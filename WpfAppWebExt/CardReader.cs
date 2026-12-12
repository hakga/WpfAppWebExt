using PCSC;
using PCSC.Iso7816;
using PCSC.Monitoring;
using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Text;
using System.Threading;

namespace WpfAppCard {
    internal class CardReader {
        private IContextFactory ContextFactory;
//        private ISCardContext? _context;
        private ISCardMonitor Monitor;
        private string? ReaderName;
        public CardReader(string readerName) {
            ContextFactory = PCSC.ContextFactory.Instance;
            Monitor = MonitorFactory.Instance.Create(SCardScope.System);
            ReaderName = readerName;
        }

        public string Detect() {
            try {
                using (var ctx = PCSC.ContextFactory.Instance.Establish(SCardScope.System)) {
                    var readers = ctx.GetReaders();
                    if (readers == null || readers.Length == 0) {
                        return "";
                    } else {
                        var found = Array.Exists(readers, r => r == ReaderName);
                        return found ? ReaderName! : string.Join(",", readers);
                    }
                }
            } catch (Exception ex) {
                return $"Error enumerating readers: {ex.Message}\n";
            }
        }

        // onPidRead: 読み取った PID を渡すコールバック
        // onLog: デバッグ/エラーメッセージを渡すコールバック（任意）
        public void CardInserted(ISCardMonitor monitor, Action<string> onPidRead, Action<string>? onLog = null) {
            // StatusChanged: EventState に依存せず、利用可能なプロパティを列挙してログする
            Monitor.StatusChanged += (sender, stateArgs) => {
                try {
                    var sb = new StringBuilder();
                    var props = stateArgs.GetType().GetProperties();
/*
                    foreach (var p in props) {
                        object? val = null;
                        try { val = p.GetValue(stateArgs); } catch { val = null; }
                        if (val is byte[] bytes) {
                            sb.AppendFormat("{0}=[{1}]; ", p.Name, BitConverter.ToString(bytes));
                        } else if (val is System.Collections.IEnumerable ie && !(val is string)) {
                            var items = new List<string>();
                            foreach (var it in ie) items.Add(it?.ToString() ?? "null");
                            sb.AppendFormat("{0}=[{1}]; ", p.Name, string.Join(",", items));
                        } else {
                            sb.AppendFormat("{0}={1}; ", p.Name, val ?? "null");
                        }
                    }
*/
                    onLog?.Invoke($"StatusChanged: {sb}");
                } catch (Exception ex) {
                    onLog?.Invoke($"StatusChanged logging error: {ex.Message}\n");
                }
            };

            Monitor.CardInserted += (sender, args) => {
                try {
                    using (var context = PCSC.ContextFactory.Instance.Establish(SCardScope.System)) {
                        if (string.IsNullOrEmpty(ReaderName)) {
                            throw new ApplicationException("no card reader");
                        }

                        using (var rfidReader = context.ConnectReader(ReaderName, SCardShareMode.Shared, SCardProtocol.Any)) {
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
                            var pid = info.Trim('\0');

                            onPidRead?.Invoke(pid);
//                            onLog?.Invoke($"PID read: {pid}");
                        }
                    }
                } catch (PCSC.Exceptions.NoServiceException e) {
                    onLog?.Invoke($"NoServiceException: {e.Message}");
                } catch (PCSC.Exceptions.PCSCException e) {
                    onLog?.Invoke($"PCSCException: {e.Message}");
                } catch (ApplicationException e) {
                    onLog?.Invoke($"ApplicationException: {e.Message}");
                } catch (Exception e) {
                    onLog?.Invoke($"Exception: {e.Message}");
                }
            };

            if (!string.IsNullOrEmpty(ReaderName)) {
                Monitor.Start(ReaderName);
                onLog?.Invoke($"Monitor started for reader '{ReaderName}'.");
            } else {
                onLog?.Invoke("Monitor not started: ReaderName is null or empty.");
            }
        }
    }
}
