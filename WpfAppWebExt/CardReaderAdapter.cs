using PCSC;
using PCSC.Exceptions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WpfAppWebExt;

namespace WpfAppCard {
    /// <summary>
    /// 最新カード情報パネルの更新通知データ。
    /// </summary>
    internal sealed record LatestCardUpdate {
        public string CorrelationId { get; init; } = string.Empty;
        public string? RawPid { get; init; }
        public DateTimeOffset ReadAt { get; init; } = DateTimeOffset.Now;
        public bool ReadSucceeded { get; init; }
        public string ReadResultText { get; init; } = string.Empty;
        public CardSendStatus SendStatus { get; init; }
    }

    // CardReader（ISCardMonitor）、自動復旧ループ、および有界非同期送信ワーカーを管理する
    internal class CardReaderAdapter : IDisposable {
        public const int DefaultMaxAutoRecoveryAttempts = 3;
        public const int DefaultAutoRecoveryIntervalMs = 5_000;
        public const int DefaultSendQueueCapacity = 50;
        public static readonly TimeSpan DefaultMaxQueueItemAge = TimeSpan.FromSeconds(10);

        private sealed record CardReadDispatchItem(string CorrelationId, string Pid, DateTimeOffset EnqueuedAt);

        private string _targetReaderName;
        private string _activeReaderName;
        private readonly Func<string, string, CancellationToken, Task<bool>> _sendCardReadAsync;
        private readonly Action<MonitorEvent> _onEvent;
        private readonly Action<CardReaderState, string, FailureGuidance?> _onStateChanged;
        private readonly Action<LatestCardUpdate> _onLatestCardUpdated;
        private readonly Func<string[]> _detectReaders;
        private readonly int _maxAutoRecoveryAttempts;
        private readonly int _autoRecoveryIntervalMs;
        private readonly TimeSpan _maxQueueItemAge;

        // 初期化・再初期化・停止の同時実行を防ぐロック
        private readonly SemaphoreSlim _initLock = new(1, 1);
        // 有界キュー: 長時間滞留時のメモリ無制限増加を防ぎ、古い未送信データを自動破棄する
        private readonly Channel<CardReadDispatchItem> _sendChannel;
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly Task _sendWorkerTask;

        private readonly object _recoveryLock = new();
        private CancellationTokenSource? _recoveryCts;
        private int _isRecovering;
        private int _disposed;
        private bool _explicitlyStopped;

        private CardReaderState _currentState = CardReaderState.Uninitialized;
        private FailureGuidance? _lastFailureGuidance;
        private string? _lastErrorCode;
        private string? _lastErrorMessage;

        public CardReader? cardReader;

        public CardReaderAdapter(
            string readerName,
            Func<string, string, CancellationToken, Task<bool>> sendCardReadAsync,
            Action<MonitorEvent> onEvent,
            Action<CardReaderState, string, FailureGuidance?> onStateChanged,
            Action<LatestCardUpdate> onLatestCardUpdated,
            Func<string[]>? detectReaders = null,
            int maxAutoRecoveryAttempts = DefaultMaxAutoRecoveryAttempts,
            int autoRecoveryIntervalMs = DefaultAutoRecoveryIntervalMs,
            int sendQueueCapacity = DefaultSendQueueCapacity,
            TimeSpan? maxQueueItemAge = null) {

            _targetReaderName = readerName;
            _activeReaderName = readerName;
            _sendCardReadAsync = sendCardReadAsync;
            _onEvent = onEvent;
            _onStateChanged = onStateChanged;
            _onLatestCardUpdated = onLatestCardUpdated;
            _detectReaders = detectReaders ?? CardReader.DetectReaders;
            _maxAutoRecoveryAttempts = Math.Max(1, maxAutoRecoveryAttempts);
            _autoRecoveryIntervalMs = Math.Max(100, autoRecoveryIntervalMs);
            _maxQueueItemAge = maxQueueItemAge ?? DefaultMaxQueueItemAge;

            _sendChannel = Channel.CreateBounded<CardReadDispatchItem>(new BoundedChannelOptions(Math.Max(1, sendQueueCapacity)) {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            _sendWorkerTask = Task.Run(ProcessSendQueueAsync);
        }

        public CardReaderState CurrentState => _currentState;
        public string ActiveReaderName => _activeReaderName;
        public bool IsMonitoring => cardReader?.IsMonitoring == true;
        public FailureGuidance? LastFailureGuidance => _lastFailureGuidance;

        public CardReaderStatusSnapshot GetStatusSnapshot() => new() {
            State = _currentState,
            ReaderName = _activeReaderName,
            IsMonitoring = IsMonitoring,
            LastErrorCode = _lastErrorCode,
            LastErrorMessage = _lastErrorMessage
        };

        /// <summary>
        /// 起動時または手動「リーダー再初期化」から監視を開始する。
        /// </summary>
        public Task<CommandExecutionResult> InitializeAsync() =>
            StartMonitoringCoreAsync(suppressErrorEvents: false, source: "init");

        /// <summary>
        /// 指定リーダー名（省略時は現行設定）で監視を再初期化する。
        /// </summary>
        public Task<CommandExecutionResult> ReinitializeAsync(string? readerName = null) {
            if (!string.IsNullOrWhiteSpace(readerName)) {
                _targetReaderName = readerName.Trim();
            }
            return StartMonitoringCoreAsync(suppressErrorEvents: false, source: "reinit");
        }

        /// <summary>
        /// Chrome コマンド（scan.start）等からカード監視を開始する。
        /// </summary>
        public Task<CommandExecutionResult> StartMonitoringAsync() =>
            StartMonitoringCoreAsync(suppressErrorEvents: false, source: "scan.start");

        /// <summary>
        /// カード監視のみを停止する（Native Messaging 受信ループや送信ワーカーは停止しない）。
        /// </summary>
        public async Task<CommandExecutionResult> StopMonitoringAsync(string reason = "scan.stop") {
            if (Volatile.Read(ref _disposed) != 0) {
                return new CommandExecutionResult {
                    Success = false,
                    ErrorCode = "DISPOSED",
                    Message = "カードリーダー管理が既に終了しています。"
                };
            }

            CancelAutoRecovery();

            await _initLock.WaitAsync().ConfigureAwait(false);
            try {
                if (Volatile.Read(ref _disposed) != 0) {
                    return new CommandExecutionResult {
                        Success = false,
                        ErrorCode = "DISPOSED",
                        Message = "カードリーダー管理が既に終了しています。"
                    };
                }

                _explicitlyStopped = true;
                DisposeCurrentReader();
                UpdateState(CardReaderState.Stopped, null);

                _onEvent(new MonitorEvent {
                    Category = EventCategory.Card,
                    Level = EventLevel.Info,
                    EventName = "カード監視停止",
                    Result = "完了",
                    Message = $"カードリーダーの監視を停止しました（理由: {reason}）。"
                });

                return new CommandExecutionResult {
                    Success = true,
                    Message = "カード監視を停止しました。",
                    ReaderStatus = GetStatusSnapshot()
                };
            } finally {
                _initLock.Release();
            }
        }

        private async Task<CommandExecutionResult> StartMonitoringCoreAsync(bool suppressErrorEvents, string source) {
            if (Volatile.Read(ref _disposed) != 0) {
                return new CommandExecutionResult {
                    Success = false,
                    ErrorCode = "DISPOSED",
                    Message = "カードリーダー管理が既に終了しています。"
                };
            }

            // 手動再初期化や scan.start が実行された場合は進行中の自動復旧をキャンセル
            if (!suppressErrorEvents) {
                CancelAutoRecovery();
            }

            await _initLock.WaitAsync().ConfigureAwait(false);
            try {
                if (Volatile.Read(ref _disposed) != 0) {
                    return new CommandExecutionResult {
                        Success = false,
                        ErrorCode = "DISPOSED",
                        Message = "カードリーダー管理が既に終了しています。"
                    };
                }

                _explicitlyStopped = false;

                // 再初期化失敗時に旧監視が残留して状態不整合になるのを防ぐため、検出前に旧監視を確実に破棄
                DisposeCurrentReader();

                if (!suppressErrorEvents) {
                    UpdateState(CardReaderState.Initializing, null);
                }

                string[] readers;
                try {
                    readers = await Task.Run(_detectReaders).ConfigureAwait(false);
                } catch (NoServiceException ex) {
                    return HandleInitFailure(
                        "PCSC_NO_SERVICE",
                        "Smart Card サービスが利用できません",
                        $"Windows の Smart Card サービスが停止しているためリーダーを検出できません ({ex.Message})。",
                        new[] {
                            "Windows サービス「Smart Card (SCardSvr)」が実行中か確認してください。",
                            "USBカードリーダーがPCに認識されていることを確認してください。",
                            "画面上部の「リーダー再初期化」を実行してください。"
                        },
                        ex,
                        suppressErrorEvents);
                } catch (PCSCException ex) {
                    return HandleInitFailure(
                        $"PCSC_{ex.SCardError}",
                        "カードリーダーの検出に失敗しました",
                        $"リーダー検出中に PC/SC エラー ({ex.SCardError}) が発生しました: {ex.Message}",
                        new[] {
                            "USBケーブルの接続を確認してください。",
                            "デバイスマネージャーでカードリーダーが正常に認識されているか確認してください。",
                            "画面上部の「リーダー再初期化」を実行してください。"
                        },
                        ex,
                        suppressErrorEvents);
                } catch (Exception ex) {
                    return HandleInitFailure(
                        "READER_DETECT_ERROR",
                        "カードリーダーの検出中にエラーが発生しました",
                        ex.Message,
                        new[] {
                            "USBケーブルの接続を確認してください。",
                            "画面上部の「リーダー再初期化」を実行してください。"
                        },
                        ex,
                        suppressErrorEvents);
                }

                if (readers.Length == 0) {
                    return HandleInitFailure(
                        "READER_NOT_FOUND",
                        "カードリーダーが検出されません",
                        "PC に接続されているスマートカードリーダーが見つかりませんでした。",
                        new[] {
                            "USBケーブルが確実に接続されているか確認してください。",
                            "別の USB ポートへ差し替えて認識を確認してください。",
                            "画面上部の「リーダー再初期化」を実行してください。"
                        },
                        null,
                        suppressErrorEvents);
                }

                // 特定機種（完全一致優先、なければ先頭一致候補の最新リビジョン）を自動選択
                string? matched = Array.Find(readers, r => string.Equals(r, _targetReaderName, StringComparison.OrdinalIgnoreCase));
                string selectedReader;
                if (matched != null) {
                    selectedReader = matched;
                } else {
                    string prefix = _targetReaderName.Substring(0, Math.Min(10, _targetReaderName.Length));
                    var candidates = readers
                        .Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .ToArray();

                    if (candidates.Length == 0) {
                        return HandleInitFailure(
                            "TARGET_READER_NOT_FOUND",
                            "対象カードリーダーが見つかりません",
                            $"指定リーダー '{_targetReaderName}' が見つかりませんでした（検出済み: {string.Join(", ", readers)}）。",
                            new[] {
                                "対象機種（PaSoRi 3.0）が接続されているか確認してください。",
                                "USBケーブルを差し直して認識を確認してください。",
                                "画面上部の「リーダー再初期化」を実行してください。"
                            },
                            null,
                            suppressErrorEvents);
                    }

                    selectedReader = SelectLatestRevision(candidates);
                }

                if (Volatile.Read(ref _disposed) != 0) {
                    return new CommandExecutionResult {
                        Success = false,
                        ErrorCode = "DISPOSED",
                        Message = "カードリーダー管理が既に終了しています。"
                    };
                }

                _activeReaderName = selectedReader;
                var reader = new CardReader(_activeReaderName);
                cardReader = reader;

                try {
                    reader.StartMonitoring(new CardReaderCallbacks {
                        OnCardDetected = HandleCardDetected,
                        OnPidReadSucceeded = HandlePidReadSucceeded,
                        OnPidReadFailed = HandlePidReadFailed,
                        OnCardRemoved = HandleCardRemoved,
                        OnMonitorFaulted = HandleMonitorFaulted,
                        OnDiagnosticLog = HandleDiagnosticLog
                    });
                } catch (Exception ex) {
                    DisposeCurrentReader();
                    return HandleInitFailure(
                        "MONITOR_START_ERROR",
                        "カードリーダー監視の開始に失敗しました",
                        $"リーダー '{_activeReaderName}' の監視を開始できませんでした: {ex.Message}",
                        new[] {
                            "他のアプリケーションがリーダーを排他占有していないか確認してください。",
                            "USBケーブルを差し直して「リーダー再初期化」を実行してください。"
                        },
                        ex,
                        suppressErrorEvents);
                }

                _lastErrorCode = null;
                _lastErrorMessage = null;
                UpdateState(CardReaderState.Ready, null);

                _onEvent(new MonitorEvent {
                    Category = EventCategory.Card,
                    Level = EventLevel.Info,
                    EventName = source == "auto_recovery" ? "リーダー自動復旧" : "リーダー監視開始",
                    Result = "成功",
                    Message = source == "auto_recovery"
                        ? $"カードリーダー '{_activeReaderName}' が復旧し、監視を自動再開しました。"
                        : $"カードリーダー '{_activeReaderName}' の監視を開始しました。"
                });

                return new CommandExecutionResult {
                    Success = true,
                    Message = $"カードリーダー '{_activeReaderName}' の監視を開始しました。",
                    ReaderStatus = GetStatusSnapshot()
                };
            } finally {
                _initLock.Release();
            }
        }

        private CommandExecutionResult HandleInitFailure(
            string errorCode,
            string title,
            string cause,
            IReadOnlyList<string> remediations,
            Exception? exception,
            bool suppressErrorEvents) {

            _lastErrorCode = errorCode;
            _lastErrorMessage = cause;

            var guidance = new FailureGuidance {
                OccurredAt = DateTimeOffset.Now,
                Title = title,
                ErrorCode = errorCode,
                Cause = cause,
                Remediations = remediations,
                ExceptionDetails = exception?.ToString()
            };

            if (!suppressErrorEvents) {
                UpdateState(CardReaderState.Error, guidance);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Card,
                    Level = EventLevel.Error,
                    EventName = "リーダー初期化",
                    Result = "失敗",
                    Message = cause,
                    ErrorCode = errorCode,
                    ExceptionDetails = exception?.ToString()
                });
            }

            return new CommandExecutionResult {
                Success = false,
                ErrorCode = errorCode,
                Message = cause,
                ReaderStatus = GetStatusSnapshot()
            };
        }

        private void HandleCardDetected(string correlationId) {
            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            UpdateState(CardReaderState.Reading, null);
            _onEvent(new MonitorEvent {
                Category = EventCategory.Card,
                Level = EventLevel.Info,
                EventName = "カード検出",
                Result = "検出",
                Message = "カードリーダー上でカードを検出しました。",
                CorrelationId = correlationId
            });
        }

        private void HandlePidReadSucceeded(string correlationId, string pid, TimeSpan duration) {
            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            string maskedPid = PidMaskingHelper.MaskPid(pid);

            _onEvent(new MonitorEvent {
                Category = EventCategory.Card,
                Level = EventLevel.Info,
                EventName = "PID読み取り",
                Result = "成功",
                Message = $"PID の読み取りに成功しました（PID: {maskedPid}）。",
                RawPid = pid,
                CorrelationId = correlationId,
                Duration = duration
            });

            _onLatestCardUpdated(new LatestCardUpdate {
                CorrelationId = correlationId,
                RawPid = pid,
                ReadAt = DateTimeOffset.Now,
                ReadSucceeded = true,
                ReadResultText = "成功",
                SendStatus = CardSendStatus.Queued
            });

            // PCSC 監視スレッドをブロックせず有界送信キューへ投入
            _sendChannel.Writer.TryWrite(new CardReadDispatchItem(correlationId, pid, DateTimeOffset.Now));

            // 読み取り自体は完了したため、監視が継続中であれば待機中へ戻す
            if (_currentState == CardReaderState.Reading) {
                UpdateState(CardReaderState.Ready, null);
            }
        }

        private void HandlePidReadFailed(string correlationId, string errorCode, string message, Exception exception, TimeSpan duration) {
            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            _lastErrorCode = errorCode;
            _lastErrorMessage = message;

            _onEvent(new MonitorEvent {
                Category = EventCategory.Card,
                Level = EventLevel.Error,
                EventName = "PID読み取り",
                Result = "失敗",
                Message = message,
                CorrelationId = correlationId,
                Duration = duration,
                ErrorCode = errorCode,
                ExceptionDetails = exception.ToString()
            });

            _onLatestCardUpdated(new LatestCardUpdate {
                CorrelationId = correlationId,
                RawPid = null,
                ReadAt = DateTimeOffset.Now,
                ReadSucceeded = false,
                ReadResultText = $"失敗 ({errorCode})",
                SendStatus = CardSendStatus.None
            });

            if (_currentState == CardReaderState.Reading) {
                UpdateState(CardReaderState.Ready, null);
            }
        }

        private void HandleCardRemoved() {
            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            _onEvent(new MonitorEvent {
                Category = EventCategory.Card,
                Level = EventLevel.Info,
                EventName = "カード離脱",
                Result = "完了",
                Message = "カードがリーダーから離れました。"
            });

            if (_currentState == CardReaderState.Reading) {
                UpdateState(CardReaderState.Ready, null);
            }
        }

        private void HandleDiagnosticLog(EventLevel level, string message) {
            if (Volatile.Read(ref _disposed) != 0) {
                return;
            }

            _onEvent(new MonitorEvent {
                Category = EventCategory.Card,
                Level = level,
                EventName = level == EventLevel.Warn ? "読み取りリトライ" : "リーダー状態変化",
                Result = level == EventLevel.Warn ? "再試行" : "通知",
                Message = message
            });
        }

        /// <summary>
        /// USB 抜去・Smart Card サービス停止などの監視異常を検知し、自動復旧フローへ遷移する。
        /// </summary>
        internal void HandleMonitorFaulted(SCardError error, Exception exception) {
            if (Volatile.Read(ref _disposed) != 0 || _explicitlyStopped) {
                return;
            }

            // 既に復旧試行中なら重複エラー通知を抑止
            if (Interlocked.CompareExchange(ref _isRecovering, 1, 0) != 0) {
                return;
            }

            string errorCode = $"PCSC_{error}";
            string cause = $"カードリーダーの監視異常を検知しました ({error}: {exception.Message})。USB 抜去または Smart Card サービス停止の可能性があります。";
            _lastErrorCode = errorCode;
            _lastErrorMessage = cause;

            var recoveringGuidance = new FailureGuidance {
                OccurredAt = DateTimeOffset.Now,
                Title = "カードリーダーの自動復旧を試行中",
                ErrorCode = errorCode,
                Cause = cause,
                Remediations = new[] {
                    $"リーダーの再検出を自動的に試行しています（{_autoRecoveryIntervalMs / 1000.0:0.#}秒間隔・最大{_maxAutoRecoveryAttempts}回）。",
                    "USBケーブルが抜けていないか確認し、抜けていれば再接続してください。"
                },
                ExceptionDetails = exception.ToString()
            };

            UpdateState(CardReaderState.Recovering, recoveringGuidance);
            _onEvent(new MonitorEvent {
                Category = EventCategory.Card,
                Level = EventLevel.Error,
                EventName = "リーダー異常検知",
                Result = "復旧開始",
                Message = cause,
                ErrorCode = errorCode,
                ExceptionDetails = exception.ToString()
            });

            CancellationToken recoveryToken;
            lock (_recoveryLock) {
                _recoveryCts?.Cancel();
                _recoveryCts?.Dispose();
                _recoveryCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                recoveryToken = _recoveryCts.Token;
            }

            _ = Task.Run(() => RunAutoRecoveryLoopAsync(errorCode, exception, recoveryToken), CancellationToken.None);
        }

        private async Task RunAutoRecoveryLoopAsync(string initialErrorCode, Exception initialException, CancellationToken token) {
            try {
                // 故障した監視インスタンスを即座に破棄
                await _initLock.WaitAsync(token).ConfigureAwait(false);
                try {
                    DisposeCurrentReader();
                } finally {
                    _initLock.Release();
                }

                for (int attempt = 1; attempt <= _maxAutoRecoveryAttempts; attempt++) {
                    await Task.Delay(_autoRecoveryIntervalMs, token).ConfigureAwait(false);

                    _onEvent(new MonitorEvent {
                        Category = EventCategory.Card,
                        Level = EventLevel.Warn,
                        EventName = "リーダー自動復旧試行",
                        Result = $"{attempt}/{_maxAutoRecoveryAttempts}",
                        Message = $"カードリーダーの再検出を試行しています（{attempt}/{_maxAutoRecoveryAttempts}回目）。"
                    });

                    // 試行途中の同一エラー連打を避けるため suppressErrorEvents: true で実行
                    var result = await StartMonitoringCoreAsync(suppressErrorEvents: true, source: "auto_recovery").ConfigureAwait(false);
                    if (result.Success) {
                        return;
                    }
                }

                if (token.IsCancellationRequested || _explicitlyStopped || Volatile.Read(ref _disposed) != 0) {
                    return;
                }

                // 規定回数失敗したら自動試行を停止し、手動再初期化を案内
                string finalCause = $"接続していたカードリーダーが検出できなくなりました（自動再接続を {_maxAutoRecoveryAttempts} 回試行しましたが復旧しませんでした）。";
                _lastErrorCode = initialErrorCode;
                _lastErrorMessage = finalCause;

                var finalGuidance = new FailureGuidance {
                    OccurredAt = DateTimeOffset.Now,
                    Title = "カードリーダーが利用できません",
                    ErrorCode = initialErrorCode,
                    Cause = finalCause,
                    Remediations = new[] {
                        "1. USBケーブルの接続を確認してください。",
                        "2. カードリーダーがPCに認識されていることを確認してください。",
                        "3. 画面上部の「リーダー再初期化」を実行してください。"
                    },
                    ExceptionDetails = initialException.ToString()
                };

                UpdateState(CardReaderState.Error, finalGuidance);
                _onEvent(new MonitorEvent {
                    Category = EventCategory.Card,
                    Level = EventLevel.Error,
                    EventName = "リーダー自動復旧失敗",
                    Result = "手動対応要",
                    Message = finalCause,
                    ErrorCode = initialErrorCode,
                    ExceptionDetails = initialException.ToString()
                });
            } catch (OperationCanceledException) {
                // 手動再初期化・監視停止・終了による中断
            } finally {
                Interlocked.Exchange(ref _isRecovering, 0);
            }
        }

        private void CancelAutoRecovery() {
            lock (_recoveryLock) {
                try {
                    _recoveryCts?.Cancel();
                } catch (ObjectDisposedException) {
                }
                _recoveryCts?.Dispose();
                _recoveryCts = null;
            }
            Interlocked.Exchange(ref _isRecovering, 0);
        }

        // キューに積まれた送信データをバックグラウンドで順次送信
        private async Task ProcessSendQueueAsync() {
            var token = _disposeCts.Token;
            try {
                await foreach (var item in _sendChannel.Reader.ReadAllAsync(token).ConfigureAwait(false)) {
                    // 滞留により古くなった未送信データは業務誤処理防止のため破棄
                    TimeSpan age = DateTimeOffset.Now - item.EnqueuedAt;
                    if (age > _maxQueueItemAge) {
                        _onEvent(new MonitorEvent {
                            Category = EventCategory.Send,
                            Level = EventLevel.Warn,
                            EventName = "送信データ破棄",
                            Result = "期限切れ",
                            Message = $"送信キュー滞留により期限切れデータ（経過 {age.TotalSeconds:0.0}秒）を破棄しました。",
                            CorrelationId = item.CorrelationId
                        });
                        continue;
                    }

                    try {
                        await _sendCardReadAsync(item.CorrelationId, item.Pid, token).ConfigureAwait(false);
                    } catch (OperationCanceledException) {
                        break;
                    } catch (ObjectDisposedException) {
                        break;
                    } catch (Exception ex) {
                        _onEvent(new MonitorEvent {
                            Category = EventCategory.Send,
                            Level = EventLevel.Error,
                            EventName = "PID送信",
                            Result = "失敗",
                            Message = $"ブラウザへの PID 送信に失敗しました: {ex.Message}",
                            CorrelationId = item.CorrelationId,
                            ErrorCode = "SEND_DISPATCH_ERROR",
                            ExceptionDetails = ex.ToString()
                        });
                    }
                }
            } catch (OperationCanceledException) {
                // Dispose による正常終了
            }
        }

        private void DisposeCurrentReader() {
            var current = cardReader;
            cardReader = null;
            current?.Dispose();
        }

        private void UpdateState(CardReaderState newState, FailureGuidance? guidance) {
            _currentState = newState;
            _lastFailureGuidance = guidance;
            _onStateChanged(newState, _activeReaderName, guidance);
        }

        private static string SelectLatestRevision(IEnumerable<string> candidates) {
            return candidates.OrderByDescending(s => s, NaturalStringComparer.Instance).First();
        }

        // 二重解放を防ぎつつ、PCSC監視・自動復旧・非同期送信ワーカーを安全に停止・破棄する
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) {
                return;
            }

            CancelAutoRecovery();
            DisposeCurrentReader();
            _sendChannel.Writer.TryComplete();
            try {
                _disposeCts.Cancel();
            } catch (ObjectDisposedException) {
            }

            try {
                _sendWorkerTask.Wait(TimeSpan.FromMilliseconds(500));
            } catch {
                // 終了時タイムアウトは無視
            }

            _disposeCts.Dispose();
            // _initLock は待機中の非同期タスクがある場合の ObjectDisposedException を避けるため安全確保後に解放
            if (_initLock.Wait(200)) {
                _initLock.Release();
                _initLock.Dispose();
            }
        }

        // 数値部分を数値として比較する自然順コンパレータ（例: "3.10" > "3.8"）
        private sealed class NaturalStringComparer : IComparer<string> {
            public static readonly NaturalStringComparer Instance = new();

            public int Compare(string? x, string? y) {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;

                int ix = 0, iy = 0;
                while (ix < x.Length && iy < y.Length) {
                    if (char.IsDigit(x[ix]) && char.IsDigit(y[iy])) {
                        int sx = ix, sy = iy;
                        while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                        while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                        int cmp = CompareNumericTokens(x.AsSpan(sx, ix - sx), y.AsSpan(sy, iy - sy));
                        if (cmp != 0) return cmp;
                    } else {
                        int cmp = char.ToUpperInvariant(x[ix]).CompareTo(char.ToUpperInvariant(y[iy]));
                        if (cmp != 0) return cmp;
                        ix++;
                        iy++;
                    }
                }
                return x.Length.CompareTo(y.Length);
            }

            private static int CompareNumericTokens(ReadOnlySpan<char> a, ReadOnlySpan<char> b) {
                var ta = a.TrimStart('0');
                var tb = b.TrimStart('0');
                if (ta.Length != tb.Length) return ta.Length.CompareTo(tb.Length);
                int cmp = ta.SequenceCompareTo(tb);
                return cmp != 0 ? cmp : a.Length.CompareTo(b.Length);
            }
        }
    }
}
