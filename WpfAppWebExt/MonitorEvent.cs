using System;

namespace WpfAppWebExt {
    internal enum EventCategory {
        Card,
        Receive,
        Send,
        Ack,
        System
    }

    internal enum EventLevel {
        Debug,
        Info,
        Warn,
        Error,
        Critical
    }

    /// <summary>
    /// 時系列イベントモニターの1レコード。
    /// RawPid はメモリ上の選択行一時表示にのみ使用し、コピー既定値やファイルログには出力しない。
    /// </summary>
    internal sealed class MonitorEvent {
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
        public EventCategory Category { get; init; }
        public EventLevel Level { get; init; } = EventLevel.Info;
        public string EventName { get; init; } = string.Empty;
        public string Result { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public string? MaskedPayload { get; init; }
        public string? RawPid { get; init; }
        public string? CorrelationId { get; init; }
        public string? MessageId { get; init; }
        public TimeSpan? Duration { get; init; }
        public string? ErrorCode { get; init; }
        public string? ExceptionDetails { get; init; }

        public string TimeDisplay => Timestamp.ToString("HH:mm:ss.fff");
        public string FullTimestampDisplay => Timestamp.ToString("yyyy/MM/dd HH:mm:ss.fff");

        public string CategoryCode => Category switch {
            EventCategory.Card => "CARD",
            EventCategory.Receive => "RECEIVE",
            EventCategory.Send => "SEND",
            EventCategory.Ack => "ACK",
            EventCategory.System => "SYSTEM",
            _ => Category.ToString().ToUpperInvariant()
        };

        public string LevelCode => Level switch {
            EventLevel.Debug => "DEBUG",
            EventLevel.Info => "INFO",
            EventLevel.Warn => "WARN",
            EventLevel.Error => "ERROR",
            EventLevel.Critical => "CRITICAL",
            _ => Level.ToString().ToUpperInvariant()
        };

        public string DurationDisplay => Duration.HasValue
            ? $"{Math.Round(Duration.Value.TotalMilliseconds):0} ms"
            : "-";

        public string CorrelationDisplay => string.IsNullOrEmpty(CorrelationId) ? "-" : CorrelationId;

        public bool HasRawPid => !string.IsNullOrEmpty(RawPid);

        public bool HasExceptionDetails => !string.IsNullOrEmpty(ExceptionDetails);

        /// <summary>
        /// クリップボードコピー用のマスク済みテキスト（生 PID は含めない）。
        /// </summary>
        public string FormatForMaskedCopy() {
            var payloadPart = string.IsNullOrEmpty(MaskedPayload) ? string.Empty : $"{Environment.NewLine}Payload: {MaskedPayload}";
            return $"[{FullTimestampDisplay}] [{CategoryCode}] [{LevelCode}] {EventName} ({Result}) [CorrelationId={CorrelationDisplay}] [Duration={DurationDisplay}] {Message}{payloadPart}";
        }
    }
}
