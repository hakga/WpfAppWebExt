using System;
using System.Collections.Generic;

namespace WpfAppWebExt {
    /// <summary>
    /// カードリーダーの稼働状態。
    /// 「カード未検出（待機中）」は正常状態として扱う。
    /// </summary>
    internal enum CardReaderState {
        Uninitialized,
        Initializing,
        Ready,
        Reading,
        Recovering,
        Stopped,
        Error
    }

    /// <summary>
    /// Chrome 拡張機能との Native Messaging 接続状態。
    /// </summary>
    internal enum ChromeConnectionState {
        Standalone,
        Disconnected,
        Connecting,
        Connected,
        NoResponse,
        VersionMismatch,
        Closed
    }

    /// <summary>
    /// 送受信・ACK の健全性。
    /// </summary>
    internal enum CommunicationHealth {
        Normal,
        Warning,
        Error
    }

    /// <summary>
    /// 画面上部に表示する総合稼働状態。
    /// </summary>
    internal enum OverallStatus {
        Normal,
        Warning,
        Error
    }

    /// <summary>
    /// 最新読み取りカードの送信段階。
    /// </summary>
    internal enum CardSendStatus {
        None,
        Queued,
        Sent,
        AckReceived,
        AckTimeout,
        Failed
    }

    /// <summary>
    /// 障害発生時に運用・保守担当者へ提示する原因・対処ガイダンス。
    /// </summary>
    internal sealed record FailureGuidance {
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.Now;
        public string Title { get; init; } = string.Empty;
        public string ErrorCode { get; init; } = string.Empty;
        public string Cause { get; init; } = string.Empty;
        public IReadOnlyList<string> Remediations { get; init; } = Array.Empty<string>();
        public string? ExceptionDetails { get; init; }

        public string RemediationsText => Remediations.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, Remediations);
    }

    /// <summary>
    /// 個別状態から総合状態と画面表示用ラベルを算出するヘルパー。
    /// </summary>
    internal static class AppStateDisplay {
        public static OverallStatus ComputeOverallStatus(
            CardReaderState readerState,
            ChromeConnectionState chromeState,
            CommunicationHealth commHealth) {

            if (readerState is CardReaderState.Error or CardReaderState.Stopped) {
                return OverallStatus.Error;
            }
            if (chromeState is ChromeConnectionState.Closed or ChromeConnectionState.VersionMismatch) {
                return OverallStatus.Error;
            }
            if (commHealth == CommunicationHealth.Error) {
                return OverallStatus.Error;
            }

            if (readerState is CardReaderState.Uninitialized or CardReaderState.Initializing or CardReaderState.Recovering) {
                return OverallStatus.Warning;
            }
            if (chromeState is ChromeConnectionState.Disconnected or ChromeConnectionState.Connecting or ChromeConnectionState.NoResponse or ChromeConnectionState.Standalone) {
                return OverallStatus.Warning;
            }
            if (commHealth == CommunicationHealth.Warning) {
                return OverallStatus.Warning;
            }

            return OverallStatus.Normal;
        }

        public static string ToLabel(CardReaderState state) => state switch {
            CardReaderState.Uninitialized => "未初期化",
            CardReaderState.Initializing => "初期化中",
            CardReaderState.Ready => "待機中",
            CardReaderState.Reading => "読み取り中",
            CardReaderState.Recovering => "再接続試行中",
            CardReaderState.Stopped => "監視停止中",
            CardReaderState.Error => "異常",
            _ => state.ToString()
        };

        public static string ToProtocolCode(CardReaderState state) => state switch {
            CardReaderState.Uninitialized => "uninitialized",
            CardReaderState.Initializing => "initializing",
            CardReaderState.Ready => "ready",
            CardReaderState.Reading => "reading",
            CardReaderState.Recovering => "recovering",
            CardReaderState.Stopped => "stopped",
            CardReaderState.Error => "error",
            _ => "unknown"
        };

        public static string ToLabel(ChromeConnectionState state) => state switch {
            ChromeConnectionState.Standalone => "未接続（単体起動）",
            ChromeConnectionState.Disconnected => "未接続",
            ChromeConnectionState.Connecting => "接続確認中",
            ChromeConnectionState.Connected => "接続済",
            ChromeConnectionState.NoResponse => "応答なし",
            ChromeConnectionState.VersionMismatch => "バージョン不一致",
            ChromeConnectionState.Closed => "切断",
            _ => state.ToString()
        };

        public static string ToProtocolCode(ChromeConnectionState state) => state switch {
            ChromeConnectionState.Standalone => "standalone",
            ChromeConnectionState.Disconnected => "disconnected",
            ChromeConnectionState.Connecting => "connecting",
            ChromeConnectionState.Connected => "connected",
            ChromeConnectionState.NoResponse => "no_response",
            ChromeConnectionState.VersionMismatch => "version_mismatch",
            ChromeConnectionState.Closed => "closed",
            _ => "unknown"
        };

        public static string ToLabel(CommunicationHealth health) => health switch {
            CommunicationHealth.Normal => "正常",
            CommunicationHealth.Warning => "遅延・警告",
            CommunicationHealth.Error => "異常",
            _ => health.ToString()
        };

        public static string ToLabel(OverallStatus status) => status switch {
            OverallStatus.Normal => "正常",
            OverallStatus.Warning => "警告",
            OverallStatus.Error => "異常",
            _ => status.ToString()
        };

        public static string ToLabel(CardSendStatus status) => status switch {
            CardSendStatus.None => "-",
            CardSendStatus.Queued => "送信待ち",
            CardSendStatus.Sent => "送信完了（ACK待機中）",
            CardSendStatus.AckReceived => "Chrome拡張機能受領確認済",
            CardSendStatus.AckTimeout => "ACKタイムアウト",
            CardSendStatus.Failed => "送信失敗",
            _ => status.ToString()
        };
    }
}
