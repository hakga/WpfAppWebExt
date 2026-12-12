using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WpfAppCard;

namespace WpfAppWebExt {
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window {
        private const string readerName = "Sony FeliCa Port/PaSoRi 3.0 0";
        private readonly Stream _stdoutStream = Console.OpenStandardOutput();
        // 終了時に受信ループを確実に停止・破棄するため CancellationTokenSource を保持
        private readonly CancellationTokenSource _listenerCts = new();
        private readonly CardReaderAdapter _adapter;
        private readonly NativeMessageListener _listener;
        // Loaded イベント再発火による二重初期化を防止
        private bool _isInitialized;

        public MainWindow() {
            InitializeComponent();
            CardReaderNameBox.Text = readerName;
            _adapter = new CardReaderAdapter(readerName, _stdoutStream, SannerLog, ErrorLog);
            _listener = new NativeMessageListener(_stdoutStream, ReceiverLog, ErrorLog, _listenerCts);

            Loaded += MainWindow_Loaded;

            SendJsonButton.Click += async (_, __) => {
                string json = JsonInputBox.Text;
                // ログに書き込み
                ErrorLog.AppendText($"送信： {json}\n");
                ErrorLog.ScrollToEnd();
                try {
                    // ウィンドウ終了時に送信処理を安全に中断できるよう _listenerCts.Token を渡す
                    await StreamWriterHelper.WriteJsonAsync(_stdoutStream, new { Text = json }, _listenerCts.Token);
                } catch (OperationCanceledException) {
                    // 終了処理中のキャンセルは無視
                } catch (Exception ex) {
                    ErrorLog.AppendText($"エラー：送信失敗: {ex.Message}\n");
                    ErrorLog.ScrollToEnd();
                }
            };
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e) {
            if (_isInitialized) {
                return;
            }
            _isInitialized = true;

            try {
                // カードリーダー初期化と Native Messaging 受信を独立して並行開始（一方の遅延・失敗で他方を止めない）
                Task initCardReaderTask = InitializeCardReaderSafeAsync();
                Task listenWebTask = ListenToWebSafeAsync();
                await Task.WhenAll(initCardReaderTask, listenWebTask);
            } catch (Exception ex) {
                // async void からの未処理例外によるアプリ強制終了を防止
                AppendErrorSafe($"起動時エラー: {ex.Message}\n");
            }
        }

        private async Task InitializeCardReaderSafeAsync() {
            try {
                await _adapter.InitializeAsync();
            } catch (Exception ex) {
                AppendErrorSafe($"カードリーダー初期化失敗: {ex.Message}\n");
            }
        }

        private async Task ListenToWebSafeAsync() {
            try {
                await _listener.ListenToWeb();
            } catch (Exception ex) {
                AppendErrorSafe($"受信ループ異常終了: {ex.Message}\n");
            }
        }

        private void AppendErrorSafe(string text) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }
                ErrorLog.AppendText(text);
                ErrorLog.ScrollToEnd();
            });
        }

        // ウィンドウ終了時に受信ループ・PCSC監視・標準出力ストリームを確実に解放
        protected override void OnClosed(EventArgs e) {
            try {
                _listenerCts.Cancel();
            } catch (ObjectDisposedException) {
            }

            _adapter.Dispose();
            _stdoutStream.Dispose();
            _listenerCts.Dispose();

            base.OnClosed(e);
        }
    }
}
