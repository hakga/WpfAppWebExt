using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using WpfAppCard;

namespace WpfAppWebExt {
    /// <summary>
    /// 運用・保守担当者向けメイン画面。
    /// 稼働状態・最新カード情報・時系列イベントモニター・詳細ペインを1画面で統合表示する。
    /// </summary>
    public partial class MainWindow : Window {
        private const string DefaultReaderName = "Sony FeliCa Port/PaSoRi 3.0 0";
        // メモリ上のイベント保持上限（長時間稼働時の肥大化を防止）
        private const int MaxEvents = 2_000;
        // PID 一時全桁表示の自動解除時間（秒）
        private const int PidRevealDurationSeconds = 30;

        private readonly Stream _stdoutStream;
        private readonly CancellationTokenSource _listenerCts = new();
        private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
        private readonly string _appVersion;

        private readonly ErrorLogWriter _errorLogWriter;
        private readonly CardReaderAdapter _adapter;
        private readonly NativeMessageListener _listener;

        private readonly ObservableCollection<MonitorEvent> _events = new();
        private readonly ICollectionView _eventsView;
        private readonly DispatcherTimer _uiTimer;

        private bool _isInitialized;
        private bool _isClosingByChromeDisconnect;
        private bool _isForceClosing;

        // 稼働状態スナップショット（UI 更新用）
        private CardReaderState _readerState = CardReaderState.Uninitialized;
        private string _activeReaderName = DefaultReaderName;
        private FailureGuidance? _readerGuidance;
        private ChromeConnectionSnapshot _chromeSnapshot = new() {
            ChromeState = ChromeConnectionState.Disconnected,
            CommHealth = CommunicationHealth.Normal
        };

        // 最新カード情報と PID 一時表示制御
        private string? _latestCardCorrelationId;
        private string? _latestRawPid;
        private int _latestPidRevealRemainingSec;
        private int _readSuccessCount;
        private int _readFailureCount;

        // 選択イベントの PID 一時表示制御
        private MonitorEvent? _selectedEvent;
        private int _selectedPidRevealRemainingSec;

        // フィルター状態
        private string _activeFilterTag = "ALL";
        private string _searchKeyword = string.Empty;

        public MainWindow() {
            // Native Messaging 専用の標準出力を取得した直後に Console.Out を無効化し、誤出力による通信破壊を防ぐ
            _stdoutStream = Console.OpenStandardOutput();
            Console.SetOut(TextWriter.Null);

            _appVersion = ResolveAppVersion();

            InitializeComponent();
            Title = $"WpfAppWebExt Ver. {_appVersion}";

            // 時系列イベント一覧（ICollectionView による非破壊フィルタリング）
            _eventsView = CollectionViewSource.GetDefaultView(_events);
            _eventsView.Filter = FilterEventItem;
            EventGrid.ItemsSource = _eventsView;

            // エラー専用ファイルロガー（ERROR / CRITICAL のみ即時書き込み・フラッシュ）
            _errorLogWriter = new ErrorLogWriter(onWriteFailure: msg => {
                AppendUiEventOnly(new MonitorEvent {
                    Category = EventCategory.System,
                    Level = EventLevel.Warn,
                    EventName = "エラーログ保存失敗",
                    Result = "警告",
                    Message = msg
                });
            });

            // 相互参照する NativeMessageListener と CardReaderAdapter を初期化
            _adapter = new CardReaderAdapter(
                DefaultReaderName,
                (correlationId, pid, token) => _listener!.SendCardReadAsync(correlationId, pid, token),
                RecordEvent,
                OnCardReaderStateChanged,
                OnLatestCardUpdated);

            _listener = new NativeMessageListener(
                _stdoutStream,
                _listenerCts,
                () => _adapter.GetStatusSnapshot(),
                () => _adapter.StartMonitoringAsync(),
                reason => _adapter.StopMonitoringAsync(reason),
                RecordEvent,
                OnChromeConnectionChanged,
                OnCardSendStatusUpdated,
                OnChromeDisconnected,
                _appVersion,
                _startedAt);

            // 1秒周期タイマー: 稼働時間更新・PID 30秒自動再マスクのカウントダウン
            _uiTimer = new DispatcherTimer {
                Interval = TimeSpan.FromSeconds(1)
            };
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            Loaded += MainWindow_Loaded;
            RefreshStatusVisuals();
        }

        private static string ResolveAppVersion() {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver == null ? "1.1.0" : $"{ver.Major}.{ver.Minor}.{ver.Build}";
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e) {
            if (_isInitialized) {
                return;
            }
            _isInitialized = true;

            RecordEvent(new MonitorEvent {
                Category = EventCategory.System,
                Level = EventLevel.Info,
                EventName = "アプリケーション起動",
                Result = "開始",
                Message = $"WpfAppWebExt Ver. {_appVersion} を起動しました。"
            });

            try {
                // カードリーダー初期化と Native Messaging 受信を独立して並行開始
                Task initCardReaderTask = InitializeCardReaderSafeAsync();
                Task listenWebTask = ListenToWebSafeAsync();
                await Task.WhenAll(initCardReaderTask, listenWebTask);
            } catch (Exception ex) {
                RecordEvent(new MonitorEvent {
                    Category = EventCategory.System,
                    Level = EventLevel.Error,
                    EventName = "起動処理エラー",
                    Result = "失敗",
                    Message = $"起動時処理で予期しないエラーが発生しました: {ex.Message}",
                    ErrorCode = "APP_STARTUP_ERROR",
                    ExceptionDetails = ex.ToString()
                });
            }
        }

        private async Task InitializeCardReaderSafeAsync() {
            try {
                await _adapter.InitializeAsync();
            } catch (Exception ex) {
                RecordEvent(new MonitorEvent {
                    Category = EventCategory.Card,
                    Level = EventLevel.Error,
                    EventName = "リーダー初期化",
                    Result = "失敗",
                    Message = $"カードリーダー初期化中に例外が発生しました: {ex.Message}",
                    ErrorCode = "READER_INIT_EXCEPTION",
                    ExceptionDetails = ex.ToString()
                });
            }
        }

        private async Task ListenToWebSafeAsync() {
            try {
                await _listener.ListenToWeb();
            } catch (Exception ex) {
                RecordEvent(new MonitorEvent {
                    Category = EventCategory.Receive,
                    Level = EventLevel.Error,
                    EventName = "受信ループ異常終了",
                    Result = "停止",
                    Message = $"Native Messaging 受信ループが異常終了しました: {ex.Message}",
                    ErrorCode = "NM_LOOP_EXCEPTION",
                    ExceptionDetails = ex.ToString()
                });
            }
        }

        // =============================================================
        // イベント記録・エラーファイル保存・DataGrid 更新
        // =============================================================

        private void RecordEvent(MonitorEvent ev) {
            // ERROR / CRITICAL は UI スレッドを待たず即時ファイル保存・フラッシュ
            if (ev.Level >= EventLevel.Error) {
                _errorLogWriter.Write(ev);
            }

            AppendUiEventOnly(ev);
        }

        private void AppendUiEventOnly(MonitorEvent ev) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }

            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }

                _events.Add(ev);
                while (_events.Count > MaxEvents) {
                    _events.RemoveAt(0);
                }

                UpdateEventCountText();

                if (AutoScrollCheckBox.IsChecked == true && EventGrid.Items.Count > 0) {
                    EventGrid.ScrollIntoView(EventGrid.Items[^1]);
                }
            });
        }

        // =============================================================
        // 状態変化コールバック・ステータス表示更新
        // =============================================================

        private void OnCardReaderStateChanged(CardReaderState state, string readerName, FailureGuidance? guidance) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }
                _readerState = state;
                _activeReaderName = readerName;
                _readerGuidance = guidance;
                RefreshStatusVisuals();
            });
        }

        private void OnChromeConnectionChanged(ChromeConnectionSnapshot snapshot) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }
                _chromeSnapshot = snapshot;
                RefreshStatusVisuals();
            });
        }

        private void OnLatestCardUpdated(LatestCardUpdate update) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }

                _latestCardCorrelationId = update.CorrelationId;
                _latestRawPid = update.RawPid;
                // 新規カード読み取り時は即座にマスク表示へ戻す
                _latestPidRevealRemainingSec = 0;

                if (update.ReadSucceeded) {
                    _readSuccessCount++;
                } else {
                    _readFailureCount++;
                }

                LatestReadTimeText.Text = update.ReadAt.ToString("yyyy/MM/dd HH:mm:ss.fff");
                LatestReadResultText.Text = update.ReadResultText;
                LatestReadResultText.Foreground = update.ReadSucceeded
                    ? BrushFromHex("#15803D")
                    : BrushFromHex("#B91C1C");

                ApplyLatestSendStatusVisual(update.SendStatus);
                CardCounterText.Text = $"読取成功: {_readSuccessCount} 件 / 失敗: {_readFailureCount} 件";
                RefreshLatestPidDisplay();
            });
        }

        private void OnCardSendStatusUpdated(string correlationId, CardSendStatus sendStatus) {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }
                if (string.Equals(_latestCardCorrelationId, correlationId, StringComparison.Ordinal)) {
                    ApplyLatestSendStatusVisual(sendStatus);
                }
            });
        }

        private void OnChromeDisconnected() {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                return;
            }
            _ = Dispatcher.InvokeAsync(() => {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) {
                    return;
                }
                // Chrome 終了に伴うポート切断時は確認ダイアログ無しで自動終了する
                _isClosingByChromeDisconnect = true;
                Close();
            });
        }

        private void RefreshStatusVisuals() {
            var overall = AppStateDisplay.ComputeOverallStatus(_readerState, _chromeSnapshot.ChromeState, _chromeSnapshot.CommHealth);

            // 総合状態バナー（色＋アイコン＋文言）
            OverallStatusText.Text = AppStateDisplay.ToLabel(overall);
            switch (overall) {
                case OverallStatus.Normal:
                    OverallStatusBanner.Background = BrushFromHex("#F0FDF4");
                    OverallStatusBanner.BorderBrush = BrushFromHex("#16A34A");
                    OverallStatusIcon.Text = "●";
                    OverallStatusIcon.Foreground = BrushFromHex("#16A34A");
                    OverallStatusText.Foreground = BrushFromHex("#15803D");
                    OverallStatusSubText.Text = "カードリーダー・Chrome 拡張機能ともに正常に稼働しています";
                    break;
                case OverallStatus.Warning:
                    OverallStatusBanner.Background = BrushFromHex("#FFFBEB");
                    OverallStatusBanner.BorderBrush = BrushFromHex("#F59E0B");
                    OverallStatusIcon.Text = "▲";
                    OverallStatusIcon.Foreground = BrushFromHex("#D97706");
                    OverallStatusText.Foreground = BrushFromHex("#B45309");
                    OverallStatusSubText.Text = BuildWarningSummary();
                    break;
                case OverallStatus.Error:
                    OverallStatusBanner.Background = BrushFromHex("#FEF2F2");
                    OverallStatusBanner.BorderBrush = BrushFromHex("#DC2626");
                    OverallStatusIcon.Text = "✖";
                    OverallStatusIcon.Foreground = BrushFromHex("#DC2626");
                    OverallStatusText.Foreground = BrushFromHex("#991B1B");
                    OverallStatusSubText.Text = "異常を検知しました。下のガイダンスとイベント詳細を確認してください";
                    break;
            }

            // カードリーダーカード
            ReaderStatusText.Text = AppStateDisplay.ToLabel(_readerState);
            ReaderNameText.Text = string.IsNullOrWhiteSpace(_activeReaderName) ? "-" : _activeReaderName;
            (ReaderStatusIcon.Text, ReaderStatusIcon.Foreground) = _readerState switch {
                CardReaderState.Ready or CardReaderState.Reading => ("●", BrushFromHex("#16A34A")),
                CardReaderState.Initializing or CardReaderState.Recovering or CardReaderState.Uninitialized => ("▲", BrushFromHex("#D97706")),
                _ => ("✖", BrushFromHex("#DC2626"))
            };

            // Chrome カード
            ChromeStatusText.Text = AppStateDisplay.ToLabel(_chromeSnapshot.ChromeState);
            ChromeLastCommText.Text = _chromeSnapshot.LastCommunicationAt.HasValue
                ? $"最終通信: {_chromeSnapshot.LastCommunicationAt.Value:HH:mm:ss.fff}"
                : "最終通信: -";
            (ChromeStatusIcon.Text, ChromeStatusIcon.Foreground) = _chromeSnapshot.ChromeState switch {
                ChromeConnectionState.Connected => ("●", BrushFromHex("#16A34A")),
                ChromeConnectionState.Standalone or ChromeConnectionState.Disconnected or ChromeConnectionState.Connecting or ChromeConnectionState.NoResponse => ("▲", BrushFromHex("#D97706")),
                _ => ("✖", BrushFromHex("#DC2626"))
            };

            // 通信状態カード
            CommStatusText.Text = AppStateDisplay.ToLabel(_chromeSnapshot.CommHealth);
            string rttText = _chromeSnapshot.LastRoundTripDuration.HasValue
                ? $"{Math.Round(_chromeSnapshot.LastRoundTripDuration.Value.TotalMilliseconds):0} ms"
                : "-";
            CommMetricsText.Text = $"応答時間: {rttText} / ACK待機: {_chromeSnapshot.PendingAckCount}件";
            (CommStatusIcon.Text, CommStatusIcon.Foreground) = _chromeSnapshot.CommHealth switch {
                CommunicationHealth.Normal => ("●", BrushFromHex("#16A34A")),
                CommunicationHealth.Warning => ("▲", BrushFromHex("#D97706")),
                _ => ("✖", BrushFromHex("#DC2626"))
            };

            // 障害ガイダンスバナー
            FailureGuidance? activeGuidance = _readerGuidance ?? _chromeSnapshot.FailureGuidance;
            if (activeGuidance != null) {
                FailureGuidanceBanner.Visibility = Visibility.Visible;
                bool isRecovering = _readerState == CardReaderState.Recovering && _chromeSnapshot.FailureGuidance == null;
                FailureGuidanceBanner.Background = isRecovering ? BrushFromHex("#FFFBEB") : BrushFromHex("#FEF2F2");
                FailureGuidanceBanner.BorderBrush = isRecovering ? BrushFromHex("#F59E0B") : BrushFromHex("#DC2626");
                GuidanceTitleText.Foreground = isRecovering ? BrushFromHex("#92400E") : BrushFromHex("#991B1B");

                GuidanceTitleText.Text = activeGuidance.Title;
                GuidanceTimeText.Text = $"発生日時: {activeGuidance.OccurredAt:yyyy/MM/dd HH:mm:ss.fff} [{activeGuidance.ErrorCode}]";
                GuidanceCauseText.Text = $"原因: {activeGuidance.Cause}";
                GuidanceRemediationsText.Text = string.IsNullOrWhiteSpace(activeGuidance.RemediationsText)
                    ? string.Empty
                    : $"対処方法:{Environment.NewLine}{activeGuidance.RemediationsText}";
            } else {
                FailureGuidanceBanner.Visibility = Visibility.Collapsed;
            }

            ErrorDetailButton.IsEnabled = activeGuidance != null || (_selectedEvent?.HasExceptionDetails == true);
        }

        private string BuildWarningSummary() {
            if (_readerState == CardReaderState.Recovering) {
                return "カードリーダーの再接続を自動試行しています";
            }
            if (_readerState is CardReaderState.Initializing or CardReaderState.Uninitialized) {
                return "カードリーダーを初期化しています";
            }
            if (_chromeSnapshot.ChromeState == ChromeConnectionState.Standalone) {
                return "スタンドアロンモードで起動中（Chrome 拡張機能は未接続です）";
            }
            if (_chromeSnapshot.ChromeState == ChromeConnectionState.NoResponse) {
                return "Chrome 拡張機能からの応答が確認できません";
            }
            return "接続確認中または一時的な遅延が発生しています";
        }

        private void ApplyLatestSendStatusVisual(CardSendStatus status) {
            LatestSendStatusText.Text = AppStateDisplay.ToLabel(status);
            LatestSendStatusText.Foreground = status switch {
                CardSendStatus.AckReceived => BrushFromHex("#15803D"),
                CardSendStatus.Sent or CardSendStatus.Queued => BrushFromHex("#1D4ED8"),
                CardSendStatus.AckTimeout or CardSendStatus.Failed => BrushFromHex("#B91C1C"),
                _ => BrushFromHex("#111827")
            };
        }

        // =============================================================
        // PID マスキング・30秒自動解除・イベント詳細表示
        // =============================================================

        private void UiTimer_Tick(object? sender, EventArgs e) {
            TimeSpan uptime = DateTimeOffset.Now - _startedAt;
            UptimeText.Text = $"稼働 {(int)uptime.TotalHours:00}:{uptime.Minutes:00}:{uptime.Seconds:00}";

            if (_latestPidRevealRemainingSec > 0) {
                _latestPidRevealRemainingSec--;
                RefreshLatestPidDisplay();
            }

            if (_selectedPidRevealRemainingSec > 0) {
                _selectedPidRevealRemainingSec--;
                RefreshSelectedEventDetail();
            }
        }

        private void RefreshLatestPidDisplay() {
            if (string.IsNullOrEmpty(_latestRawPid)) {
                LatestPidText.Text = "-";
                RevealLatestPidButton.IsEnabled = false;
                RevealLatestPidButton.Content = "全桁表示";
                return;
            }

            RevealLatestPidButton.IsEnabled = true;
            if (_latestPidRevealRemainingSec > 0) {
                LatestPidText.Text = _latestRawPid;
                RevealLatestPidButton.Content = $"マスク ({_latestPidRevealRemainingSec}s)";
            } else {
                LatestPidText.Text = PidMaskingHelper.MaskPid(_latestRawPid);
                RevealLatestPidButton.Content = "全桁表示";
            }
        }

        private void RevealLatestPidButton_Click(object sender, RoutedEventArgs e) {
            if (string.IsNullOrEmpty(_latestRawPid)) {
                return;
            }
            _latestPidRevealRemainingSec = _latestPidRevealRemainingSec > 0 ? 0 : PidRevealDurationSeconds;
            RefreshLatestPidDisplay();
        }

        private void EventGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) {
            // 別イベントへ移動したら即座に PID 全桁表示を解除して再マスク
            _selectedPidRevealRemainingSec = 0;
            _selectedEvent = EventGrid.SelectedItem as MonitorEvent;
            CopyEventButton.IsEnabled = _selectedEvent != null;
            RefreshSelectedEventDetail();
            RefreshStatusVisuals();
        }

        private void RefreshSelectedEventDetail() {
            if (_selectedEvent == null) {
                DetailTimestampText.Text = "-";
                DetailCategoryLevelText.Text = "-";
                DetailCorrelationText.Text = "-";
                DetailDurationText.Text = "-";
                DetailMessageText.Text = "イベントを選択すると詳細が表示されます。";
                DetailPayloadBox.Text = string.Empty;
                RevealSelectedPidButton.Visibility = Visibility.Collapsed;
                SelectedErrorDetailButton.Visibility = Visibility.Collapsed;
                return;
            }

            DetailTimestampText.Text = _selectedEvent.FullTimestampDisplay;
            DetailCategoryLevelText.Text = $"{_selectedEvent.CategoryCode} / {_selectedEvent.LevelCode}";
            DetailCorrelationText.Text = _selectedEvent.CorrelationDisplay;
            DetailDurationText.Text = _selectedEvent.DurationDisplay;

            bool reveal = _selectedPidRevealRemainingSec > 0 && _selectedEvent.HasRawPid;
            string message = _selectedEvent.Message;
            string payload = _selectedEvent.MaskedPayload ?? string.Empty;

            if (reveal && !string.IsNullOrEmpty(_selectedEvent.RawPid)) {
                string masked = PidMaskingHelper.MaskPid(_selectedEvent.RawPid);
                if (!string.IsNullOrEmpty(masked)) {
                    message = message.Replace(masked, _selectedEvent.RawPid, StringComparison.Ordinal);
                    payload = payload.Replace(masked, _selectedEvent.RawPid, StringComparison.Ordinal);
                }
            }

            DetailMessageText.Text = message;
            DetailPayloadBox.Text = string.IsNullOrEmpty(payload)
                ? (_selectedEvent.HasExceptionDetails ? _selectedEvent.ExceptionDetails! : "(通信データなし)")
                : payload;

            if (_selectedEvent.HasRawPid) {
                RevealSelectedPidButton.Visibility = Visibility.Visible;
                RevealSelectedPidButton.Content = reveal
                    ? $"マスクに戻す ({_selectedPidRevealRemainingSec}s)"
                    : "PID全桁表示";
            } else {
                RevealSelectedPidButton.Visibility = Visibility.Collapsed;
            }

            SelectedErrorDetailButton.Visibility = _selectedEvent.HasExceptionDetails
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void RevealSelectedPidButton_Click(object sender, RoutedEventArgs e) {
            if (_selectedEvent == null || !_selectedEvent.HasRawPid) {
                return;
            }
            _selectedPidRevealRemainingSec = _selectedPidRevealRemainingSec > 0 ? 0 : PidRevealDurationSeconds;
            RefreshSelectedEventDetail();
        }

        // =============================================================
        // フィルター・検索・自動スクロール・コピー・クリア
        // =============================================================

        private bool FilterEventItem(object obj) {
            if (obj is not MonitorEvent ev) {
                return false;
            }

            if (ev.Level == EventLevel.Debug && ShowDebugCheckBox.IsChecked != true) {
                return false;
            }

            bool categoryMatched = _activeFilterTag switch {
                "ALL" => true,
                "CARD" => ev.Category == EventCategory.Card,
                "RECEIVE" => ev.Category == EventCategory.Receive,
                "SEND" => ev.Category == EventCategory.Send,
                "ACK" => ev.Category == EventCategory.Ack,
                "SYSTEM" => ev.Category == EventCategory.System,
                "ERROR" => ev.Level >= EventLevel.Error,
                _ => true
            };

            if (!categoryMatched) {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_searchKeyword)) {
                return ev.EventName.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase)
                    || ev.Message.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase)
                    || ev.Result.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase)
                    || (ev.CorrelationId?.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase) == true)
                    || (ev.ErrorCode?.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase) == true);
            }

            return true;
        }

        private void FilterChanged(object sender, RoutedEventArgs e) {
            if (!IsLoaded) {
                return;
            }

            if (sender is RadioButton rb && rb.IsChecked == true && rb.Tag is string tag) {
                _activeFilterTag = tag;
            }

            _eventsView.Refresh();
            UpdateEventCountText();
        }

        private void SearchFilterBox_TextChanged(object sender, TextChangedEventArgs e) {
            if (!IsLoaded) {
                return;
            }
            _searchKeyword = SearchFilterBox.Text.Trim();
            _eventsView.Refresh();
            UpdateEventCountText();
        }

        private void AutoScrollCheckBox_Changed(object sender, RoutedEventArgs e) {
            if (!IsLoaded) {
                return;
            }
            AutoScrollCheckBox.Content = AutoScrollCheckBox.IsChecked == true
                ? "自動スクロール ON"
                : "自動スクロール OFF";
        }

        private void CopyEventButton_Click(object sender, RoutedEventArgs e) {
            if (_selectedEvent == null) {
                return;
            }
            try {
                // コピー操作は標準で常にマスク済みデータを使用
                Clipboard.SetText(_selectedEvent.FormatForMaskedCopy());
            } catch (Exception ex) {
                MessageBox.Show(this, $"クリップボードへのコピーに失敗しました: {ex.Message}", "コピーエラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ClearDisplayButton_Click(object sender, RoutedEventArgs e) {
            // 画面上の表示一覧のみをクリア（動作状態・最新カード・エラーログファイルには影響させない）
            _events.Clear();
            _selectedEvent = null;
            _selectedPidRevealRemainingSec = 0;
            CopyEventButton.IsEnabled = false;
            RefreshSelectedEventDetail();
            UpdateEventCountText();
        }

        private void UpdateEventCountText() {
            EventCountText.Text = $"表示 {EventGrid.Items.Count} 件 / 保持 {_events.Count} 件 (上限 {MaxEvents:N0})";
        }

        // =============================================================
        // 操作ボタン（リーダー再初期化 / 通信確認 / エラー詳細 / 診断ツール）
        // =============================================================

        private async void ReinitializeButton_Click(object sender, RoutedEventArgs e) {
            ReinitializeButton.IsEnabled = false;
            try {
                RecordEvent(new MonitorEvent {
                    Category = EventCategory.System,
                    Level = EventLevel.Info,
                    EventName = "手動再初期化要求",
                    Result = "実行",
                    Message = $"操作によりカードリーダー '{_activeReaderName}' の再初期化を実行します。"
                });
                await _adapter.ReinitializeAsync();
            } catch (Exception ex) {
                RecordEvent(new MonitorEvent {
                    Category = EventCategory.Card,
                    Level = EventLevel.Error,
                    EventName = "リーダー再初期化",
                    Result = "失敗",
                    Message = $"カードリーダーの再初期化に失敗しました: {ex.Message}",
                    ErrorCode = "READER_REINIT_ERROR",
                    ExceptionDetails = ex.ToString()
                });
            } finally {
                ReinitializeButton.IsEnabled = true;
            }
        }

        private async void PingButton_Click(object sender, RoutedEventArgs e) {
            PingButton.IsEnabled = false;
            try {
                await _listener.SendPingAsync(_listenerCts.Token);
            } finally {
                PingButton.IsEnabled = true;
            }
        }

        private void ErrorDetailButton_Click(object sender, RoutedEventArgs e) {
            FailureGuidance? guidance = _readerGuidance ?? _chromeSnapshot.FailureGuidance;
            if (guidance != null) {
                ShowErrorDetailDialog(
                    guidance.Title,
                    guidance.OccurredAt,
                    guidance.ErrorCode,
                    guidance.Cause,
                    guidance.RemediationsText,
                    guidance.ExceptionDetails);
                return;
            }

            if (_selectedEvent != null && _selectedEvent.HasExceptionDetails) {
                ShowSelectedEventErrorDialog(_selectedEvent);
            }
        }

        private void SelectedErrorDetailButton_Click(object sender, RoutedEventArgs e) {
            if (_selectedEvent != null && _selectedEvent.HasExceptionDetails) {
                ShowSelectedEventErrorDialog(_selectedEvent);
            }
        }

        private void ShowSelectedEventErrorDialog(MonitorEvent ev) {
            ShowErrorDetailDialog(
                ev.EventName,
                ev.Timestamp,
                ev.ErrorCode ?? "UNSPECIFIED",
                ev.Message,
                string.Empty,
                ev.ExceptionDetails);
        }

        private void ShowErrorDetailDialog(
            string title,
            DateTimeOffset occurredAt,
            string errorCode,
            string cause,
            string remediations,
            string? exceptionDetails) {

            string safeDetails = PidMaskingHelper.SanitizeForErrorLog(exceptionDetails);
            string body = $"発生日時: {occurredAt:yyyy/MM/dd HH:mm:ss.fff}\n" +
                          $"エラーコード: {errorCode}\n" +
                          $"原因:\n{cause}\n";
            if (!string.IsNullOrWhiteSpace(remediations)) {
                body += $"\n対処方法:\n{remediations}\n";
            }
            if (!string.IsNullOrWhiteSpace(safeDetails)) {
                body += $"\n例外・スタックトレース:\n{safeDetails}";
            }

            var dialog = new Window {
                Owner = this,
                Title = $"エラー詳細 - {title}",
                Width = 680,
                Height = 460,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = BrushFromHex("#F9FAFB")
            };

            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var textBox = new TextBox {
                Text = body,
                IsReadOnly = true,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8)
            };
            Grid.SetRow(textBox, 0);
            root.Children.Add(textBox);

            var buttonPanel = new StackPanel {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            Grid.SetRow(buttonPanel, 1);

            var copyBtn = new Button { Content = "詳細をコピー", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
            copyBtn.Click += (_, _) => Clipboard.SetText(body);

            var openLogBtn = new Button { Content = "エラーログフォルダを開く", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
            openLogBtn.Click += (_, _) => OpenErrorLogFolder();

            var closeBtn = new Button { Content = "閉じる", Padding = new Thickness(16, 5, 16, 5), IsCancel = true };
            closeBtn.Click += (_, _) => dialog.Close();

            buttonPanel.Children.Add(copyBtn);
            buttonPanel.Children.Add(openLogBtn);
            buttonPanel.Children.Add(closeBtn);
            root.Children.Add(buttonPanel);

            dialog.Content = root;
            dialog.ShowDialog();
        }

        private async void SendDiagnosticJsonButton_Click(object sender, RoutedEventArgs e) {
            string json = DiagnosticJsonBox.Text.Trim();
            if (string.IsNullOrEmpty(json)) {
                return;
            }
            SendDiagnosticJsonButton.IsEnabled = false;
            try {
                await _listener.SendDiagnosticRawJsonAsync(json, _listenerCts.Token);
            } finally {
                SendDiagnosticJsonButton.IsEnabled = true;
            }
        }

        private void OpenLogFolderButton_Click(object sender, RoutedEventArgs e) => OpenErrorLogFolder();

        private void OpenErrorLogFolder() {
            try {
                Directory.CreateDirectory(_errorLogWriter.LogDirectory);
                Process.Start(new ProcessStartInfo {
                    FileName = _errorLogWriter.LogDirectory,
                    UseShellExecute = true
                });
            } catch (Exception ex) {
                MessageBox.Show(this, $"ログフォルダを開けませんでした: {ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // =============================================================
        // 終了確認・Chrome 拡張機能への終了通知・リソース解放
        // =============================================================

        protected override async void OnClosing(CancelEventArgs e) {
            if (_isClosingByChromeDisconnect || _isForceClosing) {
                base.OnClosing(e);
                return;
            }

            var answer = MessageBox.Show(
                this,
                "アプリケーションを終了しますか？\n終了すると Chrome とのカード連携が停止します。",
                "終了確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes) {
                e.Cancel = true;
                return;
            }

            // UI スレッドを同期ブロックせず Chrome 拡張機能へ正常終了（host.closing）を通知してから閉じる
            e.Cancel = true;
            _isForceClosing = true;
            IsEnabled = false;
            try {
                await _listener.SendHostClosingAsync("user_closed");
            } finally {
                Close();
            }
        }

        protected override void OnClosed(EventArgs e) {
            _uiTimer.Stop();
            try {
                _listenerCts.Cancel();
            } catch (ObjectDisposedException) {
            }

            _adapter.Dispose();
            _listener.Dispose();
            _errorLogWriter.Dispose();
            _stdoutStream.Dispose();
            _listenerCts.Dispose();

            base.OnClosed(e);
        }

        private static SolidColorBrush BrushFromHex(string hex) {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
            brush.Freeze();
            return brush;
        }
    }
}
