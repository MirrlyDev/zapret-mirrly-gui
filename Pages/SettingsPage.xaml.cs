using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using Windows.UI.Core;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI.Pages;

public sealed partial class SettingsPage : Page
{
    private string _savedAppBackdropType = "Mica";
    private string _savedTrayBackdropType = "Acrylic";
    private string _savedAppTheme = "Dark";
    private string _savedAppLanguage = "auto";
    private bool _savedMonochromeTrayIcon = false;
    private string _draftHotKeyDpi = HotKeyService.DefaultDpiShortcut;
    private string _draftHotKeyTg = HotKeyService.DefaultTgShortcut;
    private string _draftHotKeyAll = HotKeyService.DefaultAllShortcut;
    private string? _recordingHotKeySlot = null;
    private bool _isLoading = false;
    private bool _isFirstLoad = true;
    private string? _downloadedHostsContent = null;
    private (bool UpdateAvailable, bool IsError, string CurrentVersion, string LatestVersion, string DownloadUrl, string StatusText)? _lastCoreUpdateResult;
    private List<DnsAdapterSnapshot> _dnsAdapters = new();
    private bool _isLoadingDns = false;
    private bool _isDnsOperationRunning = false;
    private WindowsDohApplyResult? _lastDnsOperationResult = null;

    public SettingsPage()
    {
        InitializeComponent();

        foreach (var item in SettingsNav.MenuItems)
        {
            if (item is NavigationViewItem nvi && nvi.Tag as string == "launch")
            {
                SettingsNav.SelectedItem = nvi;
                LaunchParamsPanel.Visibility = Visibility.Visible;
                break;
            }
        }

        LoadAllSettingsFromDisk();
        LocalizationService.ApplyToTree(this);
        RefreshLocalizedDynamicLabels();
        PreviewKeyDown += SettingsPage_PreviewKeyDown;
        Loaded += SettingsPage_Loaded;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CancelHotKeyRecording();
    }

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.ApplyToTree(this);
        RefreshLocalizedDynamicLabels();
        if (_isFirstLoad)
        {
            _isFirstLoad = false;
            AnimationHelper.AnimateElementEntrance(SettingsNav, -12, 0, 0.99, 200, 0);
            AnimationHelper.AnimateElementEntrance(SettingsScrollViewer, 12, 0, 0.985, 200, 30);
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        SettingsManager.Load();
        LoadAllSettingsFromDisk();
        LocalizationService.ApplyToTree(this);
        RefreshLocalizedDynamicLabels();

        var selectedItem = SettingsNav.SelectedItem as NavigationViewItem;
        var tag = selectedItem?.Tag as string ?? "launch";
        UpdatePanelVisibility(tag, animate: false);
    }

    private void LoadAllSettingsFromDisk()
    {
        _isLoading = true;
        try
        {
            var gf = PresetManager.GetGameFilterConfig();
            if (gf.Mode == "all") GameAllRadio.IsChecked = true;
            else if (gf.Mode == "tcp") GameTcpRadio.IsChecked = true;
            else if (gf.Mode == "udp") GameUdpRadio.IsChecked = true;
            else GameDisabledRadio.IsChecked = true;

            GameCustomTcpPortsBox.Text = gf.TcpRange == "1024-65535" ? SettingsManager.Instance.GameFilterCustomTcpPorts : gf.TcpRange;
            GameCustomUdpPortsBox.Text = gf.UdpRange == "1024-65535" ? SettingsManager.Instance.GameFilterCustomUdpPorts : gf.UdpRange;

            var ytWsMode = PresetManager.GetYoutubeWsMode();
            foreach (ComboBoxItem item in YoutubeWsComboBox.Items)
            {
                if (string.Equals(item.Tag as string, ytWsMode, StringComparison.OrdinalIgnoreCase))
                {
                    YoutubeWsComboBox.SelectedItem = item;
                    break;
                }
            }

            LoadActiveFakesSelectors();

            string ipset = PresetManager.GetIpsetStatus();
            if (ipset == "loaded") IpsetLoadedRadio.IsChecked = true;
            else if (ipset == "any") IpsetAnyRadio.IsChecked = true;
            else IpsetNoneRadio.IsChecked = true;

            AutoUpdateToggle.IsOn = LoadUpdateSettings();
            RunAtStartupToggle.IsOn = WindowsAutostartManager.IsAutostartEnabled();
            StartMinimizedToTrayToggle.IsOn = SettingsManager.Instance.StartMinimizedToTray;
            AutoConnectBypassOnStartToggle.IsOn = SettingsManager.Instance.AutoConnectBypassOnStart;
            MinimizeToTrayOnCloseToggle.IsOn = SettingsManager.Instance.MinimizeToTrayOnClose;
            MinimizeToTrayOnMinimizeToggle.IsOn = SettingsManager.Instance.MinimizeToTrayOnMinimize;
            AutoDetectIspToggle.IsOn = SettingsManager.Instance.AutoDetectIsp;
            AutoCheckGuiUpdatesToggle.IsOn = SettingsManager.Instance.AutoCheckGuiUpdates;
            string updateChannel = AppUpdateService.NormalizeUpdateChannel(SettingsManager.Instance.UpdateChannel);
            foreach (ComboBoxItem item in UpdateChannelComboBox.Items)
            {
                if (string.Equals(item.Tag as string, updateChannel, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateChannelComboBox.SelectedItem = item;
                    break;
                }
            }
            AutoUpdateDatabaseToggle.IsOn = SettingsManager.Instance.AutoUpdateDatabase;

            UpdateServiceStatusInSettings();

            if (AppUpdateService.LastCheckResult != null)
            {
                ApplyGuiUpdateResultToUi(AppUpdateService.LastCheckResult);
            }
            else
            {
                GuiUpdateStatusText.Text = LocalizationService.T(
                    $"Установлена: v{AppUpdateService.CurrentGuiVersion}",
                    $"Installed: v{AppUpdateService.CurrentGuiVersion}");
                GuiUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
                SetBadgeNotChecked(GuiVersionBadge, GuiVersionBadgeText);
            }

            if (_lastCoreUpdateResult.HasValue)
            {
                ApplyCoreUpdateResultToUi(_lastCoreUpdateResult.Value);
            }
            else
            {
                AppUpdateStatusText.Text = LocalizationService.T(
                    $"Установлена Flowseal: {ZapretService.GetLocalZapretVersion()}",
                    $"Flowseal installed: {ZapretService.GetLocalZapretVersion()}");
                AppUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
                SetBadgeNotChecked(CoreVersionBadge, CoreVersionBadgeText);
            }

            RefreshLocalIpsetAndHostsLabels();

            var interfaces = new List<string> { "default" };
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus == OperationalStatus.Up &&
                        (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                         ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                         ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel))
                    {
                        interfaces.Add(ni.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SettingsPage", "Не удалось получить список сетевых интерфейсов", ex);
            }
            BindInterfaceComboBox.ItemsSource = interfaces;

            var bindInterface = SettingsManager.Instance.BindInterface;
            int bindIdx = interfaces.FindIndex(i => i.Equals(bindInterface, StringComparison.OrdinalIgnoreCase));
            BindInterfaceComboBox.SelectedIndex = bindIdx != -1 ? bindIdx : 0;

            AutoHostlistToggle.IsOn = SettingsManager.Instance.AutoHostlist;

            bool autoPaths = SettingsManager.Instance.UseAutoPaths;
            AutoPathsToggle.IsOn = autoPaths;
            CustomZapretRootTextBox.Text = SettingsManager.Instance.CustomZapretRoot;
            CustomListsPathTextBox.Text = SettingsManager.Instance.CustomListsPath;
            CustomBackupPathTextBox.Text = SettingsManager.Instance.CustomBackupPath;
            BrowseZapretRootBtn.IsEnabled = !autoPaths;
            BrowseListsPathBtn.IsEnabled = !autoPaths;

            _savedAppBackdropType = SettingsManager.Instance.AppBackdropType;
            foreach (ComboBoxItem item in AppBackdropComboBox.Items)
            {
                if (string.Equals(item.Tag as string, _savedAppBackdropType, StringComparison.OrdinalIgnoreCase))
                {
                    AppBackdropComboBox.SelectedItem = item;
                    break;
                }
            }

            _savedTrayBackdropType = SettingsManager.Instance.TrayBackdropType;
            TrayBackdropToggle.IsOn = _savedTrayBackdropType == "Acrylic";

            _savedMonochromeTrayIcon = SettingsManager.Instance.MonochromeTrayIcon;
            MonochromeTrayIconToggle.IsOn = _savedMonochromeTrayIcon;

            _savedAppTheme = SettingsManager.Instance.AppTheme;
            if (string.Equals(_savedAppTheme, "Standard", StringComparison.OrdinalIgnoreCase))
                _savedAppTheme = "Dark";

            foreach (ComboBoxItem item in AppThemeComboBox.Items)
            {
                if (string.Equals(item.Tag as string, _savedAppTheme, StringComparison.OrdinalIgnoreCase))
                {
                    AppThemeComboBox.SelectedItem = item;
                    break;
                }
            }

            _savedAppLanguage = LocalizationService.NormalizeSelection(SettingsManager.Instance.AppLanguage);
            foreach (ComboBoxItem item in AppLanguageComboBox.Items)
            {
                if (string.Equals(item.Tag as string, _savedAppLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    AppLanguageComboBox.SelectedItem = item;
                    break;
                }
            }

            HotKeysEnabledToggle.IsOn = SettingsManager.Instance.HotKeysEnabled;
            _draftHotKeyDpi = SettingsManager.Instance.HotKeyToggleDpi ?? "";
            _draftHotKeyTg = SettingsManager.Instance.HotKeyToggleTg ?? "";
            _draftHotKeyAll = SettingsManager.Instance.HotKeyToggleAll ?? "";
            RefreshHotKeysUiState();

            RefreshDnsAdaptersAndState(selectProviderFromSettings: true);
            UpdateGameFilterIpsetWarning();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void RefreshLocalizedDynamicLabels()
    {
        bool prevLoading = _isLoading;
        _isLoading = true;
        try
        {
            RefreshLocalIpsetAndHostsLabels();
            UpdateServiceStatusInSettings();
            RefreshHotKeysUiState();
            RefreshDnsLocalizedLabels();
            UpdateGameFilterIpsetWarning();
            if (AppUpdateService.LastCheckResult != null)
            {
                ApplyGuiUpdateResultToUi(AppUpdateService.LastCheckResult);
            }
            else if (GuiUpdateStatusText != null)
            {
                GuiUpdateStatusText.Text = LocalizationService.T(
                    $"Установлена: v{AppUpdateService.CurrentGuiVersion}",
                    $"Installed: v{AppUpdateService.CurrentGuiVersion}");
                GuiUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
                SetBadgeNotChecked(GuiVersionBadge, GuiVersionBadgeText);
            }

            if (_lastCoreUpdateResult.HasValue)
            {
                ApplyCoreUpdateResultToUi(_lastCoreUpdateResult.Value);
            }
            else if (AppUpdateStatusText != null)
            {
                AppUpdateStatusText.Text = LocalizationService.T(
                    $"Установлена Flowseal: {ZapretService.GetLocalZapretVersion()}",
                    $"Flowseal installed: {ZapretService.GetLocalZapretVersion()}");
                AppUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
                SetBadgeNotChecked(CoreVersionBadge, CoreVersionBadgeText);
            }

            // Force WinUI 3 ComboBox closed-header display to redraw localized ComboBoxItem strings
            foreach (var cb in new[] { AppLanguageComboBox, AppThemeComboBox, AppBackdropComboBox, YoutubeWsComboBox, UpdateChannelComboBox, SettingsDohProviderComboBox })
            {
                if (cb != null && cb.SelectedIndex >= 0)
                {
                    int idx = cb.SelectedIndex;
                    cb.SelectedIndex = -1;
                    cb.SelectedIndex = idx;
                }
            }
        }
        finally
        {
            _isLoading = prevLoading;
        }
    }

    private void RefreshLocalIpsetAndHostsLabels()
    {
        var ipsetPath = Path.Combine(ZapretService.FindListsDirectory(), "ipset-all.txt");
        if (File.Exists(ipsetPath))
        {
            var fileInfo = new FileInfo(ipsetPath);
            if (fileInfo.Length > 20)
            {
                IPSetUpdateStatusText.Text = LocalizationService.T(
                    $"Файл ipset-all.txt готов ({fileInfo.Length / 1024.0:F1} КБ)",
                    $"ipset-all.txt is ready ({fileInfo.Length / 1024.0:F1} KB)");
                SetBadgeUpToDate(IpsetVersionBadge, IpsetVersionBadgeText);
            }
            else
            {
                IPSetUpdateStatusText.Text = LocalizationService.T(
                    "Файл ipset-all.txt содержит заглушку",
                    "ipset-all.txt contains a placeholder stub");
                SetBadgeNotChecked(IpsetVersionBadge, IpsetVersionBadgeText);
                IpsetVersionBadgeText.Text = LocalizationService.T("ЗАГЛУШКА", "STUB");
            }
        }
        else
        {
            IPSetUpdateStatusText.Text = LocalizationService.T(
                "Файл ipset-all.txt отсутствует",
                "ipset-all.txt is missing");
            SetBadgeError(IpsetVersionBadge, IpsetVersionBadgeText);
            IpsetVersionBadgeText.Text = LocalizationService.T("ОТСУТСТВУЕТ", "MISSING");
        }

        var hostsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
        if (File.Exists(hostsFile))
        {
            try
            {
                var hostsContent = File.ReadAllText(hostsFile);
                if (hostsContent.Contains("# zapret-discord-youtube start", StringComparison.OrdinalIgnoreCase))
                {
                    HostsUpdateStatusText.Text = LocalizationService.T(
                        "Записи обхода присутствуют в hosts",
                        "Bypass entries are present in hosts");
                    SetBadgeUpToDate(HostsVersionBadge, HostsVersionBadgeText);
                }
                else
                {
                    HostsUpdateStatusText.Text = LocalizationService.T(
                        "Записи обхода отсутствуют",
                        "No bypass entries in hosts");
                    SetBadgeNotChecked(HostsVersionBadge, HostsVersionBadgeText);
                    HostsVersionBadgeText.Text = LocalizationService.T("НЕТ ЗАПИСЕЙ", "NO ENTRIES");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SettingsPage", $"Файл hosts недоступен для чтения ({hostsFile})", ex);
                HostsUpdateStatusText.Text = LocalizationService.T(
                    "Файл hosts недоступен для чтения",
                    "hosts file could not be read");
                SetBadgeError(HostsVersionBadge, HostsVersionBadgeText);
            }
        }
        else
        {
            HostsUpdateStatusText.Text = LocalizationService.T(
                "Системный файл hosts не найден",
                "System hosts file not found");
            SetBadgeError(HostsVersionBadge, HostsVersionBadgeText);
            HostsVersionBadgeText.Text = LocalizationService.T("НЕ НАЙДЕН", "NOT FOUND");
        }
    }

    private void LoadActiveFakesSelectors()
    {
        var info = PresetManager.GetActiveFakesInfo();
        DiscordFakeComboBox.ItemsSource = info.AvailableFakes;
        GameFakeComboBox.ItemsSource = info.AvailableFakes;
        DiscordFakeComboBox.SelectedItem = info.AvailableFakes.Contains(info.CurrentDiscordFake) ? info.CurrentDiscordFake : null;
        GameFakeComboBox.SelectedItem = info.AvailableFakes.Contains(info.CurrentGameFake) ? info.CurrentGameFake : null;
    }

    private void ApplyFakesBtn_Click(object sender, RoutedEventArgs e)
    {
        bool ok1 = true, ok2 = true;
        bool anySelected = false;
        if (DiscordFakeComboBox.SelectedItem is string dFake)
        {
            anySelected = true;
            ok1 = PresetManager.ReplaceActiveFake(isDiscordUdp: true, dFake);
        }
        if (GameFakeComboBox.SelectedItem is string gFake)
        {
            anySelected = true;
            ok2 = PresetManager.ReplaceActiveFake(isDiscordUdp: false, gFake);
        }

        if (anySelected && ok1 && ok2)
        {
            _ = Task.Run(() =>
            {
                var applyRes = ZapretService.ApplyConfigChangesToActiveBypass(rebuildServiceCommandLine: false, syncActiveFakes: true);
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateServiceStatusInSettings();
                    if (!string.IsNullOrEmpty(applyRes.Error))
                    {
                        AnimationHelper.ShowInlineBannerAsync(
                            SettingsInlineBanner,
                            SettingsInlineLabel,
                            LocalizationService.T($"UDP-фейки обновлены, но возникла ошибка применения: {applyRes.Error}", $"UDP fakes updated, but apply failed: {applyRes.Error}"),
                            isError: true,
                            durationMs: 5000);
                    }
                });
            });
        }

        AnimationHelper.ShowInlineBannerAsync(
            SettingsInlineBanner,
            SettingsInlineLabel,
            (ok1 && ok2)
                ? LocalizationService.T("Активные UDP-фейки обновлены и применены", "Active UDP fakes updated and applied")
                : LocalizationService.T("Ошибка замены UDP-фейков", "Failed to replace UDP fakes"),
            isError: !(ok1 && ok2));
    }

    private static bool LoadUpdateSettings()
    {
        var root = ZapretService.FindZapretRoot();
        return File.Exists(Path.Combine(root, "utils", "check_updates.enabled"));
    }

    public void RefreshAutostartTogglesFromState()
    {
        bool prevLoading = _isLoading;
        _isLoading = true;
        try
        {
            if (RunAtStartupToggle != null)
                RunAtStartupToggle.IsOn = WindowsAutostartManager.IsAutostartEnabled();
            if (StartMinimizedToTrayToggle != null)
                StartMinimizedToTrayToggle.IsOn = SettingsManager.Instance.StartMinimizedToTray;
            if (AutoConnectBypassOnStartToggle != null)
                AutoConnectBypassOnStartToggle.IsOn = SettingsManager.Instance.AutoConnectBypassOnStart;
        }
        finally
        {
            _isLoading = prevLoading;
        }
    }

    private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string
               ?? (sender.SelectedItem as NavigationViewItem)?.Tag as string
               ?? (args.SelectedItemContainer?.Tag as string);

        if (tag != null)
            UpdatePanelVisibility(tag, animate: !_isLoading);
    }

    private void UpdatePanelVisibility(string tag, bool animate)
    {
        LaunchParamsPanel.Visibility = string.Equals(tag, "launch", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        FiltersPanel.Visibility = string.Equals(tag, "filters", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        DnsPanel.Visibility = string.Equals(tag, "dns", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        FilesFoldersPanel.Visibility = string.Equals(tag, "folders", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        UpdatesPanel.Visibility = string.Equals(tag, "updates", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

        if (string.Equals(tag, "dns", StringComparison.OrdinalIgnoreCase))
            RefreshDnsAdaptersAndState(selectProviderFromSettings: true);
        if (DnsOperationResultBorder != null && DnsOperationResultBorder.Visibility == Visibility.Visible &&
            _lastDnsOperationResult != null)
        {
            ShowDnsOperationResult(_lastDnsOperationResult);
        }

        if (animate)
        {
            UIElement active = tag.ToLowerInvariant() switch
            {
                "filters" => FiltersPanel,
                "dns" => DnsPanel,
                "folders" => FilesFoldersPanel,
                "updates" => UpdatesPanel,
                _ => LaunchParamsPanel
            };
            AnimationHelper.AnimatePanelSwitch(active);
        }
    }

    private void OpenRootFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = ZapretService.FindZapretRoot();
            if (!Directory.Exists(root))
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T($"Папка zapret не найдена: {root}", $"zapret folder not found: {root}"),
                    isError: true);
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsPage", "Не удалось открыть папку zapret", ex);
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Не удалось открыть папку zapret: {ex.Message}", $"Failed to open zapret folder: {ex.Message}"),
                isError: true);
        }
    }

    private void OpenListsFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var listsDir = ZapretService.FindListsDirectory();
            if (!Directory.Exists(listsDir))
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T($"Папка lists не найдена: {listsDir}", $"lists folder not found: {listsDir}"),
                    isError: true);
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{listsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsPage", "Не удалось открыть папку lists", ex);
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Не удалось открыть папку lists: {ex.Message}", $"Failed to open lists folder: {ex.Message}"),
                isError: true);
        }
    }

    private void AutoPathsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        bool auto = AutoPathsToggle.IsOn;
        BrowseZapretRootBtn.IsEnabled = !auto;
        BrowseListsPathBtn.IsEnabled = !auto;
        if (auto)
        {
            CustomZapretRootTextBox.Text = "";
            CustomListsPathTextBox.Text = "";
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    public class Win32Window : System.Windows.Forms.IWin32Window
    {
        private readonly IntPtr _hwnd;
        public Win32Window(IntPtr hwnd) => _hwnd = hwnd;
        public IntPtr Handle => _hwnd;
    }

    private static async Task<string?> PickFolderAsync(string title)
    {
        return await Task.Run(() =>
        {
            try
            {
                var hwnd = GetActiveWindow();
                string? selectedPath = null;
                var t = new Thread(() =>
                {
                    using var dialog = new System.Windows.Forms.FolderBrowserDialog
                    {
                        Description = title,
                        UseDescriptionForTitle = true
                    };
                    if (dialog.ShowDialog(hwnd != IntPtr.Zero ? new Win32Window(hwnd) : null) == System.Windows.Forms.DialogResult.OK)
                        selectedPath = dialog.SelectedPath;
                });
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                t.Join();
                return selectedPath;
            }
            catch (Exception ex)
            {
                AppLogger.Error("SettingsPage", $"Ошибка диалога выбора папки ({title})", ex);
                return null;
            }
        });
    }

    private async void BrowseZapretRootBtn_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync(LocalizationService.T("Выберите папку с утилитой zapret", "Select zapret root folder"));
        if (folder != null) CustomZapretRootTextBox.Text = folder;
    }

    private async void BrowseListsPathBtn_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync(LocalizationService.T("Выберите папку со списками доменов", "Select domain lists folder"));
        if (folder != null) CustomListsPathTextBox.Text = folder;
    }

    private async void BrowseBackupPathBtn_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync(LocalizationService.T("Выберите папку для резервных копий", "Select backup folder"));
        if (folder != null) CustomBackupPathTextBox.Text = folder;
    }

    private void ExportBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        var backupDir = CustomBackupPathTextBox.Text.Trim();
        if (string.IsNullOrEmpty(backupDir) || !Directory.Exists(backupDir))
        {
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T("Сначала укажите папку для бэкапов", "Select a backup folder first"),
                isError: true);
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        string tempZip = Path.GetTempFileName();
        try
        {
            var zipFileName = $"zapret_backup_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
            var targetZipPath = Path.Combine(backupDir, zipFileName);

            Directory.CreateDirectory(tempDir);

            var listsDir = ZapretService.FindListsDirectory();
            if (Directory.Exists(listsDir))
            {
                var tempLists = Path.Combine(tempDir, "lists");
                Directory.CreateDirectory(tempLists);
                foreach (var f in Directory.GetFiles(listsDir))
                    File.Copy(f, Path.Combine(tempLists, Path.GetFileName(f)), true);
            }

            var settingsJson = SettingsManager.SettingsFilePath;
            if (File.Exists(settingsJson))
                File.Copy(settingsJson, Path.Combine(tempDir, "settings.json"), true);

            File.Delete(tempZip);
            System.IO.Compression.ZipFile.CreateFromDirectory(tempDir, tempZip);

            SettingsManager.AtomicReplaceFile(tempZip, targetZipPath);

            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Бэкап создан: {zipFileName}", $"Backup created: {zipFileName}"),
                isError: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsPage", "Ошибка создания резервной копии ZIP", ex);
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Ошибка бэкапа: {ex.Message}", $"Backup error: {ex.Message}"),
                isError: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempZip))
                    File.Delete(tempZip);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SettingsPage", $"Не удалось удалить временный архив {tempZip}", ex);
            }
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SettingsPage", $"Не удалось удалить временную папку {tempDir}", ex);
            }
        }
    }

    private void ImportBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        string? selectedFilePath = null;
        try
        {
            var hwnd = GetActiveWindow();
            var t = new Thread(() =>
            {
                using var dialog = new System.Windows.Forms.OpenFileDialog
                {
                    Title = LocalizationService.T("Выберите файл резервной копии", "Select backup file"),
                    Filter = LocalizationService.T("ZIP-архивы (*.zip)|*.zip|Все файлы (*.*)|*.*", "ZIP archives (*.zip)|*.zip|All files (*.*)|*.*"),
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                };
                if (dialog.ShowDialog(hwnd != IntPtr.Zero ? new Win32Window(hwnd) : null) == System.Windows.Forms.DialogResult.OK)
                    selectedFilePath = dialog.FileName;
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
        }
        catch (Exception ex)
        {
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Ошибка выбора: {ex.Message}", $"Selection error: {ex.Message}"),
                isError: true);
            return;
        }

        if (string.IsNullOrEmpty(selectedFilePath)) return;

        var importResult = SettingsBackupService.ImportBackupZip(selectedFilePath);
        if (!importResult.Success)
        {
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                importResult.Message,
                isError: true,
                durationMs: 6000);
            return;
        }

        if (importResult.RestoredListsCount > 0)
        {
            _ = Task.Run(() => ZapretService.ApplyListChangesToActiveBypass());
            AssetsExtractor.NotifyListsUpdatedExternally();
        }

        if (importResult.RestoredSettings)
        {
            LocalizationService.SetLanguage(SettingsManager.Instance.AppLanguage, notify: false);
            if (!SettingsManager.Instance.AutoDetectIsp)
                IspService.ClearCache();
            else
                IspService.NotifyStateChanged();
            LoadAllSettingsFromDisk();
            if (App.Current is App myApp && myApp.MainWindowInstance != null)
            {
                myApp.MainWindowInstance.ApplyThemeSettings();
                myApp.MainWindowInstance.ApplyLanguageSettings();
                myApp.MainWindowInstance.ApplyTrayIconSettings();
            }
            RefreshLocalizedDynamicLabels();
        }

        AnimationHelper.ShowInlineBannerAsync(
            SettingsInlineBanner,
            SettingsInlineLabel,
            importResult.Message,
            isError: false,
            durationMs: 4000);
    }

    private async void ReinstallZapretBtn_Click(object sender, RoutedEventArgs e)
    {
        var confirmDialog = new ContentDialog
        {
            Title = LocalizationService.T("Переустановка zapret v2.0.0", "Reinstall zapret v2.0.0"),
            Content = LocalizationService.T(
                "Обход будет временно остановлен, бинарники и драйверы WinDivert распакуются заново. Перед удалением создаётся дисковый бэкап пользовательских списков (включая подпапки) и ваших .bat файлов.\n\nПродолжить?",
                "DPI bypass will be stopped temporarily and binaries/WinDivert drivers will be re-extracted. A disk backup of custom lists (including subfolders) and your .bat files will be created first.\n\nContinue?"),
            PrimaryButtonText = LocalizationService.T("Переустановить", "Reinstall"),
            CloseButtonText = LocalizationService.T("Отмена", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        if (await confirmDialog.ShowAsync() != ContentDialogResult.Primary) return;

        ReinstallZapretBtn.IsEnabled = false;
        if (ReinstallZapretBtn.Content is TextBlock tb) tb.Text = LocalizationService.T("Распаковка...", "Extracting...");

        try
        {
            var result = await Task.Run(() => AssetsExtractor.CleanAndReinstall());
            if (!result.IsPartialRestore)
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T(
                        $"Ядро zapret v2.0.0 переустановлено (списков: {result.RestoredListFiles}, .bat: {result.RestoredCustomBats})",
                        $"zapret v2.0.0 core reinstalled (lists: {result.RestoredListFiles}, .bat: {result.RestoredCustomBats})"),
                    isError: false);
            }
            else
            {
                var errPreview = string.Join("\n", result.RestoreErrors.Take(10));
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T(
                        $"Переустановка выполнена с неполным восстановлением ({result.RestoreErrors.Count} ош.)",
                        $"Reinstall completed with partial restore ({result.RestoreErrors.Count} errors)"),
                    isError: true);

                var warnDialog = new ContentDialog
                {
                    Title = LocalizationService.T("Неполное восстановление данных", "Incomplete data restore"),
                    Content = LocalizationService.T(
                        $"Не все файлы удалось восстановить автоматически ({result.RestoreErrors.Count} ош.):\n{errPreview}\n\nПолная резервная копия сохранена в:\n{result.BackupDirectory}",
                        $"Not all files could be restored automatically ({result.RestoreErrors.Count} errors):\n{errPreview}\n\nFull backup is preserved at:\n{result.BackupDirectory}"),
                    CloseButtonText = LocalizationService.T("Закрыть", "Close"),
                    XamlRoot = this.XamlRoot
                };
                await warnDialog.ShowAsync();
            }
        }
        catch (Exception ex)
        {
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Ошибка: {ex.Message}", $"Error: {ex.Message}"),
                isError: true);
        }
        finally
        {
            ReinstallZapretBtn.IsEnabled = true;
            if (ReinstallZapretBtn.Content is TextBlock tb2) tb2.Text = LocalizationService.T("Переустановить", "Reinstall");
        }
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var root = ZapretService.FindZapretRoot();

        try
        {
            string gfMode = GameAllRadio.IsChecked == true ? "all"
                : GameTcpRadio.IsChecked == true ? "tcp"
                : GameUdpRadio.IsChecked == true ? "udp"
                : "disabled";

            string rawTcp = GameCustomTcpPortsBox.Text.Trim();
            string rawUdp = GameCustomUdpPortsBox.Text.Trim();

            if (!string.IsNullOrEmpty(rawTcp) && !PresetManager.TryValidatePortRanges(rawTcp, out _))
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T("Некорректный TCP-диапазон (пример: 1024-1934,1936-65535)", "Invalid TCP range (e.g. 1024-1934,1936-65535)"),
                    isError: true);
                return;
            }
            if (!string.IsNullOrEmpty(rawUdp) && !PresetManager.TryValidatePortRanges(rawUdp, out _))
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T("Некорректный UDP-диапазон (пример: 1024-65535)", "Invalid UDP range (e.g. 1024-65535)"),
                    isError: true);
                return;
            }

            var prevGameFilter = PresetManager.GetGameFilterConfig();
            string prevYoutubeWs = PresetManager.GetYoutubeWsMode();
            string prevBindInterface = SettingsManager.Instance.BindInterface ?? "default";

            string effectiveTcp = string.IsNullOrEmpty(rawTcp) ? "1024-65535" : rawTcp;
            string effectiveUdp = string.IsNullOrEmpty(rawUdp) ? "1024-65535" : rawUdp;
            var newGameFilter = new GameFilterConfig(gfMode, effectiveTcp, effectiveUdp);
            PresetManager.SaveGameFilterConfig(newGameFilter);
            SettingsManager.Instance.GameFilterCustomTcpPorts = rawTcp;
            SettingsManager.Instance.GameFilterCustomUdpPorts = rawUdp;

            string newYoutubeWs = prevYoutubeWs;
            if (YoutubeWsComboBox.SelectedItem is ComboBoxItem ytItem && ytItem.Tag is string ytMode)
            {
                newYoutubeWs = ytMode;
                PresetManager.SaveYoutubeWsMode(ytMode);
            }

            string prevIpsetStatus = PresetManager.GetIpsetStatus();
            bool prevAutoHostlist = SettingsManager.Instance.AutoHostlist;
            bool prevUseAutoPaths = SettingsManager.Instance.UseAutoPaths;
            bool prevAutoDetectIsp = SettingsManager.Instance.AutoDetectIsp;
            string prevZapretRoot = SettingsManager.Instance.CustomZapretRoot ?? "";
            string prevListsPath = SettingsManager.Instance.CustomListsPath ?? "";

            string targetIpset = IpsetLoadedRadio.IsChecked == true ? "loaded"
                : IpsetNoneRadio.IsChecked == true ? "none" : "any";
            bool ipsetOk = PresetManager.SetIpsetMode(targetIpset);
            if (!ipsetOk)
            {
                bool prevLoading = _isLoading;
                _isLoading = true;
                try
                {
                    string actualIpset = PresetManager.GetIpsetStatus();
                    if (actualIpset == "loaded") IpsetLoadedRadio.IsChecked = true;
                    else if (actualIpset == "any") IpsetAnyRadio.IsChecked = true;
                    else IpsetNoneRadio.IsChecked = true;
                }
                finally
                {
                    _isLoading = prevLoading;
                }
                UpdateGameFilterIpsetWarning();
            }

            var updateCheckFile = Path.Combine(root, "utils", "check_updates.enabled");
            if (AutoUpdateToggle.IsOn)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(updateCheckFile)!);
                File.WriteAllText(updateCheckFile, "enabled", ListFileHelper.Utf8NoBom);
            }
            else if (File.Exists(updateCheckFile))
            {
                File.Delete(updateCheckFile);
            }

            bool autostartOk = WindowsAutostartManager.TrySetAutostart(
                Environment.ProcessPath,
                RunAtStartupToggle.IsOn,
                out string? autostartError);
            if (!autostartOk)
                RunAtStartupToggle.IsOn = WindowsAutostartManager.IsAutostartEnabled();

            SettingsManager.Instance.StartMinimizedToTray = StartMinimizedToTrayToggle.IsOn;
            SettingsManager.Instance.AutoConnectBypassOnStart = AutoConnectBypassOnStartToggle.IsOn;
            SettingsManager.Instance.AutostartOnboardingCompleted = true;
            SettingsManager.Instance.MinimizeToTrayOnClose = MinimizeToTrayOnCloseToggle.IsOn;
            SettingsManager.Instance.MinimizeToTrayOnMinimize = MinimizeToTrayOnMinimizeToggle.IsOn;
            SettingsManager.Instance.AutoDetectIsp = AutoDetectIspToggle.IsOn;
            SettingsManager.Instance.AutoCheckGuiUpdates = AutoCheckGuiUpdatesToggle.IsOn;
            SettingsManager.Instance.UpdateChannel = AppUpdateService.NormalizeUpdateChannel(
                (UpdateChannelComboBox.SelectedItem as ComboBoxItem)?.Tag as string);
            SettingsManager.Instance.AutoUpdateDatabase = AutoUpdateDatabaseToggle.IsOn;

            SettingsManager.Instance.AutoHostlist = AutoHostlistToggle.IsOn;
            string newBindInterface = BindInterfaceComboBox.SelectedItem as string ?? "default";
            SettingsManager.Instance.BindInterface = newBindInterface;

            SettingsManager.Instance.UseAutoPaths = AutoPathsToggle.IsOn;
            SettingsManager.Instance.CustomZapretRoot = CustomZapretRootTextBox.Text.Trim();
            SettingsManager.Instance.CustomListsPath = CustomListsPathTextBox.Text.Trim();
            SettingsManager.Instance.CustomBackupPath = CustomBackupPathTextBox.Text.Trim();

            var appBackdrop = (AppBackdropComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Mica";
            var trayBackdrop = TrayBackdropToggle.IsOn ? "Acrylic" : "None";
            var appTheme = (AppThemeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Dark";
            var appLanguage = LocalizationService.NormalizeSelection((AppLanguageComboBox.SelectedItem as ComboBoxItem)?.Tag as string);
            bool monochromeTrayIcon = MonochromeTrayIconToggle.IsOn;

            SettingsManager.Instance.AppBackdropType = appBackdrop;
            SettingsManager.Instance.TrayBackdropType = trayBackdrop;
            SettingsManager.Instance.AppTheme = appTheme;
            SettingsManager.Instance.AppLanguage = appLanguage;
            SettingsManager.Instance.MonochromeTrayIcon = monochromeTrayIcon;

            CancelHotKeyRecording();
            SettingsManager.Instance.HotKeysEnabled = HotKeysEnabledToggle.IsOn;
            SettingsManager.Instance.HotKeyToggleDpi = _draftHotKeyDpi;
            SettingsManager.Instance.HotKeyToggleTg = _draftHotKeyTg;
            SettingsManager.Instance.HotKeyToggleAll = _draftHotKeyAll;

            _savedAppBackdropType = appBackdrop;
            _savedTrayBackdropType = trayBackdrop;
            _savedAppTheme = appTheme;
            _savedAppLanguage = appLanguage;
            _savedMonochromeTrayIcon = monochromeTrayIcon;

            HotKeyRegistrationResult? hkResult = null;
            LocalizationService.SetLanguage(appLanguage, notify: false);
            if (App.Current is App myApp && myApp.MainWindowInstance != null)
            {
                myApp.MainWindowInstance.ApplyThemeSettings();
                myApp.MainWindowInstance.ApplyLanguageSettings();
                myApp.MainWindowInstance.ApplyTrayIconSettings();
                hkResult = myApp.MainWindowInstance.ApplyHotKeySettings();
            }
            RefreshLocalizedDynamicLabels();

            bool saveOk = SettingsManager.TrySave(out var saveError);

            if (prevAutoDetectIsp != SettingsManager.Instance.AutoDetectIsp)
            {
                if (!SettingsManager.Instance.AutoDetectIsp)
                {
                    IspService.ClearCache();
                    AppLogger.Info("ISP", "Автоопределение провайдера отключено пользователем; кэш очищен.");
                }
                else
                {
                    IspService.NotifyStateChanged();
                    AppLogger.Info("ISP", "Автоопределение провайдера включено пользователем.");
                }
            }

            bool pathsChanged = prevUseAutoPaths != SettingsManager.Instance.UseAutoPaths ||
                                !string.Equals(prevZapretRoot, SettingsManager.Instance.CustomZapretRoot, StringComparison.OrdinalIgnoreCase) ||
                                !string.Equals(prevListsPath, SettingsManager.Instance.CustomListsPath, StringComparison.OrdinalIgnoreCase);
            bool ipsetChanged = !string.Equals(prevIpsetStatus, targetIpset, StringComparison.OrdinalIgnoreCase);
            bool autoHostlistChanged = prevAutoHostlist != SettingsManager.Instance.AutoHostlist;
            bool ytWsChanged = !string.Equals(prevYoutubeWs, newYoutubeWs, StringComparison.OrdinalIgnoreCase);
            bool gameFilterChanged = !string.Equals(prevGameFilter.Mode, newGameFilter.Mode, StringComparison.OrdinalIgnoreCase) ||
                                     !string.Equals(prevGameFilter.TcpRange, newGameFilter.TcpRange, StringComparison.OrdinalIgnoreCase) ||
                                     !string.Equals(prevGameFilter.UdpRange, newGameFilter.UdpRange, StringComparison.OrdinalIgnoreCase);
            bool bindInterfaceChanged = !string.Equals(prevBindInterface, newBindInterface, StringComparison.OrdinalIgnoreCase);
            bool cliConfigChanged = autoHostlistChanged || ytWsChanged || gameFilterChanged || bindInterfaceChanged;

            if (pathsChanged || ipsetChanged || cliConfigChanged)
            {
                _ = Task.Run(() =>
                {
                    var applyRes = ZapretService.ApplyConfigChangesToActiveBypass(rebuildServiceCommandLine: cliConfigChanged);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        UpdateServiceStatusInSettings();
                        if (!string.IsNullOrEmpty(applyRes.Error))
                        {
                            AnimationHelper.ShowInlineBannerAsync(
                                SettingsInlineBanner,
                                SettingsInlineLabel,
                                LocalizationService.T($"Настройки сохранены, но возникла ошибка применения: {applyRes.Error}", $"Settings saved, but apply failed: {applyRes.Error}"),
                                isError: true,
                                durationMs: 5000);
                        }
                    });
                });
                if (pathsChanged || ipsetChanged)
                    AssetsExtractor.NotifyListsUpdatedExternally();
            }
            if (!saveOk)
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T(
                        $"Не удалось сохранить settings.json: {saveError}",
                        $"Failed to save settings.json: {saveError}"),
                    isError: true,
                    durationMs: 5000);
            }
            else if (!ipsetOk)
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T(
                        $"Настройки сохранены, но режим ipset ({targetIpset}) не удалось применить. Проверьте журнал.",
                        $"Settings saved, but ipset mode ({targetIpset}) could not be applied. Check the log."),
                    isError: true,
                    durationMs: 5000);
            }
            else if (!autostartOk && !string.IsNullOrWhiteSpace(autostartError))
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T(
                        $"Не удалось обновить автозапуск: {autostartError}",
                        $"Failed to update autostart: {autostartError}"),
                    isError: true);
            }
            else if (hkResult != null && hkResult.Conflicts.Count > 0)
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T(
                        $"Сохранено, но занято в Windows: {string.Join(", ", hkResult.Conflicts)}",
                        $"Saved, but already used in Windows: {string.Join(", ", hkResult.Conflicts)}"),
                    isError: true);
            }
            else
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    LocalizationService.T("Настройки применены и сохранены", "Settings applied and saved"),
                    isError: false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsPage", "Ошибка сохранения настроек", ex);
            AnimationHelper.ShowInlineBannerAsync(
                SettingsInlineBanner,
                SettingsInlineLabel,
                LocalizationService.T($"Ошибка: {ex.Message}", $"Error: {ex.Message}"),
                isError: true);
        }
    }

    private void CancelSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        CancelHotKeyRecording();
        SettingsManager.Load();
        SettingsManager.Instance.AppTheme = _savedAppTheme;
        SettingsManager.Instance.AppBackdropType = _savedAppBackdropType;
        SettingsManager.Instance.TrayBackdropType = _savedTrayBackdropType;
        SettingsManager.Instance.AppLanguage = _savedAppLanguage;
        SettingsManager.Instance.MonochromeTrayIcon = _savedMonochromeTrayIcon;

        LocalizationService.SetLanguage(_savedAppLanguage, notify: false);
        if (App.Current is App myApp && myApp.MainWindowInstance != null)
        {
            myApp.MainWindowInstance.ApplyThemeSettings();
            myApp.MainWindowInstance.ApplyLanguageSettings();
            myApp.MainWindowInstance.ApplyTrayIconSettings();
            _ = myApp.MainWindowInstance.ApplyHotKeySettings();
        }

        LoadAllSettingsFromDisk();
        LocalizationService.ApplyToTree(this);
        RefreshLocalizedDynamicLabels();
        AnimationHelper.ShowInlineBannerAsync(
            SettingsInlineBanner,
            SettingsInlineLabel,
            LocalizationService.T("Изменения отменены", "Changes discarded"),
            isError: false);
    }

    private async void CheckAppUpdatesBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckAppUpdatesBtn.IsEnabled = false;
        AppUpdateStatusText.Text = LocalizationService.T("Проверка GitHub...", "Checking GitHub...");
        AppUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
        SetBadgeChecking(CoreVersionBadge, CoreVersionBadgeText);

        var result = await ZapretService.CheckForUpdatesAsync();
        _lastCoreUpdateResult = result;
        ApplyCoreUpdateResultToUi(result);
        CheckAppUpdatesBtn.IsEnabled = true;
    }

    private void ApplyCoreUpdateResultToUi((bool UpdateAvailable, bool IsError, string CurrentVersion, string LatestVersion, string DownloadUrl, string StatusText) result)
    {
        if (AppUpdateStatusText == null || CoreVersionBadge == null || CoreVersionBadgeText == null || DownloadLatestReleaseBtn == null)
            return;

        if (result.IsError)
        {
            AppUpdateStatusText.Text = string.IsNullOrWhiteSpace(result.StatusText)
                ? LocalizationService.T("Не удалось проверить обновления ядра Flowseal.", "Failed to check Flowseal core updates.")
                : result.StatusText;
            AppUpdateStatusText.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
            DownloadLatestReleaseBtn.Visibility = Visibility.Collapsed;
            SetBadgeError(CoreVersionBadge, CoreVersionBadgeText);
        }
        else if (result.UpdateAvailable)
        {
            AppUpdateStatusText.Text = LocalizationService.T(
                $"Текущая: {result.CurrentVersion}  •  Доступна: {result.LatestVersion}",
                $"Current: {result.CurrentVersion}  •  Available: {result.LatestVersion}");
            AppUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
            DownloadLatestReleaseBtn.NavigateUri = new Uri(result.DownloadUrl);
            DownloadLatestReleaseBtn.Visibility = Visibility.Visible;
            SetBadgeUpdateAvailable(CoreVersionBadge, CoreVersionBadgeText, result.LatestVersion);
        }
        else
        {
            AppUpdateStatusText.Text = LocalizationService.T(
                $"Установлена: {result.CurrentVersion}  •  Актуально",
                $"Installed: {result.CurrentVersion}  •  Up to date");
            AppUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
            DownloadLatestReleaseBtn.Visibility = Visibility.Collapsed;
            SetBadgeUpToDate(CoreVersionBadge, CoreVersionBadgeText);
        }
    }

    private async void CheckGuiUpdatesBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckGuiUpdatesBtn.IsEnabled = false;
        GuiUpdateStatusText.Text = LocalizationService.T("Проверка GitHub...", "Checking GitHub...");
        GuiUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
        SetBadgeChecking(GuiVersionBadge, GuiVersionBadgeText);

        string selectedChannel = AppUpdateService.NormalizeUpdateChannel(
            (UpdateChannelComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? SettingsManager.Instance.UpdateChannel);
        var result = await AppUpdateService.CheckForGuiUpdatesAsync(selectedChannel);
        CheckGuiUpdatesBtn.IsEnabled = true;

        ApplyGuiUpdateResultToUi(result);

        var mainWindow = (App.Current as App)?.MainWindowInstance;
        if (mainWindow != null)
        {
            mainWindow.UpdateSidebarStatus(result);
            mainWindow.RefreshTrayUpdateStatus();
            if (!result.IsError && result.UpdateAvailable)
                mainWindow.ShowUpdateModal(result);
        }
    }

    private void ApplyGuiUpdateResultToUi(GuiUpdateResult result)
    {
        if (GuiUpdateStatusText == null || GuiVersionBadge == null || GuiVersionBadgeText == null)
            return;

        if (result.IsError)
        {
            GuiUpdateStatusText.Text = string.IsNullOrWhiteSpace(result.StatusText)
                ? result.ErrorMessage
                : result.StatusText;
            GuiUpdateStatusText.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
            SetBadgeError(GuiVersionBadge, GuiVersionBadgeText);
        }
        else if (result.UpdateAvailable)
        {
            string kind = result.IsPrerelease
                ? LocalizationService.T("Предрелиз", "Pre-release")
                : LocalizationService.T("Релиз", "Release");
            GuiUpdateStatusText.Text = LocalizationService.T(
                $"Текущая: v{AppUpdateService.CurrentGuiVersion}  •  Доступна: {result.LatestVersion} ({kind})",
                $"Current: v{AppUpdateService.CurrentGuiVersion}  •  Available: {result.LatestVersion} ({kind})");
            GuiUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
            SetBadgeUpdateAvailable(GuiVersionBadge, GuiVersionBadgeText, result.LatestVersion);
        }
        else
        {
            string channelLabel = result.Channel == AppUpdateService.UpdateChannelPrerelease ? "Pre-release" : "Stable";
            GuiUpdateStatusText.Text = result.NoEligibleReleases
                ? result.StatusText
                : LocalizationService.T(
                    $"Установлена: v{AppUpdateService.CurrentGuiVersion}  •  Актуально ({channelLabel})",
                    $"Installed: v{AppUpdateService.CurrentGuiVersion}  •  Up to date ({channelLabel})");
            GuiUpdateStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
            SetBadgeUpToDate(GuiVersionBadge, GuiVersionBadgeText);
        }
    }

    private async void UpdateIPSetListBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateIPSetListBtn.IsEnabled = false;
        IPSetUpdateStatusText.Text = LocalizationService.T("Загрузка ipset-all.txt...", "Downloading ipset-all.txt...");
        SetBadgeChecking(IpsetVersionBadge, IpsetVersionBadgeText);

        bool success = await ZapretService.UpdateIpsetListAsync();
        if (success)
        {
            var ipsetPath = Path.Combine(ZapretService.FindListsDirectory(), "ipset-all.txt");
            var sizeUnit = LocalizationService.T("КБ", "KB");
            var sizeText = File.Exists(ipsetPath) ? $" ({new FileInfo(ipsetPath).Length / 1024.0:F1} {sizeUnit})" : "";
            IPSetUpdateStatusText.Text = LocalizationService.T(
                $"Обновлено в {DateTime.Now:HH:mm:ss}{sizeText}",
                $"Updated at {DateTime.Now:HH:mm:ss}{sizeText}");
            SetBadgeUpToDate(IpsetVersionBadge, IpsetVersionBadgeText);
        }
        else
        {
            IPSetUpdateStatusText.Text = LocalizationService.T("Не удалось обновить ipset-all.txt", "Failed to update ipset-all.txt");
            SetBadgeError(IpsetVersionBadge, IpsetVersionBadgeText);
        }
        UpdateIPSetListBtn.IsEnabled = true;
    }

    private async void CheckHostsBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckHostsBtn.IsEnabled = false;
        HostsUpdateStatusText.Text = LocalizationService.T("Проверка hosts...", "Checking hosts...");
        SetBadgeChecking(HostsVersionBadge, HostsVersionBadgeText);

        var result = await ZapretService.CheckHostsStatusAsync();
        HostsUpdateStatusText.Text = result.CurrentStatus;
        _downloadedHostsContent = result.DownloadedContent;

        if (result.NeedsUpdate && !string.IsNullOrEmpty(result.DownloadedContent))
        {
            ApplyHostsUpdateBtn.Visibility = Visibility.Visible;
            SetBadgeUpdateAvailable(HostsVersionBadge, HostsVersionBadgeText, "ОБНОВИТЬ");
        }
        else if (result.NeedsUpdate)
        {
            ApplyHostsUpdateBtn.Visibility = Visibility.Collapsed;
            SetBadgeError(HostsVersionBadge, HostsVersionBadgeText);
        }
        else
        {
            ApplyHostsUpdateBtn.Visibility = Visibility.Collapsed;
            SetBadgeUpToDate(HostsVersionBadge, HostsVersionBadgeText);
        }
        CheckHostsBtn.IsEnabled = true;
    }

    private async void ApplyHostsUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyHostsUpdateBtn.IsEnabled = false;
        HostsUpdateStatusText.Text = LocalizationService.T("Обновление файла hosts...", "Updating hosts file...");
        SetBadgeChecking(HostsVersionBadge, HostsVersionBadgeText);

        bool success = await ZapretService.ApplyHostsUpdateAsync(_downloadedHostsContent);
        if (success)
        {
            HostsUpdateStatusText.Text = LocalizationService.T(
                $"Файл hosts обновлён ({DateTime.Now:HH:mm:ss})",
                $"hosts file updated ({DateTime.Now:HH:mm:ss})");
            ApplyHostsUpdateBtn.Visibility = Visibility.Collapsed;
            SetBadgeUpToDate(HostsVersionBadge, HostsVersionBadgeText);
        }
        else
        {
            HostsUpdateStatusText.Text = LocalizationService.T(
                "Ошибка проверки SHA-256 или записи hosts",
                "SHA-256 check or hosts write failed");
            ApplyHostsUpdateBtn.IsEnabled = true;
            SetBadgeError(HostsVersionBadge, HostsVersionBadgeText);
        }
    }

    private async void CleanHostsDiscordBtn_Click(object sender, RoutedEventArgs e)
    {
        CleanHostsDiscordBtn.IsEnabled = false;
        HostsUpdateStatusText.Text = LocalizationService.T("Очистка записей Discord/YouTube...", "Clearing Discord/YouTube entries...");
        SetBadgeChecking(HostsVersionBadge, HostsVersionBadgeText);

        var (success, removed) = await ZapretService.CleanHostsDiscordEntriesAsync();
        if (success)
        {
            HostsUpdateStatusText.Text = removed > 0
                ? LocalizationService.T($"Удалено записей Zapret: {removed}, кэш DNS сброшен", $"Zapret entries removed: {removed}, DNS cache flushed")
                : LocalizationService.T("Управляемых записей Zapret не найдено", "No managed Zapret entries found");
            SetBadgeUpToDate(HostsVersionBadge, HostsVersionBadgeText);
        }
        else
        {
            HostsUpdateStatusText.Text = LocalizationService.T(
                "Ошибка очистки hosts (нужны права Администратора)",
                "Failed to clear hosts (Administrator rights required)");
            SetBadgeError(HostsVersionBadge, HostsVersionBadgeText);
        }
        CleanHostsDiscordBtn.IsEnabled = true;
    }

    private static void SetBadgeChecking(Border badge, TextBlock badgeText)
    {
        badge.Background = ThemeTokens.GetBrush("StatusInfoBgBrush");
        badge.BorderBrush = ThemeTokens.GetBrush("StatusInfoBorderBrush");
        badge.BorderThickness = new Thickness(1);
        badgeText.Text = LocalizationService.T("ПРОВЕРКА", "CHECKING");
        badgeText.Foreground = ThemeTokens.GetBrush("StatusInfoBrush");
    }

    private static void SetBadgeUpToDate(Border badge, TextBlock badgeText)
    {
        badge.Background = ThemeTokens.GetBrush("StatusSuccessBgBrush");
        badge.BorderBrush = ThemeTokens.GetBrush("StatusSuccessBorderBrush");
        badge.BorderThickness = new Thickness(1);
        badgeText.Text = LocalizationService.T("АКТУАЛЬНО", "UP TO DATE");
        badgeText.Foreground = ThemeTokens.GetBrush("StatusSuccessBrush");
    }

    private static void SetBadgeUpdateAvailable(Border badge, TextBlock badgeText, string latestVer)
    {
        badge.Background = ThemeTokens.GetBrush("StatusWarningBgBrush");
        badge.BorderBrush = ThemeTokens.GetBrush("StatusWarningBorderBrush");
        badge.BorderThickness = new Thickness(1);
        badgeText.Text = latestVer == "ОБНОВИТЬ"
            ? LocalizationService.T("ОБНОВИТЬ", "UPDATE")
            : LocalizationService.T($"ДОСТУПНО {latestVer}", $"NEW {latestVer}");
        badgeText.Foreground = ThemeTokens.GetBrush("StatusWarningBrush");
    }

    private static void SetBadgeError(Border badge, TextBlock badgeText)
    {
        badge.Background = ThemeTokens.GetBrush("StatusDangerBgBrush");
        badge.BorderBrush = ThemeTokens.GetBrush("StatusDangerBorderBrush");
        badge.BorderThickness = new Thickness(1);
        badgeText.Text = LocalizationService.T("ОШИБКА", "ERROR");
        badgeText.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
    }

    private static void SetBadgeNotChecked(Border badge, TextBlock badgeText)
    {
        badge.Background = ThemeTokens.GetBrush("StatusNeutralBgBrush");
        badge.BorderBrush = ThemeTokens.GetBrush("StatusNeutralBorderBrush");
        badge.BorderThickness = new Thickness(1);
        badgeText.Text = LocalizationService.T("ЛОКАЛЬНО", "LOCAL");
        badgeText.Foreground = ThemeTokens.GetBrush("StatusNeutralBrush");
    }

    private void UpdateGameFilterIpsetWarning()
    {
        if (GameFilterIpsetWarningBorder == null || GameFilterIpsetWarningText == null)
            return;

        bool gfEnabled = GameAllRadio?.IsChecked == true ||
                         GameTcpRadio?.IsChecked == true ||
                         GameUdpRadio?.IsChecked == true;
        bool ipsetNone = IpsetNoneRadio?.IsChecked == true;

        if (gfEnabled && ipsetNone)
        {
            GameFilterIpsetWarningText.Text = LocalizationService.T(
                "Игровой фильтр не перехватывает трафик при режиме IPSet = none. Переключите IPSet на loaded (и обновите ipset-all.txt) или any.",
                "Game Filter has no effect when IPSet is set to none. Switch IPSet to loaded (and update ipset-all.txt) or any.");
            GameFilterIpsetWarningBorder.Visibility = Visibility.Visible;
        }
        else
        {
            GameFilterIpsetWarningBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void GameRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isLoading) UpdateGameFilterIpsetWarning();
    }

    private void IpsetRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isLoading) UpdateGameFilterIpsetWarning();
    }

    private void AppLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (App.Current is not App myApp || myApp.MainWindowInstance == null) return;

        var tag = LocalizationService.NormalizeSelection((AppLanguageComboBox.SelectedItem as ComboBoxItem)?.Tag as string);
        SettingsManager.Instance.AppLanguage = tag;
        LocalizationService.SetLanguage(tag, notify: false);
        myApp.MainWindowInstance.ApplyLanguageSettings();
        RefreshLocalizedDynamicLabels();
    }

    private void AppBackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        var tag = (AppBackdropComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (tag != null && App.Current is App myApp && myApp.MainWindowInstance != null)
        {
            SettingsManager.Instance.AppBackdropType = tag;
            myApp.MainWindowInstance.ApplyThemeSettings();
        }
    }

    private void TrayBackdropToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        SettingsManager.Instance.TrayBackdropType = TrayBackdropToggle.IsOn ? "Acrylic" : "None";
        if (App.Current is App myApp && myApp.MainWindowInstance != null)
            myApp.MainWindowInstance.ApplyBackdropSettings();
    }

    private void MonochromeTrayIconToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        SettingsManager.Instance.MonochromeTrayIcon = MonochromeTrayIconToggle.IsOn;
        if (App.Current is App myApp && myApp.MainWindowInstance != null)
            myApp.MainWindowInstance.ApplyTrayIconSettings();
    }

    private void AppThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (App.Current is not App myApp || myApp.MainWindowInstance == null) return;

        var tag = (AppThemeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Dark";
        SettingsManager.Instance.AppTheme = tag;
        myApp.MainWindowInstance.ApplyThemeSettings();

        // Refresh dynamic code-behind badges to match newly selected theme
        RefreshLocalizedDynamicLabels();
    }

    private void UpdateServiceStatusInSettings()
    {
        bool isInstalled = ZapretService.IsServiceInstalled();
        string status = ZapretService.GetServiceStatus();

        if (SettingsServiceStatusText == null || SettingsToggleServiceButtonText == null || SettingsRemoveServiceButton == null)
            return;

        if (isInstalled)
        {
            SettingsServiceStatusText.Text = LocalizationService.T(
                $"Статус: {ZapretService.FormatServiceStatusRu(status)}",
                $"Status: {ZapretService.FormatServiceStatusRu(status)}");
            SettingsServiceStatusText.Foreground = status == "RUNNING"
                ? ThemeTokens.GetBrush("StatusSuccessBrush")
                : ThemeTokens.GetBrush("StatusWarningBrush");
            SettingsToggleServiceButtonText.Text = status == "RUNNING"
                ? LocalizationService.T("Перезапустить службу", "Restart service")
                : LocalizationService.T("Запустить службу", "Start service");
            SettingsRemoveServiceButton.Visibility = Visibility.Visible;
        }
        else
        {
            SettingsServiceStatusText.Text = LocalizationService.T("Служба не установлена", "Service not installed");
            SettingsServiceStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
            SettingsToggleServiceButtonText.Text = LocalizationService.T("Установить службу", "Install service");
            SettingsRemoveServiceButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void SettingsToggleServiceButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsToggleServiceButton != null)
            SettingsToggleServiceButton.IsEnabled = false;

        try
        {
            string currentPreset = string.IsNullOrEmpty(SettingsManager.Instance.LastSelectedPreset)
                ? "general.bat"
                : SettingsManager.Instance.LastSelectedPreset;

            string gameFilter = PresetManager.GetGameFilterConfig().Mode;
            var result = await Task.Run(() => ZapretService.InstallServiceDetailed(currentPreset, gameFilter));
            UpdateServiceStatusInSettings();
            if (!result.Success)
            {
                if (SettingsServiceStatusText != null)
                {
                    SettingsServiceStatusText.Text = result.Message;
                    SettingsServiceStatusText.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
                }
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    result.Message,
                    isError: true);
            }
            else
            {
                AnimationHelper.ShowInlineBannerAsync(
                    SettingsInlineBanner,
                    SettingsInlineLabel,
                    result.Message,
                    isError: false);
            }
        }
        finally
        {
            if (SettingsToggleServiceButton != null)
                SettingsToggleServiceButton.IsEnabled = true;
        }
    }

    private void SettingsRemoveServiceButton_Click(object sender, RoutedEventArgs e)
    {
        ZapretService.RemoveService();
        UpdateServiceStatusInSettings();
    }

    // ── Global HotKeys Recording & Validation ──────────────────────────────

    private void HotKeysEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        CancelHotKeyRecording();
        RefreshHotKeysUiState();
    }

    private void HotKeyCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string slot) return;

        if (_recordingHotKeySlot == slot)
        {
            CancelHotKeyRecording();
            return;
        }

        _recordingHotKeySlot = slot;
        HotKeyService.SuspendHotKeys();
        RefreshHotKeysUiState();
        HotKeysStatusHintText.Text = LocalizationService.T(
            "Нажмите новое сочетание клавиш (Esc — отмена, Backspace — очистить).",
            "Press a new key combination (Esc to cancel, Backspace to clear).");
        HotKeysStatusHintText.Foreground = ThemeTokens.GetBrush("BrandAccentBrush");
    }

    private void HotKeyClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string slot) return;
        CancelHotKeyRecording();
        SetDraftHotKeySlot(slot, "");
        RefreshHotKeysUiState();
    }

    private void ResetHotKeysButton_Click(object sender, RoutedEventArgs e)
    {
        CancelHotKeyRecording();
        HotKeysEnabledToggle.IsOn = true;
        _draftHotKeyDpi = HotKeyService.DefaultDpiShortcut;
        _draftHotKeyTg = HotKeyService.DefaultTgShortcut;
        _draftHotKeyAll = HotKeyService.DefaultAllShortcut;
        RefreshHotKeysUiState();
        HotKeysStatusHintText.Text = LocalizationService.T(
            "Восстановлены стандартные сочетания. Нажмите «Применить» для сохранения.",
            "Default shortcuts restored. Click \"Apply\" to save.");
        HotKeysStatusHintText.Foreground = ThemeTokens.GetBrush("StatusSuccessBrush");
    }

    private void SettingsPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_recordingHotKeySlot == null)
            return;

        e.Handled = true;
        var key = e.Key;

        if (key == VirtualKey.Escape)
        {
            CancelHotKeyRecording();
            return;
        }

        if (key == VirtualKey.Back)
        {
            SetDraftHotKeySlot(_recordingHotKeySlot, "");
            CancelHotKeyRecording();
            return;
        }

        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        bool alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;
        bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        bool win = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftWindows) & CoreVirtualKeyStates.Down) != 0 ||
                   (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightWindows) & CoreVirtualKeyStates.Down) != 0;

        if (!HotKeyService.TryFormatFromVirtualKey(ctrl, alt, shift, win, key, out string formatted))
        {
            if (HotKeysStatusHintText != null &&
                key != VirtualKey.Control && key != VirtualKey.LeftControl && key != VirtualKey.RightControl &&
                key != VirtualKey.Menu && key != VirtualKey.LeftMenu && key != VirtualKey.RightMenu &&
                key != VirtualKey.Shift && key != VirtualKey.LeftShift && key != VirtualKey.RightShift &&
                key != VirtualKey.LeftWindows && key != VirtualKey.RightWindows)
            {
                HotKeysStatusHintText.Text = LocalizationService.T(
                    "Добавьте модификатор (Ctrl, Alt, Shift или Win) или выберите клавишу F1-F24.",
                    "Include a modifier (Ctrl, Alt, Shift, or Win) or choose an F1-F24 key.");
                HotKeysStatusHintText.Foreground = ThemeTokens.GetBrush("StatusWarningBrush");
            }
            return;
        }

        if (IsDuplicateHotKeyInOtherSlot(_recordingHotKeySlot, formatted))
        {
            HotKeysStatusHintText.Text = LocalizationService.T(
                $"Сочетание {formatted} уже назначено на другое действие.",
                $"Shortcut {formatted} is already assigned to another action.");
            HotKeysStatusHintText.Foreground = ThemeTokens.GetBrush("StatusWarningBrush");
            return;
        }

        SetDraftHotKeySlot(_recordingHotKeySlot, formatted);
        CancelHotKeyRecording();
    }

    private void CancelHotKeyRecording()
    {
        if (_recordingHotKeySlot != null)
        {
            _recordingHotKeySlot = null;
            HotKeyService.ResumeHotKeys();
            RefreshHotKeysUiState();
        }
    }

    private void SetDraftHotKeySlot(string slot, string value)
    {
        switch (slot)
        {
            case "dpi": _draftHotKeyDpi = value; break;
            case "tg": _draftHotKeyTg = value; break;
            case "all": _draftHotKeyAll = value; break;
        }
    }

    private bool IsDuplicateHotKeyInOtherSlot(string targetSlot, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (targetSlot != "dpi" && string.Equals(_draftHotKeyDpi, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        if (targetSlot != "tg" && string.Equals(_draftHotKeyTg, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        if (targetSlot != "all" && string.Equals(_draftHotKeyAll, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void RefreshHotKeysUiState()
    {
        if (HotKeyDpiButtonText == null || HotKeyTgButtonText == null || HotKeyAllButtonText == null || HotKeysEnabledToggle == null)
            return;

        bool enabled = HotKeysEnabledToggle.IsOn;
        string emptyLabel = LocalizationService.T("Не назначено", "Not assigned");
        string promptLabel = LocalizationService.T("Нажмите клавиши...", "Press keys...");

        void ApplySlot(string slot, Button btn, Button clearBtn, TextBlock textBlock, string value)
        {
            bool recording = _recordingHotKeySlot == slot;
            btn.IsEnabled = enabled;
            clearBtn.IsEnabled = enabled && !string.IsNullOrWhiteSpace(value);
            btn.Opacity = enabled ? 1.0 : 0.45;
            clearBtn.Opacity = clearBtn.IsEnabled ? 1.0 : 0.35;

            if (recording)
            {
                textBlock.Text = promptLabel;
                btn.BorderBrush = ThemeTokens.GetBrush("BrandAccentBrush");
                btn.Background = ThemeTokens.GetBrush("BrandAlphaBackground");
            }
            else
            {
                textBlock.Text = string.IsNullOrWhiteSpace(value) ? emptyLabel : value;
                btn.ClearValue(Control.BorderBrushProperty);
                btn.ClearValue(Control.BackgroundProperty);
            }
        }

        ApplySlot("dpi", HotKeyDpiButton, HotKeyDpiClearBtn, HotKeyDpiButtonText, _draftHotKeyDpi);
        ApplySlot("tg", HotKeyTgButton, HotKeyTgClearBtn, HotKeyTgButtonText, _draftHotKeyTg);
        ApplySlot("all", HotKeyAllButton, HotKeyAllClearBtn, HotKeyAllButtonText, _draftHotKeyAll);

        if (_recordingHotKeySlot == null && HotKeysStatusHintText != null)
        {
            HotKeysStatusHintText.Text = enabled
                ? LocalizationService.T(
                    "Нажмите на поле комбинации и введите новое сочетание, затем нажмите «Применить».",
                    "Click a shortcut box, press the new key combination, then click \"Apply\".")
                : LocalizationService.T(
                    "Глобальные горячие клавиши отключены.",
                    "Global hotkeys are disabled.");
            HotKeysStatusHintText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
        }
    }

    // ── System DNS & DoH Management (#20, #21, #22, #23) ───────────────────

    private void RefreshDnsAdaptersAndState(bool selectProviderFromSettings = false)
    {
        if (DnsAdapterComboBox == null || SettingsDohProviderComboBox == null)
            return;

        bool prev = _isLoadingDns;
        _isLoadingDns = true;
        try
        {
            if (selectProviderFromSettings)
            {
                string savedProvider = DnsProbeService.GetProvider(SettingsManager.Instance.SelectedDohProviderId).Id;
                foreach (ComboBoxItem item in SettingsDohProviderComboBox.Items)
                {
                    if (string.Equals(item.Tag as string, savedProvider, StringComparison.OrdinalIgnoreCase))
                    {
                        SettingsDohProviderComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            _dnsAdapters = DnsProbeService.GetNetworkAdapters(includeDownPhysical: false);
            var displayItems = _dnsAdapters.ConvertAll(a => new ComboBoxItem
            {
                Content = a.DisplayLabel,
                Tag = a.InterfaceGuid
            });
            DnsAdapterComboBox.ItemsSource = displayItems;

            string preferredGuid = DnsProbeService.NormalizeInterfaceGuid(SettingsManager.Instance.SelectedDnsAdapterGuid);
            int idx = _dnsAdapters.FindIndex(a => string.Equals(a.InterfaceGuid, preferredGuid, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && _dnsAdapters.Count > 0) idx = 0;

            DnsAdapterComboBox.SelectedIndex = idx;
            UpdateSelectedDnsAdapterReadback();
        }
        finally
        {
            _isLoadingDns = prev;
        }
    }

    private void RefreshDnsLocalizedLabels()
    {
        if (DnsAdapterComboBox == null) return;
        bool prev = _isLoadingDns;
        _isLoadingDns = true;
        try
        {
            string? selectedGuid = GetSelectedDnsAdapterGuid();
            var displayItems = _dnsAdapters.ConvertAll(a => new ComboBoxItem
            {
                Content = a.DisplayLabel,
                Tag = a.InterfaceGuid
            });
            DnsAdapterComboBox.ItemsSource = displayItems;
            int idx = string.IsNullOrEmpty(selectedGuid)
                ? -1
                : _dnsAdapters.FindIndex(a => string.Equals(a.InterfaceGuid, selectedGuid, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && _dnsAdapters.Count > 0) idx = 0;
            DnsAdapterComboBox.SelectedIndex = idx;
            UpdateSelectedDnsAdapterReadback();
            if (DnsOperationResultBorder != null &&
                DnsOperationResultBorder.Visibility == Visibility.Visible &&
                _lastDnsOperationResult != null)
            {
                string kind = _lastDnsOperationResult.Outcome switch
                {
                    WindowsDohOperationOutcome.Success => "Success",
                    WindowsDohOperationOutcome.PartialSuccess => "Warning",
                    _ => "Danger"
                };
                string badgeLabel = _lastDnsOperationResult.Outcome switch
                {
                    WindowsDohOperationOutcome.Success => LocalizationService.T("УСПЕХ", "SUCCESS"),
                    WindowsDohOperationOutcome.PartialSuccess => LocalizationService.T("ЧАСТИЧНО", "PARTIAL"),
                    _ => LocalizationService.T("ОШИБКА", "ERROR")
                };
                SetDnsModeBadge(DnsOperationResultBadge, DnsOperationResultBadgeText, badgeLabel, kind);
            }
        }
        finally
        {
            _isLoadingDns = prev;
        }
    }

    private string? GetSelectedDnsAdapterGuid()
    {
        if (DnsAdapterComboBox?.SelectedItem is ComboBoxItem item && item.Tag is string guid && !string.IsNullOrWhiteSpace(guid))
            return guid;
        return null;
    }

    private DnsAdapterSnapshot? GetSelectedDnsAdapterSnapshot()
    {
        string? guid = GetSelectedDnsAdapterGuid();
        if (string.IsNullOrWhiteSpace(guid)) return null;
        return DnsProbeService.GetAdapterSnapshotByGuid(guid);
    }

    private void UpdateSelectedDnsAdapterReadback()
    {
        if (DnsCurrentIpv4Text == null || DnsCurrentIpv6Text == null || DnsCurrentDohDetailText == null || DnsBackupStatusText == null)
            return;

        var guid = GetSelectedDnsAdapterGuid();
        var adapter = string.IsNullOrEmpty(guid)
            ? null
            : _dnsAdapters.Find(a => string.Equals(a.InterfaceGuid, guid, StringComparison.OrdinalIgnoreCase));

        if (adapter == null)
        {
            SetDnsModeBadge(DnsIpv4ModeBadge, DnsIpv4ModeBadgeText, LocalizationService.T("НЕТ", "NONE"), "Neutral");
            SetDnsModeBadge(DnsIpv6ModeBadge, DnsIpv6ModeBadgeText, LocalizationService.T("НЕТ", "NONE"), "Neutral");
            SetDnsModeBadge(DnsDohStatusBadge, DnsDohStatusBadgeText, LocalizationService.T("НЕ ОПРЕДЕЛЕНО", "UNKNOWN"), "Neutral");
            DnsCurrentIpv4Text.Text = LocalizationService.T("Активный физический сетевой адаптер не найден.", "No active physical network adapter found.");
            DnsCurrentIpv6Text.Text = "—";
            DnsCurrentDohDetailText.Text = "—";
            DnsBackupStatusText.Text = LocalizationService.T("Выберите активный адаптер для просмотра резервной копии.", "Select an active adapter to view backup status.");
            if (SettingsEnableDohBtn != null) SettingsEnableDohBtn.IsEnabled = false;
            if (SettingsRestoreDnsBtn != null) SettingsRestoreDnsBtn.IsEnabled = false;
            if (SettingsResetDhcpBtn != null) SettingsResetDhcpBtn.IsEnabled = false;
            return;
        }

        // IPv4
        string v4Mode = adapter.IsIpv4Dhcp ? "DHCP" : LocalizationService.T("СТАТИЧЕСКИЙ", "STATIC");
        SetDnsModeBadge(DnsIpv4ModeBadge, DnsIpv4ModeBadgeText, v4Mode, adapter.IsIpv4Dhcp ? "Neutral" : "Info");
        DnsCurrentIpv4Text.Text = adapter.Ipv4Servers.Count > 0
            ? string.Join(", ", adapter.Ipv4Servers)
            : LocalizationService.T("не назначены", "none");

        // IPv6
        string v6Mode = adapter.IsIpv6Dhcp ? "DHCP" : LocalizationService.T("СТАТИЧЕСКИЙ", "STATIC");
        SetDnsModeBadge(DnsIpv6ModeBadge, DnsIpv6ModeBadgeText, v6Mode, adapter.IsIpv6Dhcp ? "Neutral" : "Info");
        DnsCurrentIpv6Text.Text = adapter.Ipv6Servers.Count > 0
            ? string.Join(", ", adapter.Ipv6Servers)
            : LocalizationService.T("не назначены (авто / DHCP)", "none (auto / DHCP)");

        // DoH status
        switch (adapter.DohStatus.State)
        {
            case AdapterDohVerificationState.Active:
                SetDnsModeBadge(DnsDohStatusBadge, DnsDohStatusBadgeText, LocalizationService.T("DOH АКТИВЕН", "DOH ACTIVE"), "Success");
                break;
            case AdapterDohVerificationState.Partial:
                SetDnsModeBadge(DnsDohStatusBadge, DnsDohStatusBadgeText, LocalizationService.T("ЧАСТИЧНО", "PARTIAL"), "Warning");
                break;
            default:
                SetDnsModeBadge(DnsDohStatusBadge, DnsDohStatusBadgeText, LocalizationService.T("DOH ВЫКЛЮЧЕН", "DOH OFF"), "Warning");
                break;
        }
        DnsCurrentDohDetailText.Text = adapter.DohStatus.Summary;

        // Backup status
        var backup = DnsProbeService.GetAdapterBackup(adapter.InterfaceGuid);
        if (backup != null)
        {
            DnsBackupStatusText.Text = LocalizationService.T(
                $"Сохранено ({backup.SavedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm}): {backup.FormatSummary()}",
                $"Saved ({backup.SavedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}): {backup.FormatSummary()}");
            DnsBackupStatusText.Foreground = ThemeTokens.GetBrush("StatusSuccessBrush");
        }
        else
        {
            DnsBackupStatusText.Text = LocalizationService.T(
                "Резервная копия для этого адаптера ещё не создана. Она сохранится автоматически перед первым изменением DNS.",
                "No backup saved for this adapter yet. It will be saved automatically before the first DNS change.");
            DnsBackupStatusText.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
        }

        bool busy = _isDnsOperationRunning;
        if (SettingsEnableDohBtn != null) SettingsEnableDohBtn.IsEnabled = !busy;
        if (SettingsRestoreDnsBtn != null) SettingsRestoreDnsBtn.IsEnabled = !busy && backup != null;
        if (SettingsResetDhcpBtn != null) SettingsResetDhcpBtn.IsEnabled = !busy;
    }

    private static void SetDnsModeBadge(Border badge, TextBlock text, string label, string kind)
    {
        if (badge == null || text == null) return;
        string prefix = kind switch
        {
            "Success" => "StatusSuccess",
            "Warning" => "StatusWarning",
            "Danger" => "StatusDanger",
            "Info" => "StatusInfo",
            _ => "StatusNeutral"
        };
        badge.Background = ThemeTokens.GetBrush($"{prefix}BgBrush");
        badge.BorderBrush = ThemeTokens.GetBrush($"{prefix}BorderBrush");
        badge.BorderThickness = new Thickness(1);
        text.Text = label;
        text.Foreground = ThemeTokens.GetBrush($"{prefix}Brush");
    }

    private void DnsAdapterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingDns) return;
        var guid = GetSelectedDnsAdapterGuid();
        if (!string.IsNullOrEmpty(guid))
        {
            SettingsManager.Instance.SelectedDnsAdapterGuid = DnsProbeService.NormalizeInterfaceGuid(guid);
            SettingsManager.Save();
        }
        UpdateSelectedDnsAdapterReadback();
    }

    private void SettingsDohProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingDns) return;
        var providerId = (SettingsDohProviderComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            SettingsManager.Instance.SelectedDohProviderId = DnsProbeService.GetProvider(providerId).Id;
            SettingsManager.Save();
        }
    }

    private void DnsRefreshAdaptersBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshDnsAdaptersAndState(selectProviderFromSettings: false);
    }

    private void SetDnsControlsBusy(bool busy)
    {
        _isDnsOperationRunning = busy;
        if (DnsAdapterComboBox != null) DnsAdapterComboBox.IsEnabled = !busy;
        if (DnsRefreshAdaptersBtn != null) DnsRefreshAdaptersBtn.IsEnabled = !busy;
        if (SettingsDohProviderComboBox != null) SettingsDohProviderComboBox.IsEnabled = !busy;
        if (SettingsEnableDohBtn != null) SettingsEnableDohBtn.IsEnabled = !busy && _dnsAdapters.Count > 0;
        if (SettingsResetDhcpBtn != null) SettingsResetDhcpBtn.IsEnabled = !busy && _dnsAdapters.Count > 0;
        if (SettingsRestoreDnsBtn != null)
        {
            var guid = GetSelectedDnsAdapterGuid();
            SettingsRestoreDnsBtn.IsEnabled = !busy && !string.IsNullOrEmpty(guid) && DnsProbeService.HasAdapterBackup(guid);
        }
    }

    private void ShowDnsOperationResult(WindowsDohApplyResult result)
    {
        if (DnsOperationResultBorder == null || DnsOperationResultTitleText == null ||
            DnsOperationResultBadge == null || DnsOperationResultBadgeText == null ||
            DnsOperationResultDetailsText == null)
        {
            return;
        }
        _lastDnsOperationResult = result;

        string kind = result.Outcome switch
        {
            WindowsDohOperationOutcome.Success => "Success",
            WindowsDohOperationOutcome.PartialSuccess => "Warning",
            _ => "Danger"
        };
        string badgeLabel = result.Outcome switch
        {
            WindowsDohOperationOutcome.Success => LocalizationService.T("УСПЕХ", "SUCCESS"),
            WindowsDohOperationOutcome.PartialSuccess => LocalizationService.T("ЧАСТИЧНО", "PARTIAL"),
            _ => LocalizationService.T("ОШИБКА", "ERROR")
        };

        string prefix = kind switch
        {
            "Success" => "StatusSuccess",
            "Warning" => "StatusWarning",
            _ => "StatusDanger"
        };

        DnsOperationResultBorder.Background = ThemeTokens.GetBrush($"{prefix}BgBrush");
        DnsOperationResultBorder.BorderBrush = ThemeTokens.GetBrush($"{prefix}BorderBrush");
        DnsOperationResultTitleText.Text = result.Summary;
        DnsOperationResultTitleText.Foreground = ThemeTokens.GetBrush("TextPrimaryBrush");
        SetDnsModeBadge(DnsOperationResultBadge, DnsOperationResultBadgeText, badgeLabel, kind);

        var detailLines = new List<string>();
        foreach (var ar in result.AdapterResults)
        {
            foreach (var err in ar.Errors)
                detailLines.Add($"[{ar.AdapterName}] {err}");
        }
        if (detailLines.Count == 0 && result.Outcome != WindowsDohOperationOutcome.Success)
        {
            detailLines.AddRange(result.Logs);
        }

        if (detailLines.Count > 0)
        {
            DnsOperationResultDetailsText.Text = string.Join(Environment.NewLine, detailLines);
            DnsOperationResultDetailsText.Visibility = Visibility.Visible;
        }
        else
        {
            DnsOperationResultDetailsText.Text = "";
            DnsOperationResultDetailsText.Visibility = Visibility.Collapsed;
        }

        DnsOperationResultBorder.Visibility = Visibility.Visible;
        AccessibilityService.Announce(DnsOperationResultTitleText, result.Summary);
    }

    private async Task<bool> ConfirmDnsChangeAsync(string title, string body, string primaryButtonText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = body,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13
            },
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = LocalizationService.T("Отмена", "Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void SettingsEnableDohBtn_Click(object sender, RoutedEventArgs e)
    {
        var adapter = GetSelectedDnsAdapterSnapshot();
        if (adapter == null) return;

        string providerId = (SettingsDohProviderComboBox.SelectedItem as ComboBoxItem)?.Tag as string
                            ?? SettingsManager.Instance.SelectedDohProviderId;
        var provider = DnsProbeService.GetProvider(providerId);

        string backupNote = DnsProbeService.HasAdapterBackup(adapter.InterfaceGuid)
            ? LocalizationService.T("Ранее сохранённая резервная копия для этого адаптера будет сохранена без перезаписи.", "Existing backup for this adapter will be kept intact.")
            : LocalizationService.T("Текущие настройки IPv4 и IPv6 DNS будут автоматически сохранены в резервную копию.", "Current IPv4 and IPv6 DNS settings will be saved to backup automatically.");

        string body = LocalizationService.T(
            $"Будут изменены системные настройки DNS Windows только для выбранного адаптера:\n\n" +
            $"Адаптер: {adapter.Name} ({adapter.Description})\n" +
            $"Текущие IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Текущие IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"Новые настройки: {provider.PrimaryIp}, {provider.SecondaryIp} ({provider.TemplateUrl}, autoupgrade=yes, udpfallback=no)\n\n" +
            $"{backupNote}\n\nПродолжить?",
            $"Windows system DNS settings will be modified ONLY for the selected adapter:\n\n" +
            $"Adapter: {adapter.Name} ({adapter.Description})\n" +
            $"Current IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Current IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"New settings: {provider.PrimaryIp}, {provider.SecondaryIp} ({provider.TemplateUrl}, autoupgrade=yes, udpfallback=no)\n\n" +
            $"{backupNote}\n\nContinue?");

        if (!await ConfirmDnsChangeAsync(
                LocalizationService.T("Изменение системного DNS и DoH", "Modify system DNS and DoH"),
                body,
                LocalizationService.T("Применить DoH", "Apply DoH")))
        {
            return;
        }

        SetDnsControlsBusy(true);
        try
        {
            var result = await DnsProbeService.EnableWindowsDohAsync(provider.Id, adapter.InterfaceGuid);
            RefreshDnsAdaptersAndState(selectProviderFromSettings: false);
            ShowDnsOperationResult(result);
        }
        finally
        {
            SetDnsControlsBusy(false);
            UpdateSelectedDnsAdapterReadback();
        }
    }

    private async void SettingsRestoreDnsBtn_Click(object sender, RoutedEventArgs e)
    {
        var adapter = GetSelectedDnsAdapterSnapshot();
        if (adapter == null) return;

        var backup = DnsProbeService.GetAdapterBackup(adapter.InterfaceGuid);
        if (backup == null) return;

        string body = LocalizationService.T(
            $"Будут восстановлены сохранённые настройки DNS для выбранного адаптера:\n\n" +
            $"Адаптер: {adapter.Name} ({adapter.Description})\n" +
            $"Текущие IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Текущие IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"Будет возвращено:\nIPv4: {backup.FormatIpv4Summary()}\nIPv6: {backup.FormatIpv6Summary()}\n\nПродолжить?",
            $"Saved DNS settings will be restored ONLY for the selected adapter:\n\n" +
            $"Adapter: {adapter.Name} ({adapter.Description})\n" +
            $"Current IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Current IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"Will restore:\nIPv4: {backup.FormatIpv4Summary()}\nIPv6: {backup.FormatIpv6Summary()}\n\nContinue?");

        if (!await ConfirmDnsChangeAsync(
                LocalizationService.T("Возврат предыдущих настроек DNS", "Restore previous DNS settings"),
                body,
                LocalizationService.T("Восстановить", "Restore")))
        {
            return;
        }

        SetDnsControlsBusy(true);
        try
        {
            var result = await DnsProbeService.RestorePreviousDnsAsync(adapter.InterfaceGuid);
            RefreshDnsAdaptersAndState(selectProviderFromSettings: false);
            ShowDnsOperationResult(result);
        }
        finally
        {
            SetDnsControlsBusy(false);
            UpdateSelectedDnsAdapterReadback();
        }
    }

    private async void SettingsResetDhcpBtn_Click(object sender, RoutedEventArgs e)
    {
        var adapter = GetSelectedDnsAdapterSnapshot();
        if (adapter == null) return;

        string body = LocalizationService.T(
            $"Настройки DNS будут сброшены на автоматические (DHCP) только для выбранного адаптера:\n\n" +
            $"Адаптер: {adapter.Name} ({adapter.Description})\n" +
            $"Текущие IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Текущие IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"Исходные настройки сохраняются в резервную копию (если её ещё нет).\n\nПродолжить?",
            $"DNS settings will be reset to automatic (DHCP) ONLY for the selected adapter:\n\n" +
            $"Adapter: {adapter.Name} ({adapter.Description})\n" +
            $"Current IPv4 DNS: {adapter.FormatIpv4Summary()}\n" +
            $"Current IPv6 DNS: {adapter.FormatIpv6Summary()}\n\n" +
            $"Original settings are backed up automatically (if not already saved).\n\nContinue?");

        if (!await ConfirmDnsChangeAsync(
                LocalizationService.T("Сброс DNS на DHCP", "Reset DNS to DHCP"),
                body,
                LocalizationService.T("Сбросить в DHCP", "Reset to DHCP")))
        {
            return;
        }

        SetDnsControlsBusy(true);
        try
        {
            var result = await DnsProbeService.ResetDnsToDhcpAsync(adapter.InterfaceGuid);
            RefreshDnsAdaptersAndState(selectProviderFromSettings: false);
            ShowDnsOperationResult(result);
        }
        finally
        {
            SetDnsControlsBusy(false);
            UpdateSelectedDnsAdapterReadback();
        }
    }
}
