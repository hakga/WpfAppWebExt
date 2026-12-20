using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WpfAppWebExt {
    internal static class StreamWriterHelper {
        // Chrome/Edge Native Messaging のホスト→拡張機能の上限は 1MB (1,048,576 バイト)
        public const int MaxMessageBytes = 1024 * 1024;
        // 複数スレッドからの同時書き込みによるフレーム混線を防ぐ排他ロック
        private static readonly SemaphoreSlim _writeLock = new(1, 1);

        /// <summary>
        /// オブジェクトを JSON シリアライズして Native Messaging フレームとして排他書き込みし、
        /// 書き込み・フラッシュ完了後にシリアライズ済み JSON 文字列を返す。
        /// </summary>
        public static Task<string> WriteJsonAsync(
            Stream stream,
            object obj,
            CancellationToken token,
            JsonSerializerOptions? options = null) {

            string json = JsonSerializer.Serialize(obj, options ?? NativeMessageProtocol.SerializerOptions);
            return WriteRawJsonAsync(stream, json, token);
        }

        /// <summary>
        /// 既に JSON 文字列化済みのペイロードを検証・フレーム化して排他書き込みする。
        /// </summary>
        public static async Task<string> WriteRawJsonAsync(Stream stream, string json, CancellationToken token) {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

            // Native Messaging の 1MB 送信上限チェック
            if (jsonBytes.Length > MaxMessageBytes) {
                throw new InvalidOperationException(
                    $"Outgoing Native Messaging payload ({jsonBytes.Length} bytes) exceeds the 1MB limit ({MaxMessageBytes} bytes).");
            }

            // 長さ(4バイト・リトルエンディアン)とJSON本文を1フレームにまとめて書き込み
            byte[] frame = new byte[4 + jsonBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), jsonBytes.Length);
            Buffer.BlockCopy(jsonBytes, 0, frame, 4, jsonBytes.Length);

            // 排他制御下で一括送信（UIスレッドとのデッドロック回避のため ConfigureAwait(false) を指定）
            await _writeLock.WaitAsync(token).ConfigureAwait(false);
            try {
                await stream.WriteAsync(frame.AsMemory(), token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            } finally {
                _writeLock.Release();
            }

            return json;
        }
    }
}
