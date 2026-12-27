using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI;

public static class Program
{
    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;
    private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
    public const string RestoreWindowMessageName = "ZapretMirrlyGUI_RestoreWindow";
    private static Mutex? _singleInstanceMutex;
    private static string[] _startupArgs = Array.Empty<string>();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [STAThread]
    public static void Main(string[] args)
    {
        _startupArgs = args ?? Array.Empty<string>();
        bool skipAdminCheck = _startupArgs.Contains("--no-admin-check", StringComparer.OrdinalIgnoreCase);

        if (!IsAdministrator() && !skipAdminCheck)
        {
            if (TryRelaunchAsAdministrator(_startupArgs, out _))
            {
                return;
            }
            // If UAC was cancelled or Windows blocked auto-elevation, continue into the UI
            // so MainWindow displays the Administrator Rights Required dialog with a retry button.
        }

        bool skipSingleInstance = _startupArgs.Contains("--qa-instance", StringComparer.OrdinalIgnoreCase);
        if (!skipSingleInstance)
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\ZapretMirrlyGUI.SingleInstance", out var createdNew);
            if (!createdNew)
            {
                if (!IsAutostartLaunch && !IsMinimizedLaunch)
                {
                    try
                    {
                        uint msg = RegisterWindowMessageW(RestoreWindowMessageName);
                        if (msg != 0)
                            PostMessageW(HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Program", "Не удалось отправить сообщение восстановления существующему экземпляру", ex);
                    }
                }
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                return;
            }
        }

        try
        {
            Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", AppContext.BaseDirectory);
            WinRT.ComWrappersSupport.InitializeComWrappers();

            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }
        catch (Exception ex)
        {
            string logPath = WriteStartupCrashLog(ex);
            string msg =
                $"Не удалось запустить Zapret Mirrly GUI.\n\n" +
                $"Причина: {ex.GetType().Name}: {ex.Message}\n\n" +
                $"Что проверить:\n" +
                $"1. Установите Visual C++ 2015-2022 Redistributable (x64) или запустите установщик ZapretMirrlyGUI-Setup.exe.\n" +
                $"2. Убедитесь, что используется Windows 10 версии 1809 (17763) или выше (64-bit).\n\n" +
                $"Лог ошибки: {logPath}";
            try
            {
                MessageBoxW(IntPtr.Zero, msg, "Zapret Mirrly GUI — Ошибка запуска", MB_OK | MB_ICONERROR);
            }
            catch (Exception uiEx)
            {
                System.Diagnostics.Debug.WriteLine($"[Program] MessageBoxW failed: {uiEx.GetType().Name}: {uiEx.Message}");
            }
        }
    }

    private static string WriteStartupCrashLog(Exception ex)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ZapretMirrlyGUI",
                "crash_reports");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "startup_crash.log");
            string entry =
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] STARTUP CRASH\n" +
                $"OS: {Environment.OSVersion}\n" +
                $"64BitOS: {Environment.Is64BitOperatingSystem} | 64BitProc: {Environment.Is64BitProcess}\n" +
                $"BaseDir: {AppContext.BaseDirectory}\n" +
                $"Exception: {ex}\n" +
                $"----------------------------------------\n";
            File.AppendAllText(logPath, entry);
            return logPath;
        }
        catch (Exception logEx)
        {
            System.Diagnostics.Debug.WriteLine($"[Program] WriteStartupCrashLog failed: {logEx.GetType().Name}: {logEx.Message}");
            return $"(не удалось записать лог: {logEx.GetType().Name})";
        }
    }

    public static string[] StartupArgs => _startupArgs;
    public static bool IsAutostartLaunch => _startupArgs.Contains(WindowsAutostartManager.AutostartArg, StringComparer.OrdinalIgnoreCase);
    public static bool IsMinimizedLaunch =>
        _startupArgs.Contains("--minimized", StringComparer.OrdinalIgnoreCase) ||
        _startupArgs.Contains("--tray", StringComparer.OrdinalIgnoreCase);
    public static bool ForceShowWindow => _startupArgs.Contains("--show-window", StringComparer.OrdinalIgnoreCase);

    public static void ReleaseSingleInstanceMutex()
    {
        try
        {
            if (_singleInstanceMutex != null)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("Program", "ReleaseMutex skipped", ex);
                }
                try
                {
                    _singleInstanceMutex.Dispose();
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("Program", "Mutex Dispose skipped", ex);
                }
                _singleInstanceMutex = null;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Program", "ReleaseSingleInstanceMutex failed", ex);
        }
    }

    public static bool TryRelaunchAsAdministrator(string[]? originalArgs, out string? error)
    {
        error = null;
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                error = LocalizationService.T("Не удалось определить путь к исполняемому файлу.", "Could not determine executable path.");
                return false;
            }

            ReleaseSingleInstanceMutex();

            var filteredArgs = (originalArgs ?? Array.Empty<string>())
                .Where(a => !string.Equals(a, "--no-admin-check", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var processInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            foreach (var arg in filteredArgs)
            {
                processInfo.ArgumentList.Add(arg);
            }

            var started = System.Diagnostics.Process.Start(processInfo);
            if (started == null)
            {
                ReacquireMutexIfPossible();
                error = LocalizationService.T("Не удалось запустить процесс с правами администратора.", "Failed to start elevated process.");
                return false;
            }
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ReacquireMutexIfPossible();
            error = ex.NativeErrorCode == 1223
                ? LocalizationService.T("Запрос UAC отменён. Подтвердите запуск от имени администратора.", "UAC prompt was cancelled. Please approve administrator elevation.")
                : ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            ReacquireMutexIfPossible();
            error = ex.Message;
            return false;
        }
    }

    private static void ReacquireMutexIfPossible()
    {
        if (_startupArgs.Contains("--qa-instance", StringComparer.OrdinalIgnoreCase)) return;
        if (_singleInstanceMutex != null) return;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\ZapretMirrlyGUI.SingleInstance", out var createdNew);
            if (!createdNew)
            {
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Program", "Не удалось повторно захватить single-instance mutex", ex);
        }
    }

    public static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}
