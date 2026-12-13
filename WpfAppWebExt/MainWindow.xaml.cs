using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppCard;

namespace WpfAppWebExt {
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window {
        private const string readerName = "Sony FeliCa Port/PaSoRi 3.0 0";
        // 長時間稼働時の TextBox 肥大化を防ぐ最大文字数上限
        private const int MaxLogChars = 50_000;

        private readonly Stream _stdoutStream;
        // 終了時に受信ループを確実に停止・破棄するため CancellationTokenSource を保持
        private readonly CancellationTokenSource _listenerCts = new();
        private readonly CardReaderAdapter _adapter;
        private readonly NativeMessageListener _listener;
        // Loaded イベント再発火による二重初期化を防止
        private bool _isInitialized;

        public MainWindow() {
            // Native Messaging 専用の標準出力を取得した直後に Console.Out を無効化し、誤った Console.WriteLine による通信破壊を防ぐ
            _stdoutStream = Console.OpenStandardOutput();
            Console.SetOut(TextWriter.Null);

            InitializeComponent();
            CardReaderNameBox.Text = readerName;

            // 各クラスに TextBox ではなくログ出力コールバックを渡し、UI との結合を分離
            _adapter = new CardReaderAdapter(
                readerName,
                _stdoutStream,
                text => AppendLogSafe(ScannerLog, text),
                text => AppendLogSafe(ErrorLog, text));
            _listener = new NativeMessageListener(
                _stdoutStream,
                text => AppendLogSafe(ReceiverLog, text),
                text => AppendLogSafe(ErrorLog, text),
                _listenerCts);

            Loaded += MainWindow_Loaded;

            // 未実装だった「初期化」ボタンを実装（入力されたリーダー名で監視を再起動・実行中は連打防止）
            ResetButton.Click += async (_, __) => {
                ResetButton.IsEnabled = false;
                try {
                    string targetReader = CardReaderNameBox.Text;
                    AppendLogSafe(ErrorLog, $"カードリーダー再初期化: {targetReader}\n");
                    await _adapter.ReinitializeAsync(targetReader);
                } catch (Exception ex) {
                    AppendLogSafe(ErrorLog, $"カードリーダー再初期化失敗: {ex.Message}\n");
                } finally {
                    ResetButton.IsEnabled = true;
                }
            };

            SendJsonButton.Click += async (_, __) => {
                string text = JsonInputBox.Text;
                // 送信ログは送受信ログ(ReceiverLog)へ出力し、ErrorLog との役割を明確化
                AppendLogSafe(ReceiverLog, $"送信： {text}\n");
                SendJsonButton.IsEnabled = false;
                try {
                    // 既存プロトコルとの互換性維持のため { Text = ... } 形式で送信（終了時は _listenerCts.Token で中断）
                    await StreamWriterHelper.WriteJsonAsync(_stdoutStream, new { Text = text }, _listenerCts.Token);
                } catch (OperationCanceledException) {
                    // 終了処理中のキャンセルは無視
                } catch (Exception ex) {
                    AppendLogSafe(ErrorLog, $"エラー：送信失敗: {ex.Message}\n");
                } finally {
                    SendJsonButton.IsEnabled = true;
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
                AppendLogSafe(ErrorLog, $"起動時エラー: {ex.Message}\n");
            }
        }

        private async Task InitializeCardReaderSafeAsync() {
            try {
                await _adapter.InitializeAsync();
            } catch (Exception ex) {
                AppendLogSafe(ErrorLog, $"カードリーダー初期化失敗: {ex.Message}\n");
            }
        }

        private async Task ListenToWebSafeAsync() {
            try {
                await _listener.ListenToWeb();
            } catch (Exception ex) {
                AppendLogSafe(ErrorLog, $"受信ループ異常終了: {ex.Message}\n");
            }
        }

        // ログ追記を一元管理（シャットダウン中スキップ・最大文字数制限・末尾スクロール）
        private void AppendLogSafe(TextBox target, string text) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }
                target.AppendText(text);
                if (target.Text.Length > MaxLogChars) {
                    target.Text = target.Text[^MaxLogChars..];
                }
                target.ScrollToEnd();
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
