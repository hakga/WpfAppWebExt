using PCSC;
using PCSC.Exceptions;
using PCSC.Iso7816;
using PCSC.Monitoring;
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using WpfAppWebExt;

namespace WpfAppCard {
    /// <summary>
    /// CardReader から上位（CardReaderAdapter）へ通知する構造化コールバック群。
    /// </summary>
    internal sealed class CardReaderCallbacks {
        public Action<string>? OnCardDetected { get; init; }
        public Action<string, string, TimeSpan>? OnPidReadSucceeded { get; init; }
        public Action<string, string, string, Exception, TimeSpan>? OnPidReadFailed { get; init; }
        public Action? OnCardRemoved { get; init; }
        public Action<SCardError, Exception>? OnMonitorFaulted { get; init; }
        public Action<EventLevel, string>? OnDiagnosticLog { get; init; }
    }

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

        public bool IsMonitoring {
            get {
                lock (_syncLock) {
                    return !_disposed && _monitor != null;
                }
            }
        }

        // 利用可能なリーダー名を string[] で返す（失敗時は例外送出）
        public static string[] DetectReaders() {
            using var ctx = ContextFactory.Instance.Establish(SCardScope.System);
            return ctx.GetReaders() ?? Array.Empty<string>();
        }

        /// <summary>
        /// 単一の ISCardMonitor を生成し、カード検出・離脱・監視異常を構造化コールバックで通知する。
        /// </summary>
        public void StartMonitoring(CardReaderCallbacks callbacks) {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (string.IsNullOrEmpty(_readerName)) {
                callbacks.OnDiagnosticLog?.Invoke(EventLevel.Warn, "リーダー名が空のため監視を開始できません。");
                return;
            }

            // 既存の監視が残っていれば停止・破棄してイベント多重登録を防ぐ
            StopMonitoring();

            var monitor = MonitorFactory.Instance.Create(SCardScope.System);

            // StatusChanged は詳細調査用として DEBUG レベルで通知
            monitor.StatusChanged += (_, stateArgs) => {
                if (_disposed) {
                    return;
                }
                try {
                    callbacks.OnDiagnosticLog?.Invoke(
                        EventLevel.Debug,
                        $"リーダーステータス変化: {stateArgs.LastState} -> {stateArgs.NewState}");
                } catch {
                    // ログ通知側の例外で監視スレッドを落とさない
                }
            };

            // リーダー抜去や Smart Card サービス停止などの監視異常を自動復旧トリガーとして通知
            monitor.MonitorException += (_, ex) => {
                if (_disposed) {
                    return;
                }
                callbacks.OnMonitorFaulted?.Invoke(ex.SCardError, ex);
            };

            monitor.CardInserted += (_, _) => {
                if (_disposed) {
                    return;
                }

                string correlationId = NativeMessageProtocol.NewCorrelationId();
                var sw = Stopwatch.StartNew();
                callbacks.OnCardDetected?.Invoke(correlationId);

                try {
                    string pid = ReadPidWithRetry(callbacks.OnDiagnosticLog);
                    sw.Stop();
                    callbacks.OnPidReadSucceeded?.Invoke(correlationId, pid, sw.Elapsed);
                } catch (NoServiceException e) {
                    sw.Stop();
                    callbacks.OnPidReadFailed?.Invoke(
                        correlationId,
                        $"PCSC_{e.SCardError}",
                        $"Smart Card サービスが利用できません: {e.Message}",
                        e,
                        sw.Elapsed);
                    callbacks.OnMonitorFaulted?.Invoke(e.SCardError, e);
                } catch (PCSCException e) {
                    sw.Stop();
                    callbacks.OnPidReadFailed?.Invoke(
                        correlationId,
                        $"PCSC_{e.SCardError}",
                        $"カード読み取り失敗 ({e.SCardError}): {e.Message}",
                        e,
                        sw.Elapsed);
                    if (IsFatalMonitorError(e.SCardError)) {
                        callbacks.OnMonitorFaulted?.Invoke(e.SCardError, e);
                    }
                } catch (ApplicationException e) {
                    sw.Stop();
                    callbacks.OnPidReadFailed?.Invoke(
                        correlationId,
                        "CARD_APDU_ERROR",
                        $"カードデータ解析失敗: {e.Message}",
                        e,
                        sw.Elapsed);
                } catch (Exception e) {
                    sw.Stop();
                    callbacks.OnPidReadFailed?.Invoke(
                        correlationId,
                        "CARD_READ_UNEXPECTED",
                        $"カード読み取り中に予期しないエラーが発生しました: {e.Message}",
                        e,
                        sw.Elapsed);
                }
            };

            monitor.CardRemoved += (_, _) => {
                if (_disposed) {
                    return;
                }
                callbacks.OnCardRemoved?.Invoke();
            };

            lock (_syncLock) {
                if (_disposed) {
                    monitor.Dispose();
                    return;
                }
                _monitor = monitor;
            }

            try {
                monitor.Start(_readerName);
            } catch {
                StopMonitoring();
                throw;
            }
        }

        // 非接触カードのかざし始めによる一時的な通信失敗を吸収するため短いリトライを行う
        private string ReadPidWithRetry(Action<EventLevel, string>? onDiagnosticLog) {
            for (int attempt = 1; ; attempt++) {
                try {
                    return ReadPidOnce();
                } catch (PCSCException ex) when (attempt < ReadRetryCount && !_disposed && IsTransientCardError(ex.SCardError)) {
                    onDiagnosticLog?.Invoke(
                        EventLevel.Warn,
                        $"カード読み取りリトライ ({attempt}/{ReadRetryCount - 1}): {ex.SCardError}");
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
                and not SCardError.UnknownReader
                and not SCardError.ReaderUnavailable;

        // USB抜去やサービス停止など、監視自体の自動復旧が必要な致命的エラーを判定
        private static bool IsFatalMonitorError(SCardError error) =>
            error is SCardError.NoService
                or SCardError.ServiceStopped
                or SCardError.UnknownReader
                or SCardError.ReaderUnavailable
                or SCardError.NoReadersAvailable;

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
