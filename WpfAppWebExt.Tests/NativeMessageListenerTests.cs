using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WpfAppWebExt;
using Xunit;

namespace WpfAppWebExt.Tests {
    public class NativeMessageListenerTests {
        private static async Task WriteFrameAsync(Stream stream, object payload) {
            string json = JsonSerializer.Serialize(payload, NativeMessageProtocol.SerializerOptions);
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] frame = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), body.Length);
            Buffer.BlockCopy(body, 0, frame, 4, body.Length);
            await stream.WriteAsync(frame);
            await stream.FlushAsync();
        }

        private static async Task<JsonDocument> ReadFrameAsync(Stream stream, int timeoutMs = 3000) {
            using var cts = new CancellationTokenSource(timeoutMs);
            byte[] lenBytes = await StreamReaderHelper.ReadBytesAsync(stream, 4, timeoutMs, cts.Token);
            int len = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
            byte[] body = await StreamReaderHelper.ReadBytesAsync(stream, len, timeoutMs, cts.Token);
            return JsonDocument.Parse(Encoding.UTF8.GetString(body));
        }

        [Fact]
        public async Task Handshake_Commands_Ack_Deduplication_And_EofDisconnect_WorkEndToEnd() {
            using var inServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var inClient = new AnonymousPipeClientStream(PipeDirection.In, inServer.GetClientHandleAsString());
            using var outServer = new AnonymousPipeServerStream(PipeDirection.In);
            using var outClient = new AnonymousPipeClientStream(PipeDirection.Out, outServer.GetClientHandleAsString());

            using var cts = new CancellationTokenSource();
            var events = new ConcurrentQueue<MonitorEvent>();
            var sendStatuses = new ConcurrentQueue<(string CorrelationId, CardSendStatus Status)>();
            var readerState = CardReaderState.Ready;
            int startScanCount = 0;
            int stopScanCount = 0;
            var disconnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var listener = new NativeMessageListener(
                stdout: outClient,
                cancellationTokenSource: cts,
                getReaderStatus: () => new CardReaderStatusSnapshot {
                    State = readerState,
                    ReaderName = "Sony FeliCa Port/PaSoRi 3.0 0",
                    IsMonitoring = readerState == CardReaderState.Ready
                },
                startScanAsync: () => {
                    Interlocked.Increment(ref startScanCount);
                    readerState = CardReaderState.Ready;
                    return Task.FromResult(new CommandExecutionResult {
                        Success = true,
                        Message = "監視開始",
                        ReaderStatus = new CardReaderStatusSnapshot { State = readerState, IsMonitoring = true }
                    });
                },
                stopScanAsync: _ => {
                    Interlocked.Increment(ref stopScanCount);
                    readerState = CardReaderState.Stopped;
                    return Task.FromResult(new CommandExecutionResult {
                        Success = true,
                        Message = "監視停止",
                        ReaderStatus = new CardReaderStatusSnapshot { State = readerState, IsMonitoring = false }
                    });
                },
                onEvent: ev => events.Enqueue(ev),
                onConnectionChanged: _ => { },
                onCardSendStatusUpdated: (cor, status) => sendStatuses.Enqueue((cor, status)),
                onChromeDisconnected: () => disconnectedTcs.TrySetResult(true),
                appVersion: "1.1.0",
                appStartedAt: DateTimeOffset.Now,
                stdinOverride: inClient,
                isInputRedirectedOverride: true,
                ackTimeoutMs: 400,
                pingTimeoutMs: 400);

            Task listenTask = Task.Run(() => listener.ListenToWeb());

            // 1. 起動直後に WPF から hello が送られる
            using (var helloDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("hello", helloDoc.RootElement.GetProperty("type").GetString());
                Assert.Equal(1, helloDoc.RootElement.GetProperty("version").GetInt32());
            }

            // 2. Chrome 側から hello 応答を送ると Connected になる
            await WriteFrameAsync(inServer, new {
                version = 1,
                messageId = "ext_hello_1",
                type = "hello",
                payload = new { extensionVersion = "1.0.0", isReply = true }
            });

            // 3. status.request で実際のカードリーダー状態が返る
            await WriteFrameAsync(inServer, new {
                version = 1,
                messageId = "ext_status_1",
                correlationId = "cor_st1",
                type = "status.request"
            });
            using (var statusDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("status.response", statusDoc.RootElement.GetProperty("type").GetString());
                Assert.Equal("ready", statusDoc.RootElement.GetProperty("payload").GetProperty("cardReader").GetProperty("state").GetString());
                Assert.True(statusDoc.RootElement.GetProperty("payload").GetProperty("cardReader").GetProperty("isMonitoring").GetBoolean());
            }

            // 4. scan.stop はカード監視を停止するが受信ループは止めない
            await WriteFrameAsync(inServer, new {
                version = 1,
                messageId = "ext_stop_1",
                correlationId = "cor_stop",
                type = "scan.stop"
            });
            using (var stopDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("command.result", stopDoc.RootElement.GetProperty("type").GetString());
                Assert.True(stopDoc.RootElement.GetProperty("payload").GetProperty("ok").GetBoolean());
                Assert.Equal("stopped", stopDoc.RootElement.GetProperty("payload").GetProperty("readerState").GetString());
            }
            Assert.Equal(1, stopScanCount);

            // 5. scan.stop 後も続けて scan.start を受信・処理でき、同一 messageId は重複抑止される
            await WriteFrameAsync(inServer, new {
                version = 1,
                messageId = "ext_start_dup",
                correlationId = "cor_start",
                type = "scan.start"
            });
            using (var startDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("command.result", startDoc.RootElement.GetProperty("type").GetString());
                Assert.Equal("ready", startDoc.RootElement.GetProperty("payload").GetProperty("readerState").GetString());
            }
            await WriteFrameAsync(inServer, new {
                version = 1,
                messageId = "ext_start_dup",
                correlationId = "cor_start",
                type = "scan.start"
            });
            using (var dupAck = await ReadFrameAsync(outServer)) {
                Assert.Equal("ack", dupAck.RootElement.GetProperty("type").GetString());
                Assert.Equal("duplicate", dupAck.RootElement.GetProperty("payload").GetProperty("status").GetString());
            }
            Assert.Equal(1, startScanCount);

            // 6. 旧形式コマンド {"command":"ping"} のフォールバック互換
            await WriteFrameAsync(inServer, new { command = "ping" });
            using (var pongDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("pong", pongDoc.RootElement.GetProperty("type").GetString());
            }

            // 7. card.read 送信 -> 生 PID が送信され、ログはマスク、ACK 受信で AckReceived になる
            bool sent = await listener.SendCardReadAsync("cor_card_1", "12345678", CancellationToken.None);
            Assert.True(sent);
            string cardMsgId;
            using (var cardDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("card.read", cardDoc.RootElement.GetProperty("type").GetString());
                Assert.Equal("12345678", cardDoc.RootElement.GetProperty("payload").GetProperty("pid").GetString());
                cardMsgId = cardDoc.RootElement.GetProperty("messageId").GetString()!;
            }
            await WriteFrameAsync(inServer, new {
                version = 1,
                messageId = "ext_ack_1",
                correlationId = "cor_card_1",
                type = "ack",
                payload = new { targetMessageId = cardMsgId, status = "received" }
            });

            // 8. ACK 未返却時はタイムアウトし AckTimeout になる
            await listener.SendCardReadAsync("cor_card_timeout", "99887766", CancellationToken.None);
            using (var cardDoc2 = await ReadFrameAsync(outServer)) {
                Assert.Equal("card.read", cardDoc2.RootElement.GetProperty("type").GetString());
            }
            await Task.Delay(600);

            Assert.Contains(sendStatuses, s => s.CorrelationId == "cor_card_1" && s.Status == CardSendStatus.AckReceived);
            Assert.Contains(sendStatuses, s => s.CorrelationId == "cor_card_timeout" && s.Status == CardSendStatus.AckTimeout);

            // 9. 標準入力パイプを閉じると Chrome 切断コールバックが発火しループ終了
            inServer.Dispose();
            bool disconnected = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(disconnected);
            await listenTask.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task VersionMismatch_BlocksSubsequentCardRead() {
            using var inServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var inClient = new AnonymousPipeClientStream(PipeDirection.In, inServer.GetClientHandleAsString());
            using var outServer = new AnonymousPipeServerStream(PipeDirection.In);
            using var outClient = new AnonymousPipeClientStream(PipeDirection.Out, outServer.GetClientHandleAsString());

            using var cts = new CancellationTokenSource();
            using var listener = new NativeMessageListener(
                stdout: outClient,
                cancellationTokenSource: cts,
                getReaderStatus: () => new CardReaderStatusSnapshot { State = CardReaderState.Ready },
                startScanAsync: () => Task.FromResult(new CommandExecutionResult { Success = true }),
                stopScanAsync: _ => Task.FromResult(new CommandExecutionResult { Success = true }),
                onEvent: _ => { },
                onConnectionChanged: _ => { },
                onCardSendStatusUpdated: (_, _) => { },
                onChromeDisconnected: () => { },
                appVersion: "1.1.0",
                appStartedAt: DateTimeOffset.Now,
                stdinOverride: inClient,
                isInputRedirectedOverride: true);

            Task listenTask = Task.Run(() => listener.ListenToWeb());
            using var _ = await ReadFrameAsync(outServer); // initial hello

            await WriteFrameAsync(inServer, new { version = 99, messageId = "bad_ver", type = "hello" });
            using (var errDoc = await ReadFrameAsync(outServer)) {
                Assert.Equal("error", errDoc.RootElement.GetProperty("type").GetString());
                Assert.Equal("version_mismatch", errDoc.RootElement.GetProperty("payload").GetProperty("code").GetString());
            }

            Assert.Equal(ChromeConnectionState.VersionMismatch, listener.GetConnectionSnapshot().ChromeState);
            bool sent = await listener.SendCardReadAsync("cor_blocked", "12345678", CancellationToken.None);
            Assert.False(sent);

            inServer.Dispose();
            await listenTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }
}
