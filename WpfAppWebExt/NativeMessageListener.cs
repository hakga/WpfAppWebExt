using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WpfAppWebExt {
    internal sealed class ChromeConnectionSnapshot {
        public ChromeConnectionState ChromeState { get; init; }
        public CommunicationHealth CommHealth { get; init; }
        public DateTimeOffset? LastCommunicationAt { get; init; }
        public TimeSpan? LastRoundTripDuration { get; init; }
        public int PendingAckCount { get; init; }
        public FailureGuidance? FailureGuidance { get; init; }
    }

    internal class NativeMessageListener : IDisposable {
        // 不正な巨大ペイロードによる過剰メモリ確保を防ぐ受信上限
        private const int MaxIncomingMessageBytes = 1024 * 1024; // 1MB
        private const int BodyReadTimeoutMs = 5_000;
        private const int MaxRememberedMessageIds = 500;

        private const int StdInputHandle = -10;
        private const uint FileTypeDisk = 0x0001;
        private const uint FileTypePipe = 0x0003;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr hFile);

        /// <summary>
        /// WinExe をダブルクリック起動した場合、Console.IsInputRedirected が誤って true を返すため、
        /// OS の標準入力ハンドル種別（パイプまたはリダイレクトファイル）で Chrome 起動を正確に判定する。
        /// </summary>
        internal static bool DetectRedirectedPipe() {
            IntPtr handle = GetStdHandle(StdInputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) {
                return false;
            }
            uint fileType = GetFileType(handle);
            return fileType is FileTypePipe or FileTypeDisk;
        }

        private sealed class PendingAckEntry : IDisposable {
            public required string MessageId { get; init; }
            public required string CorrelationId { get; init; }
            public required Stopwatch Stopwatch { get; init; }
            public CancellationTokenSource TimeoutCts { get; } = new();
            public void Dispose() => TimeoutCts.Dispose();
        }

        private sealed class PendingPingEntry {
            public required string MessageId { get; init; }
            public required string CorrelationId { get; init; }
            public required Stopwatch Stopwatch { get; init; }
            public TaskCompletionSource<TimeSpan> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly CancellationTokenSource _cts;
        private readonly Stream _stdout;
        private readonly Stream? _stdinOverride;
        private readonly bool _isInputRedirected;
        private readonly int _ackTimeoutMs;
        private readonly int _pingTimeoutMs;
        private readonly string _appVersion;
        private readonly DateTimeOffset _appStartedAt;

        private readonly Func<CardReaderStatusSnapshot> _getReaderStatus;
        private readonly Func<Task<CommandExecutionResult>> _startScanAsync;
        private readonly Func<string, Task<CommandExecutionResult>> _stopScanAsync;
        private readonly Action<MonitorEvent> _onEvent;
        private readonly Action<ChromeConnectionSnapshot> _onConnectionChanged;
        private readonly Action<string, CardSendStatus> _onCardSendStatusUpdated;
        private readonly Action _onChromeDisconnected;

        private readonly ConcurrentDictionary<string, PendingAckEntry> _pendingAcks = new();
        private readonly ConcurrentDictionary<string, PendingPingEntry> _pendingPings = new();

        private readonly object _dedupLock = new();
        private readonly Queue<string> _seenMessageIdOrder = new();
        private readonly HashSet<string> _seenMessageIds = new(StringComparer.Ordinal);

        private readonly object _stateLock = new();
        private ChromeConnectionState _chromeState = ChromeConnectionState.Disconnected;
        private CommunicationHealth _commHealth = CommunicationHealth.Normal;
        private DateTimeOffset? _lastCommunicationAt;
        private TimeSpan? _lastRoundTripDuration;
        private FailureGuidance? _lastFailureGuidance;
        private bool _versionMismatch;
        private int _disposed;

        public NativeMessageListener(
            Stream stdout,
            CancellationTokenSource cancellationTokenSource,
            Func<CardReaderStatusSnapshot> getReaderStatus,
            Func<Task<CommandExecutionResult>> startScanAsync,
            Func<string, Task<CommandExecutionResult>> stopScanAsync,
            Action<MonitorEvent> onEvent,
            Action<ChromeConnectionSnapshot> onConnectionChanged,
            Action<string, CardSendStatus> onCardSendStatusUpdated,
            Action onChromeDisconnected,
            string appVersion,
            DateTimeOffset appStartedAt,
            Stream? stdinOverride = null,
            bool? isInputRedirectedOverride = null,
            int ackTimeoutMs = NativeMessageProtocol.DefaultAckTimeoutMs,
            int pingTimeoutMs = NativeMessageProtocol.DefaultPingTimeoutMs) {

            _stdout = stdout;
            _cts = cancellationTokenSource;
            _getReaderStatus = getReaderStatus;
            _startScanAsync = startScanAsync;
            _stopScanAsync = stopScanAsync;
            _onEvent = onEvent;
            _onConnectionChanged = onConnectionChanged;
            _onCardSendStatusUpdated = onCardSendStatusUpdated;
            _onChromeDisconnected = onChromeDisconnected;
            _appVersion = appVersion;
            _appStartedAt = appStartedAt;
            _stdinOverride = stdinOverride;
            _isInputRedirected = isInputRedirectedOverride ?? (stdinOverride != null || DetectRedirectedPipe());
            _ackTimeoutMs = Math.Max(100, ackTimeoutMs);
            _pingTimeoutMs = Math.Max(100, pingTimeoutMs);
        }

        public bool IsStandaloneMode => !_isInputRedirected;

        public ChromeConnectionSnapshot GetConnectionSnapshot() {
            lock (_stateLock) {
                return new ChromeConnectionSnapshot {
                    ChromeState = _chromeState,
                    CommHealth = _commHealth,
                    LastCommunicationAt = _lastCommunicationAt,
                    LastRoundTripDuration = _lastRoundTripDuration,
                    PendingAckCount = _pendingAcks.Count,
                    FailureGuidance = _lastFailureGuidance
                };
            }
        }

        public async Task ListenToWeb() {
            if (!_isInputRedirected) {
                UpdateConnectionState(ChromeConnectionState.Standalone, CommunicationHealth.Normal, null);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.System,
                    Level = EventLevel.Info,
                    EventName = "スタンドアロン起動",
                    Result = "待機",
                    Message = "Chrome Native Messaging の標準入力パイプが未接続のため、スタンドアロンモードで起動しました。"
                });
                return;
            }

            try {
                var token = _cts.Token;
                UpdateConnectionState(ChromeConnectionState.Connecting, CommunicationHealth.Normal, null);

                // Chrome 拡張機能との接続確立時に WPF 側から hello（バージョン通知）を送信
                await SendHelloAsync(isReply: false, correlationId: null, token).ConfigureAwait(false);

                Stream stdin = _stdinOverride ?? Console.OpenStandardInput();
                bool ownsStdin = _stdinOverride == null;
                if (ReferenceEquals(stdin, Stream.Null)) {
                    UpdateConnectionState(ChromeConnectionState.Standalone, CommunicationHealth.Normal, null);
                    _onEvent(new MonitorEvent {
                        Category = EventCategory.System,
                        Level = EventLevel.Info,
                        EventName = "スタンドアロン起動",
                        Result = "待機",
                        Message = "標準入力ストリームが未接続（Stream.Null）のため、スタンドアロンモードで待機します。"
                    });
                    return;
                }
                try {
                    while (!token.IsCancellationRequested) {
                        try {
                            // JSON長さ（4バイト）を待機（次メッセージ待ちはタイムアウトなし）
                            byte[] lengthBytes = await StreamReaderHelper.ReadBytesAsync(stdin, 4, null, token).ConfigureAwait(false);
                            int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);

                            // 不正な長さヘッダを検知した場合はストリーム同期不能のため受信ループを終了
                            if (length <= 0 || length > MaxIncomingMessageBytes) {
                                HandleReceiveFatalError(
                                    "NM_INVALID_LENGTH",
                                    $"不正なメッセージ長を受信しました: {length} bytes（許容範囲: 1..{MaxIncomingMessageBytes}）",
                                    null);
                                break;
                            }

                            // JSON本体を読み取り（ヘッダ受信後の本文待ちはタイムアウトあり）
                            byte[] jsonBytes = await StreamReaderHelper.ReadBytesAsync(stdin, length, BodyReadTimeoutMs, token).ConfigureAwait(false);
                            string json = Encoding.UTF8.GetString(jsonBytes);

                            await ProcessIncomingJsonAsync(json, token).ConfigureAwait(false);
                        } catch (TimeoutException tex) {
                            HandleReceiveFatalError("NM_BODY_TIMEOUT", $"受信本文の読み取りがタイムアウトしました: {tex.Message}", tex);
                            break;
                        } catch (OperationCanceledException) {
                            break;
                        } catch (EndOfStreamException) {
                            // Chrome 終了または拡張機能からのポート切断を検知
                            CancelAllPendingOperations();
                            UpdateConnectionState(ChromeConnectionState.Closed, CommunicationHealth.Error, null);
                            _onEvent(new MonitorEvent {
                                Category = EventCategory.System,
                                Level = EventLevel.Info,
                                EventName = "Chrome接続終了",
                                Result = "切断",
                                Message = "Chrome との Native Messaging ストリームが閉じられました。アプリケーションを終了します。"
                            });
                            _onChromeDisconnected();
                            break;
                        } catch (ObjectDisposedException) {
                            break;
                        } catch (Exception ex) {
                            HandleReceiveFatalError("NM_READ_ERROR", $"受信処理中にエラーが発生しました: {ex.Message}", ex);
                            break;
                        }
                    }
                } finally {
                    if (ownsStdin) {
                        stdin.Dispose();
                    }
                }
            } catch (ObjectDisposedException) {
                // 終了処理中の破棄は無視
            } catch (Exception ex) {
                HandleReceiveFatalError("NM_INIT_ERROR", $"Native Messaging 受信の初期化に失敗しました: {ex.Message}", ex);
            }
        }

        private async Task ProcessIncomingJsonAsync(string json, CancellationToken token) {
            string maskedPayload = PidMaskingHelper.MaskJsonPayload(json);

            try {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object) {
                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Receive,
                        Level = EventLevel.Error,
                        EventName = "不正JSON受信",
                        Result = "失敗",
                        Message = $"JSON ルート要素がオブジェクトではありません: {root.ValueKind}",
                        MaskedPayload = maskedPayload,
                        ErrorCode = "NM_INVALID_JSON_ROOT"
                    });
                    await SendEnvelopeAsync(
                        NativeMessageProtocol.CreateEnvelope(
                            NativeMessageTypes.Error,
                            new { code = "invalid_json", message = "JSON root must be an object." }),
                        "エラー応答送信",
                        token).ConfigureAwait(false);
                    return;
                }

                // 共通ヘッダーの解析（旧 command 形式も暫定互換としてマッピング）
                int? incomingVersion = null;
                if (root.TryGetProperty("version", out var verProp) && verProp.ValueKind == JsonValueKind.Number && verProp.TryGetInt32(out int v)) {
                    incomingVersion = v;
                }

                string? messageId = TryGetString(root, "messageId");
                string? correlationId = TryGetString(root, "correlationId");
                string? messageType = TryGetString(root, "type");
                bool isLegacyCommand = false;

                if (string.IsNullOrWhiteSpace(messageType)) {
                    string? legacyCmd = TryGetString(root, "command");
                    if (!string.IsNullOrWhiteSpace(legacyCmd)) {
                        isLegacyCommand = true;
                        messageType = MapLegacyCommand(legacyCmd);
                    }
                }

                JsonElement payloadElement = root.TryGetProperty("payload", out var payloadProp) ? payloadProp : root;

                // 通信受信時刻を更新
                MarkCommunicationReceived();

                // バージョン不一致チェック（明示指定された version が現行プロトコルと異なる場合）
                if (incomingVersion.HasValue && incomingVersion.Value != NativeMessageProtocol.CurrentVersion) {
                    string mismatchMsg = $"通信プロトコルバージョンが一致しません（期待: v{NativeMessageProtocol.CurrentVersion}, 受信: v{incomingVersion.Value}）。";
                    var guidance = new FailureGuidance {
                        OccurredAt = DateTimeOffset.Now,
                        Title = "プロトコルバージョン不一致",
                        ErrorCode = "NM_VERSION_MISMATCH",
                        Cause = mismatchMsg,
                        Remediations = new[] {
                            "Chrome 拡張機能と WpfAppWebExt のバージョンが一致しているか確認してください。",
                            "最新の組み合わせへ更新したうえで Chrome を再起動してください。"
                        }
                    };
                    lock (_stateLock) {
                        _versionMismatch = true;
                    }
                    UpdateConnectionState(ChromeConnectionState.VersionMismatch, CommunicationHealth.Error, guidance);

                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Receive,
                        Level = EventLevel.Error,
                        EventName = "バージョン不一致",
                        Result = "拒否",
                        Message = mismatchMsg,
                        MaskedPayload = maskedPayload,
                        CorrelationId = correlationId,
                        MessageId = messageId,
                        ErrorCode = "NM_VERSION_MISMATCH"
                    });

                    await SendEnvelopeAsync(
                        NativeMessageProtocol.CreateEnvelope(
                            NativeMessageTypes.Error,
                            new {
                                code = "version_mismatch",
                                message = mismatchMsg,
                                expectedVersion = NativeMessageProtocol.CurrentVersion,
                                receivedVersion = incomingVersion.Value
                            },
                            correlationId),
                        "バージョン不一致応答",
                        token).ConfigureAwait(false);
                    return;
                }

                if (_versionMismatch && !string.Equals(messageType, NativeMessageTypes.Hello, StringComparison.OrdinalIgnoreCase)) {
                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Receive,
                        Level = EventLevel.Warn,
                        EventName = "通信抑止",
                        Result = "拒否",
                        Message = $"プロトコルバージョン不一致状態のためメッセージ '{messageType}' の処理をスキップしました。",
                        CorrelationId = correlationId,
                        MessageId = messageId
                    });
                    return;
                }

                // 受信イベントの記録（ACK / pong は専用イベントで記録するため重複記録を抑える）
                if (!string.Equals(messageType, NativeMessageTypes.Ack, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(messageType, NativeMessageTypes.Pong, StringComparison.OrdinalIgnoreCase)) {
                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Receive,
                        Level = EventLevel.Info,
                        EventName = string.IsNullOrWhiteSpace(messageType) ? "メッセージ受信" : $"受信: {messageType}",
                        Result = "受信",
                        Message = isLegacyCommand
                            ? $"Chrome 拡張機能から旧形式コマンド '{messageType}' を受信しました。"
                            : $"Chrome 拡張機能から '{messageType ?? "unknown"}' を受信しました。",
                        MaskedPayload = maskedPayload,
                        CorrelationId = correlationId,
                        MessageId = messageId
                    });
                }

                // 正常なメッセージ受信により未確認／無応答状態から接続済へ昇格
                PromoteToConnectedIfNeeded();

                // messageId による重複コマンド防止（ack / pong は除く）
                if (!string.IsNullOrWhiteSpace(messageId) &&
                    !string.Equals(messageType, NativeMessageTypes.Ack, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(messageType, NativeMessageTypes.Pong, StringComparison.OrdinalIgnoreCase) &&
                    !TryMarkMessageIdSeen(messageId)) {

                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Receive,
                        Level = EventLevel.Warn,
                        EventName = "重複メッセージ抑止",
                        Result = "スキップ",
                        Message = $"既に処理済みの messageId ({messageId}) を受信したため二重実行を抑止しました。",
                        CorrelationId = correlationId,
                        MessageId = messageId
                    });

                    await SendEnvelopeAsync(
                        NativeMessageProtocol.CreateEnvelope(
                            NativeMessageTypes.Ack,
                            new { targetMessageId = messageId, status = "duplicate" },
                            correlationId),
                        "重複ACK応答",
                        token).ConfigureAwait(false);
                    return;
                }

                // コマンド・メッセージ種別ごとの実処理ディスパッチ
                switch (messageType) {
                    case NativeMessageTypes.Hello:
                        await HandleHelloAsync(payloadElement, correlationId, token).ConfigureAwait(false);
                        break;

                    case NativeMessageTypes.Ping:
                        await SendEnvelopeAsync(
                            NativeMessageProtocol.CreateEnvelope(
                                NativeMessageTypes.Pong,
                                new {
                                    replyTo = messageId,
                                    serverUnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                                },
                                correlationId),
                            "pong応答",
                            token).ConfigureAwait(false);
                        break;

                    case NativeMessageTypes.Pong:
                        HandlePong(payloadElement, correlationId, maskedPayload);
                        break;

                    case NativeMessageTypes.Ack:
                        HandleAck(payloadElement, messageId, correlationId, maskedPayload);
                        break;

                    case NativeMessageTypes.StatusRequest:
                        await HandleStatusRequestAsync(correlationId, token).ConfigureAwait(false);
                        break;

                    case NativeMessageTypes.ScanStart:
                        await HandleScanStartAsync(correlationId, token).ConfigureAwait(false);
                        break;

                    case NativeMessageTypes.ScanStop:
                        await HandleScanStopAsync(correlationId, token).ConfigureAwait(false);
                        break;

                    case NativeMessageTypes.Echo:
                        await SendEnvelopeAsync(
                            NativeMessageProtocol.CreateEnvelope(
                                NativeMessageTypes.Echo,
                                new { echo = payloadElement.Clone() },
                                correlationId),
                            "echo応答",
                            token).ConfigureAwait(false);
                        break;

                    default:
                        await SendEnvelopeAsync(
                            NativeMessageProtocol.CreateEnvelope(
                                NativeMessageTypes.Error,
                                new { code = "unknown_type", message = $"未対応のメッセージ種別です: {messageType}", type = messageType },
                                correlationId),
                            "未対応エラー応答",
                            token).ConfigureAwait(false);
                        break;
                }
            } catch (JsonException jex) {
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Receive,
                    Level = EventLevel.Error,
                    EventName = "JSON解析失敗",
                    Result = "失敗",
                    Message = $"受信データの JSON 解析に失敗しました: {jex.Message}",
                    MaskedPayload = maskedPayload,
                    ErrorCode = "NM_JSON_PARSE_ERROR",
                    ExceptionDetails = jex.ToString()
                });

                await SendEnvelopeAsync(
                    NativeMessageProtocol.CreateEnvelope(
                        NativeMessageTypes.Error,
                        new { code = "invalid_json", message = jex.Message }),
                    "JSONエラー応答",
                    token).ConfigureAwait(false);
            }
        }

        private async Task HandleHelloAsync(JsonElement payload, string? correlationId, CancellationToken token) {
            lock (_stateLock) {
                _versionMismatch = false;
            }
            UpdateConnectionState(ChromeConnectionState.Connected, CommunicationHealth.Normal, null);

            string? clientVersion = TryGetString(payload, "extensionVersion") ?? TryGetString(payload, "clientVersion");
            bool isReply = payload.ValueKind == JsonValueKind.Object &&
                           payload.TryGetProperty("isReply", out var replyProp) &&
                           replyProp.ValueKind == JsonValueKind.True;

            _onEvent(new MonitorEvent {
                Category = EventCategory.System,
                Level = EventLevel.Info,
                EventName = "ハンドシェイク完了",
                Result = "接続済",
                Message = string.IsNullOrWhiteSpace(clientVersion)
                    ? $"Chrome 拡張機能とのハンドシェイクが完了しました（Protocol v{NativeMessageProtocol.CurrentVersion}）。"
                    : $"Chrome 拡張機能 (Ver. {clientVersion}) とのハンドシェイクが完了しました（Protocol v{NativeMessageProtocol.CurrentVersion}）。",
                CorrelationId = correlationId
            });

            if (!isReply) {
                await SendHelloAsync(isReply: true, correlationId, token).ConfigureAwait(false);
            }
        }

        private Task SendHelloAsync(bool isReply, string? correlationId, CancellationToken token) {
            var readerStatus = _getReaderStatus();
            var envelope = NativeMessageProtocol.CreateEnvelope(
                NativeMessageTypes.Hello,
                new {
                    role = "host",
                    appVersion = _appVersion,
                    protocolVersion = NativeMessageProtocol.CurrentVersion,
                    isReply,
                    readerState = AppStateDisplay.ToProtocolCode(readerStatus.State)
                },
                correlationId);

            return SendEnvelopeAsync(envelope, "ハンドシェイク送信 (hello)", token);
        }

        private async Task HandleStatusRequestAsync(string? correlationId, CancellationToken token) {
            var reader = _getReaderStatus();
            var conn = GetConnectionSnapshot();
            var overall = AppStateDisplay.ComputeOverallStatus(reader.State, conn.ChromeState, conn.CommHealth);
            long uptimeSeconds = Math.Max(0, (long)(DateTimeOffset.Now - _appStartedAt).TotalSeconds);

            var envelope = NativeMessageProtocol.CreateEnvelope(
                NativeMessageTypes.StatusResponse,
                new {
                    overall = overall.ToString().ToLowerInvariant(),
                    appVersion = _appVersion,
                    uptimeSeconds,
                    cardReader = new {
                        state = AppStateDisplay.ToProtocolCode(reader.State),
                        label = AppStateDisplay.ToLabel(reader.State),
                        readerName = reader.ReaderName,
                        isMonitoring = reader.IsMonitoring,
                        lastErrorCode = reader.LastErrorCode,
                        lastErrorMessage = reader.LastErrorMessage
                    },
                    chrome = new {
                        state = AppStateDisplay.ToProtocolCode(conn.ChromeState),
                        pendingAckCount = conn.PendingAckCount
                    }
                },
                correlationId);

            await SendEnvelopeAsync(envelope, "状態応答送信 (status.response)", token).ConfigureAwait(false);
        }

        private async Task HandleScanStartAsync(string? correlationId, CancellationToken token) {
            var result = await _startScanAsync().ConfigureAwait(false);
            var envelope = NativeMessageProtocol.CreateEnvelope(
                NativeMessageTypes.CommandResult,
                new {
                    command = NativeMessageTypes.ScanStart,
                    ok = result.Success,
                    message = result.Message,
                    errorCode = result.ErrorCode,
                    readerState = result.ReaderStatus != null ? AppStateDisplay.ToProtocolCode(result.ReaderStatus.State) : null,
                    isMonitoring = result.ReaderStatus?.IsMonitoring ?? false
                },
                correlationId);

            await SendEnvelopeAsync(envelope, "監視開始結果送信", token).ConfigureAwait(false);
        }

        private async Task HandleScanStopAsync(string? correlationId, CancellationToken token) {
            // カード監視のみ停止し、Native Messaging の受信ループ（_cts）は継続させる
            var result = await _stopScanAsync("chrome_command").ConfigureAwait(false);
            var envelope = NativeMessageProtocol.CreateEnvelope(
                NativeMessageTypes.CommandResult,
                new {
                    command = NativeMessageTypes.ScanStop,
                    ok = result.Success,
                    message = result.Message,
                    errorCode = result.ErrorCode,
                    readerState = result.ReaderStatus != null ? AppStateDisplay.ToProtocolCode(result.ReaderStatus.State) : null,
                    isMonitoring = result.ReaderStatus?.IsMonitoring ?? false
                },
                correlationId);

            await SendEnvelopeAsync(envelope, "監視停止結果送信", token).ConfigureAwait(false);
        }

        private void HandleAck(JsonElement payload, string? envelopeMessageId, string? correlationId, string maskedPayload) {
            string? targetMessageId = TryGetString(payload, "targetMessageId")
                ?? TryGetString(payload, "ackMessageId")
                ?? TryGetString(payload, "messageId");
            string? status = TryGetString(payload, "status") ?? "received";

            if (!string.IsNullOrWhiteSpace(targetMessageId) && _pendingAcks.TryRemove(targetMessageId, out var pending)) {
                pending.Stopwatch.Stop();
                try {
                    pending.TimeoutCts.Cancel();
                } catch (ObjectDisposedException) {
                }
                TimeSpan elapsed = pending.Stopwatch.Elapsed;
                string resolvedCorrelation = !string.IsNullOrWhiteSpace(correlationId) ? correlationId : pending.CorrelationId;
                pending.Dispose();

                lock (_stateLock) {
                    _lastRoundTripDuration = elapsed;
                    if (_pendingAcks.IsEmpty && _commHealth != CommunicationHealth.Normal && !_versionMismatch) {
                        _commHealth = CommunicationHealth.Normal;
                    }
                }
                NotifyConnectionChanged();

                _onCardSendStatusUpdated(resolvedCorrelation, CardSendStatus.AckReceived);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Ack,
                    Level = EventLevel.Info,
                    EventName = "受領確認",
                    Result = "成功",
                    Message = $"Chrome 拡張機能から受領確認 (ACK: {status}) を受信しました（対象: {targetMessageId}）。",
                    MaskedPayload = maskedPayload,
                    CorrelationId = resolvedCorrelation,
                    MessageId = envelopeMessageId,
                    Duration = elapsed
                });
            } else {
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Ack,
                    Level = EventLevel.Warn,
                    EventName = "受領確認",
                    Result = "遅延・対象外",
                    Message = $"待機一覧に存在しない ACK を受信しました（対象: {targetMessageId ?? "不明"}、タイムアウト後の遅延応答の可能性があります）。",
                    MaskedPayload = maskedPayload,
                    CorrelationId = correlationId,
                    MessageId = envelopeMessageId
                });
            }
        }

        private void HandlePong(JsonElement payload, string? correlationId, string maskedPayload) {
            string? replyTo = TryGetString(payload, "replyTo");
            PendingPingEntry? matched = null;

            if (!string.IsNullOrWhiteSpace(replyTo) && _pendingPings.TryRemove(replyTo, out var byId)) {
                matched = byId;
            } else {
                foreach (var kv in _pendingPings) {
                    if (_pendingPings.TryRemove(kv.Key, out var any)) {
                        matched = any;
                        break;
                    }
                }
            }

            TimeSpan? rtt = null;
            string? resolvedCorrelation = correlationId;
            if (matched != null) {
                matched.Stopwatch.Stop();
                rtt = matched.Stopwatch.Elapsed;
                resolvedCorrelation ??= matched.CorrelationId;
                matched.Completion.TrySetResult(rtt.Value);
            }

            lock (_stateLock) {
                if (rtt.HasValue) {
                    _lastRoundTripDuration = rtt;
                }
                if (!_versionMismatch) {
                    _chromeState = ChromeConnectionState.Connected;
                    _commHealth = CommunicationHealth.Normal;
                    _lastFailureGuidance = null;
                }
            }
            NotifyConnectionChanged();

            _onEvent(new MonitorEvent {
                Category = EventCategory.Ack,
                Level = EventLevel.Info,
                EventName = "通信確認応答 (pong)",
                Result = "成功",
                Message = rtt.HasValue
                    ? $"Chrome 拡張機能から通信確認応答を受信しました（往復 {Math.Round(rtt.Value.TotalMilliseconds):0} ms）。"
                    : "Chrome 拡張機能から通信確認応答 (pong) を受信しました。",
                MaskedPayload = maskedPayload,
                CorrelationId = resolvedCorrelation,
                Duration = rtt
            });
        }

        /// <summary>
        /// カード読み取り結果（PID）をブラウザへ送信し、標準出力書き込み完了を記録した上で 3秒 ACK 追跡を開始する。
        /// 送信データ本体の PID はマスクしない。
        /// </summary>
        public async Task<bool> SendCardReadAsync(string correlationId, string pid, CancellationToken token) {
            if (Volatile.Read(ref _disposed) != 0) {
                return false;
            }

            if (_versionMismatch) {
                _onCardSendStatusUpdated(correlationId, CardSendStatus.Failed);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Error,
                    EventName = "ブラウザ送信",
                    Result = "抑止",
                    Message = "プロトコルバージョン不一致のためカード情報の送信を抑止しました。",
                    CorrelationId = correlationId,
                    ErrorCode = "NM_VERSION_MISMATCH"
                });
                return false;
            }

            if (!_isInputRedirected || _chromeState == ChromeConnectionState.Closed) {
                _onCardSendStatusUpdated(correlationId, CardSendStatus.Failed);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Warn,
                    EventName = "ブラウザ送信",
                    Result = "未送信",
                    Message = "Chrome 拡張機能が未接続のため PID を送信できませんでした。",
                    RawPid = pid,
                    CorrelationId = correlationId
                });
                return false;
            }

            var envelope = NativeMessageProtocol.CreateEnvelope(
                NativeMessageTypes.CardRead,
                new { pid },
                correlationId);

            // 高速な ACK 応答との競合を防ぐため、書き込み前に待機エントリを登録
            var pending = new PendingAckEntry {
                MessageId = envelope.MessageId,
                CorrelationId = correlationId,
                Stopwatch = Stopwatch.StartNew()
            };
            _pendingAcks[envelope.MessageId] = pending;
            NotifyConnectionChanged();

            try {
                string writtenJson = await StreamWriterHelper.WriteJsonAsync(_stdout, envelope, token).ConfigureAwait(false);
                string maskedJson = PidMaskingHelper.MaskJsonPayload(writtenJson);

                _onCardSendStatusUpdated(correlationId, CardSendStatus.Sent);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Info,
                    EventName = "ブラウザ送信",
                    Result = "完了",
                    Message = $"PID（{PidMaskingHelper.MaskPid(pid)}）を標準出力へ書き込みました（ACK待機中）。",
                    MaskedPayload = maskedJson,
                    RawPid = pid,
                    CorrelationId = correlationId,
                    MessageId = envelope.MessageId
                });

                // 3秒 ACK タイムアウト監視を開始
                _ = MonitorAckTimeoutAsync(pending);
                return true;
            } catch (Exception ex) {
                if (_pendingAcks.TryRemove(envelope.MessageId, out var removed)) {
                    removed.Dispose();
                }
                NotifyConnectionChanged();

                _onCardSendStatusUpdated(correlationId, CardSendStatus.Failed);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Error,
                    EventName = "ブラウザ送信",
                    Result = "失敗",
                    Message = $"標準出力への書き込みに失敗しました: {ex.Message}",
                    RawPid = pid,
                    CorrelationId = correlationId,
                    MessageId = envelope.MessageId,
                    ErrorCode = "NM_WRITE_ERROR",
                    ExceptionDetails = ex.ToString()
                });
                UpdateConnectionState(_chromeState, CommunicationHealth.Error, null);
                return false;
            }
        }

        private async Task MonitorAckTimeoutAsync(PendingAckEntry pending) {
            try {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(pending.TimeoutCts.Token, _cts.Token);
                await Task.Delay(_ackTimeoutMs, linked.Token).ConfigureAwait(false);

                if (_pendingAcks.TryRemove(pending.MessageId, out var expired)) {
                    expired.Stopwatch.Stop();
                    TimeSpan elapsed = expired.Stopwatch.Elapsed;
                    expired.Dispose();

                    UpdateConnectionState(_chromeState, CommunicationHealth.Error, null);
                    _onCardSendStatusUpdated(expired.CorrelationId, CardSendStatus.AckTimeout);
                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Ack,
                        Level = EventLevel.Error,
                        EventName = "受領確認タイムアウト",
                        Result = "タイムアウト",
                        Message = $"Chrome 拡張機能から {_ackTimeoutMs / 1000.0:0.#} 秒以内に受領確認 (ACK) を受信できませんでした（対象: {expired.MessageId}）。",
                        CorrelationId = expired.CorrelationId,
                        MessageId = expired.MessageId,
                        Duration = elapsed,
                        ErrorCode = "NM_ACK_TIMEOUT"
                    });
                }
            } catch (OperationCanceledException) {
                // 正常に ACK を受信したか、アプリ終了によりキャンセルされた
            } catch (ObjectDisposedException) {
            }
        }

        /// <summary>
        /// 画面の「通信確認」ボタンから Chrome 拡張機能へ ping を送信し、pong 応答を待機する。
        /// </summary>
        public async Task<(bool Success, TimeSpan? RoundTrip)> SendPingAsync(CancellationToken token) {
            if (!_isInputRedirected || _chromeState == ChromeConnectionState.Closed) {
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Warn,
                    EventName = "通信確認 (ping)",
                    Result = "未接続",
                    Message = "Chrome 拡張機能が接続されていないため通信確認を送信できません。"
                });
                return (false, null);
            }

            string correlationId = NativeMessageProtocol.NewCorrelationId();
            var envelope = NativeMessageProtocol.CreateEnvelope(
                NativeMessageTypes.Ping,
                new { sentUnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                correlationId);

            var pending = new PendingPingEntry {
                MessageId = envelope.MessageId,
                CorrelationId = correlationId,
                Stopwatch = Stopwatch.StartNew()
            };
            _pendingPings[envelope.MessageId] = pending;

            try {
                await SendEnvelopeAsync(envelope, "通信確認送信 (ping)", token).ConfigureAwait(false);

                using var timeoutCts = new CancellationTokenSource(_pingTimeoutMs);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, token, _cts.Token);

                Task delayTask = Task.Delay(Timeout.Infinite, linkedCts.Token);
                Task completed = await Task.WhenAny(pending.Completion.Task, delayTask).ConfigureAwait(false);

                if (completed == pending.Completion.Task && pending.Completion.Task.IsCompletedSuccessfully) {
                    return (true, pending.Completion.Task.Result);
                }

                _pendingPings.TryRemove(envelope.MessageId, out _);
                if (!token.IsCancellationRequested && !_cts.IsCancellationRequested) {
                    UpdateConnectionState(ChromeConnectionState.NoResponse, CommunicationHealth.Warning, new FailureGuidance {
                        OccurredAt = DateTimeOffset.Now,
                        Title = "Chrome 拡張機能から応答がありません",
                        ErrorCode = "NM_PING_TIMEOUT",
                        Cause = $"通信確認 (ping) に対して {_pingTimeoutMs / 1000.0:0.#} 秒以内に応答 (pong) が返りませんでした。",
                        Remediations = new[] {
                            "Chrome の拡張機能が有効になっているか確認してください。",
                            "Chrome を再起動するか、拡張機能側から再接続を実行してください。"
                        }
                    });
                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Ack,
                        Level = EventLevel.Warn,
                        EventName = "通信確認タイムアウト",
                        Result = "応答なし",
                        Message = $"通信確認 (ping) に対して {_pingTimeoutMs / 1000.0:0.#} 秒以内に応答がありませんでした。",
                        CorrelationId = correlationId,
                        MessageId = envelope.MessageId,
                        Duration = TimeSpan.FromMilliseconds(_pingTimeoutMs),
                        ErrorCode = "NM_PING_TIMEOUT"
                    });
                }
                return (false, null);
            } catch (Exception ex) {
                _pendingPings.TryRemove(envelope.MessageId, out _);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Error,
                    EventName = "通信確認 (ping)",
                    Result = "失敗",
                    Message = $"通信確認の送信に失敗しました: {ex.Message}",
                    CorrelationId = correlationId,
                    ErrorCode = "NM_PING_ERROR",
                    ExceptionDetails = ex.ToString()
                });
                return (false, null);
            }
        }

        /// <summary>
        /// ユーザーが WPF 画面を手動で閉じた際、Chrome 拡張機能へ意図的終了を通知して自動再接続を抑止させる。
        /// </summary>
        public async Task SendHostClosingAsync(string reason = "user_closed") {
            if (!_isInputRedirected || _chromeState == ChromeConnectionState.Closed || Volatile.Read(ref _disposed) != 0) {
                return;
            }

            try {
                using var cts = new CancellationTokenSource(500);
                var envelope = NativeMessageProtocol.CreateEnvelope(
                    NativeMessageTypes.HostClosing,
                    new { reason, appVersion = _appVersion });
                await StreamWriterHelper.WriteJsonAsync(_stdout, envelope, cts.Token).ConfigureAwait(false);
            } catch {
                // 終了直前の書き込み失敗は無視して終了処理を阻害しない
            }
        }

        /// <summary>
        /// 保守診断用: 手動入力した任意 JSON を検証し、書き込み完了後に送信イベントを記録する。
        /// </summary>
        public async Task<bool> SendDiagnosticRawJsonAsync(string rawJson, CancellationToken token) {
            if (!_isInputRedirected || _chromeState == ChromeConnectionState.Closed) {
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Warn,
                    EventName = "診断JSON送信",
                    Result = "未接続",
                    Message = "Chrome 拡張機能が未接続のため送信できません。"
                });
                return false;
            }

            try {
                // 送信前に JSON 妥当性を確認
                using var _ = JsonDocument.Parse(rawJson);
                string written = await StreamWriterHelper.WriteRawJsonAsync(_stdout, rawJson, token).ConfigureAwait(false);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Info,
                    EventName = "診断JSON送信",
                    Result = "完了",
                    Message = "診断用 JSON を標準出力へ書き込みました。",
                    MaskedPayload = PidMaskingHelper.MaskJsonPayload(written)
                });
                return true;
            } catch (Exception ex) {
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Error,
                    EventName = "診断JSON送信",
                    Result = "失敗",
                    Message = $"診断用 JSON の送信に失敗しました: {ex.Message}",
                    ErrorCode = "NM_DIAG_SEND_ERROR",
                    ExceptionDetails = ex.ToString()
                });
                return false;
            }
        }

        private async Task SendEnvelopeAsync(OutgoingEnvelope envelope, string eventName, CancellationToken token) {
            try {
                string writtenJson = await StreamWriterHelper.WriteJsonAsync(_stdout, envelope, token).ConfigureAwait(false);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Info,
                    EventName = eventName,
                    Result = "完了",
                    Message = $"Chrome 拡張機能へ '{envelope.Type}' を送信しました。",
                    MaskedPayload = PidMaskingHelper.MaskJsonPayload(writtenJson),
                    CorrelationId = envelope.CorrelationId,
                    MessageId = envelope.MessageId
                });
            } catch (OperationCanceledException) {
                // 終了時キャンセルは無視
            } catch (ObjectDisposedException) {
            } catch (Exception ex) {
                UpdateConnectionState(_chromeState, CommunicationHealth.Error, null);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Send,
                    Level = EventLevel.Error,
                    EventName = eventName,
                    Result = "失敗",
                    Message = $"'{envelope.Type}' の送信に失敗しました: {ex.Message}",
                    CorrelationId = envelope.CorrelationId,
                    MessageId = envelope.MessageId,
                    ErrorCode = "NM_WRITE_ERROR",
                    ExceptionDetails = ex.ToString()
                });
            }
        }

        private void HandleReceiveFatalError(string errorCode, string message, Exception? ex) {
            CancelAllPendingOperations();
            var guidance = new FailureGuidance {
                OccurredAt = DateTimeOffset.Now,
                Title = "ブラウザ通信で障害が発生しました",
                ErrorCode = errorCode,
                Cause = message,
                Remediations = new[] {
                    "Chrome 拡張機能の動作状態を確認してください。",
                    "必要に応じて Chrome 拡張機能から再接続または Chrome の再起動を行ってください。"
                },
                ExceptionDetails = ex?.ToString()
            };
            UpdateConnectionState(ChromeConnectionState.Closed, CommunicationHealth.Error, guidance);
            _onEvent(new MonitorEvent {
                Category = EventCategory.Receive,
                Level = EventLevel.Error,
                EventName = "通信障害",
                Result = "停止",
                Message = message,
                ErrorCode = errorCode,
                ExceptionDetails = ex?.ToString()
            });
        }

        private bool TryMarkMessageIdSeen(string messageId) {
            lock (_dedupLock) {
                if (!_seenMessageIds.Add(messageId)) {
                    return false;
                }
                _seenMessageIdOrder.Enqueue(messageId);
                while (_seenMessageIdOrder.Count > MaxRememberedMessageIds) {
                    string oldest = _seenMessageIdOrder.Dequeue();
                    _seenMessageIds.Remove(oldest);
                }
                return true;
            }
        }

        private static string MapLegacyCommand(string legacyCommand) => legacyCommand.Trim().ToLowerInvariant() switch {
            "ping" => NativeMessageTypes.Ping,
            "echo" => NativeMessageTypes.Echo,
            "status" => NativeMessageTypes.StatusRequest,
            "scan" => NativeMessageTypes.ScanStart,
            "stop" => NativeMessageTypes.ScanStop,
            _ => legacyCommand
        };

        private static string? TryGetString(JsonElement element, string propertyName) {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(propertyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String) {
                return prop.GetString();
            }
            return null;
        }

        private void MarkCommunicationReceived() {
            lock (_stateLock) {
                _lastCommunicationAt = DateTimeOffset.Now;
            }
            NotifyConnectionChanged();
        }

        private void PromoteToConnectedIfNeeded() {
            bool changed = false;
            lock (_stateLock) {
                if (!_versionMismatch && _chromeState is ChromeConnectionState.Connecting or ChromeConnectionState.Disconnected or ChromeConnectionState.NoResponse) {
                    _chromeState = ChromeConnectionState.Connected;
                    if (_commHealth == CommunicationHealth.Warning) {
                        _commHealth = CommunicationHealth.Normal;
                    }
                    _lastFailureGuidance = null;
                    changed = true;
                }
            }
            if (changed) {
                NotifyConnectionChanged();
            }
        }

        private void UpdateConnectionState(ChromeConnectionState chromeState, CommunicationHealth commHealth, FailureGuidance? guidance) {
            lock (_stateLock) {
                _chromeState = chromeState;
                _commHealth = commHealth;
                _lastFailureGuidance = guidance;
            }
            NotifyConnectionChanged();
        }

        private void NotifyConnectionChanged() {
            _onConnectionChanged(GetConnectionSnapshot());
        }

        private void CancelAllPendingOperations() {
            foreach (var kv in _pendingAcks) {
                if (_pendingAcks.TryRemove(kv.Key, out var pending)) {
                    try {
                        pending.TimeoutCts.Cancel();
                    } catch (ObjectDisposedException) {
                    }
                    pending.Dispose();
                }
            }

            foreach (var kv in _pendingPings) {
                if (_pendingPings.TryRemove(kv.Key, out var ping)) {
                    ping.Completion.TrySetCanceled();
                }
            }
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) {
                return;
            }
            CancelAllPendingOperations();
        }
    }
}
