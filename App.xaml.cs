using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI;

public partial class App : Application
{
    private Window? _window;

    public MainWindow? MainWindowInstance => _window as MainWindow;

    public App()
    {
        InitializeComponent();
        WindowsAutostartManager.DiagnosticLog = msg => AppLogger.Warn("Autostart", msg);
        UnigramLoopbackCore.DiagnosticLog = msg => AppLogger.Warn("UnigramLoopback", msg);
        LocalizationService.Initialize(SettingsManager.Instance.AppLanguage);

        // Disable UI system navigation/click sound effects globally (visual feedback only)
        try
        {
            ElementSoundPlayer.State = ElementSoundPlayerState.Off;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("App", "Не удалось отключить системные звуки ElementSoundPlayer", ex);
        }

        // 1. Setup Global Crash Handler for Unhandled Exceptions
        UnhandledException += (s, e) =>
        {
            LogCrash("UnhandledException (WinUI)", e.Exception, e.Message);
            e.Handled = true; // Prevent app hard crashing if possible
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogCrash("AppDomain.UnhandledException", ex, ex.Message);
            }
        };

        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            LogCrash("TaskScheduler.UnobservedTaskException", e.Exception, e.Exception.Message);
            e.SetObserved();
        };

        try
        {
            AssetsExtractor.ExtractEverythingIfNeeded();
        }
        catch (Exception ex)
        {
            LogCrash("AssetsExtractor", ex, ex.Message);
        }
    }

    public static void LogCrash(string source, Exception? ex, string customMessage = "")
    {
        try
        {
            string baseDir = AssetsExtractor.GetAppDataRoot();
            string logsDir = Path.Combine(baseDir, "crash_reports");
            Directory.CreateDirectory(logsDir);

            string timeStamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string crashFile = Path.Combine(logsDir, $"crash_{timeStamp}.txt");
            string mainCrashLog = Path.Combine(logsDir, "crash.txt");

            string details = $"==========================================" + Environment.NewLine +
                             $"[CRASH REPORT] {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}" + Environment.NewLine +
                             $"Source: {source}" + Environment.NewLine +
                             $"Message: {customMessage}" + Environment.NewLine +
                             $"Exception: {ex?.GetType().FullName}: {ex?.Message}" + Environment.NewLine +
                             (ex?.InnerException != null
                                 ? $"InnerException: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}{Environment.NewLine}{ex.InnerException.StackTrace}{Environment.NewLine}"
                                 : "") +
                             $"StackTrace:" + Environment.NewLine +
                             $"{ex?.StackTrace}" + Environment.NewLine +
                             $"==========================================" + Environment.NewLine;

            File.WriteAllText(crashFile, details);
            File.AppendAllText(mainCrashLog, details);
            System.Diagnostics.Debug.WriteLine($"[CRASH ERROR] {source}: {ex?.Message}");
        }
        catch (Exception logEx)
        {
            System.Diagnostics.Debug.WriteLine($"[CRASH ERROR] LogCrash write failed: {logEx.GetType().Name}: {logEx.Message}");
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        bool startHidden = ShouldStartHiddenInTray();
        var mainWindow = new MainWindow(startHidden);
        _window = mainWindow;
        if (!startHidden)
        {
            mainWindow.ShowAndActivateFirstTime();
        }
    }

    private static bool ShouldStartHiddenInTray()
    {
        if (Program.ForceShowWindow)
            return false;

        if (Program.IsAutostartLaunch || Program.IsMinimizedLaunch)
            return true;

        return SettingsManager.Instance.StartMinimizedToTray &&
               SettingsManager.Instance.AutostartOnboardingCompleted;
    }
}
