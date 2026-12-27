using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI.Pages;

public class StrategyScoreItem : INotifyPropertyChanged
{
    private string _configName = "";
    private string _details = "";
    private string _scoreText = "";
    private int _okCount;
    private int _failCount;
    private int _unsupCount;
    private int _blockedCount;
    private Brush _badgeBackground = ThemeTokens.GetBrush("StatusNeutralBgBrush");
    private Brush _badgeForeground = ThemeTokens.GetBrush("PrimaryCtaForegroundBrush");
    private string _rank = "";
    private Brush _rankColor = ThemeTokens.GetBrush("TextSecondaryBrush");
    private string _rankGlyph = "";
    private double _successPercent;

    public long AvgPingMs { get; set; } = -1;
    public DiagnosticPresetScore Score { get; set; } = new();

    public string ConfigName { get => _configName; set { _configName = value; OnPropertyChanged(); } }
    public string Details { get => _details; set { _details = value; OnPropertyChanged(); } }
    public string ScoreText { get => _scoreText; set { _scoreText = value; OnPropertyChanged(); } }
    public int OkCount { get => _okCount; set { _okCount = value; OnPropertyChanged(); } }
    public int FailCount { get => _failCount; set { _failCount = value; OnPropertyChanged(); } }
    public int UnsupCount { get => _unsupCount; set { _unsupCount = value; OnPropertyChanged(); } }
    public int BlockedCount { get => _blockedCount; set { _blockedCount = value; OnPropertyChanged(); } }
    public Brush BadgeBackground { get => _badgeBackground; set { _badgeBackground = value; OnPropertyChanged(); } }
    public Brush BadgeForeground { get => _badgeForeground; set { _badgeForeground = value; OnPropertyChanged(); } }
    public string Rank { get => _rank; set { _rank = value; OnPropertyChanged(); } }
    public Brush RankColor { get => _rankColor; set { _rankColor = value; OnPropertyChanged(); } }
    public string RankGlyph { get => _rankGlyph; set { _rankGlyph = value; OnPropertyChanged(); } }
    public double SuccessPercent { get => _successPercent; set { _successPercent = value; OnPropertyChanged(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public class SystemCheckDisplayItem
{
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Glyph { get; init; } = "\uE73E";
    public SystemCheckStatus Status { get; init; } = SystemCheckStatus.Pass;
    public Brush StatusBrush { get; set; } = ThemeTokens.GetBrush("TextSecondaryBrush");
    public Brush BadgeBg { get; set; } = ThemeTokens.GetBrush("StatusNeutralBgBrush");
    public Brush BadgeBorder { get; set; } = ThemeTokens.GetBrush("StatusNeutralBorderBrush");
}

public sealed partial class DiagnosticsPage : Page
{
    private CancellationTokenSource? _diagnosticCts;
    private Task? _activeDiagnosticTask;
    private long _currentRunId = 0;
    private static long _uiRunCounter = 0;
    private long _logEpoch = 0;
    private bool _isTransitioning = false;
    private bool _stopRequested = false;
    private readonly ObservableCollection<StrategyScoreItem> _strategyScores = new();
    private readonly ObservableCollection<SystemCheckDisplayItem> _systemChecks = new();
    private string _bestPresetFound = "";
    private readonly List<string> _allPresets = new();
    private readonly List<string> _selectedPresets = new();
    private readonly StringBuilder _logBuffer = new();
    private readonly List<(string Text, bool IsError)> _pendingLogLines = new();
    private DateTime _lastLogFlush = DateTime.MinValue;
    private bool _isLogFlushScheduled = false;
    private DateTime _diagStartTime = DateTime.MinValue;
    private int _totalDiagPresets = 0;
    private int _completedDiagPresets = 0;
    private readonly DispatcherTimer _realtimeEtaTimer;
    private bool _isFirstLoad = true;
    private bool _isLoadingUi = false;
    private List<DnsAdapterSnapshot> _diagDnsAdapters = new();
    private bool _isLoadingDiagDns = false;
    private bool _isDiagDnsBusy = false;

    public DiagnosticsPage()
    {
        InitializeComponent();

        StrategyScoresListView.ItemsSource = _strategyScores;
        SystemChecksItemsControl.ItemsSource = _systemChecks;
        Loaded += DiagnosticsPage_Loaded;
        Unloaded += (_, _) =>
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            IspService.IspStateChanged -= OnIspStateChanged;
        };

        _realtimeEtaTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _realtimeEtaTimer.Tick += RealtimeEtaTimer_Tick;
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string param && param == "start")
        {
            SwitchDiagnosticsTab(isSystemTab: false);
            TriggerAutoStart();
        }
        RefreshDisplayedItemBrushes();
        RefreshDiagDnsAdapters(selectProviderFromSettings: true);
        RefreshIspStatusAsync();
    }

    public void TriggerAutoStart()
    {
        DispatcherQueue.TryEnqueue(() => PlayButton_Click(this, new RoutedEventArgs()));
    }

    private void TabStrategyBtn_Click(object sender, RoutedEventArgs e) => SwitchDiagnosticsTab(isSystemTab: false);
    private void TabSystemBtn_Click(object sender, RoutedEventArgs e) => SwitchDiagnosticsTab(isSystemTab: true);

    private void SwitchDiagnosticsTab(bool isSystemTab)
    {
        if (isSystemTab)
        {
            StrategyTestingPanel.Visibility = Visibility.Collapsed;
            SystemDiagnosticsPanel.Visibility = Visibility.Visible;
            TabStrategyBtn.Style = (Style)Application.Current.Resources["SecondaryActionButtonStyle"];
            TabStrategyBtn.BorderThickness = new Thickness(0);
            TabStrategyBtn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            TabSystemBtn.ClearValue(Button.BackgroundProperty);
            TabSystemBtn.ClearValue(Button.BorderThicknessProperty);
            TabSystemBtn.Style = (Style)Application.Current.Resources["PremiumAccentButtonStyle"];

            AnimationHelper.AnimatePanelSwitch(SystemDiagnosticsPanel);
            RefreshDiagDnsAdapters(selectProviderFromSettings: true);
        }
        else
        {
            SystemDiagnosticsPanel.Visibility = Visibility.Collapsed;
            StrategyTestingPanel.Visibility = Visibility.Visible;
            TabSystemBtn.Style = (Style)Application.Current.Resources["SecondaryActionButtonStyle"];
            TabSystemBtn.BorderThickness = new Thickness(0);
            TabSystemBtn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            TabStrategyBtn.ClearValue(Button.BackgroundProperty);
            TabStrategyBtn.ClearValue(Button.BorderThicknessProperty);
            TabStrategyBtn.Style = (Style)Application.Current.Resources["PremiumAccentButtonStyle"];

            AnimationHelper.AnimatePanelSwitch(StrategyTestingPanel);
        }
    }

    private void RefreshDisplayedItemBrushes()
    {
        foreach (var check in _systemChecks)
        {
            (check.StatusBrush, check.BadgeBg, check.BadgeBorder) = ResolveCheckBrushes(check.Status);
        }
    }

    private void DiagnosticsPage_Loaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        LocalizationService.LanguageChanged += OnLanguageChanged;
        IspService.IspStateChanged -= OnIspStateChanged;
        IspService.IspStateChanged += OnIspStateChanged;
        LocalizationService.ApplyToTree(this);

        if (_isFirstLoad)
        {
            _isFirstLoad = false;
            AnimationHelper.AnimateElementEntrance(DiagnosticsHeaderGrid, 0, -10, 0.99, 180, 0);
            AnimationHelper.AnimateElementEntrance(ControlDeckBorder, 0, -8, 0.99, 200, 20);
            AnimationHelper.AnimateElementEntrance(DiagnosticsRightColumn, 12, 0, 0.985, 200, 40);
        }

        _isLoadingUi = true;
        try
        {
            _allPresets.Clear();
            _allPresets.AddRange(ZapretService.GetPresets());

            _selectedPresets.Clear();
            var savedSelected = SettingsManager.Instance.DiagnosticsSelectedPresets;
            if (savedSelected != null)
            {
                foreach (var preset in savedSelected)
                {
                    if (_allPresets.Contains(preset))
                        _selectedPresets.Add(preset);
                }
            }

            UpdateSelectConfigsButtonText();
            UpdateActiveEnvBadge();

            SetComboBoxByTag(TestTypeComboBox, SettingsManager.Instance.DiagnosticsTestType);
            SetComboBoxByTag(RunModeComboBox, SettingsManager.Instance.DiagnosticsRunMode);
            SetComboBoxByTag(TimeoutComboBox, SettingsManager.Instance.DiagnosticsTimeout);
            CustomDpiHostTextBox.Text = SettingsManager.Instance.DiagnosticsCustomDpiHost ?? "";
            CustomDpiHostRow.Visibility = SettingsManager.Instance.DiagnosticsTestType == "dpi"
                ? Visibility.Visible
                : Visibility.Collapsed;

            TimeoutComboBox.SelectionChanged -= TimeoutComboBox_SelectionChanged;
            TimeoutComboBox.SelectionChanged += TimeoutComboBox_SelectionChanged;

            RefreshLocalizedDiagnosticsCombos();
            RefreshDiagDnsAdapters(selectProviderFromSettings: true);
        }
        finally
        {
            _isLoadingUi = false;
        }

        RefreshIspStatusAsync();
    }

    private void OnIspStateChanged()
    {
        DispatcherQueue?.TryEnqueue(RefreshIspStatusAsync);
    }

    private void RefreshIspStatusAsync()
    {
        if (IspStatusTextBlock == null)
            return;

        if (!SettingsManager.Instance.AutoDetectIsp)
        {
            IspStatusTextBlock.Text = LocalizationService.T("Провайдер: отключено", "ISP: disabled");
            _ = Task.Run(IspService.GetIspNameAsync);
            return;
        }

        if (!IspService.IsUnknownIsp(IspService.CachedIspName))
        {
            IspStatusTextBlock.Text = LocalizationService.T(
                $"Провайдер: {IspService.CachedIspName}",
                $"ISP: {IspService.CachedIspName}");
            return;
        }

        IspStatusTextBlock.Text = LocalizationService.T("Провайдер: определение...", "ISP: detecting...");
        _ = Task.Run(async () =>
        {
            var ispName = await IspService.GetIspNameAsync();
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (IspStatusTextBlock == null)
                    return;

                if (!SettingsManager.Instance.AutoDetectIsp)
                {
                    IspStatusTextBlock.Text = LocalizationService.T("Провайдер: отключено", "ISP: disabled");
                    return;
                }

                IspStatusTextBlock.Text = LocalizationService.T($"Провайдер: {ispName}", $"ISP: {ispName}");
            });
        });
    }

    private void OnLanguageChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            LocalizationService.ApplyToTree(this);
            _isLoadingUi = true;
            try
            {
                RefreshLocalizedDiagnosticsCombos();
                RefreshDiagDnsLocalizedLabels();
                UpdateSelectConfigsButtonText();
                if (IspStatusTextBlock != null)
                {
                    if (!SettingsManager.Instance.AutoDetectIsp)
                    {
                        IspStatusTextBlock.Text = LocalizationService.T("Провайдер: отключено", "ISP: disabled");
                    }
                    else
                    {
                        IspStatusTextBlock.Text = !IspService.IsUnknownIsp(IspService.CachedIspName)
                            ? LocalizationService.T($"Провайдер: {IspService.CachedIspName}", $"ISP: {IspService.CachedIspName}")
                            : LocalizationService.T("Провайдер: определение...", "ISP: detecting...");
                    }
                }
            }
            finally
            {
                _isLoadingUi = false;
            }
        });
    }

    private void RefreshLocalizedDiagnosticsCombos()
    {
        foreach (var cb in new[] { TestTypeComboBox, RunModeComboBox, TimeoutComboBox })
        {
            if (cb != null && cb.SelectedIndex >= 0)
            {
                int idx = cb.SelectedIndex;
                cb.SelectedIndex = -1;
                cb.SelectedIndex = idx;
            }
        }
    }

    private void UpdateActiveEnvBadge()
    {
        if (ActiveEnvBadgeText == null) return;
        string ytWs = PresetManager.GetYoutubeWsMode();
        string ipset = PresetManager.GetIpsetStatus();
        ActiveEnvBadgeText.Text = $"YouTube WS: {ytWs}  •  IPSet: {ipset}";
    }

    private void TimeoutComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (TimeoutComboBox.SelectedItem is ComboBoxItem cbi && cbi.Tag is string tag)
        {
            SettingsManager.Instance.DiagnosticsTimeout = tag;
            SettingsManager.Save();
        }
    }

    private void CustomDpiHostTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        SettingsManager.Instance.DiagnosticsCustomDpiHost = CustomDpiHostTextBox.Text.Trim();
        SettingsManager.Save();
    }

    private static void SetComboBoxByTag(ComboBox comboBox, string tag)
    {
        if (comboBox == null || string.IsNullOrEmpty(tag)) return;
        foreach (var item in comboBox.Items)
        {
            if (item is ComboBoxItem cbi && cbi.Tag as string == tag)
            {
                comboBox.SelectedItem = cbi;
                break;
            }
        }
    }

    private void ConfigsFlyout_Opened(object sender, object e)
    {
        if (ConfigsListView == null) return;
        ConfigsListView.Items.Clear();

        foreach (var preset in _allPresets)
        {
            var checkBox = new CheckBox
            {
                Content = preset,
                Tag = preset,
                Margin = new Thickness(0, 2, 0, 2),
                IsChecked = _selectedPresets.Contains(preset)
            };
            checkBox.Checked += ConfigCheckBox_Changed;
            checkBox.Unchecked += ConfigCheckBox_Changed;
            ConfigsListView.Items.Add(checkBox);
        }
    }

    private void ConfigCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (ConfigsListView == null) return;
        _selectedPresets.Clear();
        foreach (var item in ConfigsListView.Items)
        {
            if (item is CheckBox cb && cb.IsChecked == true && cb.Tag is string preset)
                _selectedPresets.Add(preset);
        }
        UpdateSelectConfigsButtonText();
        SettingsManager.Instance.DiagnosticsSelectedPresets = new List<string>(_selectedPresets);
        SettingsManager.Save();
    }

    private void UpdateSelectConfigsButtonText()
    {
        if (SelectConfigsButton != null)
            SelectConfigsButton.Content = _selectedPresets.Count > 0
                ? LocalizationService.T($"Выбрать ({_selectedPresets.Count})", $"Select ({_selectedPresets.Count})")
                : LocalizationService.T("Выбрать", "Select");
    }

    private void TestTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TestTypeComboBox?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            if (CustomDpiHostRow != null)
                CustomDpiHostRow.Visibility = tag == "dpi" ? Visibility.Visible : Visibility.Collapsed;

            if (_isLoadingUi) return;
            SettingsManager.Instance.DiagnosticsTestType = tag;
            SettingsManager.Save();
        }
    }

    private void RunModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectConfigsButton != null && RunModeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            SelectConfigsButton.IsEnabled = tag == "select";
            if (_isLoadingUi) return;
            SettingsManager.Instance.DiagnosticsRunMode = tag;
            SettingsManager.Save();
        }
    }

    private void ConfigsFlyout_Closed(object sender, object e) { }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isTransitioning || _activeDiagnosticTask != null || ZapretService.IsDiagnosticsRunning || DiagnosticEngine.IsRunActive)
            return;

        _isTransitioning = true;
        bool started = false;
        PlayButton.IsEnabled = false;
        PlayProgressRing.IsActive = true;
        PlayProgressRing.Visibility = Visibility.Visible;

        try
        {
            if (ZapretService.IsServiceInstalled())
            {
                var serviceStatus = ZapretService.GetServiceStatus();
                var dialog = new ContentDialog
                {
                    Title = LocalizationService.T("Активная служба zapret", "Active zapret service"),
                    Content = LocalizationService.T(
                        $"Обнаружена установленная служба Windows (Статус: {ZapretService.FormatServiceStatusRu(serviceStatus)}). Для диагностики её необходимо временно удалить.\n\nУдалить службу и продолжить?",
                        $"An installed zapret Windows service was detected (Status: {ZapretService.FormatServiceStatusRu(serviceStatus)}). It must be removed before testing.\n\nRemove service and continue?"),
                    PrimaryButtonText = LocalizationService.T("Удалить и начать", "Remove & start"),
                    CloseButtonText = LocalizationService.T("Отмена", "Cancel"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot
                };

                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    StatusStripTextBlock.Text = LocalizationService.T("Удаление службы перед диагностикой...", "Removing service before test...");
                    await Task.Run(() => ZapretService.RemoveService());
                }
                else
                {
                    StatusStripTextBlock.Text = LocalizationService.T("Диагностика отменена.", "Diagnostics canceled.");
                    PlayButton.IsEnabled = true;
                    PlayProgressRing.IsActive = false;
                    PlayProgressRing.Visibility = Visibility.Collapsed;
                    return;
                }
            }

            if (ZapretService.IsRunning)
                await Task.Run(() => ZapretService.StopBypass());

            started = StartDiagnostics();
        }
        catch (Exception ex)
        {
            StatusStripTextBlock.Text = LocalizationService.T($"Ошибка: {ex.Message}", $"Error: {ex.Message}");
            PlayButton.IsEnabled = true;
            PlayProgressRing.IsActive = false;
            PlayProgressRing.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _isTransitioning = false;
            if (!started && _activeDiagnosticTask == null)
            {
                PlayButton.IsEnabled = true;
                PlayProgressRing.IsActive = false;
                PlayProgressRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private bool StartDiagnostics()
    {
        if (_activeDiagnosticTask != null || DiagnosticEngine.IsRunActive)
            return false;

        long runId = Interlocked.Increment(ref _uiRunCounter);
        Volatile.Write(ref _currentRunId, runId);
        _stopRequested = false;

        ZapretService.IsDiagnosticsRunning = true;
        UpdateActiveEnvBadge();

        PlayButton.IsEnabled = false;
        PlayProgressRing.IsActive = true;
        PlayProgressRing.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        TestTypeComboBox.IsEnabled = false;
        RunModeComboBox.IsEnabled = false;
        SelectConfigsButton.IsEnabled = false;
        TimeoutComboBox.IsEnabled = false;
        CustomDpiHostTextBox.IsEnabled = false;
        StatusProgressRing.IsActive = true;
        StatusStripTextBlock.Text = LocalizationService.T("Подготовка тестирования...", "Preparing tests...");

        _strategyScores.Clear();
        BestStrategyCard.Visibility = Visibility.Collapsed;
        BestStrategyDetailsTextBlock.Visibility = Visibility.Collapsed;
        BestStrategyDetailsTextBlock.Text = "";
        _bestPresetFound = "";
        lock (_logBuffer)
        {
            _logEpoch = runId;
            _logBuffer.Clear();
            _pendingLogLines.Clear();
            _isLogFlushScheduled = false;
        }
        ConsoleLogRichTextBlock.Blocks.Clear();

        string testType = (TestTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "standard";
        string runMode = (RunModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        string timeout = (TimeoutComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "5";
        int timeoutSec = int.TryParse(timeout, out var t) ? t : 5;

        var presetsToRun = runMode == "select" && _selectedPresets.Count > 0
            ? _selectedPresets.ToList()
            : _allPresets.ToList();

        var cts = new CancellationTokenSource();
        _diagnosticCts = cts;

        _diagStartTime = DateTime.Now;
        _totalDiagPresets = presetsToRun.Count;
        Volatile.Write(ref _completedDiagPresets, 0);
        _realtimeEtaTimer.Start();

        StatusStripTextBlock.Text = LocalizationService.T($"Тест 1 из {_totalDiagPresets}", $"Test 1 of {_totalDiagPresets}");

        var gf = PresetManager.GetGameFilterConfig();
        var options = new DiagnosticOptions
        {
            RunId = runId,
            Presets = presetsToRun,
            TimeoutSeconds = timeoutSec,
            TestType = testType,
            InitDelaySeconds = 0,
            GameFilterMode = gf.Mode,
            CustomDpiHost = CustomDpiHostTextBox.Text.Trim()
        };

        _activeDiagnosticTask = RunDiagnosticSessionAsync(runId, options, cts);
        return true;
    }

    private async Task RunDiagnosticSessionAsync(long runId, DiagnosticOptions options, CancellationTokenSource cts)
    {
        bool wasCancelled = false;
        string? errorMessage = null;
        var engineProgress = new Progress<DiagnosticProgressEvent>(evt => OnDiagnosticProgress(runId, evt));

        try
        {
            await Task.Run(() => DiagnosticEngine.RunAsync(options, engineProgress, cts.Token));
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            if (runId == Volatile.Read(ref _currentRunId))
            {
                AppendToConsole($"[ERROR] Ошибка диагностики: {ex.Message}", isError: true);
            }
        }
        finally
        {
            cts.Dispose();

            void CompleteOnUi()
            {
                if (runId != Volatile.Read(ref _currentRunId))
                    return;

                _activeDiagnosticTask = null;
                _diagnosticCts = null;
                FinalizeDiagnosticResultsAndUi(runId, wasCancelled || _stopRequested, errorMessage);
                UpdateActiveEnvBadge();
            }

            if (DispatcherQueue.HasThreadAccess)
                CompleteOnUi();
            else
                DispatcherQueue.TryEnqueue(CompleteOnUi);
        }
    }

    private void AddStrategyScore(PresetResult result, long runId)
    {
        void ApplyOnUi()
        {
            if (runId != Volatile.Read(ref _currentRunId))
                return;

            var score = DiagnosticPresetScore.FromPresetResult(result, ensureBatSuffix: true);

            for (int i = 0; i < _strategyScores.Count; i++)
            {
                if (_strategyScores[i].ConfigName.Equals(score.PresetName, StringComparison.OrdinalIgnoreCase))
                {
                    _strategyScores.RemoveAt(i);
                    break;
                }
            }

            var item = new StrategyScoreItem
            {
                ConfigName = score.PresetName,
                Score = score,
                AvgPingMs = score.AvgPingMs,
                OkCount = score.SuccessCount,
                FailCount = score.FailCount,
                UnsupCount = score.UnsupCount,
                BlockedCount = score.BlockedCount,
                SuccessPercent = score.SuccessRate
            };

            if (score.IsDpi)
            {
                item.Details = $"OK: {score.SuccessCount}  •  Fail: {score.FailCount}  •  Block: {score.BlockedCount}  •  Unsup: {score.UnsupCount}";
            }
            else if (score.BlockedCount > 0)
            {
                item.Details = LocalizationService.T(
                    $"OK: {score.SuccessCount}  •  Ошибки: {score.FailCount}  •  Блок: {score.BlockedCount}  •  Пинг: {score.PingText}",
                    $"OK: {score.SuccessCount}  •  Fail: {score.FailCount}  •  Block: {score.BlockedCount}  •  Ping: {score.PingText}");
            }
            else
            {
                item.Details = LocalizationService.T(
                    $"OK: {score.SuccessCount}  •  Ошибки: {score.FailCount}  •  Неподд.: {score.UnsupCount}  •  Пинг: {score.PingText}",
                    $"OK: {score.SuccessCount}  •  Fail: {score.FailCount}  •  Unsup: {score.UnsupCount}  •  Ping: {score.PingText}");
            }

            item.ScoreText = LocalizationService.T(
                $"{score.CompositeScore:F0} б.",
                $"{score.CompositeScore:F0} pts");

            item.BadgeBackground = score.SuccessCount == 0
                ? ThemeTokens.GetBrush("StatusDangerBrush")
                : score.SuccessRate >= 65.0 ? ThemeTokens.GetBrush("StatusSuccessBrush")
                : score.SuccessRate >= 30.0 ? ThemeTokens.GetBrush("StatusWarningBrush")
                : ThemeTokens.GetBrush("StatusDangerBrush");
            item.BadgeForeground = ThemeTokens.GetBrush("PrimaryCtaForegroundBrush");

            _strategyScores.Add(item);

            var sorted = _strategyScores.ToList();
            sorted.Sort((a, b) => DiagnosticStrategyEvaluator.Compare(a.Score, b.Score));

            var accentBrush = ThemeTokens.GetBrush("BrandAccentBrush");
            var secondaryBrush = ThemeTokens.GetBrush("TextSecondaryBrush");
            var mutedBrush = ThemeTokens.GetBrush("TextMutedBrush");

            for (int i = 0; i < sorted.Count; i++)
            {
                var currentItem = sorted[i];
                currentItem.Rank = (i + 1).ToString();
                currentItem.RankGlyph = (i + 1).ToString();
                currentItem.RankColor = i == 0 ? accentBrush : (i <= 2 ? secondaryBrush : mutedBrush);

                int oldIndex = _strategyScores.IndexOf(sorted[i]);
                if (oldIndex != i)
                    _strategyScores.Move(oldIndex, i);
            }
        }

        if (DispatcherQueue.HasThreadAccess)
            ApplyOnUi();
        else
            DispatcherQueue.TryEnqueue(ApplyOnUi);
    }

    private void AppendToConsole(string text, bool isError = false, long? expectedEpoch = null)
    {
        long scheduledEpoch;
        lock (_logBuffer)
        {
            if (expectedEpoch.HasValue && expectedEpoch.Value != _logEpoch)
                return;

            scheduledEpoch = _logEpoch;
            _logBuffer.AppendLine(text);
            if (_logBuffer.Length > 150000)
                _logBuffer.Remove(0, 50000);

            _pendingLogLines.Add((text, isError));
            if (_isLogFlushScheduled) return;
            _isLogFlushScheduled = true;
        }

        var elapsed = (DateTime.UtcNow - _lastLogFlush).TotalMilliseconds;
        if (elapsed >= 100)
        {
            DispatcherQueue.TryEnqueue(() => FlushLogToUI(scheduledEpoch));
        }
        else
        {
            int delayMs = Math.Max(10, (int)(100 - elapsed));
            Task.Delay(delayMs).ContinueWith(_ => DispatcherQueue.TryEnqueue(() => FlushLogToUI(scheduledEpoch)));
        }
    }

    private void FlushLogToUI(long expectedEpoch)
    {
        List<(string Text, bool IsError)> linesToRender;
        lock (_logBuffer)
        {
            if (expectedEpoch != _logEpoch)
                return;

            _isLogFlushScheduled = false;
            linesToRender = new List<(string Text, bool IsError)>(_pendingLogLines);
            _pendingLogLines.Clear();
        }

        if (linesToRender.Count == 0 || ConsoleLogRichTextBlock == null) return;

        var errBrush = ThemeTokens.GetBrush("StatusDangerBrush");
        var warnBrush = ThemeTokens.GetBrush("StatusWarningBrush");
        var okBrush = ThemeTokens.GetBrush("StatusSuccessBrush");
        var infoBrush = ThemeTokens.GetBrush("StatusInfoBrush");
        var textBrush = ThemeTokens.GetBrush("ConsoleForegroundBrush");

        try
        {
            foreach (var item in linesToRender)
            {
                if (string.IsNullOrEmpty(item.Text)) continue;

                var parts = item.Text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                foreach (var part in parts)
                {
                    if (string.IsNullOrEmpty(part) && parts.Length > 1 && part == parts.Last())
                        continue;

                    var paragraph = new Paragraph();
                    var run = new Run { Text = part };

                    bool isErrorLine = item.IsError ||
                        part.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("[SKIP]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains(":SSL", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains(":ERROR", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains(":ERR(", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains(":BLOCK(", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("BLOCKED", StringComparison.OrdinalIgnoreCase);

                    bool isWarningLine = part.Contains("[WARN]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("[NOTE]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("UNSUP", StringComparison.OrdinalIgnoreCase);

                    bool isSuccessLine = part.Contains("[DONE]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains(":OK", StringComparison.Ordinal) ||
                        part.Contains("успешно", StringComparison.OrdinalIgnoreCase);

                    bool isActionLine = part.Contains("[START]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("[REPORT]", StringComparison.OrdinalIgnoreCase) ||
                        part.Contains("[INFO]", StringComparison.OrdinalIgnoreCase);

                    run.Foreground = isErrorLine ? errBrush
                        : isWarningLine ? warnBrush
                        : isSuccessLine ? okBrush
                        : isActionLine ? infoBrush
                        : textBrush;

                    paragraph.Inlines.Add(run);
                    ConsoleLogRichTextBlock.Blocks.Add(paragraph);
                }
            }

            while (ConsoleLogRichTextBlock.Blocks.Count > 1000)
                ConsoleLogRichTextBlock.Blocks.RemoveAt(0);

            ConsoleLogScrollViewer?.ChangeView(null, ConsoleLogScrollViewer.ScrollableHeight, null, false);
            _lastLogFlush = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("DiagnosticsPage", "Ошибка обновления панели вывода диагностики", ex);
        }
    }

    private void ResetUIState(string statusText)
    {
        ZapretService.IsDiagnosticsRunning = false;
        _realtimeEtaTimer.Stop();

        DispatcherQueue.TryEnqueue(() =>
        {
            PlayButton.IsEnabled = true;
            PlayProgressRing.IsActive = false;
            PlayProgressRing.Visibility = Visibility.Collapsed;
            StopButton.IsEnabled = false;

            string runMode = (RunModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
            SelectConfigsButton.IsEnabled = runMode == "select";

            TestTypeComboBox.IsEnabled = true;
            RunModeComboBox.IsEnabled = true;
            TimeoutComboBox.IsEnabled = true;
            CustomDpiHostTextBox.IsEnabled = true;
            StatusProgressRing.IsActive = false;
            StatusStripTextBlock.Text = statusText;
        });
    }

    private void FinalizeDiagnosticResultsAndUi(long runId, bool wasCancelled, string? errorMessage)
    {
        if (runId != Volatile.Read(ref _currentRunId))
            return;

        if (_strategyScores.Count > 0)
        {
            var scores = _strategyScores.Select(s => s.Score).ToList();
            DiagnosticResultManager.SaveResults(scores);

            var winner = DiagnosticStrategyEvaluator.SelectBest(DiagnosticResultManager.AllRankedPresets);
            if (winner != null)
            {
                _bestPresetFound = winner.PresetName;
                BestStrategyTextBlock.Text = winner.PresetName;
                BestStrategyDetailsTextBlock.Text = winner.SummaryText;
                BestStrategyDetailsTextBlock.Visibility = Visibility.Visible;
                BestStrategyCard.Visibility = Visibility.Visible;
            }
        }

        int tested = Volatile.Read(ref _completedDiagPresets);
        if (wasCancelled)
        {
            ResetUIState(LocalizationService.T("Диагностика остановлена пользователем", "Diagnostics stopped by user"));
        }
        else if (!string.IsNullOrEmpty(errorMessage))
        {
            ResetUIState(LocalizationService.T($"Ошибка: {errorMessage}", $"Error: {errorMessage}"));
        }
        else
        {
            var totalElapsed = DateTime.Now - _diagStartTime;
            ResetUIState(LocalizationService.T(
                $"Завершено за {totalElapsed:mm\\:ss}  •  Проверено: {tested}",
                $"Finished in {totalElapsed:mm\\:ss}  •  Tested: {tested}"));
        }
    }

    private async Task StopDiagnosticsAsync()
    {
        if (_activeDiagnosticTask == null && _diagnosticCts == null)
            return;

        _stopRequested = true;
        StopButton.IsEnabled = false;
        PlayButton.IsEnabled = false;
        StatusProgressRing.IsActive = true;
        StatusStripTextBlock.Text = LocalizationService.T("Остановка диагностики и очистка...", "Stopping diagnostics and cleaning up...");

        _diagnosticCts?.Cancel();
        await Task.Run(() => ZapretService.KillAllWinwsProcesses());

        var taskToWait = _activeDiagnosticTask;
        if (taskToWait != null)
        {
            try
            {
                await taskToWait;
            }
            catch (OperationCanceledException)
            {
                // Expected when user requests diagnostics stop.
            }
            catch (Exception ex)
            {
                AppLogger.Warn("DiagnosticsPage", "Ошибка ожидания завершения задачи диагностики", ex);
            }
        }
    }

    private void OnDiagnosticProgress(long expectedRunId, DiagnosticProgressEvent evt)
    {
        if (expectedRunId != Volatile.Read(ref _currentRunId))
            return;
        if (evt.RunId > 0 && evt.RunId != expectedRunId)
            return;

        if (!string.IsNullOrEmpty(evt.Message) && evt.Message != "done")
            AppendToConsole(evt.Message, evt.IsError, expectedEpoch: expectedRunId);

        if (evt.Type == DiagnosticEventType.PresetFinished && evt.Result != null)
        {
            AddStrategyScore(evt.Result, expectedRunId);
            Interlocked.Increment(ref _completedDiagPresets);
        }
    }

    private void RealtimeEtaTimer_Tick(object? sender, object e)
    {
        if (!ZapretService.IsDiagnosticsRunning || _diagStartTime == DateTime.MinValue || _stopRequested)
            return;

        int completed = Volatile.Read(ref _completedDiagPresets);
        var elapsed = DateTime.Now - _diagStartTime;
        double avgSecPerPreset = completed > 0 ? elapsed.TotalSeconds / completed : 2.5;
        int remainingPresets = Math.Max(0, _totalDiagPresets - completed);
        int etaSec = (int)Math.Max(0, Math.Ceiling(remainingPresets * avgSecPerPreset));

        string etaStr = remainingPresets > 0 ? $"  •  ~{etaSec} {LocalizationService.T("сек", "s")}" : "";
        int currentNumber = Math.Min(_totalDiagPresets, completed + 1);

        if (StatusStripTextBlock != null)
            StatusStripTextBlock.Text = LocalizationService.T(
                $"Тест {currentNumber} из {_totalDiagPresets}{etaStr} ({elapsed:mm\\:ss})",
                $"Test {currentNumber} of {_totalDiagPresets}{etaStr} ({elapsed:mm\\:ss})");
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopDiagnosticsAsync();
    }

    private void OpenReportsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(ZapretService.FindZapretRoot(), "utils", "test results");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error("DiagnosticsPage", "Не удалось открыть папку с отчётами диагностики", ex);
            StatusStripTextBlock.Text = LocalizationService.T(
                $"Не удалось открыть папку отчётов: {ex.Message}",
                $"Failed to open reports folder: {ex.Message}");
        }
    }

    private void CopyConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        string fullLog;
        lock (_logBuffer) { fullLog = _logBuffer.ToString(); }
        if (string.IsNullOrEmpty(fullLog)) return;
        var dataPackage = new DataPackage();
        dataPackage.SetText(fullLog);
        Clipboard.SetContent(dataPackage);
        AnimationHelper.FlashCopyConfirmationAsync(CopyConsoleIcon);
        AccessibilityService.Announce(CopyConsoleButton, LocalizationService.T("Журнал диагностики скопирован.", "Diagnostics log copied."));
    }

    private void ApplyBestNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_bestPresetFound)) return;

        var gf = PresetManager.GetGameFilterConfig();
        SettingsManager.Instance.LastSelectedPreset = _bestPresetFound;
        SettingsManager.Save();
        ZapretService.StartBypass(_bestPresetFound, gf.Mode);

        if (StatusStripTextBlock != null)
            StatusStripTextBlock.Text = LocalizationService.T($"Запущен пресет «{_bestPresetFound}»", $"Started preset \"{_bestPresetFound}\"");
    }

    private async void ApplyBestStrategyButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_bestPresetFound)) return;

        var btn = sender as Button;
        if (btn != null) btn.IsEnabled = false;
        try
        {
            var preset = _bestPresetFound;
            var gf = PresetManager.GetGameFilterConfig();
            var installResult = await Task.Run(() => ZapretService.InstallServiceDetailed(preset, gf.Mode));
            if (installResult.Success)
            {
                SettingsManager.Instance.LastSelectedPreset = preset;
                SettingsManager.Save();

                if (StatusStripTextBlock != null)
                    StatusStripTextBlock.Text = LocalizationService.T($"Стратегия «{preset}» установлена и запущена как служба", $"Strategy \"{preset}\" installed and started as service");
            }
            else if (StatusStripTextBlock != null)
            {
                StatusStripTextBlock.Text = installResult.Message;
            }
        }
        finally
        {
            if (btn != null) btn.IsEnabled = true;
        }
    }

    // ── System Diagnostics Tab (Flowseal v2.0.0 16 checks) ───────────────────

    private async void RunSystemDiagnosticsBtn_Click(object sender, RoutedEventArgs e)
    {
        RunSystemDiagnosticsBtn.IsEnabled = false;
        FixSystemConflictsBtn.IsEnabled = false;
        ClearDiscordCacheBtn.IsEnabled = false;
        EnableWindowsDohBtn.IsEnabled = false;
        ResetDnsDhcpBtn.IsEnabled = false;
        SysDiagProgressRing.IsActive = true;
        SysDiagProgressRing.Visibility = Visibility.Visible;
        SystemDiagnosticsLogTextBox.Text = LocalizationService.T("Запуск системной диагностики Flowseal v2.0...\n", "Running Flowseal v2.0 system diagnostics...\n");

        try
        {
            var (checks, logs) = await SystemDiagnosticsService.RunAllChecksAsync();
            _systemChecks.Clear();

            int pass = 0, warn = 0, fail = 0;
            foreach (var check in checks)
            {
                string glyph;
                switch (check.Status)
                {
                    case SystemCheckStatus.Pass:
                        pass++;
                        glyph = "\uE73E";
                        break;
                    case SystemCheckStatus.Warn:
                        warn++;
                        glyph = "\uE7BA";
                        break;
                    default:
                        fail++;
                        glyph = "\uE711";
                        break;
                }

                var (fg, bg, border) = ResolveCheckBrushes(check.Status);
                _systemChecks.Add(new SystemCheckDisplayItem
                {
                    Title = check.Title,
                    Summary = check.Summary,
                    Detail = check.Detail,
                    Glyph = glyph,
                    Status = check.Status,
                    StatusBrush = fg,
                    BadgeBg = bg,
                    BadgeBorder = border
                });
            }

            SystemDiagEmptyState.Visibility = _systemChecks.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            SystemDiagSummaryText.Text = LocalizationService.T(
                $"Пройдено: {pass}  •  Предупреждений: {warn}  •  Ошибок: {fail}",
                $"Passed: {pass}  •  Warnings: {warn}  •  Errors: {fail}");
            SystemDiagnosticsLogTextBox.Text += string.Join(Environment.NewLine, logs)
                + LocalizationService.T("\n\nСистемная диагностика завершена.\n", "\n\nSystem diagnostics finished.\n");
            AccessibilityService.Announce(SystemDiagSummaryText, SystemDiagSummaryText.Text);
        }
        finally
        {
            SysDiagProgressRing.IsActive = false;
            SysDiagProgressRing.Visibility = Visibility.Collapsed;
            RunSystemDiagnosticsBtn.IsEnabled = true;
            FixSystemConflictsBtn.IsEnabled = true;
            ClearDiscordCacheBtn.IsEnabled = true;
            EnableWindowsDohBtn.IsEnabled = true;
            ResetDnsDhcpBtn.IsEnabled = true;
        }
    }

    private static (Brush fg, Brush bg, Brush border) ResolveCheckBrushes(SystemCheckStatus status)
    {
        return status switch
        {
            SystemCheckStatus.Pass => (
                ThemeTokens.GetBrush("StatusSuccessBrush"),
                ThemeTokens.GetBrush("StatusSuccessBgBrush"),
                ThemeTokens.GetBrush("StatusSuccessBorderBrush")),
            SystemCheckStatus.Warn => (
                ThemeTokens.GetBrush("StatusWarningBrush"),
                ThemeTokens.GetBrush("StatusWarningBgBrush"),
                ThemeTokens.GetBrush("StatusWarningBorderBrush")),
            _ => (
                ThemeTokens.GetBrush("StatusDangerBrush"),
                ThemeTokens.GetBrush("StatusDangerBgBrush"),
                ThemeTokens.GetBrush("StatusDangerBorderBrush"))
        };
    }

    private async void FixSystemConflictsBtn_Click(object sender, RoutedEventArgs e)
    {
        FixSystemConflictsBtn.IsEnabled = false;
        SystemDiagnosticsLogTextBox.Text += LocalizationService.T("\nУстранение конфликтов и сброс драйвера...\n", "\nFixing conflicts and unloading driver...\n");
        var logs = await SystemDiagnosticsService.FixConflictsAsync();
        SystemDiagnosticsLogTextBox.Text += string.Join(Environment.NewLine, logs) + "\n";
        FixSystemConflictsBtn.IsEnabled = true;
    }

    private async void ClearDiscordCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        ClearDiscordCacheBtn.IsEnabled = false;
        SystemDiagnosticsLogTextBox.Text += LocalizationService.T("\nОчистка кэша Discord (Stable, PTB, Canary, Development)...\n", "\nClearing Discord cache (Stable, PTB, Canary, Development)...\n");
        var logs = await SystemDiagnosticsService.ClearAllDiscordCachesAsync();
        SystemDiagnosticsLogTextBox.Text += string.Join(Environment.NewLine, logs) + "\n";
        ClearDiscordCacheBtn.IsEnabled = true;
    }

    private void SetDohButtonsEnabled(bool enabled)
    {
        _isDiagDnsBusy = !enabled;
        if (DiagDnsAdapterComboBox != null) DiagDnsAdapterComboBox.IsEnabled = enabled;
        if (DiagDnsRefreshBtn != null) DiagDnsRefreshBtn.IsEnabled = enabled;
        if (DohProviderComboBox != null) DohProviderComboBox.IsEnabled = enabled;
        if (RunSystemDiagnosticsBtn != null) RunSystemDiagnosticsBtn.IsEnabled = enabled;
        if (EnableWindowsDohBtn != null) EnableWindowsDohBtn.IsEnabled = enabled && _diagDnsAdapters.Count > 0;
        if (ResetDnsDhcpBtn != null) ResetDnsDhcpBtn.IsEnabled = enabled && _diagDnsAdapters.Count > 0;
        if (RestorePrevDnsBtn != null)
        {
            var guid = GetSelectedDiagAdapterGuid();
            RestorePrevDnsBtn.IsEnabled = enabled && !string.IsNullOrEmpty(guid) && DnsProbeService.HasAdapterBackup(guid);
        }
    }

    private void RefreshDiagDnsAdapters(bool selectProviderFromSettings = false)
    {
        if (DiagDnsAdapterComboBox == null || DohProviderComboBox == null) return;
        bool prev = _isLoadingDiagDns;
        _isLoadingDiagDns = true;
        try
        {
            if (selectProviderFromSettings)
            {
                string savedProvider = DnsProbeService.GetProvider(SettingsManager.Instance.SelectedDohProviderId).Id;
                SetComboBoxByTag(DohProviderComboBox, savedProvider);
            }

            _diagDnsAdapters = DnsProbeService.GetNetworkAdapters(includeDownPhysical: false);
            var items = _diagDnsAdapters.ConvertAll(a => new ComboBoxItem
            {
                Content = a.DisplayLabel,
                Tag = a.InterfaceGuid
            });
            DiagDnsAdapterComboBox.ItemsSource = items;

            string preferredGuid = DnsProbeService.NormalizeInterfaceGuid(SettingsManager.Instance.SelectedDnsAdapterGuid);
            int idx = _diagDnsAdapters.FindIndex(a => string.Equals(a.InterfaceGuid, preferredGuid, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && _diagDnsAdapters.Count > 0) idx = 0;
            DiagDnsAdapterComboBox.SelectedIndex = idx;
            UpdateDiagDnsStatusLine();
        }
        finally
        {
            _isLoadingDiagDns = prev;
        }
    }

    private void RefreshDiagDnsLocalizedLabels()
    {
        if (DiagDnsAdapterComboBox == null) return;
        bool prev = _isLoadingDiagDns;
        _isLoadingDiagDns = true;
        try
        {
            string? selectedGuid = GetSelectedDiagAdapterGuid();
            var items = _diagDnsAdapters.ConvertAll(a => new ComboBoxItem
            {
                Content = a.DisplayLabel,
                Tag = a.InterfaceGuid
            });
            DiagDnsAdapterComboBox.ItemsSource = items;
            int idx = string.IsNullOrEmpty(selectedGuid)
                ? -1
                : _diagDnsAdapters.FindIndex(a => string.Equals(a.InterfaceGuid, selectedGuid, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && _diagDnsAdapters.Count > 0) idx = 0;
            DiagDnsAdapterComboBox.SelectedIndex = idx;
            UpdateDiagDnsStatusLine();
        }
        finally
        {
            _isLoadingDiagDns = prev;
        }
    }

    private string? GetSelectedDiagAdapterGuid()
    {
        if (DiagDnsAdapterComboBox?.SelectedItem is ComboBoxItem item && item.Tag is string guid && !string.IsNullOrWhiteSpace(guid))
            return guid;
        return null;
    }

    private void UpdateDiagDnsStatusLine()
    {
        if (DiagDnsStatusText == null) return;
        var guid = GetSelectedDiagAdapterGuid();
        var adapter = string.IsNullOrEmpty(guid)
            ? null
            : _diagDnsAdapters.Find(a => string.Equals(a.InterfaceGuid, guid, StringComparison.OrdinalIgnoreCase));

        if (adapter == null)
        {
            DiagDnsStatusText.Text = LocalizationService.T("Активный адаптер не найден.", "No active adapter found.");
            if (EnableWindowsDohBtn != null) EnableWindowsDohBtn.IsEnabled = false;
            if (ResetDnsDhcpBtn != null) ResetDnsDhcpBtn.IsEnabled = false;
            if (RestorePrevDnsBtn != null) RestorePrevDnsBtn.IsEnabled = false;
            return;
        }

        string dohBadge = adapter.DohStatus.State switch
        {
            AdapterDohVerificationState.Active => LocalizationService.T("DoH активен", "DoH active"),
            AdapterDohVerificationState.Partial => LocalizationService.T("DoH частично", "DoH partial"),
            _ => LocalizationService.T("DoH выключен", "DoH off")
        };
        bool hasBackup = DnsProbeService.HasAdapterBackup(adapter.InterfaceGuid);
        string backupLabel = hasBackup
            ? LocalizationService.T(" • есть бэкап", " • backup saved")
            : "";
        DiagDnsStatusText.Text = $"IPv4: {adapter.FormatIpv4Summary()} • {dohBadge}{backupLabel}";

        if (!_isDiagDnsBusy)
        {
            if (EnableWindowsDohBtn != null) EnableWindowsDohBtn.IsEnabled = true;
            if (ResetDnsDhcpBtn != null) ResetDnsDhcpBtn.IsEnabled = true;
            if (RestorePrevDnsBtn != null) RestorePrevDnsBtn.IsEnabled = hasBackup;
        }
    }

    private void DiagDnsAdapterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingDiagDns) return;
        var guid = GetSelectedDiagAdapterGuid();
        if (!string.IsNullOrEmpty(guid))
        {
            SettingsManager.Instance.SelectedDnsAdapterGuid = DnsProbeService.NormalizeInterfaceGuid(guid);
            SettingsManager.Save();
        }
        UpdateDiagDnsStatusLine();
    }

    private void DohProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingDiagDns) return;
        var providerId = (DohProviderComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            SettingsManager.Instance.SelectedDohProviderId = DnsProbeService.GetProvider(providerId).Id;
            SettingsManager.Save();
        }
    }

    private void DiagDnsRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshDiagDnsAdapters(selectProviderFromSettings: false);
    }

    private async Task<bool> ConfirmDiagDnsChangeAsync(string title, string body, string primaryButtonText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = LocalizationService.T("Отмена", "Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void EnableWindowsDohBtn_Click(object sender, RoutedEventArgs e)
    {
        var guid = GetSelectedDiagAdapterGuid();
        var adapter = string.IsNullOrEmpty(guid) ? null : DnsProbeService.GetAdapterSnapshotByGuid(guid);
        if (adapter == null)
        {
            DiagDnsStatusText.Text = LocalizationService.T("Выберите сетевой адаптер.", "Select a network adapter.");
            return;
        }

        string providerId = (DohProviderComboBox.SelectedItem as ComboBoxItem)?.Tag as string
                            ?? SettingsManager.Instance.SelectedDohProviderId;
        var provider = DnsProbeService.GetProvider(providerId);

        string body = LocalizationService.T(
            $"Будут изменены системные настройки DNS Windows только для выбранного адаптера:\n\n" +
            $"Адаптер: {adapter.Name} ({adapter.Description})\n" +
            $"Текущие IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Текущие IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"Новые настройки: {provider.PrimaryIp}, {provider.SecondaryIp} ({provider.TemplateUrl}, udpfallback=no)\n\n" +
            $"Исходные настройки будут сохранены в резервную копию (если её ещё нет). Продолжить?",
            $"Windows system DNS settings will be modified ONLY for the selected adapter:\n\n" +
            $"Adapter: {adapter.Name} ({adapter.Description})\n" +
            $"Current IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Current IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"New settings: {provider.PrimaryIp}, {provider.SecondaryIp} ({provider.TemplateUrl}, udpfallback=no)\n\n" +
            $"Original settings will be saved to backup (if not already saved). Continue?");

        if (!await ConfirmDiagDnsChangeAsync(
                LocalizationService.T("Изменение системного DNS и DoH", "Modify system DNS and DoH"),
                body,
                LocalizationService.T("Применить DoH", "Apply DoH")))
        {
            return;
        }

        SetDohButtonsEnabled(false);
        SystemDiagnosticsLogTextBox.Text += LocalizationService.T(
            $"\nНастройка системного DoH ({provider.DisplayName}) для «{adapter.Name}»...\n",
            $"\nConfiguring system DoH ({provider.DisplayName}) for '{adapter.Name}'...\n");

        try
        {
            var result = await DnsProbeService.EnableWindowsDohAsync(provider.Id, adapter.InterfaceGuid);
            SystemDiagnosticsLogTextBox.Text += string.Join(Environment.NewLine, result.Logs) + "\n";
            if (result.RequiresWindows11)
            {
                SystemDiagnosticsLogTextBox.Text += LocalizationService.T(
                    $"[INFO] Для браузера: Chrome/Edge -> chrome://settings/security, Firefox -> about:preferences#privacy -> {provider.TemplateUrl}\n",
                    $"[INFO] Browser setup: Chrome/Edge -> chrome://settings/security, Firefox -> about:preferences#privacy -> {provider.TemplateUrl}\n");
            }
            SystemDiagSummaryText.Text = result.Summary;
            AccessibilityService.Announce(SystemDiagSummaryText, result.Summary);
            RefreshDiagDnsAdapters(selectProviderFromSettings: false);
        }
        finally
        {
            SetDohButtonsEnabled(true);
            UpdateDiagDnsStatusLine();
        }
    }

    private async void RestorePrevDnsBtn_Click(object sender, RoutedEventArgs e)
    {
        var guid = GetSelectedDiagAdapterGuid();
        var adapter = string.IsNullOrEmpty(guid) ? null : DnsProbeService.GetAdapterSnapshotByGuid(guid);
        if (adapter == null) return;

        var backup = DnsProbeService.GetAdapterBackup(adapter.InterfaceGuid);
        if (backup == null) return;

        string body = LocalizationService.T(
            $"Восстановить предыдущие DNS для адаптера «{adapter.Name}»?\n\n" +
            $"Текущие IPv4: {adapter.FormatIpv4Summary()}\n" +
            $"Будет возвращено: {backup.FormatSummary()}",
            $"Restore previous DNS settings for adapter '{adapter.Name}'?\n\n" +
            $"Current IPv4: {adapter.FormatIpv4Summary()}\n" +
            $"Will restore: {backup.FormatSummary()}");

        if (!await ConfirmDiagDnsChangeAsync(
                LocalizationService.T("Возврат предыдущих настроек DNS", "Restore previous DNS settings"),
                body,
                LocalizationService.T("Восстановить", "Restore")))
        {
            return;
        }

        SetDohButtonsEnabled(false);
        SystemDiagnosticsLogTextBox.Text += LocalizationService.T(
            $"\nВосстановление предыдущих настроек DNS для «{adapter.Name}»...\n",
            $"\nRestoring previous DNS settings for '{adapter.Name}'...\n");

        try
        {
            var result = await DnsProbeService.RestorePreviousDnsAsync(adapter.InterfaceGuid);
            SystemDiagnosticsLogTextBox.Text += string.Join(Environment.NewLine, result.Logs) + "\n";
            SystemDiagSummaryText.Text = result.Summary;
            AccessibilityService.Announce(SystemDiagSummaryText, result.Summary);
            RefreshDiagDnsAdapters(selectProviderFromSettings: false);
        }
        finally
        {
            SetDohButtonsEnabled(true);
            UpdateDiagDnsStatusLine();
        }
    }

    private async void ResetDnsDhcpBtn_Click(object sender, RoutedEventArgs e)
    {
        var guid = GetSelectedDiagAdapterGuid();
        var adapter = string.IsNullOrEmpty(guid) ? null : DnsProbeService.GetAdapterSnapshotByGuid(guid);
        if (adapter == null) return;

        string body = LocalizationService.T(
            $"Сбросить DNS на автоматический режим (DHCP) только для адаптера «{adapter.Name}»?\n\n" +
            $"Текущие IPv4: {adapter.FormatIpv4Summary()}\n" +
            $"Текущие IPv6: {adapter.FormatIpv6Summary()}",
            $"Reset DNS to automatic (DHCP) ONLY for adapter '{adapter.Name}'?\n\n" +
            $"Current IPv4: {adapter.FormatIpv4Summary()}\n" +
            $"Current IPv6: {adapter.FormatIpv6Summary()}");

        if (!await ConfirmDiagDnsChangeAsync(
                LocalizationService.T("Сброс DNS на DHCP", "Reset DNS to DHCP"),
                body,
                LocalizationService.T("Сбросить в DHCP", "Reset to DHCP")))
        {
            return;
        }

        SetDohButtonsEnabled(false);
        SystemDiagnosticsLogTextBox.Text += LocalizationService.T(
            $"\nСброс DNS на автоматический режим (DHCP) для «{adapter.Name}»...\n",
            $"\nResetting DNS to automatic (DHCP) for '{adapter.Name}'...\n");

        try
        {
            var result = await DnsProbeService.ResetDnsToDhcpAsync(adapter.InterfaceGuid);
            SystemDiagnosticsLogTextBox.Text += string.Join(Environment.NewLine, result.Logs) + "\n";
            SystemDiagSummaryText.Text = result.Summary;
            AccessibilityService.Announce(SystemDiagSummaryText, result.Summary);
            RefreshDiagDnsAdapters(selectProviderFromSettings: false);
        }
        finally
        {
            SetDohButtonsEnabled(true);
            UpdateDiagDnsStatusLine();
        }
    }
}
