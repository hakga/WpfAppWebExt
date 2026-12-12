using PCSC.Exceptions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Controls;
using WpfAppWebExt;

namespace WpfAppCard {
    // CardReader（ISCardMonitor）および非同期送信ワーカーを安全に終了するため IDisposable を実装
    internal class CardReaderAdapter : IDisposable {
        private string _readerName;
        private readonly Stream _stdoutStream;
        private readonly TextBox _readViewer;
        private readonly TextBox _logViewer;
        // PCSC監視スレッド上での .Wait() 同期ブロックを廃止し、非同期キュー経由で送信する
        private readonly Channel<object> _sendChannel = Channel.CreateUnbounded<object>(new UnboundedChannelOptions {
            SingleReader = true
        });
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly Task _sendWorkerTask;
        private int _disposed;

        public CardReader? cardReader;

        public CardReaderAdapter(string readerName, Stream stdoutStream, TextBox readViewer, TextBox LogViewer) {
            _readerName = readerName;
            _stdoutStream = stdoutStream;
            _readViewer = readViewer;
            _logViewer = LogViewer;
            _sendWorkerTask = Task.Run(ProcessSendQueueAsync);
        }

        public async Task InitializeAsync() {
            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            string[] readers;
            try {
                // UIスレッドをブロックしないようバックグラウンドでリーダー一覧を取得
                readers = await Task.Run(CardReader.DetectReaders).ConfigureAwait(false);
            } catch (NoServiceException ex) {
                AppendTextSafe(_logViewer, $"Smart Card サービスが利用できません: {ex.Message}\n");
                return;
            } catch (PCSCException ex) {
                AppendTextSafe(_logViewer, $"リーダー検出エラー ({ex.SCardError}): {ex.Message}\n");
                return;
            } catch (Exception ex) {
                AppendTextSafe(_logViewer, $"リーダー検出エラー: {ex.Message}\n");
                return;
            }

            if (readers.Length == 0) {
                AppendTextSafe(_logViewer, "No card readers found.\n");
                return;
            }

            // 完全一致するリーダーがあれば優先し、なければ先頭一致候補からリビジョン最大のものを選ぶ
            var matched = Array.Find(readers, r => string.Equals(r, _readerName, StringComparison.OrdinalIgnoreCase));
            if (matched != null) {
                _readerName = matched;
            } else {
                AppendTextSafe(_logViewer, $"Available readers: {string.Join(", ", readers)}\n");
                string prefix = _readerName.Substring(0, Math.Min(10, _readerName.Length));
                var candidates = readers
                    .Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToArray();

                if (candidates.Length == 0) {
                    AppendTextSafe(_logViewer, $"Specified reader '{_readerName}' not found.\n");
                    return;
                }

                // 数値トークンを考慮した自然順比較でリビジョンが最大のリーダーを選択
                _readerName = SelectLatestRevision(candidates);
            }

            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            // 旧インスタンスがあれば破棄してから単一の CardReader で監視を開始（ISCardMonitor リーク防止）
            cardReader?.Dispose();
            var reader = new CardReader(_readerName);
            cardReader = reader;

            reader.StartMonitoring(
                pid => {
                    AppendTextSafe(_readViewer, $"PID: {pid}\n");
                    // 同期 .Wait() を行わず送信キューへ投入して PCSC スレッドを即座に解放
                    _sendChannel.Writer.TryWrite(new { pid = pid });
                },
                msg => {
                    AppendTextSafe(_logViewer, $"{msg}\n");
                }
            );

            // 不要だった Thread.Sleep(1000) を削除し、監視開始直後に初期化完了を記録
            AppendTextSafe(_logViewer, $"CardReader '{_readerName}' initialized.\n");
        }

        // キューに積まれた送信データをバックグラウンドで順次送信（送信失敗時も監視スレッドを止めない）
        private async Task ProcessSendQueueAsync() {
            var token = _disposeCts.Token;
            try {
                await foreach (var payload in _sendChannel.Reader.ReadAllAsync(token).ConfigureAwait(false)) {
                    try {
                        await StreamWriterHelper.WriteJsonAsync(_stdoutStream, payload, token).ConfigureAwait(false);
                    } catch (OperationCanceledException) {
                        break;
                    } catch (ObjectDisposedException) {
                        break;
                    } catch (Exception ex) {
                        AppendTextSafe(_logViewer, $"PID送信エラー: {ex.Message}\n");
                    }
                }
            } catch (OperationCanceledException) {
                // Dispose による正常終了
            }
        }

        // 同期 Dispatcher.Invoke によるデッドロックを防ぎ、終了処理中も安全にスキップする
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

        private static string SelectLatestRevision(IEnumerable<string> candidates) {
            return candidates.OrderByDescending(s => s, NaturalStringComparer.Instance).First();
        }

        // 二重解放を防ぎつつ、PCSC監視と非同期送信ワーカーを安全に停止・破棄する
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) {
                return;
            }

            cardReader?.Dispose();
            cardReader = null;
            _sendChannel.Writer.TryComplete();
            _disposeCts.Cancel();
            _disposeCts.Dispose();
        }

        // 数値部分を数値として比較する自然順コンパレータ（例: "3.10" > "3.8"）
        private sealed class NaturalStringComparer : IComparer<string> {
            public static readonly NaturalStringComparer Instance = new();

            public int Compare(string? x, string? y) {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;

                int ix = 0, iy = 0;
                while (ix < x.Length && iy < y.Length) {
                    if (char.IsDigit(x[ix]) && char.IsDigit(y[iy])) {
                        int sx = ix, sy = iy;
                        while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                        while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                        int cmp = CompareNumericTokens(x.AsSpan(sx, ix - sx), y.AsSpan(sy, iy - sy));
                        if (cmp != 0) return cmp;
                    } else {
                        int cmp = char.ToUpperInvariant(x[ix]).CompareTo(char.ToUpperInvariant(y[iy]));
                        if (cmp != 0) return cmp;
                        ix++;
                        iy++;
                    }
                }
                return x.Length.CompareTo(y.Length);
            }

            private static int CompareNumericTokens(ReadOnlySpan<char> a, ReadOnlySpan<char> b) {
                var ta = a.TrimStart('0');
                var tb = b.TrimStart('0');
                if (ta.Length != tb.Length) return ta.Length.CompareTo(tb.Length);
                int cmp = ta.SequenceCompareTo(tb);
                return cmp != 0 ? cmp : a.Length.CompareTo(b.Length);
            }
        }
    }
}
