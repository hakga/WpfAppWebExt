using System;
using System.Collections.Generic;
using System.IO;

namespace WpfAppWebExt {
    static class StreamReaderHelper {
        static public async Task<byte[]> ReadBytesAsync(Stream stream, int count, int timeoutMs, CancellationToken token) {
            var buffer = new byte[count];
            var totalRead = 0;
            var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, token);

            while (totalRead < count) {
                int read = await stream.ReadAsync(
                    buffer.AsMemory(totalRead, count - totalRead),
                    linkedCts.Token);

                if (read == 0)
                    throw new EndOfStreamException("Stream closed before reading all bytes.");

                totalRead += read;
            }
            return buffer;
        }
    }

}
