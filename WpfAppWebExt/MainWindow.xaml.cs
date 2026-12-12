using PCSC;
using PCSC.Monitoring;
using System.IO;
using System.Threading;
using System.Windows;
using WpfAppCard;

namespace WpfAppWebExt {
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window {
        private const string readerName = "Sony FeliCa Port/PaSoRi 3.0 0";
        private readonly Stream _stdoutStream = Console.OpenStandardOutput();
        CardReaderAdapter _adapter;
        NativeMessageListener _listener;
        public MainWindow() {
            InitializeComponent();
            CardReaderNameBox.Text = readerName;
            _adapter = new CardReaderAdapter(readerName, _stdoutStream, SannerLog, ErrorLog);
            _listener = new NativeMessageListener(_stdoutStream, ReceiverLog, ErrorLog, new CancellationTokenSource());

            Loaded += MainWindow_Loaded;

            SendJsonButton.Click += async (_, __) => {
                string json = JsonInputBox.Text;
                // ログに書き込み
                ErrorLog.AppendText($"送信： {json}\n");
                ErrorLog.ScrollToEnd();
                try {
                    await StreamWriterHelper.WriteJsonAsync(_stdoutStream, new { Text = JsonInputBox.Text }, CancellationToken.None);
                } catch (Exception ex) {
                    ErrorLog.AppendText($"エラー：送信失敗: {ex.Message}\n");
                    ErrorLog.ScrollToEnd();
                }
            };
        }
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e) {
            await _adapter.InitializeAsync();
            await _listener.ListenToWeb();
        }
    }
}