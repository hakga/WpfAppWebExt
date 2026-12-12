using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace WpfAppWebExt {
    class NativeMessageListener {
        // 不正な巨大ペイロードによる過剰メモリ確保を防ぐ受信上限
        private const int MaxIncomingMessageBytes = 1024 * 1024; // 1MB
        private const int BodyReadTimeoutMs = 5000;

        private readonly CancellationTokenSource _cts;
        private readonly Stream _stdout;
        private readonly TextBox ReceiverLog;
        private readonly TextBox ErrorLog;
        public NativeMessageListener(Stream stream, TextBox ReceiverLog, TextBox ErrorLog, CancellationTokenSource cancellationToken) {
            _stdout = stream;
            this.ReceiverLog = ReceiverLog;
            this.ErrorLog = ErrorLog;
            this._cts = cancellationToken;
        }
        public async Task ListenToWeb() {
            try {
                // Dispose 後もトークン参照で例外にならないよう CancellationToken を取得しておく
                var token = _cts.Token;
                using var _stdin = Console.OpenStandardInput();

                while (!token.IsCancellationRequested) {
                    try {
                        // JSON長さ（4バイト）を待機（次メッセージ待ちはタイムアウトなし）
                        byte[] lengthBytes = await StreamReaderHelper.ReadBytesAsync(_stdin, 4, null, token);
                        int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);

                        // 不正な長さヘッダを検知した場合はストリーム同期不能のため受信ループを終了
                        if (length <= 0 || length > MaxIncomingMessageBytes) {
                            AppendError($"不正なメッセージ長を受信しました: {length} bytes（許容範囲: 1..{MaxIncomingMessageBytes}）");
                            break;
                        }

                        // JSON本体を読み取り（ヘッダ受信後の本文待ちはタイムアウトあり）
                        byte[] jsonBytes = await StreamReaderHelper.ReadBytesAsync(_stdin, length, BodyReadTimeoutMs, token);
                        string json = Encoding.UTF8.GetString(jsonBytes);

                        // JSONを解析して命令を判定（汎用化）
                        try {
                            using var doc = JsonDocument.Parse(json);
                            var root = doc.RootElement;

                            // ルートが JSON オブジェクト以外でも受信ループを終了させずエラー応答を返して継続
                            if (root.ValueKind != JsonValueKind.Object) {
                                AppendError($"JSONルート要素がオブジェクトではありません: {root.ValueKind}");
                                await StreamWriterHelper.WriteJsonAsync(_stdout, new { error = "invalid_json", message = "JSON root must be an object." }, token);
                                continue;
                            }

                            string? command = null;
                            if (root.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String) {
                                command = cmdProp.GetString();
                            }

                            // シンプルな { key:value } を文字列辞書に格納
                            var payload = new Dictionary<string, string?>();
                            foreach (var prop in root.EnumerateObject()) {
                                if (prop.Value.ValueKind == JsonValueKind.String) {
                                    payload[prop.Name] = prop.Value.GetString();
                                } else {
                                    // string 以外はそのまま RawText を入れる（簡易）
                                    payload[prop.Name] = prop.Value.GetRawText();
                                }
                            }

                            object response;
                            bool shouldStop = false;

                            // サンプルで想定するコマンド群（必要に応じて増やす／実処理を呼ぶ）
                            switch (command) {
                                case "scan":
                                    // 実処理（スキャン開始）を呼ぶ場合は Scanner インスタンス等を渡す設計に変更してください
                                    response = new { ok = "scan started" };
                                    break;
                                case "status":
                                    response = new { status = "ok" };
                                    break;
                                case "ping":
                                    response = new { pong = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                                    break;
                                case "stop":
                                    // 応答を送り終えてからループを停止する
                                    shouldStop = true;
                                    response = new { ok = "stopping" };
                                    break;
                                case "echo":
                                    // 受け取った payload をそのまま返す
                                    response = new { echo = payload };
                                    break;
                                default:
                                    response = new { error = "unknown command", command = command };
                                    break;
                            }

                            await StreamWriterHelper.WriteJsonAsync(_stdout, response, token);
                            if (shouldStop) {
                                _cts.Cancel();
                            }
                        } catch (JsonException jex) {
                            AppendError("JSON parse error: " + jex.Message);
                            await StreamWriterHelper.WriteJsonAsync(_stdout, new { error = "invalid_json", message = jex.Message }, token);
                        }

                        // UI に表示（終了処理中でも例外にならないよう安全に非同期更新）
                        AppendTextSafe(ReceiverLog, $"受信： {json}\n");
                    } catch (TimeoutException tex) {
                        AppendError($"本文の受信がタイムアウトしました: {tex.Message}");
                        break;
                    } catch (OperationCanceledException) {
                        AppendError("受信処理がキャンセルされました。");
                        break;
                    } catch (EndOfStreamException) {
                        AppendError("ストリームが閉じられました。終了します。");
                        break;
                    } catch (ObjectDisposedException) {
                        // ウィンドウ終了時のストリーム・CTS 破棄による終了
                        break;
                    } catch (Exception ex) {
                        AppendError($"エラー: {ex.Message}");
                        break;
                    }
                }
            } catch (ObjectDisposedException) {
                // 終了処理中の破棄は無視
            } catch (Exception ex) {
                AppendError($"初期化失敗: {ex.Message}");
            }
        }

        // エラーログにメッセージ追加（同期 Dispatcher.Invoke を避け、シャットダウン中も安全にスキップ）
        private void AppendError(string message) {
            AppendTextSafe(ErrorLog, $"[エラー] {message}\n");
        }

        private static void AppendTextSafe(TextBox target, string text) {
            var dispatcher = target.Dispatcher;
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) {
                return;
            }

            _ = dispatcher.InvokeAsync(() => {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) {
                    return;
                }
                target.AppendText(text);
                target.ScrollToEnd();
            });
        }
    }
}
