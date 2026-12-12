using PCSC;
using PCSC.Monitoring;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Controls;
using WpfAppWebExt;

namespace WpfAppCard {
    internal class CardReaderAdapter {
        private string _readerName;
        private Stream _stdoutStream;
        private TextBox _readViewer;
        private TextBox _logViewer;
        public CardReader cardReader;
        public CardReaderAdapter(string readerName, Stream stdoutStream, TextBox readViewer, TextBox LogViewer) {
            _readerName = readerName;
            _stdoutStream = stdoutStream;
            _readViewer = readViewer;
            _logViewer = LogViewer;
            cardReader = new CardReader(_readerName);
        }
        async public Task InitializeAsync() {
            var readers = cardReader.Detect();
            // 指定リーダー名と完全一致しない場合のみ代替候補を検索（一致時も後続の監視を必ず開始する）
            if (readers != _readerName) {
                if (string.IsNullOrEmpty(readers)) {
                    _logViewer.AppendText("No card readers found.\n");
                    return;
                }

                _logViewer.AppendText($"Available readers: {readers}\n");
                // 10文字未満のリーダー名でも例外にならないよう長さを制限して先頭一致候補を検索
                string prefix = _readerName.Substring(0, Math.Min(10, _readerName.Length));
                var reader = readers.Split(",").Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
                if (reader == null) {
                    _logViewer.AppendText($"Specified reader '{_readerName}' not found.\n");
                    return;
                }
                cardReader = new CardReader(_readerName = reader);
            }

            var monitor = MonitorFactory.Instance.Create(SCardScope.System);

            cardReader.CardInserted(monitor,
                pid => {
                    _readViewer.Dispatcher.Invoke(() => {
                        _readViewer.AppendText($"PID: {pid}\n");
                    });
                    StreamWriterHelper.WriteJsonAsync(_stdoutStream, new { pid = pid }, System.Threading.CancellationToken.None).Wait();
                },
                msg => {
                    _logViewer.Dispatcher.Invoke(() => {
                        _logViewer.AppendText($"{msg}\n");
                    });
                }
            );

            await Task.Run(() => {
                System.Threading.Thread.Sleep(1000);
                _logViewer.Dispatcher.Invoke(() => {
                    _logViewer.AppendText($"CardReader '{_readerName}' initialized.\n");
                });
            });
        }
    }
}