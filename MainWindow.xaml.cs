using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using ZapretMirrlyGUI.Pages;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI;

public sealed partial class MainWindow : Window
{
    private bool _isPaneExpandedByLogo;
    private string _currentTag = "dashboard";
    private string _lastChangelogMarkdown = "";
    private PendingListsMigrationInfo? _pendingMigrationInfo;
    private bool _isApplyingMigration = false;
    private GuiUpdateResult? _deferredUpdateResult;
    private System.Collections.Generic.List<StartupConflictItem> _pendingStartupConflicts = new();
    private System.Collections.ObjectModel.ObservableCollection<StartupConflictDisplayItem> _conflictDisplayItems = new();
    private bool _isResolvingConflicts = false;
    private bool _isConflictsPartialFailureMode = false;
    private bool _isUpdatingConflictButtons = false;
    private bool _conflictsCheckDone = false;
    private bool _migrationCheckDone = false;
    private bool _startupFlowStarted = false;
    private bool _isExiting = false;
    private bool _isHotKeyActionRunning = false;
    private readonly bool _startedHidden;
    private bool _hasActivatedOnce;
    private uint _restoreWindowMsg;
    private bool _dpiAutoConnectAttempted;
    private bool _autostartOnboardingChecked;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", CharSet = CharSet.Auto, EntryPoint = "SetWindowSubclass")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc callback, uint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", CharSet = CharSet.Auto, EntryPoint = "DefSubclassProc")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private SubclassProc? _subclassProc;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    private const uint WDA_NONE = 0x00000000;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr pChangeFilterStruct);
    private const uint MSGFLT_ALLOW = 1;

    public MainWindow(bool startHidden = false)
    {
        _startedHidden = startHidden;
        InitializeComponent();
        ApplyThemeSettings();
        ApplyBackdropSettings();
        ApplyTrayIconSettings();
        RootFrame.Navigated += (_, _) =>
        {
            if (RootFrame.Content is DependencyObject page)
                LocalizationService.ApplyToTree(page);
        };
        ApplyLanguageSettings();

        AppWindow.Title = "Zapret Mirrly GUI";

        var assetsPath = AssetsExtractor.GetAssetsPath();
        var iconPath = Path.Combine(assetsPath, "AppIcon.ico");
        if (!File.Exists(iconPath))
            iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        var logoPath = Path.Combine(assetsPath, "SidebarLogoNav.png");
        if (!File.Exists(logoPath))
            logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SidebarLogoNav.png");
        if (File.Exists(logoPath))
            SidebarLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(logoPath));

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        uint dpi = GetDpiForWindow(hWnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(
            (int)Math.Round(1280 * scale),
            (int)Math.Round(760 * scale)));

        _subclassProc = new SubclassProc(WindowSubclassCallback);
        SetWindowSubclass(hWnd, _subclassProc, 1, IntPtr.Zero);

        SetWindowDisplayAffinity(hWnd, WDA_NONE);
        InitializeTrayIcon(hWnd);

        _restoreWindowMsg = RegisterWindowMessage(Program.RestoreWindowMessageName);
        if (_restoreWindowMsg != 0)
        {
            try { ChangeWindowMessageFilterEx(hWnd, _restoreWindowMsg, MSGFLT_ALLOW, IntPtr.Zero); }
        catch (Exception ex) { AppLogger.Warn("MainWindow", "ChangeWindowMessageFilterEx не удалось", ex); }
        }
        if (_startedHidden)
        {
            try { AppWindow.Hide(); }
        catch (Exception ex) { AppLogger.Warn("MainWindow", "Не удалось скрыть окно при запуске в трей", ex); }
        }

        AppWindow.Closing += AppWindow_Closing;

        var hkResult = HotKeyService.RegisterFromSettings(hWnd, SettingsManager.Instance);
        HotKeyService.OnToggleDpiHotKeyPressed += () => DispatcherQueue.TryEnqueue(ToggleDpiFromHotKey);
        HotKeyService.OnToggleTgHotKeyPressed += () => DispatcherQueue.TryEnqueue(ToggleTgFromHotKey);
        HotKeyService.OnToggleAllHotKeyPressed += () => DispatcherQueue.TryEnqueue(ToggleAllFromHotKey);
        if (hkResult.Conflicts.Count > 0)
        {
            System.Diagnostics.Debug.WriteLine($"[HotKeyService] Conflicts: {string.Join(", ", hkResult.Conflicts)}");
        }

        NetworkMonitorService.StartMonitoring();
        NetworkMonitorService.OnNetworkConnecting += msg =>
            DispatcherQueue.TryEnqueue(() => OverlayNotificationWindow.ShowConnectingToast(msg));
        NetworkMonitorService.OnNetworkResult += (dpiSuccess, tgSuccess, dpiPingText, tgPingText) =>
            DispatcherQueue.TryEnqueue(() => OverlayNotificationWindow.ShowNetworkToast(dpiSuccess, tgSuccess, dpiPingText, tgPingText));

        RootNavigationView.SelectedItem = DashboardItem;
        NavigateTo("dashboard");

        HideUpdateOverlayStoryboard.Completed += (s, e) =>
        {
            UpdateNotificationOverlay.Visibility = Visibility.Collapsed;
        };

        HideListsMigrationStoryboard.Completed += (s, e) =>
        {
            ListsMigrationOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            ShowNextPendingStartupOverlay();
        };

        HideAutostartOnboardingStoryboard.Completed += (s, e) =>
        {
            AutostartOnboardingOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            ShowNextPendingStartupOverlay();
        };

        HideStartupConflictsStoryboard.Completed += (s, e) =>
        {
            StartupConflictsOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            TryAutoConnectDpiBypassIfEnabled();
            ShowNextPendingStartupOverlay();
        };

        HideAdminRequiredStoryboard.Completed += (s, e) =>
        {
            AdminRequiredOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            StartPostAdminStartupFlow();
        };

        StartupConflictsItemsControl.ItemsSource = _conflictDisplayItems;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!Program.IsAdministrator())
            {
                ShowAdminRequiredModal();
            }
            else
            {
                StartPostAdminStartupFlow();
            }
        });

        if (SettingsManager.Instance.TgWsProxyEnabled && SettingsManager.Instance.TgWsProxyAutoStart)
        {
            _ = TgWsProxyService.StartProxyAsync();
        }
    }

    private IntPtr WindowSubclassCallback(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == HotKeyService.WM_HOTKEY && HotKeyService.ProcessWndProcMessage(uMsg, wParam))
            return IntPtr.Zero;

        if (uMsg == 0x0024) // WM_GETMINMAXINFO
        {
            uint dpi = GetDpiForWindow(hWnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var mmi = (MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(MINMAXINFO))!;
            mmi.ptMinTrackSize.x = (int)Math.Round(1080 * scale);
            mmi.ptMinTrackSize.y = (int)Math.Round(640 * scale);
            Marshal.StructureToPtr(mmi, lParam, false);
            return IntPtr.Zero;
        }

        if (uMsg == WM_SIZE && wParam.ToInt32() == SIZE_MINIMIZED && SettingsManager.Instance.MinimizeToTrayOnMinimize)
        {
            AppWindow.Hide();
            return IntPtr.Zero;
        }

        if (uMsg == WM_SETTINGCHANGE && SettingsManager.Instance.MonochromeTrayIcon)
        {
            ApplyTrayIconSettings();
        }

        if (_restoreWindowMsg != 0 && uMsg == _restoreWindowMsg && !_isExiting)
        {
            RestoreWindow();
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMsg != 0 && uMsg == _taskbarCreatedMsg && _nid.hWnd != IntPtr.Zero)
        {
            if (_trayIconHandle == IntPtr.Zero)
                _trayIconHandle = LoadTrayIconHandle(GetTargetTrayIconFileName());
            _nid.hIcon = _trayIconHandle;
            Shell_NotifyIcon(NIM_ADD, ref _nid);
            return IntPtr.Zero;
        }

        if (uMsg == TRAY_CALLBACK_MSG)
        {
            if (_isExiting)
                return IntPtr.Zero;

            int subMsg = lParam.ToInt32();
            if (subMsg == WM_LBUTTONUP || subMsg == WM_LBUTTONDBLCLK)
            {
                ShowTrayWindow(false);
                return IntPtr.Zero;
            }
            if (subMsg == WM_RBUTTONUP)
            {
                ShowTrayWindow(true);
                return IntPtr.Zero;
            }
        }

        if (uMsg == WM_COMMAND)
        {
            int commandId = wParam.ToInt32();
            if (commandId == 1001)
            {
                if (!_isExiting)
                    RestoreWindow();
                return IntPtr.Zero;
            }
            if (commandId == 1002)
            {
                ExitAppPublic();
                return IntPtr.Zero;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private async void ToggleDpiFromHotKey()
    {
        if (_isExiting || _isHotKeyActionRunning) return;
        _isHotKeyActionRunning = true;
        try
        {
            await Task.Run(() =>
            {
                if (ZapretService.IsRunning)
                    ZapretService.StopBypass();
                else
                    ZapretService.StartBypass(SettingsManager.Instance.LastSelectedPreset, PresetManager.GetGameFilterConfig().Mode);
            });

            if (_isExiting) return;
            string label = string.IsNullOrEmpty(HotKeyService.ActiveDpiLabel) ? "HotKey" : $"HotKey: {HotKeyService.ActiveDpiLabel}";
            OverlayNotificationWindow.ShowToast(ZapretService.IsRunning, TgWsProxyService.IsRunning, label);
        }
        finally
        {
            _isHotKeyActionRunning = false;
        }
    }

    private async void ToggleTgFromHotKey()
    {
        if (_isExiting || _isHotKeyActionRunning) return;
        _isHotKeyActionRunning = true;
        try
        {
            if (TgWsProxyService.IsRunning)
                await TgWsProxyService.StopProxyAsync();
            else
                await TgWsProxyService.StartProxyAsync();

            if (_isExiting) return;
            string label = string.IsNullOrEmpty(HotKeyService.ActiveTgLabel) ? "HotKey" : $"HotKey: {HotKeyService.ActiveTgLabel}";
            OverlayNotificationWindow.ShowToast(ZapretService.IsRunning, TgWsProxyService.IsRunning, label);
        }
        finally
        {
            _isHotKeyActionRunning = false;
        }
    }

    private async void ToggleAllFromHotKey()
    {
        if (_isExiting || _isHotKeyActionRunning) return;
        _isHotKeyActionRunning = true;
        try
        {
            if (ZapretService.IsRunning || TgWsProxyService.IsRunning)
            {
                await Task.Run(() => ZapretService.StopBypass());
                await TgWsProxyService.StopProxyAsync();
            }
            else
            {
                await Task.Run(() => ZapretService.StartBypass(SettingsManager.Instance.LastSelectedPreset, PresetManager.GetGameFilterConfig().Mode));
                await TgWsProxyService.StartProxyAsync();
            }

            if (_isExiting) return;
            string label = string.IsNullOrEmpty(HotKeyService.ActiveAllLabel) ? "HotKey" : $"HotKey: {HotKeyService.ActiveAllLabel}";
            OverlayNotificationWindow.ShowToast(ZapretService.IsRunning, TgWsProxyService.IsRunning, label);
        }
        finally
        {
            _isHotKeyActionRunning = false;
        }
    }

    private void RootNavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is not string tag) return;

        if (string.Equals(tag, "paneToggle", StringComparison.OrdinalIgnoreCase))
        {
            _isPaneExpandedByLogo = !_isPaneExpandedByLogo;
            RootNavigationView.IsPaneOpen = _isPaneExpandedByLogo;
        }
        else if (string.Equals(tag, "update_status", StringComparison.OrdinalIgnoreCase))
        {
            UpdateStatusItem_Tapped();
        }
    }

    private void RootNavigationView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is string tag)
            NavigateTo(tag);
    }

    private void NavigateTo(string tag, object? parameter = null)
    {
        if (string.Equals(tag, "paneToggle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tag, "update_status", StringComparison.OrdinalIgnoreCase))
            return;

        var targetPage = tag switch
        {
            "dashboard" => typeof(DashboardPage),
            "settings" => typeof(SettingsPage),
            "lists" => typeof(ListsPage),
            "diagnostics" => typeof(DiagnosticsPage),
            "tgwsproxy" => typeof(TgWsProxyPage),
            "support" => typeof(SupportPage),
            _ => typeof(DashboardPage)
        };

        NavigationViewItem? navItem = tag switch
        {
            "dashboard" => DashboardItem,
            "settings" => SettingsItem,
            "lists" => ListsItem,
            "diagnostics" => DiagnosticsItem,
            "tgwsproxy" => TgWsProxyItem,
            "support" => SupportItem,
            _ => null
        };
        if (navItem != null && !ReferenceEquals(RootNavigationView.SelectedItem, navItem))
            RootNavigationView.SelectedItem = navItem;

        if (RootFrame.CurrentSourcePageType != targetPage)
        {
            _currentTag = tag;
            RootFrame.Navigate(targetPage, parameter, new EntranceNavigationTransitionInfo());
        }
        else if (parameter != null && RootFrame.Content is Page page)
        {
            if (page is DiagnosticsPage diagPage && parameter.ToString() == "start")
                diagPage.TriggerAutoStart();
        }
    }

    // --- Win32 System Tray & Window control API ---
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int NIM_ADD = 0x00000000;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIM_DELETE = 0x00000002;
    private const int NIF_MESSAGE = 0x00000001;
    private const int NIF_ICON = 0x00000002;
    private const int NIF_TIP = 0x00000004;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int SW_RESTORE = 9;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const int SIZE_MINIMIZED = 1;
    private const int WM_APP = 0x8000;
    private const int TRAY_CALLBACK_MSG = WM_APP + 100;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_COMMAND = 0x0111;

    private NOTIFYICONDATA _nid;
    private IntPtr _trayIconHandle = IntPtr.Zero;
    private string _activeTrayIconFile = "";
    private uint _taskbarCreatedMsg;
    private TrayWindow? _trayWindow;

    private static bool IsWindowsTaskbarLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int val)
                return val == 1;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("MainWindow", "Не удалось прочитать SystemUsesLightTheme из реестра", ex);
        }
        return false;
    }

    private static string GetTargetTrayIconFileName()
    {
        if (!SettingsManager.Instance.MonochromeTrayIcon)
            return "AppIcon.ico";

        return IsWindowsTaskbarLight() ? "AppIconMonoDark.ico" : "AppIconMonoLight.ico";
    }

    private static IntPtr LoadTrayIconHandle(string iconFileName)
    {
        var assetsPath = AssetsExtractor.GetAssetsPath();
        var iconPath = Path.Combine(assetsPath, iconFileName);
        if (!File.Exists(iconPath))
            iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", iconFileName);
        if (!File.Exists(iconPath) && !string.Equals(iconFileName, "AppIcon.ico", StringComparison.OrdinalIgnoreCase))
        {
            iconPath = Path.Combine(assetsPath, "AppIcon.ico");
            if (!File.Exists(iconPath))
                iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        }

        if (!File.Exists(iconPath))
            return IntPtr.Zero;

        int cx = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        int cy = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
        return LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
    }

    private void InitializeTrayIcon(IntPtr hWnd)
    {
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        string iconFile = GetTargetTrayIconFileName();
        IntPtr hIcon = LoadTrayIconHandle(iconFile);
        _trayIconHandle = hIcon;
        _activeTrayIconFile = iconFile;

        _nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hWnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = TRAY_CALLBACK_MSG,
            hIcon = hIcon,
            szTip = "Zapret Mirrly GUI"
        };

        Shell_NotifyIcon(NIM_ADD, ref _nid);
    }

    public void ApplyTrayIconSettings()
    {
        if (_nid.hWnd == IntPtr.Zero) return;

        string targetFile = GetTargetTrayIconFileName();
        if (string.Equals(targetFile, _activeTrayIconFile, StringComparison.OrdinalIgnoreCase) && _trayIconHandle != IntPtr.Zero)
            return;

        IntPtr newHandle = LoadTrayIconHandle(targetFile);
        if (newHandle == IntPtr.Zero) return;

        IntPtr oldHandle = _trayIconHandle;
        _trayIconHandle = newHandle;
        _activeTrayIconFile = targetFile;
        _nid.hIcon = newHandle;
        _nid.uFlags = NIF_ICON;
        Shell_NotifyIcon(NIM_MODIFY, ref _nid);
        _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;

        if (oldHandle != IntPtr.Zero && oldHandle != newHandle)
            DestroyIcon(oldHandle);
    }

    private void RemoveTrayIcon()
    {
        if (_nid.hWnd != IntPtr.Zero)
        {
            Shell_NotifyIcon(NIM_DELETE, ref _nid);
            _nid.hWnd = IntPtr.Zero;
        }
        if (_trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
    }

    private bool IsWindowVisibleSafe()
    {
        try { return AppWindow.IsVisible; }
        catch (Exception ex)
        {
            AppLogger.Debug("MainWindow", "AppWindow.IsVisible check failed", ex);
            return false;
        }
    }

    public void ShowAndActivateFirstTime()
    {
        if (_hasActivatedOnce) return;
        _hasActivatedOnce = true;
        this.Activate();
    }

    private void RestoreWindow()
    {
        if (!_hasActivatedOnce)
        {
            _hasActivatedOnce = true;
            this.Activate();
        }
        AppWindow.Show();
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ShowWindow(hWnd, SW_RESTORE);
        SetForegroundWindow(hWnd);
        ShowNextPendingStartupOverlay();
    }

    private void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_isExiting)
        {
            args.Cancel = true;
            return;
        }

        if (SettingsManager.Instance.MinimizeToTrayOnClose)
        {
            args.Cancel = true;
            AppWindow.Hide();
            return;
        }

        args.Cancel = true;
        _ = ShutdownAndExitAsync(stopBypassAndDrivers: true);
    }

    public void ShowTrayWindow(bool isMenuMode)
    {
        if (_isExiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExiting) return;
            if (_trayWindow == null)
            {
                _trayWindow = new TrayWindow(this);
                _trayWindow.Closed += (s, e) => _trayWindow = null;
            }
            _trayWindow.ShowAndPosition(isMenuMode);
        });
    }

    public void RestoreWindowPublic() => RestoreWindow();
    public void NavigateToPublic(string tag, object? parameter = null) => NavigateTo(tag, parameter);

    public void ApplyLanguageSettings()
    {
        LocalizationService.ApplyToTree(RootGrid);

        if (RootFrame.Content is DependencyObject page)
            LocalizationService.ApplyToTree(page);

        LocalizationService.ApplyToTree(ListsMigrationOverlay);
        if (ListsMigrationOverlay.Visibility == Visibility.Visible && _pendingMigrationInfo != null)
            PopulateListsMigrationTexts(_pendingMigrationInfo);

        if (AdminRequiredOverlay.Visibility == Visibility.Visible)
            PopulateAdminRequiredTexts();

        if (AutostartOnboardingOverlay.Visibility == Visibility.Visible)
            PopulateAutostartOnboardingTexts();

        if (StartupConflictsOverlay.Visibility == Visibility.Visible)
            PopulateStartupConflictsTexts();

        if (AppUpdateService.LastCheckResult != null)
        {
            UpdateSidebarStatus(AppUpdateService.LastCheckResult);
        }
        else
        {
            UpdateSidebarUncheckedStatus();
        }

        _trayWindow?.ApplyLanguage();
        LocalizationService.NotifyLanguageChanged();
    }

    public HotKeyRegistrationResult ApplyHotKeySettings()
    {
        return HotKeyService.ReapplyCurrentSettings(SettingsManager.Instance);
    }

    public void ExitAppPublic()
    {
        _ = ShutdownAndExitAsync(stopBypassAndDrivers: true);
    }

    private void UpdateShutdownUi(string title, string detail, bool isComplete)
    {
        bool showInMainWindow = false;
        try { showInMainWindow = AppWindow.IsVisible; }
        catch (Exception ex) { AppLogger.Debug("MainWindow", "AppWindow.IsVisible check failed during shutdown", ex); }

        if (showInMainWindow)
        {
            ShutdownOverlay.Visibility = Visibility.Visible;
            UpdateRootNavEnabled();
            ShutdownTitleText.Text = title;
            ShutdownDetailText.Text = detail;
            ShutdownDetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;

            if (isComplete)
            {
                ShutdownProgressRing.IsActive = false;
                ShutdownProgressRing.Visibility = Visibility.Collapsed;
                ShutdownCompleteIcon.Visibility = Visibility.Visible;
            }
            else
            {
                ShutdownCompleteIcon.Visibility = Visibility.Collapsed;
                ShutdownProgressRing.Visibility = Visibility.Visible;
                ShutdownProgressRing.IsActive = true;
            }
        }
        else
        {
            OverlayNotificationWindow.ShowShutdownToast(title, detail, isComplete);
        }
    }

    public async Task ShutdownAndExitAsync(bool stopBypassAndDrivers = true)
    {
        if (_isExiting) return;
        _isExiting = true;

        try
        {
            _trayWindow?.PrepareForShutdown();

            string title = LocalizationService.T("Завершение работы...", "Shutting down...");
            bool hasZapretToStop = stopBypassAndDrivers && (
                ZapretService.IsRunning ||
                ZapretService.IsAnyZapretProcessRunning() ||
                ZapretService.IsAnyWinDivertActive());
            bool hasProxyToStop = TgWsProxyService.IsRunning;

            if (hasZapretToStop)
            {
                UpdateShutdownUi(
                    title,
                    LocalizationService.T(
                        "Остановка процесса winws2.exe и драйвера WinDivert...",
                        "Stopping winws2.exe and WinDivert driver..."),
                    isComplete: false);
            }
            else if (hasProxyToStop)
            {
                UpdateShutdownUi(
                    title,
                    LocalizationService.T(
                        "Остановка служб Zapret Mirrly GUI...",
                        "Stopping Zapret Mirrly GUI services..."),
                    isComplete: false);
            }

            if (stopBypassAndDrivers)
                ZapretService.BeginShutdown();

            HotKeyService.UnregisterGlobalHotKeys();
            NetworkMonitorService.StopMonitoring();

            bool showedZapretDone = false;
            if (stopBypassAndDrivers)
            {
                var stopResult = await Task.Run(() => ZapretService.StopBypass(
                    unloadWinDivert: true,
                    onProgress: msg => DispatcherQueue.TryEnqueue(() => UpdateShutdownUi(title, msg, isComplete: false))));

                if (stopResult.HadLocalProcess || stopResult.KilledOrphans || stopResult.WinDivertWasActive)
                {
                    showedZapretDone = true;
                    string doneDetail = stopResult.RemainingDriverStatus != null
                        ? LocalizationService.T(
                            $"Процесс zapret остановлен, но WinDivert активен ({stopResult.RemainingDriverStatus}).",
                            $"zapret process stopped, but WinDivert is still active ({stopResult.RemainingDriverStatus}).")
                        : stopResult.ManagedServiceStillRunning
                            ? LocalizationService.T(
                                "Локальные процессы остановлены. Служба Windows zapret остаётся активной.",
                                "Local processes stopped. Windows zapret service remains running.")
                            : stopResult.WinDivertWasActive
                                ? LocalizationService.T(
                                    "Драйвер WinDivert остановлен. Процесс zapret завершён.",
                                    "WinDivert driver stopped. zapret process finished.")
                                : LocalizationService.T(
                                    "Процесс zapret завершён.",
                                    "zapret process finished.");

                    UpdateShutdownUi(
                        LocalizationService.T("Завершение zapret", "zapret shutdown"),
                        doneDetail,
                        isComplete: stopResult.RemainingDriverStatus == null);
                    await Task.Delay(550);
                }
            }

            if (TgWsProxyService.IsRunning)
            {
                UpdateShutdownUi(
                    title,
                    LocalizationService.T(
                        "Остановка Telegram-прокси (mirrlyengine)...",
                        "Stopping Telegram proxy (mirrlyengine)..."),
                    isComplete: false);
                await Task.Run(() => TgWsProxyService.StopProxy(persistDisabled: false));
                hasProxyToStop = true;
            }

            if (showedZapretDone || hasProxyToStop)
            {
                UpdateShutdownUi(
                    LocalizationService.T("Завершение работы", "Shutdown complete"),
                    LocalizationService.T(
                        "Все процессы Zapret Mirrly GUI остановлены.",
                        "All Zapret Mirrly GUI processes stopped."),
                    isComplete: true);
                await Task.Delay(350);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.ShutdownAndExitAsync", ex);
        }
        finally
        {
            RemoveTrayIcon();
            OverlayNotificationWindow.CloseToastWindow();
            if (_trayWindow != null)
            {
                try { _trayWindow.Close(); }
                catch (Exception ex) { AppLogger.Debug("MainWindow", "_trayWindow.Close failed during exit", ex); }
                _trayWindow = null;
            }
            Program.ReleaseSingleInstanceMutex();
            Environment.Exit(0);
        }
    }

    // ── GUI Update & Changelog Modal ─────────────────────────────────────────
    private string _currentDownloadUrl = "";
    private string _latestVersionTag = "";

    private async Task CheckForGUIUpdatesOnStartupAsync()
    {
        if (!SettingsManager.Instance.AutoCheckGuiUpdates)
        {
            ZapretService.Log("[UPDATER] Автопроверка обновлений GUI отключена в настройках; сетевой запрос к GitHub не выполнялся.");
            UpdateSidebarUncheckedStatus();
            _trayWindow?.UpdateTrayUpdateStatus();
            return;
        }

        var result = await AppUpdateService.CheckForGuiUpdatesAsync(SettingsManager.Instance.UpdateChannel);
        UpdateSidebarStatus(result);
        _trayWindow?.UpdateTrayUpdateStatus();

        if (!result.IsError && result.UpdateAvailable)
        {
            if (SettingsManager.Instance.SkippedGuiVersion == result.LatestVersion)
            {
                var timePassed = DateTime.UtcNow - SettingsManager.Instance.SkippedGuiVersionTime;
                if (timePassed.TotalDays < 7)
                    return;
            }

            if (IsAnyBlockingStartupOverlayVisible() || !_migrationCheckDone || !_conflictsCheckDone || (_startedHidden && !IsWindowVisibleSafe()))
            {
                _deferredUpdateResult = result;
                return;
            }

            ShowUpdateModal(result);
        }
    }

    public void RefreshTrayUpdateStatus() => _trayWindow?.UpdateTrayUpdateStatus();

    public void UpdateSidebarUncheckedStatus()
    {
        if (UpdateStatusItem == null) return;

        UpdateStatusIcon.Glyph = "\uE946";
        UpdateStatusIcon.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
        UpdateStatusItem.Content = LocalizationService.T(
            $"Версия v{AppUpdateService.CurrentGuiVersion}",
            $"Version v{AppUpdateService.CurrentGuiVersion}");

        if (UpdateTooltipIcon != null)
        {
            UpdateTooltipIcon.Glyph = "\uE946";
            UpdateTooltipIcon.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
        }
        if (UpdateTooltipTitle != null)
        {
            UpdateTooltipTitle.Text = LocalizationService.T(
                $"Версия v{AppUpdateService.CurrentGuiVersion}",
                $"Version v{AppUpdateService.CurrentGuiVersion}");
        }
        if (UpdateTooltipDesc != null)
        {
            UpdateTooltipDesc.Text = !SettingsManager.Instance.AutoCheckGuiUpdates
                ? LocalizationService.T(
                    "Автопроверка обновлений отключена.",
                    "Automatic update checks are disabled.")
                : LocalizationService.T(
                    $"Установлена версия Zapret Mirrly GUI v{AppUpdateService.CurrentGuiVersion}.",
                    $"Zapret Mirrly GUI v{AppUpdateService.CurrentGuiVersion} is installed.");
        }
    }

    public void UpdateSidebarStatus(GuiUpdateResult result)
    {
        if (result == null) return;

        if (result.IsError)
        {
            UpdateStatusIcon.Glyph = "\uE783";
            UpdateStatusIcon.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
            UpdateStatusItem.Content = LocalizationService.T("Ошибка проверки", "Update check failed");

            UpdateTooltipIcon.Glyph = "\uE783";
            UpdateTooltipIcon.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
            UpdateTooltipTitle.Text = LocalizationService.T("Ошибка проверки обновлений", "Update check failed");
            UpdateTooltipDesc.Text = !string.IsNullOrWhiteSpace(result.StatusText)
                ? result.StatusText
                : result.ErrorMessage;
        }
        else if (result.UpdateAvailable)
        {
            UpdateStatusIcon.Glyph = "\uE896";
            UpdateStatusIcon.Foreground = ThemeTokens.GetBrush("StatusWarningBrush");
            UpdateStatusItem.Content = LocalizationService.T("Доступно обновление", "Update available");

            UpdateTooltipIcon.Glyph = "\uE896";
            UpdateTooltipIcon.Foreground = ThemeTokens.GetBrush("StatusWarningBrush");
            UpdateTooltipTitle.Text = LocalizationService.T("Доступна новая версия", "New version available");
            UpdateTooltipDesc.Text = LocalizationService.T(
                $"Версия {result.LatestVersion} ({(result.IsPrerelease ? "Предрелиз" : "Релиз")}) готова к загрузке.",
                $"Version {result.LatestVersion} ({(result.IsPrerelease ? "Pre-release" : "Release")}) is ready to download.");
        }
        else
        {
            UpdateStatusIcon.Glyph = "\uE930";
            UpdateStatusIcon.Foreground = ThemeTokens.GetBrush("TextSecondaryBrush");
            UpdateStatusItem.Content = LocalizationService.T($"Версия v{AppUpdateService.CurrentGuiVersion}", $"Version v{AppUpdateService.CurrentGuiVersion}");

            UpdateTooltipIcon.Glyph = "\uE930";
            UpdateTooltipIcon.Foreground = ThemeTokens.GetBrush("StatusSuccessBrush");
            UpdateTooltipTitle.Text = LocalizationService.T("Приложение актуально", "Application is up to date");
            UpdateTooltipDesc.Text = !string.IsNullOrWhiteSpace(result.StatusText)
                ? result.StatusText
                : LocalizationService.T(
                    $"Установлена версия Zapret Mirrly GUI v{AppUpdateService.CurrentGuiVersion}.",
                    $"Zapret Mirrly GUI v{AppUpdateService.CurrentGuiVersion} is installed.");
        }
    }

    private void UpdateStatusItem_Tapped()
    {
        var result = AppUpdateService.LastCheckResult;
        if (result != null && !result.IsError && result.UpdateAvailable)
            ShowUpdateModal(result);
        else
            ShowCurrentVersionModal();
    }

    public void ShowUpdateModal(GuiUpdateResult update)
    {
        ShowVersionModal(
            versionTag: update.LatestVersion,
            title: LocalizationService.T("Доступно обновление", "Update available"),
            changelog: update.Changelog ?? "",
            isPrerelease: update.IsPrerelease,
            isNewUpdate: true,
            downloadUrl: update.DownloadUrl);
    }

    public void ShowCurrentVersionModal()
    {
        var changelog = AppUpdateService.LastCheckResult is { IsError: false } lastOk
            ? lastOk.Changelog
            : null;
        if (string.IsNullOrWhiteSpace(changelog))
        {
            changelog = LocalizationService.T(
                @"### Zapret Mirrly GUI v2.2.0

Изменения по сравнению с v2.1.5:
• **Автозапуск без UAC и первый запуск**:
  - Автозапуск перенесён в Планировщик заданий Windows (задача при входе с повышенными правами без запроса UAC).
  - Добавлено окно первичной настройки автозапуска, сворачивания в трей и автоподключения обхода.
• **DNS и DoH по выбранному адаптеру (#20–#23)**:
  - Настройка и сброс DNS/DoH выполняются только на выбранном адаптере с резервной копией, проверкой кода выхода команд и честной проверкой DoH.
• **Диагностика и тестирование стратегий (#24–#27)**:
  - Убрана подстановка фиктивного пинга 45 мс, унифицирован расчёт лучшей стратегии, добавлена блокировка параллельных запусков и строгая проверка HTTP-кодов.
• **Списки, ядро и устойчивость работы (#15–#19, #28, #38, #40)**:
  - Атомарное сохранение списков, изоляция ошибок чтения, блокировка редактора на время записи, безопасная очистка hosts, резервное копирование при переустановке, сохранение пользовательских .bat, проверка запуска службы и безопасный ввод/вывод процессов.
• **Обновления, приватность, логи и установщик (#12, #29–#37, #39, #41)**:
  - Отключение автопроверки обновлений реально блокирует сетевые запросы, ошибки отображаются явно, добавлены SemVer-каналы (`stable`/`prerelease`) и валидация ZIP-бэкапов.
  - Добавлен переключатель автоопределения провайдера (`AutoDetectIsp`) и структурированный журнал `AppLogger` вместо пустых блоков catch.
  - Установщик получил транзакционную установку с откатом, сохранение настроек автозапуска при обновлении и строгую деинсталляцию по манифесту.",
                @"### Zapret Mirrly GUI v2.2.0

Changes since v2.1.5:
• **UAC-free autostart and first-run onboarding**:
  - Logon autostart uses Windows Task Scheduler (`Highest` level, no UAC prompt).
  - Added first-run onboarding modal for autostart, tray mode, and bypass auto-connect.
• **Per-adapter DNS and DoH (#20–#23)**:
  - DNS/DoH changes target only the selected adapter with backup restore, strict command verification, and accurate DoH checks.
• **Diagnostics and strategy testing (#24–#27)**:
  - Removed hardcoded 45 ms ping fallback, unified strategy scoring, added a single-flight diagnostic lock, and enforced HTTP status checks.
• **Lists, core, and process hardening (#15–#19, #28, #38, #40)**:
  - Atomic list saves, load-error isolation, save-time editor lock, safe hosts cleanup, reinstall backup, custom `.bat` preservation, real service start verification, and safe process IO.
• **Updates, privacy, logging, and installer (#12, #29–#37, #39, #41)**:
  - Disabling auto-check suppresses network requests, update errors surface explicitly, added SemVer channels (`stable`/`prerelease`) and ZIP import validation.
  - Added `AutoDetectIsp` privacy toggle and structured `AppLogger` replacing silent catch blocks.
  - Added transactional installer staging/rollback, autostart preservation on upgrade, and strict manifest-only uninstall.");
        }

        ShowVersionModal(
            versionTag: AppUpdateService.CurrentGuiVersion,
            title: LocalizationService.T($"История версии v{AppUpdateService.CurrentGuiVersion}", $"Changelog v{AppUpdateService.CurrentGuiVersion}"),
            changelog: changelog,
            isPrerelease: false,
            isNewUpdate: false,
            downloadUrl: null);
    }

    public void ShowVersionModal(string versionTag, string title, string changelog, bool isPrerelease, bool isNewUpdate, string? downloadUrl)
    {
        _currentDownloadUrl = downloadUrl ?? "";
        _latestVersionTag = versionTag;
        _lastChangelogMarkdown = changelog ?? "";

        LocalizationService.ApplyToTree(UpdateNotificationOverlay);
        if (UpdateModalTitleText != null) UpdateModalTitleText.Text = title;
        if (UpdateTagNameText != null) UpdateTagNameText.Text = LocalizationService.T($"Версия {versionTag}", $"Version {versionTag}");
        PopulateRichTextBlockWithMarkdown(UpdateChangelogText, _lastChangelogMarkdown);

        if (isPrerelease)
        {
            if (UpdateStableBadge != null) UpdateStableBadge.Visibility = Visibility.Collapsed;
            if (UpdatePrereleaseBadge != null) UpdatePrereleaseBadge.Visibility = Visibility.Visible;
        }
        else
        {
            if (UpdateStableBadge != null) UpdateStableBadge.Visibility = Visibility.Visible;
            if (UpdatePrereleaseBadge != null) UpdatePrereleaseBadge.Visibility = Visibility.Collapsed;
        }

        if (isNewUpdate)
        {
            if (InstallUpdateButton != null) InstallUpdateButton.Visibility = Visibility.Visible;
            if (SkipVersionButton != null) SkipVersionButton.Visibility = Visibility.Visible;
            if (CloseUpdateOverlayButtonText != null) CloseUpdateOverlayButtonText.Text = LocalizationService.T("Позже", "Later");
        }
        else
        {
            if (InstallUpdateButton != null) InstallUpdateButton.Visibility = Visibility.Collapsed;
            if (SkipVersionButton != null) SkipVersionButton.Visibility = Visibility.Collapsed;
            if (CloseUpdateOverlayButtonText != null) CloseUpdateOverlayButtonText.Text = LocalizationService.T("Закрыть", "Close");
        }

        UpdateNotificationOverlay.Visibility = Visibility.Visible;
        if (AccessibilityService.AreAnimationsEnabled())
        {
            ShowUpdateOverlayStoryboard.Begin();
        }
        else
        {
            UpdateNotificationOverlay.Opacity = 1.0;
            UpdateCardScale.ScaleX = 1.0;
            UpdateCardScale.ScaleY = 1.0;
            UpdateCardTranslate.Y = 0;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            Control? focusTarget = (InstallUpdateButton != null && InstallUpdateButton.Visibility == Visibility.Visible)
                ? InstallUpdateButton
                : CloseUpdateOverlayButton;
            focusTarget?.Focus(FocusState.Programmatic);
        });
    }

    private void UpdateNotificationOverlay_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && UpdateNotificationOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            HideUpdateModal();
        }
    }

    private void HideUpdateModal()
    {
        if (AccessibilityService.AreAnimationsEnabled())
        {
            HideUpdateOverlayStoryboard.Begin();
        }
        else
        {
            UpdateNotificationOverlay.Opacity = 0.0;
            UpdateNotificationOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentDownloadUrl))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _currentDownloadUrl,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppLogger.Error("MainWindow", "Не удалось открыть ссылку обновления", ex);
            }
        }
        HideUpdateModal();
    }

    private void SkipVersion_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_latestVersionTag))
        {
            SettingsManager.Instance.SkippedGuiVersion = _latestVersionTag;
            SettingsManager.Instance.SkippedGuiVersionTime = DateTime.UtcNow;
            SettingsManager.Save();
        }
        HideUpdateModal();
    }

    private void CloseUpdateOverlay_Click(object sender, RoutedEventArgs e) => HideUpdateModal();

    // ── Upgrade Lists Migration Modal ────────────────────────────────────────

    private void ShowListsMigrationModal(PendingListsMigrationInfo info)
    {
        _pendingMigrationInfo = info;
        LocalizationService.ApplyToTree(ListsMigrationOverlay);
        PopulateListsMigrationTexts(info);

        KeepListsMigrationButton.IsEnabled = true;
        UpdateSystemListsMigrationButton.IsEnabled = true;
        ReplaceAllListsMigrationButton.IsEnabled = true;

        RootNavigationView.IsEnabled = false;
        ListsMigrationOverlay.Visibility = Visibility.Visible;

        if (AccessibilityService.AreAnimationsEnabled())
        {
            ShowListsMigrationStoryboard.Begin();
        }
        else
        {
            ListsMigrationOverlay.Opacity = 1.0;
            ListsMigrationCardScale.ScaleX = 1.0;
            ListsMigrationCardScale.ScaleY = 1.0;
            ListsMigrationCardTranslate.Y = 0;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            KeepListsMigrationButton?.Focus(FocusState.Programmatic);
        });
    }

    private void PopulateListsMigrationTexts(PendingListsMigrationInfo info)
    {
        string fromLabel = string.Equals(info.PreviousVersion, "previous", StringComparison.OrdinalIgnoreCase)
            ? LocalizationService.T("предыдущей версии", "previous version")
            : $"v{info.PreviousVersion}";

        ListsMigrationTitleText.Text = LocalizationService.T(
            "Обнаружено обновление программы",
            "Application update detected");
        ListsMigrationVersionText.Text = LocalizationService.T(
            $"Переход с {fromLabel} на v{info.CurrentVersion}",
            $"Upgraded from {fromLabel} to v{info.CurrentVersion}");
        ListsMigrationBadgeText.Text = LocalizationService.T("СПИСКИ", "LISTS");

        ListsMigrationSummaryText.Text = LocalizationService.T(
            "Ваши текущие файлы списков отличаются от файлов из новой версии. Выберите, как поступить со списками доменов и IP:",
            "Your current list files differ from the ones bundled with this update. Choose how to handle domain and IP lists:");

        var lines = new System.Collections.Generic.List<string>();
        if (info.DifferingSystemLists.Count > 0)
        {
            lines.Add(LocalizationService.T(
                $"Системные списки с отличиями ({info.DifferingSystemLists.Count}): {string.Join(", ", info.DifferingSystemLists)}",
                $"System lists with changes ({info.DifferingSystemLists.Count}): {string.Join(", ", info.DifferingSystemLists)}"));
        }
        if (info.ExistingUserLists.Count > 0)
        {
            lines.Add(LocalizationService.T(
                $"Пользовательские списки ({info.ExistingUserLists.Count}): {string.Join(", ", info.ExistingUserLists)}",
                $"User lists ({info.ExistingUserLists.Count}): {string.Join(", ", info.ExistingUserLists)}"));
        }
        if (lines.Count == 0)
        {
            lines.Add(info.TargetListsDirectory);
        }
        ListsMigrationFilesText.Text = string.Join(Environment.NewLine, lines);

        ListsMigrationBackupNoteText.Text = LocalizationService.T(
            "Перед обновлением или заменой предыдущие списки автоматически сохраняются в LocalAppData\\ZapretMirrlyGUI\\backups.",
            "Before updating or replacing, existing lists are backed up automatically to LocalAppData\\ZapretMirrlyGUI\\backups.");

        KeepListsMigrationButtonText.Text = LocalizationService.T(
            "Сохранить мои списки (рекомендуется)",
            "Keep my current lists (recommended)");
        UpdateSystemListsMigrationButtonText.Text = LocalizationService.T(
            "Обновить системные, оставить мои (*-user.txt)",
            "Update system lists, keep mine (*-user.txt)");
        ReplaceAllListsMigrationButtonText.Text = LocalizationService.T(
            "Заменить все на новые из обновления",
            "Replace all with lists from update");
    }

    private void HideListsMigrationModal()
    {
        if (AccessibilityService.AreAnimationsEnabled())
        {
            HideListsMigrationStoryboard.Begin();
        }
        else
        {
            ListsMigrationOverlay.Opacity = 0.0;
            ListsMigrationOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            ShowNextPendingStartupOverlay();
        }
    }

    // ── First-Run Autostart Onboarding Modal ─────────────────────────────────

    private void ShowAutostartOnboardingModal()
    {
        PopulateAutostartOnboardingTexts();
        AutostartOnboardingErrorText.Visibility = Visibility.Collapsed;
        AutostartOnboardingErrorText.Text = "";

        OnboardingRunAtStartupCheck.IsChecked = true;
        OnboardingStartMinimizedCheck.IsChecked = true;
        OnboardingAutoConnectDpiCheck.IsChecked = true;

        ApplyAutostartOnboardingButton.IsEnabled = true;
        DeclineAutostartOnboardingButton.IsEnabled = true;

        AutostartOnboardingOverlay.Visibility = Visibility.Visible;
        UpdateRootNavEnabled();

        if (AccessibilityService.AreAnimationsEnabled())
        {
            ShowAutostartOnboardingStoryboard.Begin();
        }
        else
        {
            AutostartOnboardingOverlay.Opacity = 1.0;
            AutostartOnboardingCardScale.ScaleX = 1.0;
            AutostartOnboardingCardScale.ScaleY = 1.0;
            AutostartOnboardingCardTranslate.Y = 0;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyAutostartOnboardingButton?.Focus(FocusState.Programmatic);
        });
    }

    private void PopulateAutostartOnboardingTexts()
    {
        AutostartOnboardingTitleText.Text = LocalizationService.T(
            "Автозапуск и фоновая работа",
            "Autostart and background mode");
        AutostartOnboardingSubtitleText.Text = LocalizationService.T(
            "По умолчанию автозапуск выключен. Выберите, как приложение должно работать после перезагрузки ПК.",
            "Autostart is disabled by default. Choose how the app should behave after PC reboot.");
        AutostartOnboardingBadgeText.Text = LocalizationService.T("ПЕРВЫЙ ЗАПУСК", "FIRST RUN");

        OnboardingRunAtStartupCheck.Content = LocalizationService.T(
            "Запускать вместе с Windows (через Планировщик, без UAC)",
            "Start with Windows (via Task Scheduler, no UAC)");
        OnboardingStartMinimizedCheck.Content = LocalizationService.T(
            "Запускать сразу свёрнутым в системный трей",
            "Start minimized to system tray");
        OnboardingAutoConnectDpiCheck.Content = LocalizationService.T(
            "Автоматически подключать DPI-обход при запуске",
            "Automatically connect DPI bypass on startup");

        AutostartOnboardingNoteText.Text = LocalizationService.T(
            "Параметры всегда можно изменить позже в разделе «Настройки -> Приложение».",
            "You can change these options anytime later in Settings -> Application.");
        ApplyAutostartOnboardingButtonText.Text = LocalizationService.T(
            "Применить выбранное",
            "Apply selected");
        DeclineAutostartOnboardingButtonText.Text = LocalizationService.T(
            "Оставить выключенным",
            "Keep disabled");
    }

    private void HideAutostartOnboardingModal()
    {
        if (AccessibilityService.AreAnimationsEnabled())
        {
            HideAutostartOnboardingStoryboard.Begin();
        }
        else
        {
            AutostartOnboardingOverlay.Opacity = 0.0;
            AutostartOnboardingOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            ShowNextPendingStartupOverlay();
        }
    }

    private void ApplyAutostartOnboarding_Click(object sender, RoutedEventArgs e)
    {
        bool enableStartup = OnboardingRunAtStartupCheck.IsChecked == true;
        bool startMinimized = OnboardingStartMinimizedCheck.IsChecked == true;
        bool autoConnectDpi = OnboardingAutoConnectDpiCheck.IsChecked == true;

        AutostartOnboardingErrorText.Visibility = Visibility.Collapsed;
        AutostartOnboardingErrorText.Text = "";

        if (!WindowsAutostartManager.TrySetAutostart(Environment.ProcessPath, enableStartup, out var autostartError) && enableStartup)
        {
            AutostartOnboardingErrorText.Text = LocalizationService.T(
                $"Не удалось зарегистрировать автозапуск: {autostartError}. Запустите приложение от имени администратора или настройте позже.",
                $"Failed to register autostart: {autostartError}. Run the app as Administrator or configure it later.");
            AutostartOnboardingErrorText.Visibility = Visibility.Visible;
            AccessibilityService.Announce(AutostartOnboardingErrorText, AutostartOnboardingErrorText.Text);
            return;
        }

        SettingsManager.Instance.StartMinimizedToTray = startMinimized;
        SettingsManager.Instance.AutoConnectBypassOnStart = autoConnectDpi;
        SettingsManager.Instance.AutostartOnboardingCompleted = true;
        SettingsManager.Save();

        if (RootFrame.Content is SettingsPage sp)
            sp.RefreshAutostartTogglesFromState();

        HideAutostartOnboardingModal();

        if (autoConnectDpi)
            TryAutoConnectDpiBypassIfEnabled();
    }

    private void DeclineAutostartOnboarding_Click(object sender, RoutedEventArgs e)
    {
        SettingsManager.Instance.AutostartOnboardingCompleted = true;
        SettingsManager.Save();
        HideAutostartOnboardingModal();
    }

    private void AutostartOnboardingOverlay_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && AutostartOnboardingOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            DeclineAutostartOnboarding_Click(sender, e);
        }
    }

    // ── Startup Orchestration, Admin Required & Conflict Overlays ────────────

    private bool IsAnyBlockingStartupOverlayVisible()
    {
        return AdminRequiredOverlay.Visibility == Visibility.Visible ||
               ListsMigrationOverlay.Visibility == Visibility.Visible ||
               AutostartOnboardingOverlay.Visibility == Visibility.Visible ||
               StartupConflictsOverlay.Visibility == Visibility.Visible ||
               ShutdownOverlay.Visibility == Visibility.Visible;
    }

    private void UpdateRootNavEnabled()
    {
        RootNavigationView.IsEnabled = !IsAnyBlockingStartupOverlayVisible();
    }

    private void StartPostAdminStartupFlow()
    {
        if (_startupFlowStarted) return;
        _startupFlowStarted = true;

        _ = RunPostAdminStartupFlowAsync();
    }

    private void TryAutoConnectDpiBypassIfEnabled()
    {
        if (_dpiAutoConnectAttempted) return;
        if (!Program.IsAdministrator()) return;
        if (!SettingsManager.Instance.AutoConnectBypassOnStart) return;
        if (ZapretService.IsShuttingDown || _isExiting) return;
        if (ZapretService.IsRunning || ZapretService.IsManagedZapretServiceActive()) return;

        _dpiAutoConnectAttempted = true;
        _ = AutoConnectDpiBypassAsync();
    }

    private async Task AutoConnectDpiBypassAsync()
    {
        try
        {
            await Task.Run(async () =>
            {
                if (ZapretService.IsShuttingDown || _isExiting) return;
                if (ZapretService.IsRunning || ZapretService.IsManagedZapretServiceActive()) return;

                string preset = SettingsManager.Instance.LastSelectedPreset;
                if (string.IsNullOrWhiteSpace(preset))
                {
                    var presets = ZapretService.GetPresets();
                    preset = presets.Count > 0 ? presets[0] : "general.bat";
                }
                string mode = PresetManager.GetGameFilterConfig().Mode;

                ZapretService.StartBypass(preset, mode);

                if (!ZapretService.IsRunning && !ZapretService.IsShuttingDown && !_isExiting && !ZapretService.IsManagedZapretServiceActive())
                {
                    await Task.Delay(3000);
                    if (!ZapretService.IsRunning && !ZapretService.IsShuttingDown && !_isExiting && !ZapretService.IsManagedZapretServiceActive())
                    {
                        ZapretService.StartBypass(preset, mode);
                    }
                }
            });
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.AutoConnectDpiBypassAsync", ex);
        }
    }

    private async Task RunPostAdminStartupFlowAsync()
    {
        if (Program.IsAdministrator())
        {
            try
            {
                await Task.Run(() => WindowsAutostartManager.MigrateLegacyRunEntryIfPresent(Environment.ProcessPath));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow", "Не удалось выполнить миграцию устаревшей записи автозапуска Run", ex);
            }
        }

        var pendingMigration = AssetsExtractor.GetPendingListsMigration();
        _pendingMigrationInfo = pendingMigration;
        _migrationCheckDone = true;

        if (pendingMigration != null && !(_startedHidden && !IsWindowVisibleSafe()))
        {
            _pendingMigrationInfo = null;
            ShowListsMigrationModal(pendingMigration);
        }

        // Detect conflicting services/processes/drivers only when running elevated.
        if (Program.IsAdministrator())
        {
            try
            {
                _pendingStartupConflicts = await SystemDiagnosticsService.DetectStartupConflictsAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow", "Не удалось определить конфликты служб при запуске", ex);
                _pendingStartupConflicts = new System.Collections.Generic.List<StartupConflictItem>();
            }
        }
        else
        {
            _pendingStartupConflicts = new System.Collections.Generic.List<StartupConflictItem>();
        }
        _conflictsCheckDone = true;

        bool hasHardConflict = false;
        foreach (var c in _pendingStartupConflicts)
        {
            if (c.IsHardConflict)
            {
                hasHardConflict = true;
                break;
            }
        }

        if (_pendingStartupConflicts.Count == 0 || (_startedHidden && !hasHardConflict))
        {
            TryAutoConnectDpiBypassIfEnabled();
        }

        ShowNextPendingStartupOverlay();

        await CheckForGUIUpdatesOnStartupAsync();
        if (Program.IsAdministrator() && SettingsManager.Instance.AutoUpdateDatabase && pendingMigration == null)
        {
            await Task.Run(async () =>
            {
                try { await ZapretService.UpdateIpsetListAsync(); }
                catch (Exception ex) { AppLogger.Error("MainWindow", "Ошибка автообновления ipset-all.txt при запуске", ex); }
            });
        }
    }

    private void ShowNextPendingStartupOverlay()
    {
        if (IsAnyBlockingStartupOverlayVisible())
            return;

        if (_startedHidden && !IsWindowVisibleSafe())
            return;

        if (_pendingMigrationInfo != null)
        {
            var migration = _pendingMigrationInfo;
            _pendingMigrationInfo = null;
            ShowListsMigrationModal(migration);
            return;
        }

        if (_pendingStartupConflicts.Count > 0)
        {
            ShowStartupConflictsModal(_pendingStartupConflicts, partialFailureMode: false);
            return;
        }

        if (_conflictsCheckDone && !SettingsManager.Instance.AutostartOnboardingCompleted && !_autostartOnboardingChecked)
        {
            _autostartOnboardingChecked = true;
            ShowAutostartOnboardingModal();
            return;
        }

        if (_deferredUpdateResult != null && _migrationCheckDone && _conflictsCheckDone)
        {
            var update = _deferredUpdateResult;
            _deferredUpdateResult = null;
            ShowUpdateModal(update);
        }
    }

    // ── Administrator Rights Required Modal ──────────────────────────────────

    private void ShowAdminRequiredModal()
    {
        if (_startedHidden && !IsWindowVisibleSafe())
            RestoreWindow();

        PopulateAdminRequiredTexts();
        AdminRequiredErrorText.Visibility = Visibility.Collapsed;
        AdminRequiredErrorText.Text = "";
        RestartAsAdminButton.IsEnabled = true;

        AdminRequiredOverlay.Visibility = Visibility.Visible;
        UpdateRootNavEnabled();

        if (AccessibilityService.AreAnimationsEnabled())
        {
            ShowAdminRequiredStoryboard.Begin();
        }
        else
        {
            AdminRequiredOverlay.Opacity = 1.0;
            AdminRequiredCardScale.ScaleX = 1.0;
            AdminRequiredCardScale.ScaleY = 1.0;
            AdminRequiredCardTranslate.Y = 0;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            RestartAsAdminButton?.Focus(FocusState.Programmatic);
        });
    }

    private void PopulateAdminRequiredTexts()
    {
        AdminRequiredTitleText.Text = LocalizationService.T(
            "Требуются права администратора",
            "Administrator rights required");
        AdminRequiredSubtitleText.Text = LocalizationService.T(
            "Приложение запущено без повышения привилегий",
            "Application started without elevation");
        AdminRequiredBadgeText.Text = LocalizationService.T("ПРАВА", "ADMIN");
        AdminRequiredBodyText.Text = LocalizationService.T(
            "Для работы обхода DPI (winws2.exe и драйвера WinDivert), включения TCP Timestamps, управления службой Windows и остановки конфликтующих программ Zapret Mirrly GUI должен запускаться от имени администратора.",
            "Zapret Mirrly GUI must run as Administrator to operate DPI bypass (winws2.exe and WinDivert driver), enable TCP Timestamps, manage the Windows service, and stop conflicting programs.");
        RestartAsAdminButtonText.Text = LocalizationService.T(
            "Перезапустить от имени администратора",
            "Restart as Administrator");
        ContinueWithoutAdminButtonText.Text = LocalizationService.T(
            "Продолжить без прав",
            "Continue without admin");
        ExitAppNoAdminButtonText.Text = LocalizationService.T("Выйти", "Exit");
    }

    private void HideAdminRequiredModal()
    {
        if (AccessibilityService.AreAnimationsEnabled())
        {
            HideAdminRequiredStoryboard.Begin();
        }
        else
        {
            AdminRequiredOverlay.Opacity = 0.0;
            AdminRequiredOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            StartPostAdminStartupFlow();
        }
    }

    private void RestartAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        RestartAsAdminButton.IsEnabled = false;
        AdminRequiredErrorText.Visibility = Visibility.Collapsed;

        if (Program.TryRelaunchAsAdministrator(Program.StartupArgs, out var error))
        {
            _ = ShutdownAndExitAsync(stopBypassAndDrivers: false);
            return;
        }

        RestartAsAdminButton.IsEnabled = true;
        AdminRequiredErrorText.Text = error ?? LocalizationService.T(
            "Не удалось перезапустить с правами администратора. Попробуйте запустить файл вручную через ПКМ -> «Запуск от имени администратора».",
            "Could not restart as Administrator. Try right-clicking the executable and selecting \"Run as administrator\".");
        AdminRequiredErrorText.Visibility = Visibility.Visible;
        AccessibilityService.Announce(AdminRequiredErrorText, AdminRequiredErrorText.Text);
    }

    private void ContinueWithoutAdmin_Click(object sender, RoutedEventArgs e) => HideAdminRequiredModal();

    private void ExitAppNoAdmin_Click(object sender, RoutedEventArgs e) => ExitAppPublic();

    private void AdminRequiredOverlay_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (AdminRequiredOverlay.Visibility != Visibility.Visible) return;

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            RestartAsAdmin_Click(sender, e);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            HideAdminRequiredModal();
        }
    }

    // ── Startup Conflicts Modal ──────────────────────────────────────────────

    [Microsoft.UI.Xaml.Data.Bindable]
    public sealed class StartupConflictDisplayItem : System.ComponentModel.INotifyPropertyChanged
    {
        public StartupConflictItem Model { get; }
        public string DisplayName => Model.DisplayName;
        public string CategoryLabel => Model.CategoryLabel;
        public string Detail => Model.Detail;
        public string ActionHint => Model.ActionHint;
        public string AutomationName => $"{Model.DisplayName}, {Model.CategoryLabel}";

        public bool IsSelected
        {
            get => Model.IsSelected;
            set
            {
                if (Model.IsSelected == value) return;
                Model.IsSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }

        public bool CanToggle { get; set; } = true;
        public bool ResolutionFailed => Model.ResolutionFailed;
        public string ResolutionError => Model.ResolutionError;
        public string ResolutionManualHint => Model.ResolutionManualHint;
        public Visibility ErrorVisibility => Model.ResolutionFailed ? Visibility.Visible : Visibility.Collapsed;

        public Brush BadgeBgBrush => Model.Kind switch
        {
            ConflictKind.BypassService or ConflictKind.OrphanDriver => ThemeTokens.GetBrush("StatusDangerBgBrush"),
            ConflictKind.VpnService => ThemeTokens.GetBrush("StatusInfoBgBrush"),
            _ => ThemeTokens.GetBrush("StatusWarningBgBrush")
        };

        public Brush BadgeBorderBrush => Model.Kind switch
        {
            ConflictKind.BypassService or ConflictKind.OrphanDriver => ThemeTokens.GetBrush("StatusDangerBorderBrush"),
            ConflictKind.VpnService => ThemeTokens.GetBrush("StatusInfoBorderBrush"),
            _ => ThemeTokens.GetBrush("StatusWarningBorderBrush")
        };

        public Brush BadgeFgBrush => Model.Kind switch
        {
            ConflictKind.BypassService or ConflictKind.OrphanDriver => ThemeTokens.GetBrush("StatusDangerBrush"),
            ConflictKind.VpnService => ThemeTokens.GetBrush("StatusInfoBrush"),
            _ => ThemeTokens.GetBrush("StatusWarningBrush")
        };

        public Brush RowBorderBrush => Model.ResolutionFailed
            ? ThemeTokens.GetBrush("StatusDangerBorderBrush")
            : ThemeTokens.GetBrush("CardBorderBrush");

        public Brush RowBackgroundBrush => Model.ResolutionFailed
            ? ThemeTokens.GetBrush("StatusDangerBgBrush")
            : ThemeTokens.GetBrush("CardBackgroundBrush");

        public StartupConflictDisplayItem(StartupConflictItem model, bool canToggle)
        {
            Model = model;
            CanToggle = canToggle;
        }

        public void NotifyResolutionChanged()
        {
            OnPropertyChanged(nameof(ResolutionFailed));
            OnPropertyChanged(nameof(ResolutionError));
            OnPropertyChanged(nameof(ResolutionManualHint));
            OnPropertyChanged(nameof(ErrorVisibility));
            OnPropertyChanged(nameof(RowBorderBrush));
            OnPropertyChanged(nameof(RowBackgroundBrush));
            OnPropertyChanged(nameof(CanToggle));
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
            => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
    }

    private void ShowStartupConflictsModal(System.Collections.Generic.List<StartupConflictItem> conflicts, bool partialFailureMode)
    {
        _isConflictsPartialFailureMode = partialFailureMode;
        _conflictDisplayItems.Clear();
        foreach (var item in conflicts)
        {
            _conflictDisplayItems.Add(new StartupConflictDisplayItem(item, canToggle: !partialFailureMode && !_isResolvingConflicts));
        }

        PopulateStartupConflictsTexts();
        UpdateConflictsActionButtons();

        ConflictsBusyPanel.Visibility = Visibility.Collapsed;
        ConflictsProgressRing.IsActive = false;

        StartupConflictsOverlay.Visibility = Visibility.Visible;
        UpdateRootNavEnabled();

        if (AccessibilityService.AreAnimationsEnabled())
        {
            ShowStartupConflictsStoryboard.Begin();
        }
        else
        {
            StartupConflictsOverlay.Opacity = 1.0;
            StartupConflictsCardScale.ScaleX = 1.0;
            StartupConflictsCardScale.ScaleY = 1.0;
            StartupConflictsCardTranslate.Y = 0;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            Control? focusTarget = partialFailureMode ? RecheckConflictsButton : CloseSelectedConflictsButton;
            focusTarget?.Focus(FocusState.Programmatic);
        });
    }

    private void PopulateStartupConflictsTexts()
    {
        if (_isConflictsPartialFailureMode)
        {
            StartupConflictsTitleText.Text = LocalizationService.T(
                "Не удалось закрыть часть конфликтов",
                "Some conflicts could not be closed");
            StartupConflictsSubtitleText.Text = LocalizationService.T(
                "Закройте или остановите перечисленные программы и службы вручную, затем нажмите «Повторить проверку».",
                "Close or stop the items below manually, then click \"Re-check\".");
            StartupConflictsBadgeText.Text = LocalizationService.T("ВРУЧНУЮ", "MANUAL");
            StartupConflictsBadge.Background = ThemeTokens.GetBrush("StatusDangerBgBrush");
            StartupConflictsBadge.BorderBrush = ThemeTokens.GetBrush("StatusDangerBorderBrush");
            StartupConflictsBadgeText.Foreground = ThemeTokens.GetBrush("StatusDangerBrush");
            SkipConflictsButtonText.Text = LocalizationService.T("Закрыть", "Close");
        }
        else
        {
            StartupConflictsTitleText.Text = LocalizationService.T(
                "Обнаружены конфликтующие программы и службы",
                "Conflicting apps and services detected");
            StartupConflictsSubtitleText.Text = LocalizationService.T(
                "Они могут мешать работе winws2.exe и драйвера WinDivert. Выберите, что остановить.",
                "They may interfere with winws2.exe and the WinDivert driver. Choose which items to stop.");
            StartupConflictsBadgeText.Text = LocalizationService.T("КОНФЛИКТЫ", "CONFLICTS");
            StartupConflictsBadge.Background = ThemeTokens.GetBrush("StatusWarningBgBrush");
            StartupConflictsBadge.BorderBrush = ThemeTokens.GetBrush("StatusWarningBorderBrush");
            StartupConflictsBadgeText.Foreground = ThemeTokens.GetBrush("StatusWarningBrush");
            SkipConflictsButtonText.Text = LocalizationService.T("Пропустить", "Skip");
        }

        SelectAllConflictsButtonText.Text = LocalizationService.T("Выбрать все", "Select all");
        DeselectAllConflictsButtonText.Text = LocalizationService.T("Снять выбор", "Clear");
        CloseSelectedConflictsButtonText.Text = LocalizationService.T("Закрыть выбранное", "Close selected");
        RecheckConflictsButtonText.Text = LocalizationService.T("Повторить проверку", "Re-check");
        CloseAllConflictsButtonText.Text = LocalizationService.T("Закрыть всё", "Close all");

        UpdateConflictsCountText();
    }

    private void UpdateConflictsCountText()
    {
        int total = _conflictDisplayItems.Count;
        int selected = 0;
        foreach (var item in _conflictDisplayItems)
        {
            if (item.IsSelected) selected++;
        }
        ConflictsCountText.Text = _isConflictsPartialFailureMode
            ? LocalizationService.T($"Осталось элементов: {total}", $"Remaining items: {total}")
            : LocalizationService.T($"Выбрано {selected} из {total}", $"Selected {selected} of {total}");
    }

    private void UpdateConflictsActionButtons()
    {
        if (_isUpdatingConflictButtons) return;
        _isUpdatingConflictButtons = true;
        try
        {
            bool anySelected = false;
            foreach (var item in _conflictDisplayItems)
            {
                if (item.IsSelected) { anySelected = true; break; }
            }

            ConflictsSelectionBar.Visibility = _isConflictsPartialFailureMode ? Visibility.Collapsed : Visibility.Visible;
            CloseSelectedConflictsButton.Visibility = _isConflictsPartialFailureMode ? Visibility.Collapsed : Visibility.Visible;
            CloseAllConflictsButton.Visibility = _isConflictsPartialFailureMode ? Visibility.Collapsed : Visibility.Visible;
            RecheckConflictsButton.Visibility = _isConflictsPartialFailureMode ? Visibility.Visible : Visibility.Collapsed;

            CloseSelectedConflictsButton.IsEnabled = !_isResolvingConflicts && anySelected;
            CloseAllConflictsButton.IsEnabled = !_isResolvingConflicts && _conflictDisplayItems.Count > 0;
            RecheckConflictsButton.IsEnabled = !_isResolvingConflicts;
            SkipConflictsButton.IsEnabled = !_isResolvingConflicts;
            SelectAllConflictsButton.IsEnabled = !_isResolvingConflicts;
            DeselectAllConflictsButton.IsEnabled = !_isResolvingConflicts;

            foreach (var item in _conflictDisplayItems)
            {
                item.CanToggle = !_isResolvingConflicts && !_isConflictsPartialFailureMode;
                item.NotifyResolutionChanged();
            }

            UpdateConflictsCountText();
        }
        finally
        {
            _isUpdatingConflictButtons = false;
        }
    }

    private void HideStartupConflictsModal()
    {
        _pendingStartupConflicts.Clear();
        if (AccessibilityService.AreAnimationsEnabled())
        {
            HideStartupConflictsStoryboard.Begin();
        }
        else
        {
            StartupConflictsOverlay.Opacity = 0.0;
            StartupConflictsOverlay.Visibility = Visibility.Collapsed;
            UpdateRootNavEnabled();
            TryAutoConnectDpiBypassIfEnabled();
            ShowNextPendingStartupOverlay();
        }
    }

    private void ConflictCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (ConflictsCountText == null || CloseSelectedConflictsButton == null) return;
        UpdateConflictsActionButtons();
    }

    private void SelectAllConflicts_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _conflictDisplayItems) item.IsSelected = true;
        UpdateConflictsActionButtons();
    }

    private void DeselectAllConflicts_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _conflictDisplayItems) item.IsSelected = false;
        UpdateConflictsActionButtons();
    }

    private void CloseSelectedConflicts_Click(object sender, RoutedEventArgs e)
    {
        var selected = new System.Collections.Generic.List<StartupConflictItem>();
        foreach (var item in _conflictDisplayItems)
        {
            if (item.IsSelected) selected.Add(item.Model);
        }
        if (selected.Count == 0) return;
        _ = ExecuteConflictResolutionAsync(selected);
    }

    private void CloseAllConflicts_Click(object sender, RoutedEventArgs e)
    {
        var all = new System.Collections.Generic.List<StartupConflictItem>();
        foreach (var item in _conflictDisplayItems)
        {
            item.IsSelected = true;
            all.Add(item.Model);
        }
        if (all.Count == 0) return;
        _ = ExecuteConflictResolutionAsync(all);
    }

    private async Task ExecuteConflictResolutionAsync(System.Collections.Generic.List<StartupConflictItem> targets)
    {
        if (_isResolvingConflicts) return;
        _isResolvingConflicts = true;

        ConflictsBusyPanel.Visibility = Visibility.Visible;
        ConflictsProgressRing.IsActive = true;
        ConflictsStatusText.Text = LocalizationService.T(
            $"Остановка выбранных элементов ({targets.Count})...",
            $"Stopping selected items ({targets.Count})...");
        UpdateConflictsActionButtons();

        System.Collections.Generic.List<ConflictResolutionItemResult> results;
        try
        {
            results = await SystemDiagnosticsService.ResolveStartupConflictsAsync(targets);
        }
        catch (Exception ex)
        {
            results = targets.ConvertAll(t => new ConflictResolutionItemResult(
                t,
                false,
                ex.Message,
                LocalizationService.T("Остановите этот элемент вручную.", "Stop this item manually.")));
        }

        _isResolvingConflicts = false;
        ConflictsProgressRing.IsActive = false;

        var failed = new System.Collections.Generic.List<StartupConflictItem>();
        foreach (var res in results)
        {
            if (!res.Success)
            {
                res.Item.ResolutionFailed = true;
                res.Item.ResolutionError = res.Message;
                res.Item.ResolutionManualHint = res.ManualHint;
                failed.Add(res.Item);
            }
        }

        if (failed.Count == 0)
        {
            ConflictsBusyPanel.Visibility = Visibility.Collapsed;
            AccessibilityService.Announce(
                RootNavigationView,
                LocalizationService.T("Конфликтующие элементы остановлены.", "Conflicting items stopped."));
            HideStartupConflictsModal();
            return;
        }

        _pendingStartupConflicts = failed;
        _isConflictsPartialFailureMode = true;
        _conflictDisplayItems.Clear();
        foreach (var item in failed)
        {
            _conflictDisplayItems.Add(new StartupConflictDisplayItem(item, canToggle: false));
        }

        PopulateStartupConflictsTexts();
        UpdateConflictsActionButtons();
        ConflictsStatusText.Text = LocalizationService.T(
            $"Не удалось остановить: {failed.Count}. Закройте их вручную и повторите проверку.",
            $"Failed to stop: {failed.Count}. Close them manually and re-check.");
        ConflictsBusyPanel.Visibility = Visibility.Visible;
        AccessibilityService.Announce(ConflictsStatusText, ConflictsStatusText.Text);
    }

    private async void RecheckConflicts_Click(object sender, RoutedEventArgs e)
    {
        if (_isResolvingConflicts) return;
        _isResolvingConflicts = true;

        ConflictsBusyPanel.Visibility = Visibility.Visible;
        ConflictsProgressRing.IsActive = true;
        ConflictsStatusText.Text = LocalizationService.T("Повторная проверка конфликтов...", "Re-checking conflicts...");
        UpdateConflictsActionButtons();

        System.Collections.Generic.List<StartupConflictItem> remaining;
        try
        {
            remaining = await SystemDiagnosticsService.DetectStartupConflictsAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow", "Не удалось повторно проверить конфликты служб", ex);
            remaining = new System.Collections.Generic.List<StartupConflictItem>();
        }

        _isResolvingConflicts = false;
        ConflictsProgressRing.IsActive = false;

        if (remaining.Count == 0)
        {
            ConflictsBusyPanel.Visibility = Visibility.Collapsed;
            AccessibilityService.Announce(
                RootNavigationView,
                LocalizationService.T("Конфликты не обнаружены.", "No conflicts detected."));
            HideStartupConflictsModal();
            return;
        }

        _pendingStartupConflicts = remaining;
        _isConflictsPartialFailureMode = false;
        _conflictDisplayItems.Clear();
        foreach (var item in remaining)
        {
            _conflictDisplayItems.Add(new StartupConflictDisplayItem(item, canToggle: true));
        }

        PopulateStartupConflictsTexts();
        UpdateConflictsActionButtons();
        ConflictsStatusText.Text = LocalizationService.T(
            $"Всё ещё обнаружено: {remaining.Count}",
            $"Still detected: {remaining.Count}");
    }

    private void SkipConflicts_Click(object sender, RoutedEventArgs e)
    {
        if (_isResolvingConflicts) return;
        HideStartupConflictsModal();
    }

    private void StartupConflictsOverlay_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape &&
            StartupConflictsOverlay.Visibility == Visibility.Visible &&
            !_isResolvingConflicts)
        {
            e.Handled = true;
            HideStartupConflictsModal();
        }
    }

    private void ListsMigrationOverlay_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape &&
            ListsMigrationOverlay.Visibility == Visibility.Visible &&
            !_isApplyingMigration)
        {
            e.Handled = true;
            _ = ExecuteListsMigrationAsync(ListsMigrationAction.KeepAllExisting);
        }
    }

    private void KeepListsMigration_Click(object sender, RoutedEventArgs e) =>
        _ = ExecuteListsMigrationAsync(ListsMigrationAction.KeepAllExisting);

    private void UpdateSystemListsMigration_Click(object sender, RoutedEventArgs e) =>
        _ = ExecuteListsMigrationAsync(ListsMigrationAction.UpdateSystemKeepUser);

    private void ReplaceAllListsMigration_Click(object sender, RoutedEventArgs e) =>
        _ = ExecuteListsMigrationAsync(ListsMigrationAction.ReplaceAllWithNew);

    private async Task ExecuteListsMigrationAsync(ListsMigrationAction action)
    {
        if (_isApplyingMigration) return;
        _isApplyingMigration = true;

        KeepListsMigrationButton.IsEnabled = false;
        UpdateSystemListsMigrationButton.IsEnabled = false;
        ReplaceAllListsMigrationButton.IsEnabled = false;

        string? backupPath = null;
        string? error = null;
        bool ok = false;

        try
        {
            ok = await Task.Run(() => AssetsExtractor.ApplyListsMigration(action, out backupPath, out error));
        }
        catch (Exception ex)
        {
            error = ex.Message;
            ok = false;
        }
        finally
        {
            _pendingMigrationInfo = null;
            _isApplyingMigration = false;
            HideListsMigrationModal();
        }

        if (RootFrame.Content is ListsPage listsPage)
        {
            listsPage.ReloadListsAfterMigration();
        }

        if (ok)
        {
            string doneMsg = action switch
            {
                ListsMigrationAction.KeepAllExisting => LocalizationService.T("Текущие списки сохранены", "Current lists preserved"),
                ListsMigrationAction.UpdateSystemKeepUser => LocalizationService.T("Системные списки обновлены, пользовательские сохранены", "System lists updated, user lists preserved"),
                _ => LocalizationService.T("Списки заменены на новые из обновления", "Lists replaced with update defaults")
            };
            AccessibilityService.Announce(RootNavigationView, doneMsg);
        }
        else if (!string.IsNullOrWhiteSpace(error))
        {
            try
            {
                var errDialog = new ContentDialog
                {
                    Title = LocalizationService.T("Ошибка применения списков", "Failed to apply lists"),
                    Content = error,
                    CloseButtonText = LocalizationService.T("Закрыть", "Close"),
                    XamlRoot = RootGrid.XamlRoot
                };
                await errDialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Error("MainWindow", "Не удалось отобразить диалог ошибки", ex);
            }
        }
    }

    private void PopulateRichTextBlockWithMarkdown(RichTextBlock rtb, string markdown)
    {
        rtb.Blocks.Clear();
        if (string.IsNullOrEmpty(markdown)) return;

        var primaryBrush = ThemeTokens.GetBrush("TextPrimaryBrush");
        var secondaryBrush = ThemeTokens.GetBrush("TextSecondaryBrush");
        var accentBrush = ThemeTokens.GetBrush("BrandAccentBrush");
        var linkBrush = ThemeTokens.GetBrush("StatusInfoBrush");
        var ruleBrush = ThemeTokens.GetBrush("HairlineBorderBrush");

        var lines = markdown.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        Paragraph? currentParagraph = null;

        foreach (var line in lines)
        {
            var trimmedLine = line.Trim();

            if (trimmedLine.StartsWith(">"))
            {
                string quoteText = trimmedLine.TrimStart('>').Trim();
                var quoteParagraph = new Paragraph { Margin = new Thickness(12, 6, 0, 6) };
                quoteParagraph.Inlines.Add(new Run { Text = "┃  ", FontWeight = FontWeights.Bold, Foreground = accentBrush });
                var quoteContent = new Italic { Foreground = secondaryBrush };
                ParseInlineMarkdown(quoteContent.Inlines, quoteText, accentBrush, linkBrush);
                quoteParagraph.Inlines.Add(quoteContent);
                rtb.Blocks.Add(quoteParagraph);
                currentParagraph = null;
                continue;
            }

            if (trimmedLine.StartsWith("#"))
            {
                int depth = 0;
                while (depth < trimmedLine.Length && trimmedLine[depth] == '#') depth++;
                string headerText = trimmedLine.Substring(depth).Trim();

                var headerParagraph = new Paragraph { Margin = new Thickness(0, depth == 1 ? 12 : 8, 0, 4) };
                headerParagraph.Inlines.Add(new Run
                {
                    Text = headerText,
                    FontSize = depth == 1 ? 15.5 : (depth == 2 ? 14 : 13),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = primaryBrush
                });
                rtb.Blocks.Add(headerParagraph);
                currentParagraph = null;
                continue;
            }

            if (trimmedLine == "---" || trimmedLine == "***")
            {
                var ruleParagraph = new Paragraph { Margin = new Thickness(0, 10, 0, 10) };
                ruleParagraph.Inlines.Add(new InlineUIContainer
                {
                    Child = new Border
                    {
                        Height = 1,
                        Background = ruleBrush,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Width = rtb.ActualWidth > 0 ? rtb.ActualWidth : 540
                    }
                });
                rtb.Blocks.Add(ruleParagraph);
                currentParagraph = null;
                continue;
            }

            if (trimmedLine.StartsWith("* ") || trimmedLine.StartsWith("- ") || trimmedLine.StartsWith("• "))
            {
                var itemText = trimmedLine.Substring(2).Trim();
                var listParagraph = new Paragraph { Margin = new Thickness(14, 3, 0, 3) };
                listParagraph.Inlines.Add(new Run { Text = "•  ", FontWeight = FontWeights.Bold, Foreground = accentBrush });
                ParseInlineMarkdown(listParagraph.Inlines, itemText, accentBrush, linkBrush);
                rtb.Blocks.Add(listParagraph);
                currentParagraph = null;
                continue;
            }

            if (trimmedLine.Length > 2 && char.IsDigit(trimmedLine[0]))
            {
                int dotIndex = trimmedLine.IndexOf('.');
                if (dotIndex > 0 && dotIndex < trimmedLine.Length - 1 && trimmedLine[dotIndex + 1] == ' ' && IsAllDigits(trimmedLine.Substring(0, dotIndex)))
                {
                    var numberPrefix = trimmedLine.Substring(0, dotIndex + 2);
                    var itemText = trimmedLine.Substring(dotIndex + 2).Trim();
                    var listParagraph = new Paragraph { Margin = new Thickness(14, 3, 0, 3) };
                    listParagraph.Inlines.Add(new Run { Text = numberPrefix + " ", FontWeight = FontWeights.Bold, Foreground = accentBrush });
                    ParseInlineMarkdown(listParagraph.Inlines, itemText, accentBrush, linkBrush);
                    rtb.Blocks.Add(listParagraph);
                    currentParagraph = null;
                    continue;
                }
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                currentParagraph = null;
                continue;
            }

            if (currentParagraph == null)
            {
                currentParagraph = new Paragraph { Margin = new Thickness(0, 4, 0, 4) };
                rtb.Blocks.Add(currentParagraph);
            }
            else
            {
                currentParagraph.Inlines.Add(new LineBreak());
            }

            ParseInlineMarkdown(currentParagraph.Inlines, line, accentBrush, linkBrush);
        }
    }

    private void ParseInlineMarkdown(InlineCollection inlines, string text, Brush codeBrush, Brush linkBrush)
    {
        if (string.IsNullOrEmpty(text)) return;

        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end != -1)
                {
                    inlines.Add(new Run
                    {
                        Text = text.Substring(i + 1, end - (i + 1)),
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 12,
                        Foreground = codeBrush
                    });
                    i = end + 1;
                    continue;
                }
            }

            if (text[i] == '[')
            {
                int endText = text.IndexOf("](", i + 1);
                if (endText != -1)
                {
                    int endUrl = text.IndexOf(')', endText + 2);
                    if (endUrl != -1)
                    {
                        var linkText = text.Substring(i + 1, endText - (i + 1));
                        var urlStr = text.Substring(endText + 2, endUrl - (endText + 2));
                        try
                        {
                            var hyperlink = new Hyperlink { NavigateUri = new Uri(urlStr), Foreground = linkBrush };
                            hyperlink.Inlines.Add(new Run { Text = linkText });
                            inlines.Add(hyperlink);
                            i = endUrl + 1;
                            continue;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Debug("MainWindow", "Не удалось разобрать URL в markdown changelog", ex);
                        }
                    }
                }
            }

            if (text.Substring(i).StartsWith("**"))
            {
                int end = text.IndexOf("**", i + 2);
                if (end != -1)
                {
                    var bold = new Bold();
                    ParseInlineMarkdown(bold.Inlines, text.Substring(i + 2, end - (i + 2)), codeBrush, linkBrush);
                    inlines.Add(bold);
                    i = end + 2;
                    continue;
                }
            }

            if (text.Substring(i).StartsWith("__"))
            {
                int end = text.IndexOf("__", i + 2);
                if (end != -1)
                {
                    var bold = new Bold();
                    ParseInlineMarkdown(bold.Inlines, text.Substring(i + 2, end - (i + 2)), codeBrush, linkBrush);
                    inlines.Add(bold);
                    i = end + 2;
                    continue;
                }
            }

            int nextSpecial = -1;
            for (int k = i + 1; k < text.Length; k++)
            {
                if (text[k] == '*' || text[k] == '_' || text[k] == '`' || text[k] == '[')
                {
                    nextSpecial = k;
                    break;
                }
            }

            if (nextSpecial == -1)
            {
                inlines.Add(new Run { Text = text.Substring(i) });
                break;
            }

            inlines.Add(new Run { Text = text.Substring(i, nextSpecial - i) });
            i = nextSpecial;
        }
    }

    private static bool IsAllDigits(string str)
    {
        if (string.IsNullOrEmpty(str)) return false;
        foreach (char c in str)
        {
            if (!char.IsDigit(c)) return false;
        }
        return true;
    }

    public void ApplyBackdropSettings()
    {
        var type = SettingsManager.Instance.AppBackdropType;
        var theme = SettingsManager.Instance.AppTheme;

        if (type == "Mica")
        {
            var kind = string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase)
                ? Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base
                : Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt;
            this.SystemBackdrop = new MicaBackdrop { Kind = kind };
            if (RootGrid != null)
                RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        else if (type == "Acrylic")
        {
            this.SystemBackdrop = new DesktopAcrylicBackdrop();
            if (RootGrid != null)
                RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        else
        {
            this.SystemBackdrop = null;
            if (RootGrid != null)
            {
                if (string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase))
                    RootGrid.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 244, 245, 247));
                else if (string.Equals(theme, "Amoled", StringComparison.OrdinalIgnoreCase))
                    RootGrid.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                else
                    RootGrid.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 18, 19, 22));
            }
        }

        _trayWindow?.ApplyBackdropSettings();
    }

    private void ApplyThemeResources()
    {
        var theme = SettingsManager.Instance.AppTheme;
        var backdrop = SettingsManager.Instance.AppBackdropType;
        bool isAmoled = string.Equals(theme, "Amoled", StringComparison.OrdinalIgnoreCase);

        void ApplyToDictionary(ResourceDictionary dict)
        {
            if (isAmoled)
            {
                dict["WindowBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                dict["TrayWindowBackground"] = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 0, 0, 0));
                dict["TrayWindowOpaqueBackground"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                dict["SurfaceCardBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 10, 10, 12));
                dict["CardBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 10, 10, 12));
                dict["CardBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 30, 32, 38));
                dict["HairlineBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 26, 28, 34));
                dict["SurfaceElevatedBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 17, 18, 22));
                dict["WidgetCardBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 17, 18, 22));
                dict["WidgetCardBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 34, 36, 44));
                dict["SurfaceSubtleBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 8, 9, 12));
                dict["ConsoleBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                dict["ConsoleBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 24, 26, 32));
                dict["SecondaryBtnBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 15, 16, 20));
                dict["SecondaryBtnPointerOverBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 24, 26, 32));
                dict["SecondaryBtnPressedBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 10, 11, 14));
                dict["SecondaryBtnBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 36, 39, 48));

                var navColor = (backdrop == "Mica" || backdrop == "Acrylic")
                    ? Microsoft.UI.Colors.Transparent
                    : Windows.UI.Color.FromArgb(255, 0, 0, 0);
                SetNavBg(dict, new SolidColorBrush(navColor));
            }
            else
            {
                dict["WindowBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 18, 19, 22));
                dict["TrayWindowBackground"] = new SolidColorBrush(Windows.UI.Color.FromArgb(216, 22, 24, 28));
                dict["TrayWindowOpaqueBackground"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 20, 22, 26));
                dict["SurfaceCardBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 24, 26, 31));
                dict["CardBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 24, 26, 31));
                dict["CardBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 43, 51));
                dict["HairlineBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 37, 40, 48));
                dict["SurfaceElevatedBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 31, 34, 41));
                dict["WidgetCardBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 31, 34, 41));
                dict["WidgetCardBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 46, 50, 59));
                dict["SurfaceSubtleBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 20, 22, 27));
                dict["ConsoleBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 13, 14, 18));
                dict["ConsoleBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 34, 37, 45));
                dict["SecondaryBtnBackgroundBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 32, 35, 42));
                dict["SecondaryBtnPointerOverBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 44, 53));
                dict["SecondaryBtnPressedBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 26, 29, 35));
                dict["SecondaryBtnBorderBrush"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 50, 54, 66));

                SetNavBg(dict, new SolidColorBrush(Microsoft.UI.Colors.Transparent));
            }
        }

        if (Application.Current.Resources.ThemeDictionaries.TryGetValue("Dark", out object? darkObj) && darkObj is ResourceDictionary darkDict)
            ApplyToDictionary(darkDict);
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue("Default", out object? defaultObj) && defaultObj is ResourceDictionary defaultDict)
            ApplyToDictionary(defaultDict);
    }

    private static void SetNavBg(ResourceDictionary dict, SolidColorBrush brush)
    {
        dict["NavigationViewContentBackground"] = brush;
        dict["NavigationViewContentGridBackground"] = brush;
        dict["NavigationViewPaneBackground"] = brush;
        dict["NavigationViewExpandedPaneBackground"] = brush;
        dict["NavigationViewDefaultPaneBackground"] = brush;
        dict["NavigationViewListBackground"] = brush;
        dict["ApplicationPageBackgroundThemeBrush"] = brush;
        dict["TabViewBackground"] = brush;
        dict["TabViewContentBackground"] = brush;
        dict["TabViewHeaderBackground"] = brush;
        dict["TabViewItemHeaderBackground"] = brush;
        dict["TabViewItemHeaderBackgroundSelected"] = brush;
        dict["TabViewItemHeaderBackgroundPointerOver"] = brush;
        dict["TabViewItemHeaderBackgroundPressed"] = brush;
    }

    public void ApplyThemeSettings()
    {
        var theme = SettingsManager.Instance.AppTheme;
        bool isLight = string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase);
        ElementTheme elementTheme = isLight ? ElementTheme.Light : ElementTheme.Dark;

        ApplyThemeResources();

        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int useDark = isLight ? 0 : 1;
        DwmSetWindowAttribute(hWnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

        if (this.Content is FrameworkElement rootElement)
        {
            rootElement.RequestedTheme = elementTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            rootElement.RequestedTheme = elementTheme;
        }

        ApplyBackdropSettings();
        ApplyTrayIconSettings();

        if (AppUpdateService.LastCheckResult != null)
            UpdateSidebarStatus(AppUpdateService.LastCheckResult);
        else
            UpdateSidebarUncheckedStatus();

        if (!string.IsNullOrEmpty(_lastChangelogMarkdown) && UpdateNotificationOverlay.Visibility == Visibility.Visible)
            PopulateRichTextBlockWithMarkdown(UpdateChangelogText, _lastChangelogMarkdown);

        if (_trayWindow != null)
        {
            try { _trayWindow.ApplyThemeSettings(); }
            catch (Exception ex) { AppLogger.Debug("MainWindow", "Не удалось обновить тему окна трея", ex); }
        }

        OverlayNotificationWindow.RefreshTheme();
    }
}
