using System;
using System.IO;
using System.Text;

namespace WpfAppWebExt {
    /// <summary>
    /// ERROR / CRITICAL レベルのみを即時ファイル保存する専用ロガー。
    /// ・保存先: %LOCALAPPDATA%\WpfAppWebExt\Logs\yyyyMMdd-error.log
    /// ・10MB ローテーション、30日超ファイル削除
    /// ・PID や通常送受信 JSON は一切記録しない
    /// </summary>
    internal sealed class ErrorLogWriter : IDisposable {
        public const long DefaultMaxFileBytes = 10L * 1024L * 1024L; // 10MB
        public const int DefaultRetentionDays = 30;

        private readonly string _logDirectory;
        private readonly long _maxFileBytes;
        private readonly int _retentionDays;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Action<string>? _onWriteFailure;
        private readonly object _syncLock = new();
        private DateOnly _lastCleanupDate = DateOnly.MinValue;
        private bool _disposed;

        public ErrorLogWriter(
            string? logDirectory = null,
            long maxFileBytes = DefaultMaxFileBytes,
            int retentionDays = DefaultRetentionDays,
            Func<DateTimeOffset>? clock = null,
            Action<string>? onWriteFailure = null) {

            _logDirectory = string.IsNullOrWhiteSpace(logDirectory)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WpfAppWebExt",
                    "Logs")
                : logDirectory;
            _maxFileBytes = maxFileBytes > 0 ? maxFileBytes : DefaultMaxFileBytes;
            _retentionDays = retentionDays > 0 ? retentionDays : DefaultRetentionDays;
            _clock = clock ?? (() => DateTimeOffset.Now);
            _onWriteFailure = onWriteFailure;

            TryCleanupOldLogsSafe(_clock());
        }

        public string LogDirectory => _logDirectory;

        /// <summary>
        /// ERROR / CRITICAL のみ書き込む。正常イベントや WARN/INFO/DEBUG は無視する。
        /// </summary>
        public bool Write(MonitorEvent ev) {
            if (ev == null || ev.Level < EventLevel.Error) {
                return false;
            }

            lock (_syncLock) {
                if (_disposed) {
                    return false;
                }

                try {
                    DateTimeOffset now = ev.Timestamp == default ? _clock() : ev.Timestamp;
                    Directory.CreateDirectory(_logDirectory);

                    DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
                    if (today != _lastCleanupDate) {
                        CleanupOldLogsCore(now);
                        _lastCleanupDate = today;
                    }

                    string filePath = ResolveTargetLogFilePath(today);
                    string entry = FormatErrorEntry(ev, now);
                    byte[] bytes = Encoding.UTF8.GetBytes(entry);

                    using var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                    fs.Write(bytes, 0, bytes.Length);
                    // Chrome Job Object による強制終了時にも欠損させないため即時フラッシュ
                    fs.Flush(flushToDisk: true);
                    return true;
                } catch (Exception ex) {
                    _onWriteFailure?.Invoke($"エラーログのファイル保存に失敗しました: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// 30日を超えたエラーログファイルを削除する。
        /// </summary>
        public void CleanupOldLogs() {
            lock (_syncLock) {
                if (_disposed) {
                    return;
                }
                TryCleanupOldLogsSafe(_clock());
            }
        }

        private string ResolveTargetLogFilePath(DateOnly date) {
            string prefix = $"{date:yyyyMMdd}-error";
            string basePath = Path.Combine(_logDirectory, $"{prefix}.log");
            if (!File.Exists(basePath) || new FileInfo(basePath).Length < _maxFileBytes) {
                return basePath;
            }

            for (int seq = 1; seq < 10_000; seq++) {
                string candidate = Path.Combine(_logDirectory, $"{prefix}-{seq}.log");
                if (!File.Exists(candidate) || new FileInfo(candidate).Length < _maxFileBytes) {
                    return candidate;
                }
            }

            return Path.Combine(_logDirectory, $"{prefix}-{Guid.NewGuid():N}.log");
        }

        private static string FormatErrorEntry(MonitorEvent ev, DateTimeOffset timestamp) {
            string safeMessage = PidMaskingHelper.SanitizeForErrorLog(ev.Message, ev.RawPid);
            string safeException = PidMaskingHelper.SanitizeForErrorLog(ev.ExceptionDetails, ev.RawPid);
            string errorCode = string.IsNullOrWhiteSpace(ev.ErrorCode) ? "UNSPECIFIED" : ev.ErrorCode;
            string correlationId = string.IsNullOrWhiteSpace(ev.CorrelationId) ? "-" : ev.CorrelationId;

            var sb = new StringBuilder();
            sb.AppendLine("------------------------------------------------------------");
            sb.AppendLine($"Timestamp     : {timestamp:yyyy-MM-ddTHH:mm:ss.fffzzz}");
            sb.AppendLine($"Level         : {ev.LevelCode}");
            sb.AppendLine($"Category      : {ev.CategoryCode}");
            sb.AppendLine($"ErrorCode     : {errorCode}");
            sb.AppendLine($"EventName     : {ev.EventName}");
            sb.AppendLine($"CorrelationId : {correlationId}");
            sb.AppendLine($"Message       : {safeMessage}");
            if (!string.IsNullOrWhiteSpace(safeException)) {
                sb.AppendLine("Exception     :");
                sb.AppendLine(safeException);
            }
            return sb.ToString();
        }

        private void TryCleanupOldLogsSafe(DateTimeOffset now) {
            try {
                if (!Directory.Exists(_logDirectory)) {
                    return;
                }
                CleanupOldLogsCore(now);
                _lastCleanupDate = DateOnly.FromDateTime(now.LocalDateTime);
            } catch (Exception ex) {
                _onWriteFailure?.Invoke($"古いエラーログの削除に失敗しました: {ex.Message}");
            }
        }

        private void CleanupOldLogsCore(DateTimeOffset now) {
            DateOnly cutoffDate = DateOnly.FromDateTime(now.LocalDateTime).AddDays(-_retentionDays);
            foreach (string path in Directory.EnumerateFiles(_logDirectory, "*-error*.log")) {
                string fileName = Path.GetFileName(path);
                bool isExpired = false;

                // ファイル名先頭 yyyyMMdd から日付判定し、解析不能時は最終更新日時で判定
                if (fileName.Length >= 8 &&
                    DateOnly.TryParseExact(fileName[..8], "yyyyMMdd", out var fileDate)) {
                    isExpired = fileDate < cutoffDate;
                } else {
                    DateTime lastWrite = File.GetLastWriteTime(path);
                    isExpired = DateOnly.FromDateTime(lastWrite) < cutoffDate;
                }

                if (isExpired) {
                    try {
                        File.Delete(path);
                    } catch {
                        // ロック中ファイルなどは次回クリーンアップへ持ち越す
                    }
                }
            }
        }

        public void Dispose() {
            lock (_syncLock) {
                _disposed = true;
            }
        }
    }
}
