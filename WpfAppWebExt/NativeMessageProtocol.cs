using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WpfAppWebExt {
    /// <summary>
    /// Chrome 拡張機能と WPF アプリ間の共通メッセージ仕様（Protocol v1）。
    /// </summary>
    internal static class NativeMessageProtocol {
        public const int CurrentVersion = 1;
        public const int DefaultAckTimeoutMs = 3_000;
        public const int DefaultPingTimeoutMs = 3_000;

        public static readonly JsonSerializerOptions SerializerOptions = new() {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string NewMessageId() => $"msg_{Guid.NewGuid():N}"[..16];

        public static string NewCorrelationId() => $"cor_{Guid.NewGuid():N}"[..12];

        public static string NowTimestamp() => DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");

        public static OutgoingEnvelope CreateEnvelope(
            string type,
            object? payload = null,
            string? correlationId = null,
            string? messageId = null) {

            return new OutgoingEnvelope {
                Version = CurrentVersion,
                MessageId = string.IsNullOrWhiteSpace(messageId) ? NewMessageId() : messageId,
                CorrelationId = correlationId,
                Type = type,
                Timestamp = NowTimestamp(),
                Payload = payload
            };
        }
    }

    internal static class NativeMessageTypes {
        public const string Hello = "hello";
        public const string Ping = "ping";
        public const string Pong = "pong";
        public const string Echo = "echo";
        public const string StatusRequest = "status.request";
        public const string StatusResponse = "status.response";
        public const string ScanStart = "scan.start";
        public const string ScanStop = "scan.stop";
        public const string CardRead = "card.read";
        public const string Ack = "ack";
        public const string CommandResult = "command.result";
        public const string HostClosing = "host.closing";
        public const string Error = "error";
    }

    internal sealed class OutgoingEnvelope {
        public int Version { get; init; } = NativeMessageProtocol.CurrentVersion;
        public string MessageId { get; init; } = string.Empty;
        public string? CorrelationId { get; init; }
        public string Type { get; init; } = string.Empty;
        public string Timestamp { get; init; } = string.Empty;
        public object? Payload { get; init; }
    }

    internal sealed class CardReaderStatusSnapshot {
        public CardReaderState State { get; init; }
        public string ReaderName { get; init; } = string.Empty;
        public bool IsMonitoring { get; init; }
        public string? LastErrorCode { get; init; }
        public string? LastErrorMessage { get; init; }
    }

    internal sealed class CommandExecutionResult {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public string? ErrorCode { get; init; }
        public CardReaderStatusSnapshot? ReaderStatus { get; init; }
    }
}
