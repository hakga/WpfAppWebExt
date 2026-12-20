using PCSC;
using PCSC.Exceptions;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WpfAppCard;
using WpfAppWebExt;
using Xunit;

namespace WpfAppWebExt.Tests {
    public class CardReaderAdapterAndProcessTests {
        [Fact]
        public async Task AutoRecovery_RetriesConfiguredTimes_SuppressesDuplicateErrors_ThenMovesToError() {
            var states = new ConcurrentQueue<CardReaderState>();
            var events = new ConcurrentQueue<MonitorEvent>();
            int detectAttempts = 0;

            using var adapter = new CardReaderAdapter(
                readerName: "Sony FeliCa Port/PaSoRi 3.0 0",
                sendCardReadAsync: (_, _, _) => Task.FromResult(true),
                onEvent: ev => events.Enqueue(ev),
                onStateChanged: (state, _, _) => states.Enqueue(state),
                onLatestCardUpdated: _ => { },
                detectReaders: () => {
                    Interlocked.Increment(ref detectAttempts);
                    return Array.Empty<string>(); // リーダー未接続を模擬
                },
                maxAutoRecoveryAttempts: 3,
                autoRecoveryIntervalMs: 120);

            // USB 抜去などの監視異常を模擬（連続2回発火しても1回に集約されることを確認）
            var fault = new PCSCException(SCardError.UnknownReader, "USB reader removed");
            adapter.HandleMonitorFaulted(SCardError.UnknownReader, fault);
            adapter.HandleMonitorFaulted(SCardError.UnknownReader, fault);

            // 3回リトライ（約 360ms）後に Error 状態へ遷移するのを待機
            var sw = Stopwatch.StartNew();
            while (adapter.CurrentState != CardReaderState.Error && sw.ElapsedMilliseconds < 3000) {
                await Task.Delay(50);
            }

            Assert.Equal(CardReaderState.Error, adapter.CurrentState);
            Assert.Equal(3, detectAttempts);
            Assert.Contains(CardReaderState.Recovering, states);
            Assert.NotNull(adapter.LastFailureGuidance);
            Assert.Contains("リーダー再初期化", adapter.LastFailureGuidance!.RemediationsText);

            // 初期検知 1件 + 最終失敗 1件 のみ ERROR 記録（試行ごとの重複 ERROR 連打は抑止）
            int errorCount = events.Count(e => e.Level == EventLevel.Error);
            Assert.Equal(2, errorCount);
        }

        [Fact]
        public async Task WpfProcess_NativeMessagingPipe_HandshakeAndAutoExitOnStdinEof() {
            // ビルド済みの WpfAppWebExt.exe を Native Messaging ホスト同様にパイプ起動して結合検証
            string exePath = Path.Combine(
                AppContext.BaseDirectory,
                "WpfAppWebExt.exe");

            if (!File.Exists(exePath)) {
                return;
            }

            var psi = new ProcessStartInfo {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = false
            };

            using var proc = Process.Start(psi)!;
            try {
                Stream stdin = proc.StandardInput.BaseStream;
                Stream stdout = proc.StandardOutput.BaseStream;

                using var cts = new CancellationTokenSource(8000);

                // 1. WPF 起動時の hello フレームを受信
                byte[] lenBuf = await StreamReaderHelper.ReadBytesAsync(stdout, 4, 5000, cts.Token);
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                byte[] bodyBuf = await StreamReaderHelper.ReadBytesAsync(stdout, len, 5000, cts.Token);
                using (var helloDoc = JsonDocument.Parse(Encoding.UTF8.GetString(bodyBuf))) {
                    Assert.Equal("hello", helloDoc.RootElement.GetProperty("type").GetString());
                    Assert.Equal(1, helloDoc.RootElement.GetProperty("version").GetInt32());
                }

                // 2. ping を送信し pong を受信
                string pingJson = """{"version":1,"messageId":"proc_ping_1","type":"ping"}""";
                byte[] pingBytes = Encoding.UTF8.GetBytes(pingJson);
                byte[] pingFrame = new byte[4 + pingBytes.Length];
                BinaryPrimitives.WriteInt32LittleEndian(pingFrame.AsSpan(0, 4), pingBytes.Length);
                Buffer.BlockCopy(pingBytes, 0, pingFrame, 4, pingBytes.Length);
                await stdin.WriteAsync(pingFrame, cts.Token);
                await stdin.FlushAsync(cts.Token);

                byte[] pongLenBuf = await StreamReaderHelper.ReadBytesAsync(stdout, 4, 5000, cts.Token);
                int pongLen = BinaryPrimitives.ReadInt32LittleEndian(pongLenBuf);
                byte[] pongBodyBuf = await StreamReaderHelper.ReadBytesAsync(stdout, pongLen, 5000, cts.Token);
                using (var pongDoc = JsonDocument.Parse(Encoding.UTF8.GetString(pongBodyBuf))) {
                    Assert.Equal("pong", pongDoc.RootElement.GetProperty("type").GetString());
                }

                // 3. stdin を閉じると確認ダイアログなしで WPF プロセスが自動終了する
                proc.StandardInput.Close();
                bool exited = proc.WaitForExit(5000);
                Assert.True(exited, "Chrome の stdin EOF 後に WPF プロセスが自動終了しませんでした。");
            } finally {
                if (!proc.HasExited) {
                    proc.Kill(entireProcessTree: true);
                }
            }
        }

        [Fact]
        public async Task WpfProcess_StandaloneDoubleClickLaunch_StaysRunning() {
            string exePath = Path.Combine(AppContext.BaseDirectory, "WpfAppWebExt.exe");
            if (!File.Exists(exePath)) {
                return;
            }

            // エクスプローラーからのダブルクリック相当（標準入力リダイレクトなし）で起動
            var psi = new ProcessStartInfo {
                FileName = exePath,
                UseShellExecute = true
            };

            using var proc = Process.Start(psi)!;
            try {
                await Task.Delay(1500);
                Assert.False(proc.HasExited, $"単体起動直後に終了しました (ExitCode={(proc.HasExited ? proc.ExitCode : -1)})");
            } finally {
                if (!proc.HasExited) {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
        }
    }
}
