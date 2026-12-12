using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WpfAppWebExt {
    static class StreamReaderHelper {
        // timeoutMs が null または 0 以下の場合はタイムアウトなしで待機する
        public static async Task<byte[]> ReadBytesAsync(Stream stream, int count, int? timeoutMs, CancellationToken token) {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count == 0) {
                return Array.Empty<byte>();
            }

            var buffer = new byte[count];
            var totalRead = 0;

            // タイマーリソースリーク防止のため using で確実に破棄
            using var timeoutCts = timeoutMs is > 0 ? new CancellationTokenSource(timeoutMs.Value) : null;
            using var linkedCts = timeoutCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, token)
                : null;
            var effectiveToken = linkedCts?.Token ?? token;

            try {
                while (totalRead < count) {
                    int read = await stream.ReadAsync(
                        buffer.AsMemory(totalRead, count - totalRead),
                        effectiveToken).ConfigureAwait(false);

                    if (read == 0)
                        throw new EndOfStreamException("Stream closed before reading all bytes.");

                    totalRead += read;
                }
            } catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !token.IsCancellationRequested) {
                // 外部からのキャンセルとタイムアウトを区別して通知
                throw new TimeoutException($"Timed out after {timeoutMs}ms while reading {count} bytes (read {totalRead} bytes).");
            }

            return buffer;
        }
    }
}
