using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ZapretMirrlyGUI.Services;

public static class ZapretService
{
    private const string PinnedFlowsealCommit = "88eb5d4a216c6d68ca3acd23a331038b52d3b889";
    private const string ExpectedIpsetSha256 = "3CC04A2921AB490134C68B6609612F49CA7F69524AD3DDD4C144AFC6C3E6CA59";
    private const string ExpectedHostsSha256 = "F0AD6AF666C8642003E2C5F4F9B181E99BE95DCF15693572ECCEE4D39A3A86C0";

    private static readonly object _processLock = new();
    private static readonly object _lifecycleLock = new();
    private static volatile bool _isShuttingDown;
    private static Process? _runningProcess;
    private static string _activePreset = "";
    private static string? _activeGameFilterMode;
    private static readonly Queue<string> _logHistory = new();
    private const int MaxLogHistory = 2000;

    public sealed record ListApplyResult(bool LocalRestarted, bool ServiceSynced, bool ServiceRestarted, string? Error);
    public sealed record CommandExecutionResult(
        int ExitCode,
        string StdOut,
        string StdErr,
        bool TimedOut,
        string? ErrorMessage)
    {
        public bool Success => !TimedOut && ExitCode == 0 && string.IsNullOrEmpty(ErrorMessage);
        public string CombinedOutput => string.IsNullOrWhiteSpace(StdErr)
            ? StdOut
            : (string.IsNullOrWhiteSpace(StdOut) ? $"Error: {StdErr}" : $"{StdOut}\nError: {StdErr}");
    }
    public sealed record ServiceInstallResult(
        bool Success,
        bool ServiceInstalled,
        bool ServiceRunning,
        string Message);
    public sealed record ZapretStopResult(
        bool HadLocalProcess,
        bool KilledOrphans,
        bool ManagedServiceStillRunning,
        bool WinDivertWasActive,
        bool WinDivertStopped,
        string? RemainingDriverStatus);

    public static void BeginShutdown() => _isShuttingDown = true;
    public static bool IsShuttingDown => _isShuttingDown;

    public static event Action<string>? OnLogReceived;
    public static event Action<bool>? OnStatusChanged;

    public static bool IsRunning
    {
        get
        {
            lock (_processLock)
            {
                try { return _runningProcess != null && !_runningProcess.HasExited; }
                catch (Exception ex)
                {
                    AppLogger.Debug("ZapretService", "IsRunning handle check failed", ex);
                    return false;
                }
            }
        }
    }
    public static string ActivePreset
    {
        get
        {
            lock (_processLock) { return _activePreset; }
        }
    }
    public static int? ActiveProcessId
    {
        get
        {
            lock (_processLock)
            {
                try { return _runningProcess != null && !_runningProcess.HasExited ? _runningProcess.Id : null; }
                catch (Exception ex)
                {
                    AppLogger.Debug("ZapretService", "ActiveProcessId handle check failed", ex);
                    return null;
                }
            }
        }
    }
    public static bool IsDiagnosticsRunning { get; set; } = false;

    private static Encoding GetConsoleProcessEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("ZapretService", "OEM code page unavailable, falling back to UTF-8", ex);
            return Encoding.UTF8;
        }
    }

    private static string WaitReadTask(Task<string> task, int drainMs)
    {
        try
        {
            if (task.Wait(drainMs) && task.IsCompletedSuccessfully)
                return task.Result;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ZapretService", "Ошибка чтения вывода консольного процесса", ex);
        }
        return "";
    }

    private static CommandExecutionResult RunElevatedWithResult(string fileName, string arguments, int timeoutMs = 15000)
    {
        var tmpOut = Path.GetTempFileName();
        try
        {
            string cmdArgs;
            if (string.Equals(fileName, "cmd.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "cmd", StringComparison.OrdinalIgnoreCase))
            {
                var inner = arguments.Trim();
                if (inner.StartsWith("/c ", StringComparison.OrdinalIgnoreCase))
                    inner = inner.Substring(3).Trim();
                cmdArgs = $"/c ({inner}) > \"{tmpOut}\" 2>&1";
            }
            else
            {
                cmdArgs = $"/c (\"{fileName}\" {arguments}) > \"{tmpOut}\" 2>&1";
            }

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = cmdArgs,
                Verb = "runas",
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new CommandExecutionResult(-1, "", "", false, "Не удалось запустить процесс");
            }

            bool exited = proc.WaitForExit(timeoutMs);
            var consoleEnc = GetConsoleProcessEncoding();
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); }
                catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось завершить зависший повышенный процесс {fileName}", ex); }
                try { proc.WaitForExit(2000); }
                catch (Exception ex) { AppLogger.Debug("ZapretService", $"WaitForExit after kill failed for {fileName}", ex); }
                string partial = "";
                try { if (File.Exists(tmpOut)) partial = File.ReadAllText(tmpOut, consoleEnc).Trim(); }
                catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось прочитать частичный вывод {tmpOut}", ex); }
                return new CommandExecutionResult(-1, partial, "", true, $"Превышен таймаут запуска {fileName} ({timeoutMs} мс)");
            }

            int exitCode = 0;
            try { exitCode = proc.ExitCode; }
            catch (Exception ex) { AppLogger.Debug("ZapretService", $"ExitCode unavailable for {fileName}", ex); }
            string output = "";
            try { if (File.Exists(tmpOut)) output = File.ReadAllText(tmpOut, consoleEnc).Trim(); }
            catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось прочитать вывод {tmpOut}", ex); }
            return new CommandExecutionResult(exitCode, output, "", false, null);
        }
        catch (Exception ex)
        {
            return new CommandExecutionResult(-1, "", "", false, ex.Message);
        }
        finally
        {
            try { File.Delete(tmpOut); }
            catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось удалить временный файл вывода {tmpOut}", ex); }
        }
    }

    private static string RunElevated(string fileName, string arguments, int timeoutMs = 15000)
    {
        var res = RunElevatedWithResult(fileName, arguments, timeoutMs);
        if (!string.IsNullOrEmpty(res.ErrorMessage))
            return $"[ERROR] {res.ErrorMessage}";
        return res.StdOut;
    }

    internal static bool IsValidZapretRoot(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;

        return File.Exists(Path.Combine(dir, "bin", "winws2.exe")) &&
               AssetsExtractor.HasAnyPresetBatFiles(dir);
    }

    internal static string FindZapretRootCore(
        bool useAutoPaths,
        string? customRoot,
        string? exeDir,
        string appDataZapretPath)
    {
        if (!useAutoPaths && !string.IsNullOrWhiteSpace(customRoot) && Directory.Exists(customRoot))
        {
            return customRoot;
        }

        if (!string.IsNullOrEmpty(exeDir))
        {
            var localCandidate = Path.Combine(exeDir, "zapret");
            if (IsValidZapretRoot(localCandidate))
            {
                return localCandidate;
            }

            // Walk ancestors ONLY inside a .NET development build output tree (bin\Debug or bin\Release)
            // matching a repo root with ZapretMirrlyGUI.csproj — never capture arbitrary user dirs like C:\zapret.
            bool isDevBuildOutput =
                exeDir.Contains(@"\bin\Debug", StringComparison.OrdinalIgnoreCase) ||
                exeDir.Contains(@"\bin\Release", StringComparison.OrdinalIgnoreCase) ||
                exeDir.Contains("/bin/Debug", StringComparison.OrdinalIgnoreCase) ||
                exeDir.Contains("/bin/Release", StringComparison.OrdinalIgnoreCase);

            if (isDevBuildOutput)
            {
                var current = exeDir;
                while (!string.IsNullOrEmpty(current))
                {
                    if (File.Exists(Path.Combine(current, "ZapretMirrlyGUI.csproj")))
                    {
                        var devCandidate = Path.Combine(current, "zapret");
                        if (IsValidZapretRoot(devCandidate))
                            return devCandidate;
                        break;
                    }
                    var parent = Directory.GetParent(current)?.FullName;
                    if (parent == current) break;
                    current = parent;
                }
            }
        }

        return appDataZapretPath;
    }

    public static string FindZapretRoot()
    {
        var exePath = Environment.ProcessPath;
        var exeDir = string.IsNullOrEmpty(exePath) ? AppContext.BaseDirectory : Path.GetDirectoryName(exePath);
        return FindZapretRootCore(
            SettingsManager.Instance.UseAutoPaths,
            SettingsManager.Instance.CustomZapretRoot,
            exeDir,
            AssetsExtractor.GetZapretPath());
    }

    public static string FindListsDirectory()
    {
        if (!SettingsManager.Instance.UseAutoPaths)
        {
            var custom = SettingsManager.Instance.CustomListsPath;
            if (!string.IsNullOrWhiteSpace(custom) && Directory.Exists(custom))
            {
                return custom;
            }
        }
        return Path.Combine(FindZapretRoot(), "lists");
    }

    public static string GetWinwsExecutablePath(string? rootOverride = null)
    {
        var root = rootOverride ?? FindZapretRoot();
        var winws2 = Path.Combine(root, "bin", "winws2.exe");
        if (File.Exists(winws2)) return winws2;
        var winws1 = Path.Combine(root, "bin", "winws.exe");
        return File.Exists(winws1) ? winws1 : winws2;
    }

    public static string GetLocalZapretVersion()
    {
        try
        {
            var root = FindZapretRoot();
            var serviceBat = Path.Combine(root, "service.bat");
            if (File.Exists(serviceBat))
            {
                foreach (var line in File.ReadLines(serviceBat).Take(15))
                {
                    var m = Regex.Match(line, @"LOCAL_VERSION=([^\s""]+)", RegexOptions.IgnoreCase);
                    if (m.Success) return m.Groups[1].Value.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ZapretService", "Не удалось прочитать LOCAL_VERSION из service.bat", ex);
        }

        return "2.0.0";
    }

    public static List<string> GetPresets()
    {
        return PresetManager.GetAvailablePresets();
    }

    public static string ParseArgumentsFromBatch(string batchFilename, string? gameFilterMode = null, bool forService = false)
    {
        return PresetManager.BuildFinalWinwsArguments(batchFilename, gameFilterMode, forService);
    }

    public static void StartBypass(string batchFilename, string? gameFilterMode = null)
    {
        lock (_lifecycleLock)
        {
            if (_isShuttingDown)
            {
                Log("[SERVICE] Запуск отменён: приложение завершает работу.");
                return;
            }
            if (IsRunning) StopBypass();
            EnsureNoConflictingServiceBeforeLocalStart();
            KillAllWinwsProcesses();
            System.Threading.Thread.Sleep(250);

            PresetManager.EnsureUserListsExist();
            ListFileHelper.RepairAllListsInDirectory(FindListsDirectory());
            EnableTcpTimestamps();

            var effectiveMode = string.IsNullOrWhiteSpace(gameFilterMode)
                ? PresetManager.GetGameFilterConfig().Mode
                : gameFilterMode.Trim().ToLowerInvariant();

            var root = FindZapretRoot();
            var winwsPath = GetWinwsExecutablePath(root);
            var args = ParseArgumentsFromBatch(batchFilename, effectiveMode, forService: false);
            if (string.IsNullOrWhiteSpace(args))
            {
                Log($"[SERVICE ERROR] Не удалось разобрать аргументы пресета {batchFilename}.");
                OnStatusChanged?.Invoke(false);
                return;
            }

            Log($"[SERVICE] Запуск {batchFilename} (winws2.exe, фоновый режим)...");
            Log($"[CMD] \"{winwsPath}\" {args}");

            bool isAdmin = Program.IsAdministrator();
            var startInfo = isAdmin
                ? new ProcessStartInfo
                {
                    FileName = winwsPath,
                    Arguments = args,
                    WorkingDirectory = Path.Combine(root, "bin"),
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
                : new ProcessStartInfo
                {
                    FileName = winwsPath,
                    Arguments = args,
                    WorkingDirectory = Path.Combine(root, "bin"),
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

            Process? proc = null;
            int exitLogged = 0;

            try
            {
                proc = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                proc.Exited += (s, e) =>
                {
                    int? code = null;
                    try { code = proc.ExitCode; }
                    catch (Exception ex) { AppLogger.Debug("ZapretService", "ExitCode unavailable in Exited event", ex); }

                    bool isCurrent;
                    lock (_processLock)
                    {
                        isCurrent = ReferenceEquals(_runningProcess, proc);
                        if (isCurrent)
                        {
                            _runningProcess = null;
                            _activePreset = "";
                            _activeGameFilterMode = null;
                        }
                    }

                    if (isCurrent && System.Threading.Interlocked.Exchange(ref exitLogged, 1) == 0)
                    {
                        OnStatusChanged?.Invoke(false);
                        string codeSuffix = code.HasValue ? $" (код: {code.Value})" : "";
                        Log($"[SERVICE] Процесс winws2.exe завершён{codeSuffix}.");
                    }
                };

                proc.Start();
                lock (_processLock)
                {
                    _runningProcess = proc;
                    _activePreset = batchFilename;
                    _activeGameFilterMode = effectiveMode;
                }

                // Wait briefly to catch immediate exit caused by WinDivert/service conflicts or bad CLI arguments.
                if (proc.WaitForExit(350))
                {
                    int? exitCode = null;
                    try { exitCode = proc.ExitCode; }
                    catch (Exception ex) { AppLogger.Debug("ZapretService", "ExitCode unavailable after immediate exit", ex); }

                    lock (_processLock)
                    {
                        if (ReferenceEquals(_runningProcess, proc))
                        {
                            _runningProcess = null;
                            _activePreset = "";
                            _activeGameFilterMode = null;
                        }
                    }

                    if (System.Threading.Interlocked.Exchange(ref exitLogged, 1) == 0)
                    {
                        string codeInfo = exitCode.HasValue ? $" (код: {exitCode.Value})" : "";
                        Log($"[SERVICE ERROR] winws2.exe завершился сразу после запуска{codeInfo}. Проверьте конфликт со службой zapret/WinDivert, антивирусом или параметрами пресета.");
                        OnStatusChanged?.Invoke(false);
                    }
                    try { proc.Dispose(); }
                    catch (Exception ex) { AppLogger.Debug("ZapretService", "proc.Dispose failed after immediate exit", ex); }
                    return;
                }

                OnStatusChanged?.Invoke(true);
                Log($"[SERVICE] winws2.exe успешно запущен в фоновом режиме (PID: {proc.Id}).");
            }
            catch (Exception ex)
            {
                Log($"[SERVICE ERROR] Не удалось запустить winws2.exe: {ex.Message}");
                lock (_processLock)
                {
                    if (ReferenceEquals(_runningProcess, proc))
                    {
                        _runningProcess = null;
                        _activePreset = "";
                        _activeGameFilterMode = null;
                    }
                }
                try { proc?.Dispose(); }
                catch (Exception disposeEx) { AppLogger.Debug("ZapretService", "proc.Dispose failed in StartBypass catch", disposeEx); }
                OnStatusChanged?.Invoke(false);
            }
        }
    }

    private static readonly string[] WinDivertServiceNames = { "WinDivert", "WinDivert14" };

    public static bool IsManagedZapretServiceActive()
    {
        try
        {
            string svcStatus = GetServiceStatus().ToUpperInvariant();
            return svcStatus is "RUNNING" or "START_PENDING" or "STOP_PENDING";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ZapretService", "Не удалось проверить статус службы zapret", ex);
            return false;
        }
    }

    public static bool IsAnyZapretProcessRunning()
    {
        foreach (var procName in new[] { "winws2", "winws" })
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                try
                {
                    if (procs.Length > 0)
                        return true;
                }
                finally
                {
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); }
                        catch (Exception ex) { AppLogger.Debug("ZapretService", $"Dispose failed for process {procName}", ex); }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ZapretService", $"Не удалось проверить запущенные процессы {procName}", ex);
            }
        }
        return false;
    }

    public static bool IsAnyWinDivertActive()
    {
        foreach (var driverName in WinDivertServiceNames)
        {
            try
            {
                string st = Win32ServiceManager.GetServiceStatusName(driverName).ToUpperInvariant();
                if (st is "RUNNING" or "START_PENDING" or "STOP_PENDING")
                    return true;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ZapretService", $"Не удалось проверить статус драйвера {driverName}", ex);
            }
        }
        return false;
    }

    private static string? GetActiveWinDivertSummary()
    {
        var active = new List<string>();
        foreach (var driverName in WinDivertServiceNames)
        {
            try
            {
                string st = Win32ServiceManager.GetServiceStatusName(driverName).ToUpperInvariant();
                if (st is "RUNNING" or "START_PENDING" or "STOP_PENDING")
                    active.Add($"{driverName}: {st}");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ZapretService", $"Не удалось получить сводку драйвера {driverName}", ex);
            }
        }
        return active.Count > 0 ? string.Join(", ", active) : null;
    }

    private static bool StopAndUnloadWinDivertInternal(
        Action<string>? onProgress,
        out bool wasActive,
        out string? remainingStatus)
    {
        wasActive = false;
        remainingStatus = null;

        if (!Program.IsAdministrator())
        {
            remainingStatus = GetActiveWinDivertSummary();
            wasActive = remainingStatus != null;
            return !wasActive;
        }

        foreach (var driverName in WinDivertServiceNames)
        {
            string driverStatus = Win32ServiceManager.GetServiceStatusName(driverName).ToUpperInvariant();
            if (driverStatus is not ("RUNNING" or "START_PENDING" or "STOP_PENDING"))
                continue;

            wasActive = true;
            onProgress?.Invoke(LocalizationService.T(
                $"Остановка драйвера {driverName}...",
                $"Stopping {driverName} driver..."));
            Log($"[SERVICE] Остановка и выгрузка драйвера {driverName} ({driverStatus})...");

            Win32ServiceManager.RemoveWin32Service(driverName);

            string afterWin32 = Win32ServiceManager.GetServiceStatusName(driverName).ToUpperInvariant();
            if (afterWin32 is "RUNNING" or "START_PENDING" or "STOP_PENDING")
            {
                ExecuteCommand("sc.exe", $"stop {driverName}");
                ExecuteCommand("sc.exe", $"delete {driverName}");
            }
        }

        if (!wasActive)
            return true;

        // Wait up to 4s for Windows kernel driver handles to finish closing and unload.
        for (int i = 0; i < 20; i++)
        {
            remainingStatus = GetActiveWinDivertSummary();
            if (remainingStatus == null)
                return true;
            System.Threading.Thread.Sleep(200);
        }

        remainingStatus = GetActiveWinDivertSummary();
        return remainingStatus == null;
    }

    private static void EnsureNoConflictingServiceBeforeLocalStart()
    {
        try
        {
            if (IsManagedZapretServiceActive())
            {
                string svcStatus = GetServiceStatus().ToUpperInvariant();
                Log($"[SERVICE] Обнаружена активная служба Windows zapret ({svcStatus}). Остановка и удаление перед запуском GUI...");
                RemoveServiceCore(stopLocalFirst: false);
                return;
            }

            if (!StopAndUnloadWinDivertInternal(onProgress: null, out var wasActive, out var remaining) && wasActive)
            {
                Log($"[SERVICE WARNING] Зависший драйвер WinDivert не удалось полностью выгрузить ({remaining}).");
            }
        }
        catch (Exception ex)
        {
            Log($"[SERVICE WARNING] Ошибка проверки конфликтующих служб: {ex.Message}");
        }
    }

    public static ZapretStopResult StopBypass(bool unloadWinDivert = true, Action<string>? onProgress = null)
    {
        lock (_lifecycleLock)
        {
            bool hadLocalProcess = StopLocalProcessInternal(onProgress);
            bool managedServiceActive = IsManagedZapretServiceActive();
            bool killedOrphans = false;
            bool winDivertWasActive = false;
            bool winDivertStopped = true;
            string? remainingDriverStatus = null;

            if (!managedServiceActive)
            {
                killedOrphans = KillAllWinwsProcessesInternal();

                if (unloadWinDivert)
                {
                    winDivertStopped = StopAndUnloadWinDivertInternal(
                        onProgress,
                        out winDivertWasActive,
                        out remainingDriverStatus);

                    if (winDivertWasActive)
                    {
                        if (winDivertStopped)
                        {
                            Log("[SERVICE] Драйвер WinDivert полностью остановлен.");
                        }
                        else
                        {
                            Log($"[SERVICE WARNING] Драйвер WinDivert всё ещё активен ({remainingDriverStatus}). Возможно, его удерживает сторонний процесс.");
                        }
                    }
                }
            }
            else if (hadLocalProcess)
            {
                Log("[SERVICE] Локальный процесс остановлен. Служба Windows zapret остаётся активной.");
            }

            if (hadLocalProcess || killedOrphans || winDivertWasActive)
            {
                string completionText = remainingDriverStatus != null
                    ? LocalizationService.T(
                        $"Процесс zapret завершён, но WinDivert активен ({remainingDriverStatus}).",
                        $"zapret process stopped, but WinDivert is still active ({remainingDriverStatus}).")
                    : managedServiceActive
                        ? LocalizationService.T(
                            "Локальный процесс zapret завершён. Служба Windows продолжает работу.",
                            "Local zapret process stopped. Windows service remains running.")
                        : LocalizationService.T(
                            "Процесс zapret завершён.",
                            "zapret process stopped.");

                onProgress?.Invoke(completionText);
                Log(winDivertWasActive && winDivertStopped
                    ? "[SERVICE] Процесс zapret и драйвер WinDivert завершены."
                    : "[SERVICE] Процесс zapret завершён.");
            }

            OnStatusChanged?.Invoke(false);

            return new ZapretStopResult(
                hadLocalProcess,
                killedOrphans,
                managedServiceActive,
                winDivertWasActive,
                winDivertStopped,
                remainingDriverStatus);
        }
    }

    private static bool StopLocalProcessInternal(Action<string>? onProgress = null)
    {
        Process? proc;
        lock (_processLock)
        {
            proc = _runningProcess;
            _runningProcess = null;
            _activePreset = "";
            _activeGameFilterMode = null;
        }

        if (proc == null)
            return false;

        try
        {
            if (!proc.HasExited)
            {
                onProgress?.Invoke(LocalizationService.T(
                    "Остановка процесса winws2.exe...",
                    "Stopping winws2.exe process..."));
                Log("[SERVICE] Завершение процесса winws2.exe...");
                proc.Kill(entireProcessTree: true);
                try { proc.WaitForExit(3000); }
                catch (Exception ex) { AppLogger.Debug("ZapretService", "WaitForExit failed while stopping local winws2.exe", ex); }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"[SERVICE ERROR] Ошибка при завершении процесса: {ex.Message}");
            return true;
        }
        finally
        {
            try { proc.Dispose(); }
            catch (Exception ex) { AppLogger.Debug("ZapretService", "proc.Dispose failed in StopLocalProcessInternal", ex); }
        }
    }

    public static void KillAllWinwsProcesses()
    {
        _ = KillAllWinwsProcessesInternal();
    }

    private static bool KillAllWinwsProcessesInternal()
    {
        bool killedAny = false;
        foreach (var procName in new[] { "winws2", "winws" })
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        try
                        {
                            int pid = proc.Id;
                            if (!proc.HasExited)
                            {
                                proc.Kill(true);
                                try { proc.WaitForExit(3000); }
                                catch (Exception ex) { AppLogger.Debug("ZapretService", $"WaitForExit failed for {procName}.exe (PID {pid})", ex); }
                                killedAny = true;
                                Log($"[SERVICE] Принудительно завершен процесс {procName}.exe (PID: {pid})");
                            }
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("ZapretService", $"Не удалось завершить экземпляр {procName}.exe", ex);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[SERVICE ERROR] Не удалось завершить процессы {procName}.exe: {ex.Message}");
            }
        }
        return killedAny;
    }

    public static CommandExecutionResult ExecuteCommandWithResult(string fileName, string arguments, int timeoutMs = 15000)
    {
        try
        {
            var consoleEnc = GetConsoleProcessEncoding();
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = consoleEnc,
                StandardErrorEncoding = consoleEnc
            };
            using var process = Process.Start(startInfo);
            if (process == null)
                return RunElevatedWithResult(fileName, arguments, timeoutMs);

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            bool exited = process.WaitForExit(timeoutMs);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось завершить зависший процесс {fileName}", ex); }
                try { process.WaitForExit(2000); }
                catch (Exception ex) { AppLogger.Debug("ZapretService", $"WaitForExit failed after timeout kill for {fileName}", ex); }
            }

            var output = WaitReadTask(stdoutTask, 2000).Trim();
            var error = WaitReadTask(stderrTask, 2000).Trim();

            if (!exited)
            {
                return new CommandExecutionResult(
                    -1,
                    output,
                    error,
                    TimedOut: true,
                    ErrorMessage: $"Команда {fileName} превысила таймаут ({timeoutMs} мс)");
            }

            int exitCode = process.ExitCode;
            if (exitCode == 5 ||
                output.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
            {
                return RunElevatedWithResult(fileName, arguments, timeoutMs);
            }

            return new CommandExecutionResult(exitCode, output, error, TimedOut: false, ErrorMessage: null);
        }
        catch (Exception ex)
        {
            return new CommandExecutionResult(-1, "", "", TimedOut: false, ErrorMessage: $"Исключение при вызове {fileName}: {ex.Message}");
        }
    }

    public static string ExecuteCommand(string fileName, string arguments)
        => ExecuteCommand(fileName, arguments, 15000);

    public static string ExecuteCommand(string fileName, string arguments, int timeoutMs)
    {
        var res = ExecuteCommandWithResult(fileName, arguments, timeoutMs);
        if (!string.IsNullOrEmpty(res.ErrorMessage))
            return $"[ERROR] {res.ErrorMessage}";
        return res.CombinedOutput;
    }

    public static bool IsServiceInstalled() => Win32ServiceManager.IsServiceInstalled("zapret");
    public static string GetServiceStatus() => Win32ServiceManager.GetServiceStatusName("zapret");

    public static string FormatServiceStatusRu(string? rawStatus)
    {
        return (rawStatus ?? "").ToUpperInvariant() switch
        {
            "RUNNING" => LocalizationService.T("Работает", "Running"),
            "STOPPED" or "ОТКЛЮЧЕН" => LocalizationService.T("Остановлена", "Stopped"),
            "START_PENDING" => LocalizationService.T("Запускается", "Starting"),
            "STOP_PENDING" => LocalizationService.T("Останавливается", "Stopping"),
            "NOT_INSTALLED" or "НЕ УСТАНОВЛЕНА" => LocalizationService.T("Не установлена", "Not installed"),
            _ => string.IsNullOrWhiteSpace(rawStatus) ? LocalizationService.T("Неизвестно", "Unknown") : rawStatus
        };
    }

    private static string ExtractFirstUsefulLine(params string?[] candidates)
    {
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var line = raw
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => !string.IsNullOrEmpty(l));
            if (!string.IsNullOrEmpty(line))
                return line;
        }
        return "";
    }

    internal static bool StartAndVerifyService(string serviceName, out string? failureReason)
    {
        failureReason = null;
        var win32Start = Win32ServiceManager.StartWin32ServiceDetailed(serviceName);
        CommandExecutionResult? scRes = null;

        if (!win32Start.Success)
        {
            Log($"[SERVICE WARNING] Win32 StartService({serviceName}) завершился ошибкой: {win32Start.ErrorMessage}. Пробуем sc.exe start...");
            scRes = ExecuteCommandWithResult("sc.exe", $"start {serviceName}", timeoutMs: 15000);
            Log($"[SERVICE] sc.exe start {serviceName}: exit={scRes.ExitCode}, timedOut={scRes.TimedOut}, out={ExtractFirstUsefulLine(scRes.StdOut, scRes.StdErr, scRes.ErrorMessage)}");

            var afterFallback = Win32ServiceManager.QueryServiceStatusDetailed(serviceName);
            bool scAccepted = scRes.Success || scRes.ExitCode == 1056;
            if (!scAccepted && afterFallback.StatusName is not ("RUNNING" or "START_PENDING"))
            {
                var detailParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(win32Start.ErrorMessage))
                    detailParts.Add(win32Start.ErrorMessage);

                if (scRes.TimedOut)
                    detailParts.Add($"sc.exe: timeout");
                else if (!string.IsNullOrWhiteSpace(scRes.ErrorMessage))
                    detailParts.Add($"sc.exe: {scRes.ErrorMessage}");
                else
                {
                    var scDetail = ExtractFirstUsefulLine(scRes.StdErr, scRes.StdOut);
                    detailParts.Add(string.IsNullOrEmpty(scDetail)
                        ? $"sc.exe exit={scRes.ExitCode}"
                        : $"sc.exe exit={scRes.ExitCode}: {scDetail}");
                }

                if (afterFallback.Installed)
                {
                    detailParts.Add($"status={afterFallback.StatusName}, win32Exit={afterFallback.Win32ExitCode}");
                }
                else
                {
                    detailParts.Add($"status={afterFallback.StatusName}");
                }

                failureReason = string.Join("; ", detailParts);
                return false;
            }
        }

        // Poll actual service status for up to 5 seconds and confirm it stays RUNNING.
        Win32ServiceManager.ServiceStatusSnapshot lastSnap = Win32ServiceManager.QueryServiceStatusDetailed(serviceName);
        for (int i = 0; i < 25; i++)
        {
            lastSnap = Win32ServiceManager.QueryServiceStatusDetailed(serviceName);
            if (lastSnap.StatusName == "RUNNING")
            {
                System.Threading.Thread.Sleep(400);
                var confirmSnap = Win32ServiceManager.QueryServiceStatusDetailed(serviceName);
                if (confirmSnap.StatusName == "RUNNING")
                    return true;

                lastSnap = confirmSnap;
                break;
            }

            if (lastSnap.StatusName != "START_PENDING")
                break;

            System.Threading.Thread.Sleep(200);
        }

        var parts = new List<string> { $"status={lastSnap.StatusName}" };
        if (lastSnap.Win32ExitCode != 0)
            parts.Add($"win32Exit={lastSnap.Win32ExitCode}");
        if (lastSnap.ServiceSpecificExitCode != 0)
            parts.Add($"serviceExit={lastSnap.ServiceSpecificExitCode}");
        if (!win32Start.Success && !string.IsNullOrWhiteSpace(win32Start.ErrorMessage))
            parts.Add(win32Start.ErrorMessage);
        if (scRes != null && !scRes.Success)
        {
            var scLine = ExtractFirstUsefulLine(scRes.ErrorMessage, scRes.StdErr, scRes.StdOut);
            if (!string.IsNullOrEmpty(scLine))
                parts.Add($"sc.exe: {scLine}");
        }

        failureReason = string.Join("; ", parts);
        return false;
    }

    public static ServiceInstallResult InstallServiceDetailed(string batchFilename, string? gameFilterMode = null)
    {
        Log("[SERVICE] Остановка и удаление предыдущей службы zapret...");
        RemoveService();

        EnableTcpTimestamps();
        PresetManager.EnsureUserListsExist();
        ListFileHelper.RepairAllListsInDirectory(FindListsDirectory());

        if (!ServiceStagingManager.PrepareAndVerifyServiceDirectory(out var serviceRoot, out var stageError))
        {
            Log($"[SERVICE ERROR] Не удалось подготовить защищённый каталог службы: {stageError}");
            return new ServiceInstallResult(
                false,
                false,
                false,
                LocalizationService.T(
                    $"Ошибка подготовки защищённого каталога службы: {stageError}",
                    $"Failed to prepare hardened service directory: {stageError}"));
        }

        var winwsPath = Path.Combine(serviceRoot, "bin", "winws2.exe");
        var args = ParseArgumentsFromBatch(batchFilename, gameFilterMode, forService: true);
        if (string.IsNullOrWhiteSpace(args))
        {
            ServiceStagingManager.CleanupServiceDirectory();
            return new ServiceInstallResult(
                false,
                false,
                false,
                LocalizationService.T(
                    "Ошибка разбора параметров выбранного пресета для службы.",
                    "Failed to parse selected preset arguments for service."));
        }

        if (!ServiceStagingManager.VerifyServiceIntegrity(serviceRoot, out var preCreateErr))
        {
            ServiceStagingManager.CleanupServiceDirectory();
            Log($"[SERVICE ERROR] Нарушена целостность файлов перед созданием службы: {preCreateErr}");
            return new ServiceInstallResult(
                false,
                false,
                false,
                LocalizationService.T(
                    $"Ошибка целостности файлов службы: {preCreateErr}",
                    $"Service file integrity check failed: {preCreateErr}"));
        }

        var binaryPathWithArgs = $"\"{winwsPath}\" {args}";
        Log($"[SERVICE] Установка службы Windows zapret ({winwsPath}): {binaryPathWithArgs}");

        var createWin32 = Win32ServiceManager.CreateWinwsServiceDetailed(
            "zapret",
            "zapret",
            binaryPathWithArgs,
            "Zapret DPI bypass software");

        bool created = createWin32.Success;
        string? createError = createWin32.ErrorMessage;

        if (!created)
        {
            var escaped = binaryPathWithArgs.Replace("\"", "\\\"");
            var scCreate = ExecuteCommandWithResult("sc.exe", $"create zapret binPath= \"{escaped}\" DisplayName= \"zapret\" start= auto", timeoutMs: 15000);
            created = scCreate.Success || Win32ServiceManager.IsServiceInstalled("zapret");
            if (!created)
            {
                var scLine = ExtractFirstUsefulLine(scCreate.ErrorMessage, scCreate.StdErr, scCreate.StdOut);
                createError = string.IsNullOrEmpty(scLine)
                    ? $"{createWin32.ErrorMessage}; sc.exe exit={scCreate.ExitCode}"
                    : $"{createWin32.ErrorMessage}; sc.exe: {scLine}";
            }
        }

        if (!created)
        {
            ServiceStagingManager.CleanupServiceDirectory();
            Log($"[SERVICE ERROR] Не удалось создать службу zapret: {createError}");
            return new ServiceInstallResult(
                false,
                false,
                false,
                LocalizationService.T(
                    $"Ошибка при установке службы zapret: {createError}",
                    $"Failed to install zapret service: {createError}"));
        }

        if (!ServiceStagingManager.VerifyServiceIntegrity(serviceRoot, out var preStartErr))
        {
            RemoveService();
            Log($"[SERVICE ERROR] Повторная проверка целостности перед запуском не пройдена: {preStartErr}");
            return new ServiceInstallResult(
                false,
                false,
                false,
                LocalizationService.T(
                    $"Ошибка целостности файлов службы перед запуском: {preStartErr}",
                    $"Pre-start service integrity check failed: {preStartErr}"));
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\zapret", true);
            if (key != null)
            {
                var strategyName = Path.GetFileNameWithoutExtension(batchFilename);
                key.SetValue("zapret-discord-youtube", strategyName);
            }
        }
        catch (Exception ex)
        {
            Log($"[SERVICE WARNING] Не удалось записать имя стратегии в реестр: {ex.Message}");
        }

        Log("[SERVICE] Запуск службы zapret...");
        if (StartAndVerifyService("zapret", out var startError))
        {
            Log("[SERVICE] Служба zapret установлена и запущена (RUNNING).");
            return new ServiceInstallResult(
                true,
                true,
                true,
                LocalizationService.T("Служба успешно установлена и запущена.", "Service installed and started."));
        }

        Log($"[SERVICE ERROR] Служба zapret установлена, но не запущена: {startError}");
        return new ServiceInstallResult(
            false,
            IsServiceInstalled(),
            false,
            LocalizationService.T(
                $"Служба установлена, но не запущена: {startError}",
                $"Service installed, but failed to start: {startError}"));
    }

    public static string InstallService(string batchFilename, string? gameFilterMode = null)
        => InstallServiceDetailed(batchFilename, gameFilterMode).Message;

    public static string? GetInstalledServiceStrategy()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\zapret");
            var val = key?.GetValue("zapret-discord-youtube")?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(val)) return null;
            return val.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ? val : val + ".bat";
        }
        catch (Exception ex)
        {
            AppLogger.Debug("ZapretService", "Не удалось прочитать стратегию службы из реестра", ex);
            return null;
        }
    }

    public static string RemoveService()
    {
        lock (_lifecycleLock)
        {
            return RemoveServiceCore(stopLocalFirst: true);
        }
    }

    private static string RemoveServiceCore(bool stopLocalFirst)
    {
        Log("[SERVICE] Остановка и удаление службы zapret...");
        if (stopLocalFirst)
        {
            StopLocalProcessInternal();
        }

        Win32ServiceManager.RemoveWin32Service("zapret");
        Win32ServiceManager.RemoveWin32Service("WinDivert");
        Win32ServiceManager.RemoveWin32Service("WinDivert14");

        ExecuteCommand("sc.exe", "stop zapret");
        ExecuteCommand("sc.exe", "delete zapret");
        ExecuteCommand("sc.exe", "stop WinDivert");
        ExecuteCommand("sc.exe", "delete WinDivert");
        ExecuteCommand("sc.exe", "stop WinDivert14");
        ExecuteCommand("sc.exe", "delete WinDivert14");

        for (int i = 0; i < 20; i++)
        {
            string st = GetServiceStatus().ToUpperInvariant();
            if (st is not ("RUNNING" or "START_PENDING" or "STOP_PENDING") &&
                GetActiveWinDivertSummary() == null)
            {
                break;
            }
            System.Threading.Thread.Sleep(200);
        }

        KillAllWinwsProcesses();
        OnStatusChanged?.Invoke(false);
        ServiceStagingManager.CleanupServiceDirectory();
        return "Служба zapret удалена.";
    }

    internal static void LogExternal(string message) => Log(message);

    public static void Log(string message)
    {
        var formatted = $"{DateTime.Now:HH:mm:ss} {message}";
        lock (_logHistory)
        {
            _logHistory.Enqueue(formatted);
            while (_logHistory.Count > MaxLogHistory)
            {
                _logHistory.Dequeue();
            }
        }
        OnLogReceived?.Invoke(formatted);
        AppLogger.WriteRawLine(formatted);
    }

    public static IReadOnlyList<string> GetLogHistory()
    {
        lock (_logHistory)
        {
            return _logHistory.ToArray();
        }
    }

    public static bool TryParseNetshTimestampsEnabled(string? netshOutput, out bool enabled)
    {
        enabled = false;
        if (string.IsNullOrWhiteSpace(netshOutput))
            return false;

        foreach (var raw in netshOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.IndexOf("RFC 1323", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("timestamps", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("метки времени", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            int colon = line.IndexOf(':');
            string val = colon >= 0 ? line.Substring(colon + 1).Trim() : line;

            if (Regex.IsMatch(val, @"\b(enabled|включен[аоы]?)\b", RegexOptions.IgnoreCase))
            {
                enabled = true;
                return true;
            }
            if (Regex.IsMatch(val, @"\b(disabled|отключен[аоы]?)\b", RegexOptions.IgnoreCase))
            {
                enabled = false;
                return true;
            }
        }

        return false;
    }

    public static bool AreTcpTimestampsEnabled()
    {
        try
        {
            var output = ExecuteCommand("netsh.exe", "interface tcp show global");
            if (TryParseNetshTimestampsEnabled(output, out bool liveEnabled))
                return liveEnabled;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ZapretService", "Ошибка проверки TCP Timestamps через netsh", ex);
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\Tcpip\Parameters");
            var val = key?.GetValue("Tcp1323Opts");
            if (val != null)
            {
                int opts = Convert.ToInt32(val);
                return (opts & 2) != 0;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ZapretService", "Ошибка чтения Tcp1323Opts из реестра", ex);
        }

        return false;
    }

    public static void EnableTcpTimestamps()
    {
        bool liveEnabled = false;
        try
        {
            var statusOutput = ExecuteCommand("netsh.exe", "interface tcp show global");
            if (TryParseNetshTimestampsEnabled(statusOutput, out bool parsed))
                liveEnabled = parsed;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ZapretService", "Ошибка предварительной проверки TCP Timestamps через netsh", ex);
        }

        // Windows Tcp1323Opts is a bitmask: bit 0 (1) = Window Scaling, bit 1 (2) = Timestamps, 3 = both.
        // Repair existing registry entries where bit 1 was cleared (e.g. legacy value 1 from older builds).
        bool registryRepaired = false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\Tcpip\Parameters", true);
            var rawVal = key?.GetValue("Tcp1323Opts");
            if (key != null && rawVal != null)
            {
                int opts = Convert.ToInt32(rawVal);
                if ((opts & 2) == 0)
                {
                    int fixedOpts = (opts & 1) | 2;
                    key.SetValue("Tcp1323Opts", fixedOpts, Microsoft.Win32.RegistryValueKind.DWord);
                    registryRepaired = true;
                    Log($"[SERVICE] Исправлен Tcp1323Opts в реестре ({opts} -> {fixedOpts}) для включения RFC 1323 Timestamps.");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[SERVICE WARNING] Не удалось проверить/обновить Tcp1323Opts в реестре: {ex.Message}");
        }

        if (liveEnabled && !registryRepaired)
            return;

        try
        {
            var res = ExecuteCommand("netsh.exe", "interface tcp set global timestamps=enabled");
            var verifyOutput = ExecuteCommand("netsh.exe", "interface tcp show global");
            if (TryParseNetshTimestampsEnabled(verifyOutput, out bool nowEnabled) && nowEnabled)
            {
                Log("[SERVICE] TCP Timestamps включены (netsh interface tcp set global timestamps=enabled).");
            }
            else
            {
                Log($"[SERVICE WARNING] Не удалось подтвердить включение TCP Timestamps (netsh): {res.Trim()}");
            }
        }
        catch (Exception ex)
        {
            Log($"[SERVICE WARNING] Ошибка включения TCP Timestamps через netsh: {ex.Message}");
        }
    }

    private static HttpClient CreatePinnedHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretMirrlyGUI/2.2.1");
        return client;
    }

    private static bool VerifySha256(byte[] data, string expectedHex)
    {
        byte[] actualHash = SHA256.HashData(data);
        byte[] expectedBytes = Convert.FromHexString(expectedHex);
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedBytes);
    }

    private static bool ValidateIpsetContent(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;

        int entryCount = 0;
        foreach (var raw in content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;

            int slash = line.IndexOf('/');
            string ipPart = slash >= 0 ? line.Substring(0, slash) : line;
            if (!IPAddress.TryParse(ipPart, out var addr)) return false;

            if (slash >= 0)
            {
                if (!int.TryParse(line.Substring(slash + 1), out int prefix)) return false;
                int maxPrefix = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
                if (prefix < 0 || prefix > maxPrefix) return false;
            }

            entryCount++;
        }

        return entryCount > 0;
    }

    private static bool ValidateHostsContent(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;

        int entryCount = 0;
        foreach (var raw in content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;

            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;
            if (!IPAddress.TryParse(parts[0], out _)) return false;

            for (int i = 1; i < parts.Length; i++)
            {
                var host = parts[i];
                if (!Regex.IsMatch(host, @"^[A-Za-z0-9]([A-Za-z0-9\-\.]{0,251}[A-Za-z0-9])?$"))
                    return false;
            }

            entryCount++;
        }

        return entryCount > 0;
    }

    public static async Task<bool> UpdateIpsetListAsync()
    {
        var ipsetFile = Path.Combine(FindListsDirectory(), "ipset-all.txt");
        var backupFile = ipsetFile + ".backup";
        string url = $"https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/{PinnedFlowsealCommit}/.service/ipset-service.txt";

        try
        {
            Log($"[SERVICE] Скачивание ipset-all.txt (commit {PinnedFlowsealCommit[..8]})...");
            using var client = CreatePinnedHttpClient(TimeSpan.FromSeconds(12));
            var response = await client.GetAsync(url);
            if (response.IsSuccessStatusCode)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync();
                if (!VerifySha256(bytes, ExpectedIpsetSha256))
                {
                    Log("[SERVICE ERROR] Нарушена контрольная сумма SHA-256 файла ipset-service.txt. Запись отменена.");
                    return false;
                }

                var content = Encoding.UTF8.GetString(bytes);
                if (!ValidateIpsetContent(content))
                {
                    Log("[SERVICE ERROR] Формат загруженного ipset-service.txt не прошёл валидацию.");
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(ipsetFile)!);
                ListFileHelper.WriteNormalizedText(ipsetFile, content);

                if (File.Exists(backupFile)) File.Delete(backupFile);
                File.Copy(ipsetFile, backupFile);
                var applyRes = ApplyListChangesToActiveBypass();
                if (!string.IsNullOrEmpty(applyRes.Error))
                {
                    Log($"[SERVICE WARNING] ipset-all.txt сохранён, но возникла ошибка применения: {applyRes.Error}");
                }

                Log("[SERVICE] Список ipset-all.txt успешно проверен (SHA-256) и обновлен.");
                return true;
            }
            else
            {
                Log($"[SERVICE ERROR] Ошибка скачивания ipset (HTTP {(int)response.StatusCode}). Пробуем резервную копию...");
                if (File.Exists(backupFile))
                {
                    File.Copy(backupFile, ipsetFile, overwrite: true);
                    ListFileHelper.RepairFileIfCorrupted(ipsetFile);
                    ApplyListChangesToActiveBypass();
                    return true;
                }
                return false;
            }
        }
        catch (Exception ex)
        {
            Log($"[SERVICE ERROR] Ошибка сети при обновлении ipset: {ex.Message}. Пробуем резервную копию...");
            if (File.Exists(backupFile))
            {
                File.Copy(backupFile, ipsetFile, overwrite: true);
                ListFileHelper.RepairFileIfCorrupted(ipsetFile);
                ApplyListChangesToActiveBypass();
                return true;
            }
            return false;
        }
    }

    public static ListApplyResult ApplyListChangesToActiveBypass()
        => ApplyConfigChangesToActiveBypass(rebuildServiceCommandLine: false, syncActiveFakes: false);

    public static ListApplyResult ApplyConfigChangesToActiveBypass(
        bool rebuildServiceCommandLine = false,
        bool syncActiveFakes = false)
    {
        bool localRunning = IsRunning;
        bool serviceInstalled = IsServiceInstalled();
        bool serviceRunning = serviceInstalled &&
                              string.Equals(GetServiceStatus(), "RUNNING", StringComparison.OrdinalIgnoreCase);

        bool serviceSynced = false;
        bool serviceRestarted = false;
        bool localRestarted = false;
        string? error = null;

        string freshGameFilterMode = PresetManager.GetGameFilterConfig().Mode;
        string presetToRestart = !string.IsNullOrWhiteSpace(ActivePreset)
            ? ActivePreset
            : (!string.IsNullOrWhiteSpace(SettingsManager.Instance.LastSelectedPreset)
                ? SettingsManager.Instance.LastSelectedPreset
                : "general.bat");

        if (serviceInstalled)
        {
            if (rebuildServiceCommandLine && serviceRunning)
            {
                string servicePreset = GetInstalledServiceStrategy() ?? presetToRestart;
                var presetPath = Path.Combine(FindZapretRoot(), servicePreset);
                if (!File.Exists(presetPath))
                    servicePreset = presetToRestart;

                var installRes = InstallServiceDetailed(servicePreset, freshGameFilterMode);
                serviceSynced = installRes.ServiceInstalled;
                serviceRestarted = installRes.Success && installRes.ServiceRunning;
                if (serviceRestarted)
                {
                    Log($"[SERVICE] Параметры обновлены, служба zapret переустановлена и перезапущена ({servicePreset}).");
                }
                else
                {
                    error = installRes.Message;
                    Log($"[SERVICE ERROR] Не удалось применить новые параметры к службе zapret: {installRes.Message}");
                }
            }
            else
            {
                serviceSynced = ServiceStagingManager.SyncListsIfServiceInstalled(out var syncErr);
                if (!serviceSynced)
                {
                    error = syncErr ?? LocalizationService.T("Не удалось синхронизировать списки со службой.", "Failed to sync lists to service.");
                    Log($"[SERVICE ERROR] {error}");
                }
                else if (syncActiveFakes)
                {
                    if (!ServiceStagingManager.SyncActiveFakeBinsIfServiceInstalled(out var fakeErr))
                    {
                        serviceSynced = false;
                        error = fakeErr ?? LocalizationService.T("Не удалось синхронизировать активные UDP-фейки со службой.", "Failed to sync active UDP fakes to service.");
                        Log($"[SERVICE ERROR] {error}");
                    }
                }

                if (serviceSynced && serviceRunning)
                {
                    bool stopped = Win32ServiceManager.StopWin32Service("zapret");
                    if (!stopped)
                    {
                        ExecuteCommand("sc.exe", "stop zapret");
                    }

                    for (int i = 0; i < 25; i++)
                    {
                        var st = GetServiceStatus();
                        if (!string.Equals(st, "RUNNING", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(st, "STOP_PENDING", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                        System.Threading.Thread.Sleep(200);
                    }

                    if (StartAndVerifyService("zapret", out var restartErr))
                    {
                        serviceRestarted = true;
                        Log("[SERVICE] Файлы синхронизированы, служба zapret перезапущена.");
                    }
                    else
                    {
                        error = LocalizationService.T(
                            $"Не удалось перезапустить службу zapret: {restartErr}",
                            $"Failed to restart zapret service: {restartErr}");
                        Log($"[SERVICE ERROR] {error}");
                    }
                }
            }
        }

        if (localRunning && !(rebuildServiceCommandLine && serviceRunning))
        {
            StartBypass(presetToRestart, freshGameFilterMode);
            localRestarted = IsRunning;
            if (localRestarted)
            {
                Log($"[SERVICE] Параметры обновлены, процесс winws2.exe перезапущен ({presetToRestart}).");
            }
            else if (error == null)
            {
                error = LocalizationService.T("Не удалось перезапустить winws2.exe после применения изменений.", "Failed to restart winws2.exe after applying changes.");
            }
        }

        return new ListApplyResult(localRestarted, serviceSynced, serviceRestarted, error);
    }

    public static async Task<(bool NeedsUpdate, string CurrentStatus, string? DownloadedContent)> CheckHostsStatusAsync()
    {
        var hostsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
        string url = $"https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/{PinnedFlowsealCommit}/.service/hosts";

        try
        {
            if (!File.Exists(hostsFile))
                return (true, LocalizationService.T("Файл hosts не найден", "hosts file not found"), null);

            string? remoteContent = null;
            bool hashMismatch = false;
            try
            {
                using var client = CreatePinnedHttpClient(TimeSpan.FromSeconds(10));
                var response = await client.GetAsync(url);
                if (response.IsSuccessStatusCode)
                {
                    var bytes = await response.Content.ReadAsByteArrayAsync();
                    if (VerifySha256(bytes, ExpectedHostsSha256))
                    {
                        var candidate = Encoding.UTF8.GetString(bytes);
                        if (ValidateHostsContent(candidate))
                            remoteContent = candidate;
                    }
                    else
                    {
                        hashMismatch = true;
                        Log("[SERVICE ERROR] Ошибка проверки SHA-256 эталонного файла hosts Flowseal.");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ZapretService", "Не удалось загрузить эталонный hosts из Flowseal", ex, mirrorToUi: true);
            }

            if (hashMismatch)
                return (false, LocalizationService.T("Ошибка проверки SHA-256 эталонного hosts Flowseal", "Flowseal hosts SHA-256 verification failed"), null);

            var localContent = await File.ReadAllTextAsync(hostsFile, Encoding.UTF8);

            // Flowseal v2.0.0 checks for stale youtube.com / youtu.be entries in hosts
            if (localContent.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                localContent.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                return (true, LocalizationService.T("В hosts обнаружены записи youtube.com/youtu.be, которые могут нарушать работу YouTube", "youtube.com/youtu.be entries found in hosts; may break YouTube"), remoteContent);
            }

            if (string.IsNullOrWhiteSpace(remoteContent))
            {
                return (false, LocalizationService.T("Не удалось загрузить эталонный hosts из Flowseal (проверка локально)", "Could not download Flowseal reference hosts (checked locally)"), null);
            }

            var remoteLines = remoteContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrEmpty(l))
                .ToList();

            if (remoteLines.Count == 0)
                return (false, LocalizationService.T("Файл hosts актуален", "hosts file is up to date"), remoteContent);

            bool hasFirst = localContent.Contains(remoteLines.First(), StringComparison.OrdinalIgnoreCase);
            bool hasLast = localContent.Contains(remoteLines.Last(), StringComparison.OrdinalIgnoreCase);

            return (hasFirst && hasLast)
                ? (false, LocalizationService.T("Файл hosts в актуальном состоянии (Flowseal)", "hosts file is up to date (Flowseal)"), remoteContent)
                : (true, LocalizationService.T("Требуется обновление записей hosts из Flowseal", "Flowseal hosts entries update recommended"), remoteContent);
        }
        catch (Exception ex)
        {
            return (false, LocalizationService.T($"Ошибка проверки hosts: {ex.Message}", $"hosts check error: {ex.Message}"), null);
        }
    }

    private static readonly Regex ManagedHostsStartRegex = new(
        @"^\s*#\s*zapret-discord-youtube\s+start\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ManagedHostsEndRegex = new(
        @"^\s*#\s*zapret-discord-youtube\s+end\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string RemoveManagedZapretHostsBlocks(
        string? content,
        out int removedEntryCount,
        out int removedBlockCount)
    {
        removedEntryCount = 0;
        removedBlockCount = 0;

        if (string.IsNullOrEmpty(content))
            return "";

        bool hadTrailingNewline = content.EndsWith('\n') || content.EndsWith('\r');
        string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (hadTrailingNewline && lines.Length > 0 && lines[^1].Length == 0)
        {
            Array.Resize(ref lines, lines.Length - 1);
        }

        var preserved = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (ManagedHostsStartRegex.IsMatch(lines[i]))
            {
                int closingIndex = -1;
                for (int j = i + 1; j < lines.Length; j++)
                {
                    if (ManagedHostsStartRegex.IsMatch(lines[j]))
                    {
                        // Current start marker is unclosed; do not consume across another block.
                        break;
                    }

                    if (ManagedHostsEndRegex.IsMatch(lines[j]))
                    {
                        closingIndex = j;
                        break;
                    }
                }

                if (closingIndex >= 0)
                {
                    removedBlockCount++;
                    for (int k = i + 1; k < closingIndex; k++)
                    {
                        var trimmed = lines[k].Trim();
                        if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith('#'))
                            removedEntryCount++;
                    }

                    i = closingIndex;
                    // Avoid stacking duplicate blank lines around a removed block.
                    if (i + 1 < lines.Length &&
                        string.IsNullOrWhiteSpace(lines[i + 1]) &&
                        (preserved.Count == 0 || string.IsNullOrWhiteSpace(preserved[^1])))
                    {
                        i++;
                    }
                    continue;
                }
            }

            preserved.Add(lines[i]);
        }

        while (preserved.Count > 0 && string.IsNullOrWhiteSpace(preserved[^1]) && removedBlockCount > 0)
        {
            preserved.RemoveAt(preserved.Count - 1);
        }

        if (preserved.Count == 0)
            return "";

        var result = string.Join("\r\n", preserved);
        if (hadTrailingNewline || removedBlockCount > 0)
            result += "\r\n";
        return result;
    }

    public static async Task<(bool Success, int RemovedCount)> CleanHostsDiscordEntriesAsync()
    {
        var hostsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
        try
        {
            Log("[SERVICE] Очистка управляемых блоков Zapret в файле hosts...");
            if (!File.Exists(hostsFile)) return (true, 0);

            var localContent = await File.ReadAllTextAsync(hostsFile, Encoding.UTF8);
            var cleanedContent = RemoveManagedZapretHostsBlocks(
                localContent,
                out int removedEntries,
                out int removedBlocks);

            if (removedBlocks <= 0)
            {
                Log("[SERVICE] В файле hosts нет управляемых блоков Zapret.");
                return (true, 0);
            }

            try
            {
                await File.WriteAllTextAsync(hostsFile, cleanedContent, ListFileHelper.Utf8NoBom);
                ExecuteCommandWithResult("ipconfig.exe", "/flushdns", timeoutMs: 10000);
            }
            catch (UnauthorizedAccessException)
            {
                var tempFile = Path.GetTempFileName();
                try
                {
                    await File.WriteAllTextAsync(tempFile, cleanedContent, ListFileHelper.Utf8NoBom);
                    var arguments = $"/c copy /y \"{tempFile}\" \"{hostsFile}\" && ipconfig /flushdns";
                    var elevatedRes = RunElevatedWithResult("cmd.exe", arguments, timeoutMs: 15000);
                    if (!elevatedRes.Success)
                    {
                        var reason = ExtractFirstUsefulLine(elevatedRes.ErrorMessage, elevatedRes.StdErr, elevatedRes.StdOut);
                        Log($"[SERVICE ERROR] Не удалось очистить hosts с повышением прав: {reason}");
                        return (false, 0);
                    }
                }
                finally
                {
                    try { File.Delete(tempFile); }
                    catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось удалить временный файл hosts {tempFile}", ex); }
                }
            }

            int reportedRemoved = removedEntries > 0 ? removedEntries : removedBlocks;
            Log($"[SERVICE] Удалены управляемые блоки Zapret из hosts (блоков: {removedBlocks}, записей: {reportedRemoved}).");
            return (true, reportedRemoved);
        }
        catch (Exception ex)
        {
            Log($"[SERVICE ERROR] Ошибка при очистке hosts: {ex.Message}");
            return (false, 0);
        }
    }

    public static async Task<bool> ApplyHostsUpdateAsync(string? content)
    {
        var hostsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

        try
        {
            Log("[SERVICE] Обновление файла hosts...");

            if (string.IsNullOrWhiteSpace(content))
            {
                Log("[SERVICE ERROR] Отклонена попытка записи пустого содержимого hosts.");
                return false;
            }

            var rawBytes = Encoding.UTF8.GetBytes(content);
            if (!VerifySha256(rawBytes, ExpectedHostsSha256) || !ValidateHostsContent(content))
            {
                Log("[SERVICE ERROR] Отклонена запись hosts: не пройдена проверка SHA-256 или формата.");
                return false;
            }

            var localContent = File.Exists(hostsFile) ? await File.ReadAllTextAsync(hostsFile, Encoding.UTF8) : "";
            var cleanContent = RemoveManagedZapretHostsBlocks(localContent, out _, out _).TrimEnd();

            var managedBlock = "# zapret-discord-youtube start\r\n" + content.Trim() + "\r\n# zapret-discord-youtube end";
            var newHostsContent = string.IsNullOrEmpty(cleanContent)
                ? managedBlock + "\r\n"
                : cleanContent + "\r\n\r\n" + managedBlock + "\r\n";

            try
            {
                await File.WriteAllTextAsync(hostsFile, newHostsContent, ListFileHelper.Utf8NoBom);
                ExecuteCommandWithResult("ipconfig.exe", "/flushdns", timeoutMs: 10000);
            }
            catch (UnauthorizedAccessException)
            {
                var tempFile = Path.GetTempFileName();
                try
                {
                    await File.WriteAllTextAsync(tempFile, newHostsContent, ListFileHelper.Utf8NoBom);
                    var arguments = $"/c copy /y \"{tempFile}\" \"{hostsFile}\" && ipconfig /flushdns";
                    var elevatedRes = RunElevatedWithResult("cmd.exe", arguments, timeoutMs: 15000);
                    if (!elevatedRes.Success)
                    {
                        var reason = ExtractFirstUsefulLine(elevatedRes.ErrorMessage, elevatedRes.StdErr, elevatedRes.StdOut);
                        Log($"[SERVICE ERROR] Не удалось обновить hosts с повышением прав: {reason}");
                        return false;
                    }
                }
                finally
                {
                    try { File.Delete(tempFile); }
                    catch (Exception ex) { AppLogger.Warn("ZapretService", $"Не удалось удалить временный файл hosts {tempFile}", ex); }
                }
            }

            Log("[SERVICE] Файл hosts обновлён после проверки SHA-256.");
            return true;
        }
        catch (Exception ex)
        {
            Log($"[SERVICE ERROR] Исключение при обновлении hosts: {ex.Message}");
            return false;
        }
    }

    public static async Task<(bool UpdateAvailable, bool IsError, string CurrentVersion, string LatestVersion, string DownloadUrl, string StatusText)> CheckForUpdatesAsync()
    {
        string currentVersion = GetLocalZapretVersion();
        const string fallbackUrl = "https://github.com/Flowseal/zapret-discord-youtube/releases/latest";
        const string latestReleaseApiUrl = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/latest";

        try
        {
            using var client = CreatePinnedHttpClient(TimeSpan.FromSeconds(8));
            using var response = await client.GetAsync(latestReleaseApiUrl);

            if (!response.IsSuccessStatusCode)
            {
                string bodySnippet = "";
                try { bodySnippet = await response.Content.ReadAsStringAsync(); }
                catch (Exception ex) { AppLogger.Debug("ZapretService", "Не удалось прочитать тело ответа GitHub API при ошибке", ex); }
                bool isRateLimit = AppUpdateService.IsRateLimitResponse(response, bodySnippet);
                string errMsg = isRateLimit
                    ? LocalizationService.T(
                        $"Превышен лимит запросов GitHub API (HTTP {(int)response.StatusCode}). Повторите позже.",
                        $"GitHub API rate limit exceeded (HTTP {(int)response.StatusCode}). Try again later.")
                    : LocalizationService.T(
                        $"Ошибка проверки версии ядра (HTTP {(int)response.StatusCode}).",
                        $"Core version check failed (HTTP {(int)response.StatusCode}).");
                Log($"[UPDATER ERROR] {errMsg}");
                return (false, true, currentVersion, currentVersion, fallbackUrl, errMsg);
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var latestVersion = root.TryGetProperty("tag_name", out var tagProp)
                ? (tagProp.GetString() ?? "").Trim()
                : "";
            var releaseUrl = root.TryGetProperty("html_url", out var urlProp)
                ? (urlProp.GetString() ?? "").Trim()
                : fallbackUrl;

            if (string.IsNullOrEmpty(latestVersion))
            {
                string errMsg = LocalizationService.T("Получен пустой ответ от GitHub Releases.", "Empty response from GitHub Releases.");
                Log($"[UPDATER ERROR] {errMsg}");
                return (false, true, currentVersion, currentVersion, fallbackUrl, errMsg);
            }

            if (AppUpdateService.IsNewerVersion(currentVersion, latestVersion))
            {
                return (true, false, currentVersion, latestVersion, releaseUrl, LocalizationService.T($"Доступна новая версия Flowseal: {latestVersion}", $"New Flowseal version available: {latestVersion}"));
            }

            return (false, false, currentVersion, currentVersion, fallbackUrl, LocalizationService.T($"Установлена актуальная версия Flowseal ({currentVersion}).", $"Flowseal is up to date ({currentVersion})."));
        }
        catch (JsonException ex)
        {
            string errMsg = LocalizationService.T($"Ошибка разбора ответа GitHub (Flowseal): {ex.Message}", $"Failed to parse GitHub response (Flowseal): {ex.Message}");
            Log($"[UPDATER ERROR] {errMsg}");
            return (false, true, currentVersion, currentVersion, fallbackUrl, errMsg);
        }
        catch (TaskCanceledException)
        {
            string errMsg = LocalizationService.T("Превышено время ожидания ответа от GitHub (Flowseal).", "Timed out waiting for GitHub response (Flowseal).");
            Log($"[UPDATER ERROR] {errMsg}");
            return (false, true, currentVersion, currentVersion, fallbackUrl, errMsg);
        }
        catch (HttpRequestException ex)
        {
            string errMsg = LocalizationService.T($"Нет подключения к GitHub (Flowseal): {ex.Message}", $"Unable to connect to GitHub (Flowseal): {ex.Message}");
            Log($"[UPDATER ERROR] {errMsg}");
            return (false, true, currentVersion, currentVersion, fallbackUrl, errMsg);
        }
        catch (Exception ex)
        {
            string errMsg = LocalizationService.T($"Не удалось проверить обновления Flowseal: {ex.Message}", $"Failed to check Flowseal updates: {ex.Message}");
            Log($"[UPDATER ERROR] {errMsg}");
            return (false, true, currentVersion, currentVersion, fallbackUrl, errMsg);
        }
    }
}
