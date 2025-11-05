using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace WpfAppWebExt {
    class NativeMessageListener {
        CancellationTokenSource? _cts;
        private readonly Stream _stdout;
        private readonly TextBox ReceiverLog;
        private readonly TextBox ErrorLog;
        public NativeMessageListener(Stream stream, TextBox ReceiverLog, TextBox ErrorLog) {
            _stdout = stream;
            this.ReceiverLog = ReceiverLog;
            this.ErrorLog = ErrorLog;
        }
        public async Task ListenToWeb() {
            _cts = new CancellationTokenSource();
            try {
                var _stdin = Console.OpenStandardInput();

                while (!_cts.Token.IsCancellationRequested) {
                    try {
                        // JSON長さ（4バイト）を非同期で取得（タイムアウト5秒）
                        byte[] lengthBytes = await StreamReaderHelper.ReadBytesAsync(_stdin, 4, 5000, _cts.Token);
                        int length = BitConverter.ToInt32(lengthBytes, 0);

                        // JSON本体を読み取り
                        byte[] jsonBytes = await StreamReaderHelper.ReadBytesAsync(_stdin, length, 5000, _cts.Token);
                        string json = Encoding.UTF8.GetString(jsonBytes);

                        // JSONを解析して命令を判定
                        if (json.Contains("\"command\":\"scan\"")) {
                            StreamWriterHelper.WriteJsonAsync(_stdout, new { ok = "ok" }, System.Threading.CancellationToken.None).Wait();
                        }

                        // UI に表示（受信ログ）
                        await ReceiverLog.Dispatcher.InvokeAsync(() => {
                            ReceiverLog.AppendText($"受信： {json}\n");
                            ReceiverLog.ScrollToEnd();
                        });
                    } catch (OperationCanceledException) {
                        AppendError("受信処理がキャンセルされました。");
                        break;
                    } catch (EndOfStreamException) {
                        AppendError("ストリームが閉じられました。終了します。");
                        break;
                    } catch (Exception ex) {
                        AppendError($"エラー: {ex.Message}");
                        break;
                    }
                }
            } catch (Exception ex) {
                AppendError($"初期化失敗: {ex.Message}");
            }
        }
        // エラーログにメッセージ追加
        private void AppendError(string message) {
            ErrorLog.Dispatcher.Invoke(() => {
                ErrorLog.AppendText($"[エラー] {message}\n");
            });
        }
    }
}
