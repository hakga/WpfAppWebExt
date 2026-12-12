using PCSC;
using PCSC.Exceptions;
using PCSC.Iso7816;
using PCSC.Monitoring;
using System;
using System.Text;
using System.Threading;

namespace WpfAppCard {
    // ISCardMonitor の確実な解放のため IDisposable を実装
    internal class CardReader : IDisposable {
        private const int ReadRetryCount = 3;
        private const int ReadRetryDelayMs = 100;

        private readonly IContextFactory _contextFactory;
        private readonly string? _readerName;
        private readonly object _syncLock = new();
        private ISCardMonitor? _monitor;
        private bool _disposed;

        public CardReader(string readerName) {
            _contextFactory = ContextFactory.Instance;
            _readerName = readerName;
        }

        // カンマ結合やエラー文字列混在を廃止し、利用可能なリーダー名を string[] で返す（失敗時は例外送出）
        public static string[] DetectReaders() {
            using var ctx = ContextFactory.Instance.Establish(SCardScope.System);
            return ctx.GetReaders() ?? Array.Empty<string>();
        }

        // 未使用だった外部 monitor 引数を廃止し、本クラス内で単一の ISCardMonitor を管理する
        // onPidRead: 読み取った PID を渡すコールバック
        // onLog: デバッグ/エラーメッセージを渡すコールバック（任意）
        public void StartMonitoring(Action<string> onPidRead, Action<string>? onLog = null) {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (string.IsNullOrEmpty(_readerName)) {
                onLog?.Invoke("Monitor not started: ReaderName is null or empty.");
                return;
            }

            // 既存の監視が残っていれば停止・破棄してイベント多重登録を防ぐ
            StopMonitoring();

            var monitor = MonitorFactory.Instance.Create(SCardScope.System);

            // StatusChanged: 状態変化を通知（空ログ・リフレクション負荷を避け、必要時のみ拡張）
            monitor.StatusChanged += (sender, stateArgs) => {
                try {
                    onLog?.Invoke($"StatusChanged: {stateArgs.LastState} -> {stateArgs.NewState}");
                } catch (Exception ex) {
                    onLog?.Invoke($"StatusChanged logging error: {ex.Message}");
                }
            };

            // リーダー抜去や Smart Card サービス停止などの監視エラーを検知して通知
            monitor.MonitorException += (sender, ex) => {
                onLog?.Invoke($"MonitorException: {ex.SCardError} ({ex.Message})");
            };

            monitor.CardInserted += (sender, args) => {
                if (_disposed) {
                    return;
                }

                try {
                    string pid = ReadPidWithRetry(onLog);
                    onPidRead?.Invoke(pid);
                } catch (NoServiceException e) {
                    onLog?.Invoke($"NoServiceException: {e.Message}");
                } catch (PCSCException e) {
                    onLog?.Invoke($"PCSCException: {e.SCardError} ({e.Message})");
                } catch (ApplicationException e) {
                    onLog?.Invoke($"ApplicationException: {e.Message}");
                } catch (Exception e) {
                    onLog?.Invoke($"Exception: {e.Message}");
                }
            };

            lock (_syncLock) {
                if (_disposed) {
                    monitor.Dispose();
                    return;
                }
                _monitor = monitor;
            }

            monitor.Start(_readerName);
            onLog?.Invoke($"Monitor started for reader '{_readerName}'.");
        }

        // 非接触カードのかざし始めによる一時的な通信失敗を吸収するため短いリトライを行う
        private string ReadPidWithRetry(Action<string>? onLog) {
            for (int attempt = 1; ; attempt++) {
                try {
                    return ReadPidOnce();
                } catch (PCSCException ex) when (attempt < ReadRetryCount && !_disposed && IsTransientCardError(ex.SCardError)) {
                    onLog?.Invoke($"カード読み取りリトライ ({attempt}/{ReadRetryCount - 1}): {ex.SCardError}");
                    Thread.Sleep(ReadRetryDelayMs);
                }
            }
        }

        // サービス停止やカード抜去など、リトライしても回復しないエラーを除外
        private static bool IsTransientCardError(SCardError error) =>
            error is not SCardError.NoService
                and not SCardError.ServiceStopped
                and not SCardError.RemovedCard
                and not SCardError.NoSmartcard
                and not SCardError.UnknownReader;

        private string ReadPidOnce() {
            using var context = _contextFactory.Establish(SCardScope.System);
            if (string.IsNullOrEmpty(_readerName)) {
                throw new ApplicationException("no card reader");
            }

            using var rfidReader = context.ConnectReader(_readerName, SCardShareMode.Shared, SCardProtocol.Any);
            // 連続する APDU 通信中に他プロセスのアクセスが割り込まないようトランザクションで保護
            using var transaction = rfidReader.Transaction(SCardReaderDisposition.Leave);

            var apduGetData = new CommandApdu(IsoCase.Case2Short, rfidReader.Protocol) {
                CLA = 0xFF,
                Instruction = InstructionCode.GetData,
                P1 = 0x00,
                P2 = 0x00,
                Le = 0
            };
            var sendPci = SCardPCI.GetPci(rfidReader.Protocol);
            var receivePci = new SCardPCI();
            var receiveBuffer = new byte[256];
            var commandGetData = apduGetData.ToArray();
            var bytesReceived = rfidReader.Transmit(
                sendPci,
                commandGetData,
                commandGetData.Length,
                receivePci,
                receiveBuffer,
                receiveBuffer.Length);

            // 応答が不正(2バイト未満)な場合に SW1/SW2 参照で例外にならないよう整形
            static string FormatSw(ResponseApdu res) => res.IsValid ? $"{res.SW1:X2}{res.SW2:X2}" : "invalid";

            // GetData 応答の SW1/SW2=9000（正常終了）とデータ有無を検証
            var responseGetData = new ResponseApdu(receiveBuffer, bytesReceived, IsoCase.Case2Short, rfidReader.Protocol);
            if (!responseGetData.IsValid || responseGetData.SW1 != 0x90 || responseGetData.SW2 != 0x00 || !responseGetData.HasData) {
                throw new ApplicationException($"cannot read uid (SW={FormatSw(responseGetData)})");
            }

            byte[] ReadBinary(byte[] dataIn) {
                var apduSelectFile = new CommandApdu(IsoCase.Case4Short, rfidReader.Protocol) {
                    CLA = 0xFF,
                    Instruction = InstructionCode.SelectFile,
                    P1 = 0x00,
                    P2 = 0x01,
                    Data = dataIn,
                    Le = 0
                };
                var commandSelectFile = apduSelectFile.ToArray();
                var bytesReceivedSelectedFile = rfidReader.Transmit(
                    sendPci,
                    commandSelectFile,
                    commandSelectFile.Length,
                    receivePci,
                    receiveBuffer,
                    receiveBuffer.Length);

                // SelectFile コマンドに合わせて Case4Short で解析し、SW1/SW2=9000 を検証
                var responseApdu = new ResponseApdu(receiveBuffer, bytesReceivedSelectedFile, IsoCase.Case4Short, rfidReader.Protocol);
                if (!responseApdu.IsValid || responseApdu.SW1 != 0x90 || responseApdu.SW2 != 0x00) {
                    throw new ApplicationException($"SelectFile failed (SW={FormatSw(responseApdu)})");
                }

                var apduReadBinary = new CommandApdu(IsoCase.Case2Short, rfidReader.Protocol) {
                    CLA = 0xFF,
                    Instruction = InstructionCode.ReadBinary,
                    P1 = 0x00,
                    P2 = 0x00,
                    Le = 0
                };
                var commandReadBinary = apduReadBinary.ToArray();
                var bytesReceivedReadBinary = rfidReader.Transmit(
                    sendPci,
                    commandReadBinary,
                    commandReadBinary.Length,
                    receivePci,
                    receiveBuffer,
                    receiveBuffer.Length);

                // ReadBinary 応答の SW1/SW2=9000 とデータ有無を検証
                var responseApduReadBinary = new ResponseApdu(receiveBuffer, bytesReceivedReadBinary, IsoCase.Case2Short, rfidReader.Protocol);
                if (!responseApduReadBinary.IsValid || responseApduReadBinary.SW1 != 0x90 || responseApduReadBinary.SW2 != 0x00 || !responseApduReadBinary.HasData) {
                    throw new ApplicationException($"cannot read pid (SW={FormatSw(responseApduReadBinary)})");
                }

                // 末尾のステータスワード(SW1/SW2)混入を防ぐため GetData() でデータ本体のみ取得
                var data = responseApduReadBinary.GetData();
                var len = Math.Min(16, data.Length);
                var outBuf = new byte[len];
                Array.Copy(data, outBuf, len);
                return outBuf;
            }

            var receiveBytes = ReadBinary(new byte[] { 0x0B, 0x01 });
            string info = Encoding.ASCII.GetString(receiveBytes);
            return info.Trim('\0');
        }

        // ロック外で Cancel/Dispose を実行し、イベントコールバックとのデッドロックを防ぐ
        public void StopMonitoring() {
            ISCardMonitor? monitor;
            lock (_syncLock) {
                monitor = _monitor;
                _monitor = null;
            }

            if (monitor == null) {
                return;
            }

            try {
                monitor.Cancel();
            } catch {
                // 既に停止済み・サービス停止時の例外は無視して確実に Dispose へ進む
            } finally {
                monitor.Dispose();
            }
        }

        public void Dispose() {
            lock (_syncLock) {
                if (_disposed) {
                    return;
                }
                _disposed = true;
            }
            StopMonitoring();
        }
    }
}
