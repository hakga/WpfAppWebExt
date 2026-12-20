using System;
using System.IO;
using System.Linq;
using WpfAppWebExt;
using Xunit;

namespace WpfAppWebExt.Tests {
    public class PidMaskingAndErrorLogTests {
        [Theory]
        [InlineData("12345678", "****5678")]
        [InlineData("ABCDEF1234567890", "****7890")]
        [InlineData("1234", "****")]
        [InlineData("12", "****")]
        [InlineData("", "")]
        [InlineData(null, "")]
        public void MaskPid_AppliesExpectedMasking(string? input, string expected) {
            Assert.Equal(expected, PidMaskingHelper.MaskPid(input));
        }

        [Fact]
        public void MaskJsonPayload_MasksNestedPidWithoutLeakingPlaintext() {
            string raw = """{"version":1,"type":"card.read","payload":{"pid":"12345678","extra":"ok"}}""";
            string masked = PidMaskingHelper.MaskJsonPayload(raw);

            Assert.DoesNotContain("12345678", masked);
            Assert.Contains("****5678", masked);
            Assert.Contains("\"extra\": \"ok\"", masked);
        }

        [Fact]
        public void OverallStatus_TreatsReadyAndReadingAsNormal() {
            Assert.Equal(
                OverallStatus.Normal,
                AppStateDisplay.ComputeOverallStatus(CardReaderState.Ready, ChromeConnectionState.Connected, CommunicationHealth.Normal));
            Assert.Equal(
                OverallStatus.Normal,
                AppStateDisplay.ComputeOverallStatus(CardReaderState.Reading, ChromeConnectionState.Connected, CommunicationHealth.Normal));
            Assert.Equal(
                OverallStatus.Warning,
                AppStateDisplay.ComputeOverallStatus(CardReaderState.Recovering, ChromeConnectionState.Connected, CommunicationHealth.Normal));
            Assert.Equal(
                OverallStatus.Error,
                AppStateDisplay.ComputeOverallStatus(CardReaderState.Error, ChromeConnectionState.Connected, CommunicationHealth.Normal));
            Assert.Equal(
                OverallStatus.Error,
                AppStateDisplay.ComputeOverallStatus(CardReaderState.Ready, ChromeConnectionState.VersionMismatch, CommunicationHealth.Normal));
        }

        [Fact]
        public void ErrorLogWriter_WritesOnlyErrorAndCritical_AndRedactsPid() {
            string tempDir = Path.Combine(Path.GetTempPath(), "WpfAppWebExt_Test_" + Guid.NewGuid().ToString("N"));
            try {
                var fixedNow = new DateTimeOffset(2026, 12, 19, 16, 0, 0, TimeSpan.FromHours(9));
                using var writer = new ErrorLogWriter(tempDir, maxFileBytes: 1024 * 1024, retentionDays: 30, clock: () => fixedNow);

                // INFO / WARN は保存されない
                Assert.False(writer.Write(new MonitorEvent {
                    Timestamp = fixedNow,
                    Category = EventCategory.Card,
                    Level = EventLevel.Info,
                    EventName = "PID読み取り",
                    Message = "通常ログ",
                    RawPid = "12345678"
                }));
                Assert.False(writer.Write(new MonitorEvent {
                    Timestamp = fixedNow,
                    Category = EventCategory.Card,
                    Level = EventLevel.Warn,
                    EventName = "警告ログ",
                    Message = "一時リトライ"
                }));
                Assert.False(Directory.Exists(tempDir) && Directory.GetFiles(tempDir).Length > 0);

                // ERROR のみ保存され、PID は確実に除去される
                Assert.True(writer.Write(new MonitorEvent {
                    Timestamp = fixedNow,
                    Category = EventCategory.Send,
                    Level = EventLevel.Error,
                    EventName = "ブラウザ送信",
                    Message = "送信失敗 PID: 12345678",
                    RawPid = "12345678",
                    CorrelationId = "cor_test01",
                    ErrorCode = "NM_WRITE_ERROR",
                    ExceptionDetails = "System.IO.IOException: broken pipe {\"pid\":\"12345678\"}"
                }));

                string logPath = Path.Combine(tempDir, "20261219-error.log");
                Assert.True(File.Exists(logPath));
                string content = File.ReadAllText(logPath);

                Assert.Contains("NM_WRITE_ERROR", content);
                Assert.Contains("cor_test01", content);
                Assert.DoesNotContain("12345678", content);
                Assert.Contains("[REDACTED_PID]", content);
            } finally {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void ErrorLogWriter_RotatesWhenMaxBytesExceeded_AndDeletesExpiredFiles() {
            string tempDir = Path.Combine(Path.GetTempPath(), "WpfAppWebExt_Rot_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try {
                // 31日前の古いログを配置
                string oldFile = Path.Combine(tempDir, "20261101-error.log");
                File.WriteAllText(oldFile, "old error log");

                var fixedNow = new DateTimeOffset(2026, 12, 19, 16, 0, 0, TimeSpan.FromHours(9));
                // テスト用に上限 200 bytes でローテーションを検証
                using var writer = new ErrorLogWriter(tempDir, maxFileBytes: 200, retentionDays: 30, clock: () => fixedNow);

                Assert.False(File.Exists(oldFile));

                writer.Write(new MonitorEvent {
                    Timestamp = fixedNow,
                    Category = EventCategory.System,
                    Level = EventLevel.Error,
                    EventName = "エラー1",
                    Message = new string('A', 220),
                    ErrorCode = "ERR_1"
                });
                writer.Write(new MonitorEvent {
                    Timestamp = fixedNow,
                    Category = EventCategory.System,
                    Level = EventLevel.Critical,
                    EventName = "エラー2",
                    Message = "2件目のエラー",
                    ErrorCode = "ERR_2"
                });

                string[] files = Directory.GetFiles(tempDir, "20261219-error*.log").Select(Path.GetFileName).OrderBy(x => x).ToArray()!;
                Assert.Contains("20261219-error.log", files);
                Assert.Contains("20261219-error-1.log", files);
            } finally {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
