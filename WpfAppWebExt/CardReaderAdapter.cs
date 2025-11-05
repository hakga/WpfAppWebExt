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
            if (readers == _readerName) {
            } else {
                if (string.IsNullOrEmpty(readers)) {
                    _logViewer.AppendText("No card readers found.\n");
                    return;
                } else {
                    _logViewer.AppendText($"Available readers: {readers}\n");
                    // リビジョンの違いであれば新しい方を採用する
                    string prefix = _readerName.Substring(0, 10);   // 先頭10文字が一致したものの中でリビジョンが最大のものを選ぶ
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
}