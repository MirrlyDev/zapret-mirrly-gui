using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI.Setup;

internal static class InstallEngine
{
    public const string AppDisplayName = "Zapret Mirrly GUI";
    public const string AppPublisher = "MirrlyDev";
    public const string AppVersion = "2.2.1";
    public const string AppExeName = "ZapretMirrlyGUI.exe";
    public const string UninstallExeName = "Uninstall.exe";
    public const string InstallManifestFileName = ".zapret-mirrly-install-manifest.txt";
    public const string UninstallRegSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZapretMirrlyGUI";
    private const string PayloadResourceName = "ZapretMirrlyGUI.Setup.payload.zip";

    private static readonly object LogLock = new();

    static InstallEngine()
    {
        WindowsAutostartManager.DiagnosticLog = msg => WriteDiagnosticLog("Autostart", msg);
        UnigramLoopbackCore.DiagnosticLog = msg => WriteDiagnosticLog("UnigramLoopback", msg);
    }

    internal static void WriteDiagnosticLog(string category, string message, Exception? ex = null)
    {
        string suffix = ex != null ? $" ({ex.GetType().Name}: {ex.Message})" : "";
        WriteSetupLog(InstallEnvironment.Default.LogFilePath, $"[{category}] {message}{suffix}");
    }
    private static readonly string[] OwnedStartMenuShortcutNames =
    {
        $"{AppDisplayName}.lnk",
        $"Uninstall {AppDisplayName}.lnk"
    };

    internal enum OperationOutcome
    {
        Success,
        PartialSuccess,
        Cancelled,
        Failed
    }

    internal sealed class OperationResult
    {
        public OperationOutcome Outcome { get; }
        public bool Ok => Outcome == OperationOutcome.Success;
        public string Message { get; }
        public IReadOnlyList<string> Details { get; }
        public bool RolledBack { get; }
        public int PreservedForeignCount { get; }
        public string? LogFilePath { get; }

        public OperationResult(
            OperationOutcome outcome,
            string message,
            IReadOnlyList<string>? details = null,
            bool rolledBack = false,
            int preservedForeignCount = 0,
            string? logFilePath = null)
        {
            Outcome = outcome;
            Message = message;
            Details = details ?? Array.Empty<string>();
            RolledBack = rolledBack;
            PreservedForeignCount = preservedForeignCount;
            LogFilePath = logFilePath;
        }
    }

    internal sealed class UninstallRegistrySnapshot
    {
        public bool Existed { get; set; }
        public Dictionary<string, (object Value, RegistryValueKind Kind)> Values { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class InstallEnvironment
    {
        public static readonly InstallEnvironment Default = new();

        public string SettingsFilePath { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapretMirrlyGUI",
            "settings.json");

        public string ProgramDataDir { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ZapretMirrlyGUI");

        public string LocalAppDataDir { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapretMirrlyGUI");

        public string CommonDesktopDir { get; set; } =
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        public string UserDesktopDir { get; set; } =
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        public string CommonProgramsDir { get; set; } =
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);

        public string LogFilePath { get; set; } = Path.Combine(
            Path.GetTempPath(),
            "ZapretMirrlyGUI-Setup.log");

        public string? SetupExePathOverride { get; set; }

        public Func<bool> IsAutostartEnabled { get; set; } = () => WindowsAutostartManager.IsAutostartEnabled();

        public Func<string?, bool, (bool Ok, string? Error)> SetAutostart { get; set; } = (exePath, enable) =>
        {
            bool ok = WindowsAutostartManager.TrySetAutostart(exePath, enable, out string? err);
            return (ok, err);
        };

        public Func<(bool Ok, string? Error)> RemoveAutostart { get; set; } = () =>
        {
            bool ok = WindowsAutostartManager.RemoveAutostart(out string? err);
            return (ok, err);
        };

        public Action<bool, List<string>> StopProcessesAndServices { get; set; } = StopRunningProcessesAndServiceTracked;

        public Action<string, bool, List<string>> DeleteService { get; set; } = DeleteWin32ServiceTracked;

        public Action<string, string, string, string> CreateShortcut { get; set; } = CreateShortcutFile;

        public Action<string, string, string> RegisterUninstallEntry { get; set; } = RegisterUninstallEntryCore;

        public Func<UninstallRegistrySnapshot> SnapshotUninstallRegistry { get; set; } = SnapshotUninstallRegistryCore;

        public Action<UninstallRegistrySnapshot> RestoreUninstallRegistry { get; set; } = RestoreUninstallRegistryCore;

        public Action<bool, List<string>> RemoveUninstallRegistry { get; set; } = RemoveUninstallRegistryTracked;

        public Func<bool, (bool Ok, string Detail)> EnsureUnigramLoopback { get; set; } = SystemChecks.EnsureUnigramLoopbackExempt;

        public Action<string, string, bool, List<string>> RunDeferredSelfDelete { get; set; } = RunDeferredSelfDeleteCore;
    }

    public static string GetDefaultInstallDirectory()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zapret Mirrly GUI");
    }

    public static string? TryGetExistingInstallDirectory()
    {
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(UninstallRegSubKey);
            if (key?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
            {
                string trimmed = loc.TrimEnd('\\', '/');
                if (Directory.Exists(trimmed) && SystemChecks.ValidateInstallPath(trimmed, ru: false).IsValid)
                    return trimmed;
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog("INSTALL", "Failed to read existing InstallLocation from registry", ex);
        }

        string exeDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (SystemChecks.ValidateInstallPath(exeDir, ru: false).IsValid &&
            File.Exists(Path.Combine(exeDir, AppExeName)) &&
            (File.Exists(Path.Combine(exeDir, InstallManifestFileName)) ||
             File.Exists(Path.Combine(exeDir, UninstallExeName))))
        {
            return exeDir;
        }

        string defDir = GetDefaultInstallDirectory();
        if (File.Exists(Path.Combine(defDir, AppExeName)))
            return defDir;

        return null;
    }

    public static bool HasEmbeddedPayload()
    {
        return Assembly.GetExecutingAssembly().GetManifestResourceInfo(PayloadResourceName) != null;
    }

    internal static bool HasAppInstallMarker(string installDir)
    {
        if (!Directory.Exists(installDir))
            return false;

        return File.Exists(Path.Combine(installDir, AppExeName)) ||
               File.Exists(Path.Combine(installDir, InstallManifestFileName)) ||
               File.Exists(Path.Combine(installDir, UninstallExeName));
    }

    internal static bool TryReadExistingAutostartSettings(
        out bool startMinimizedToTray,
        out bool autoConnectBypassOnStart,
        string? settingsPathOverride = null)
    {
        startMinimizedToTray = false;
        autoConnectBypassOnStart = false;

        try
        {
            string settingsPath = !string.IsNullOrWhiteSpace(settingsPathOverride)
                ? settingsPathOverride!
                : InstallEnvironment.Default.SettingsFilePath;
            if (!File.Exists(settingsPath))
                return false;

            string json = File.ReadAllText(settingsPath, Encoding.UTF8);
            bool foundAny = false;

            var minSpan = FindTopLevelProperty(json, "StartMinimizedToTray");
            if (minSpan.Success)
            {
                string raw = json.Substring(minSpan.ValueStart, minSpan.ValueEnd - minSpan.ValueStart).Trim();
                if (bool.TryParse(raw, out bool val))
                {
                    startMinimizedToTray = val;
                    foundAny = true;
                }
            }

            var autoSpan = FindTopLevelProperty(json, "AutoConnectBypassOnStart");
            if (autoSpan.Success)
            {
                string raw = json.Substring(autoSpan.ValueStart, autoSpan.ValueEnd - autoSpan.ValueStart).Trim();
                if (bool.TryParse(raw, out bool val))
                {
                    autoConnectBypassOnStart = val;
                    foundAny = true;
                }
            }

            return foundAny;
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog("INSTALL", "Failed to read existing autostart settings from settings.json", ex);
            return false;
        }
    }

    private static void WriteSetupLog(string logPath, string message)
    {
        try
        {
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string line = $"[{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}] {message}{Environment.NewLine}";
            lock (LogLock)
            {
                File.AppendAllText(logPath, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }
        catch (Exception ex)
        {
            // Logging must never crash install/uninstall or rollback.
            Trace.WriteLine($"[InstallEngine] WriteSetupLog failed ({logPath}): {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static async Task<OperationResult> InstallAsync(
        string installDir,
        bool installVcRedistIfMissing,
        bool createDesktopShortcut,
        bool createStartMenuShortcut,
        bool runAtStartup,
        bool ru,
        IProgress<(string Status, double Progress)> progress,
        CancellationToken ct,
        bool startMinimizedToTray = false,
        bool autoConnectBypassOnStart = false,
        bool markAutostartOnboardingCompleted = false,
        InstallEnvironment? environment = null)
    {
        var env = environment ?? InstallEnvironment.Default;
        string logPath = env.LogFilePath;

        var pathCheck = SystemChecks.ValidateInstallPath(installDir, ru);
        if (!pathCheck.IsValid)
        {
            string err = pathCheck.ErrorMessage ?? (ru ? "Недопустимый путь установки." : "Invalid installation path.");
            WriteSetupLog(logPath, $"[INSTALL] Rejected path '{installDir}': {err}");
            return new OperationResult(OperationOutcome.Failed, err, logFilePath: logPath);
        }

        string targetDir = SystemChecks.NormalizeDirectoryPath(installDir);
        string normalizedRoot = targetDir.EndsWith("\\", StringComparison.Ordinal) ? targetDir : targetDir + "\\";

        if (!HasEmbeddedPayload())
        {
            string err = ru
                ? "Внутренний архив payload.zip не найден в установщике."
                : "Embedded payload.zip archive was not found.";
            WriteSetupLog(logPath, $"[INSTALL] ERROR: {err}");
            return new OperationResult(OperationOutcome.Failed, err, logFilePath: logPath);
        }

        WriteSetupLog(logPath, $"[INSTALL] Starting transactional install/update v{AppVersion} -> '{targetDir}' (runAtStartup={runAtStartup}, startMinimized={startMinimizedToTray}, autoConnect={autoConnectBypassOnStart})");

        string txRoot = Path.Combine(Path.GetTempPath(), $"ZapretMirrlySetup_Tx_{Guid.NewGuid():N}");
        string stagingDir = Path.Combine(txRoot, "staging");
        string backupDir = Path.Combine(txRoot, "backup");

        var backedUpFiles = new List<(string RelPath, string BackupPath)>();
        var backedUpRelSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchedBackedUpRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newlyCreatedFiles = new List<string>();
        var createdDirs = new List<string>();
        var createdShortcutFiles = new List<string>();

        bool targetMutated = false;
        bool phase4Mutated = false;
        bool committed = false;

        byte[]? previousSettingsBytes = null;
        bool previousSettingsExisted = false;
        bool previousAutostartEnabled = false;
        UninstallRegistrySnapshot? previousUninstallReg = null;
        bool autostartChanged = false;

        try
        {
            if (installVcRedistIfMissing && !SystemChecks.IsVcRedistX64Installed())
            {
                var (vcOk, vcMsg) = await SystemChecks.DownloadAndInstallVcRedistAsync(ru, progress, ct);
                if (!vcOk)
                {
                    WriteSetupLog(logPath, $"[INSTALL] VC++ redist failed: {vcMsg}");
                    return new OperationResult(OperationOutcome.Failed, vcMsg, logFilePath: logPath);
                }
            }

            ct.ThrowIfCancellationRequested();

            // Phase 1: Stage full payload, uninstaller copy, and manifest in isolated temp directory.
            Directory.CreateDirectory(stagingDir);
            Directory.CreateDirectory(backupDir);

            progress.Report((ru ? "Распаковка файлов во временную папку..." : "Extracting files to staging folder...", 36));
            var stagedFiles = await Task.Run(() => ExtractPayloadToStaging(stagingDir, ru, progress, ct), ct);

            string stagedMainExe = Path.Combine(stagingDir, AppExeName);
            if (!File.Exists(stagedMainExe))
            {
                throw new InvalidOperationException(ru
                    ? $"После распаковки во временную папку не найден {AppExeName}."
                    : $"{AppExeName} is missing in staging folder after extraction.");
            }

            string currentSetupExe = !string.IsNullOrWhiteSpace(env.SetupExePathOverride)
                ? env.SetupExePathOverride!
                : (Process.GetCurrentProcess().MainModule?.FileName ?? "");
            string stagedUninstallExe = Path.Combine(stagingDir, UninstallExeName);
            if (!string.IsNullOrEmpty(currentSetupExe) && File.Exists(currentSetupExe))
            {
                ct.ThrowIfCancellationRequested();
                File.Copy(currentSetupExe, stagedUninstallExe, overwrite: true);
                if (!stagedFiles.Contains(UninstallExeName, StringComparer.OrdinalIgnoreCase))
                    stagedFiles.Add(UninstallExeName);
            }

            var manifestEntries = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rel in stagedFiles)
            {
                if (TryNormalizeRelativeManifestEntry(rel, out string clean))
                    manifestEntries.Add(clean);
            }
            manifestEntries.Add(InstallManifestFileName);

            WriteInstallManifest(stagingDir, manifestEntries);
            var stagedSet = new HashSet<string>(manifestEntries, StringComparer.OrdinalIgnoreCase);
            WriteSetupLog(logPath, $"[INSTALL] Phase 1 staging complete: {stagedSet.Count} file(s) staged at '{stagingDir}'");

            // Phase 2: Stop running app/service, inspect previous manifest, and back up replaced/obsolete files.
            ct.ThrowIfCancellationRequested();
            progress.Report((ru ? "Остановка запущенных процессов и службы zapret..." : "Stopping running processes and zapret service...", 68));
            await Task.Run(() =>
            {
                var stopWarnings = new List<string>();
                env.StopProcessesAndServices(ru, stopWarnings);
                foreach (string w in stopWarnings)
                    WriteSetupLog(logPath, $"[INSTALL] Stop warning: {w}");
            }, ct);

            ct.ThrowIfCancellationRequested();
            var previousManifestFiles = ReadStrictManifestEntries(targetDir);
            var obsoleteFiles = previousManifestFiles
                .Where(rel => !stagedSet.Contains(rel))
                .OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var filesToBackup = new SortedSet<string>(stagedSet, StringComparer.OrdinalIgnoreCase);
            foreach (string obs in obsoleteFiles)
                filesToBackup.Add(obs);

            // Check reparse points across all planned paths before modifying targetDir.
            if (Directory.Exists(targetDir))
            {
                if (SystemChecks.IsReparsePoint(targetDir))
                {
                    throw new InvalidOperationException(ru
                        ? "Целевой каталог является символической ссылкой или точкой соединения."
                        : "Target directory is a symbolic link or junction point.");
                }

                foreach (string rel in filesToBackup)
                {
                    string fullDest = Path.GetFullPath(Path.Combine(targetDir, rel));
                    if (!fullDest.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Unsafe target path: {rel}");

                    if (SystemChecks.HasReparsePointInPath(targetDir, fullDest))
                    {
                        throw new InvalidOperationException(ru
                            ? $"Обнаружена символическая ссылка или точка соединения на пути: {rel}"
                            : $"Reparse point detected in target path: {rel}");
                    }
                }
            }

            // Snapshot external state before Phase 4 mutations.
            previousSettingsExisted = File.Exists(env.SettingsFilePath);
            if (previousSettingsExisted)
            {
                previousSettingsBytes = File.ReadAllBytes(env.SettingsFilePath);
            }
            previousAutostartEnabled = env.IsAutostartEnabled();
            previousUninstallReg = env.SnapshotUninstallRegistry();

            progress.Report((ru ? "Создание резервной копии текущей версии..." : "Backing up existing installation files...", 70));
            await Task.Run(() =>
            {
                int totalBackup = Math.Max(1, filesToBackup.Count);
                int idx = 0;
                foreach (string rel in filesToBackup)
                {
                    ct.ThrowIfCancellationRequested();
                    idx++;

                    string srcExisting = Path.GetFullPath(Path.Combine(targetDir, rel));
                    if (!File.Exists(srcExisting))
                        continue;

                    string bkpPath = Path.GetFullPath(Path.Combine(backupDir, rel));
                    string? bkpParent = Path.GetDirectoryName(bkpPath);
                    if (!string.IsNullOrEmpty(bkpParent))
                        Directory.CreateDirectory(bkpParent);

                    File.Copy(srcExisting, bkpPath, overwrite: true);
                    backedUpFiles.Add((rel, bkpPath));
                    backedUpRelSet.Add(rel);

                    if (idx % 12 == 0 || idx == totalBackup)
                    {
                        double pct = 70.0 + (6.0 * idx / totalBackup);
                        progress.Report((ru ? $"Резервное копирование ({idx}/{totalBackup})..." : $"Backing up ({idx}/{totalBackup})...", pct));
                    }
                }
            }, ct);
            WriteSetupLog(logPath, $"[INSTALL] Phase 2 backup complete: {backedUpFiles.Count} existing file(s) backed up, {obsoleteFiles.Count} obsolete file(s) queued for removal.");

            // Phase 3: Journaled commit into targetDir (write manifest last).
            ct.ThrowIfCancellationRequested();
            progress.Report((ru ? "Применение обновления..." : "Applying installation files...", 76));

            var orderedCopyList = manifestEntries
                .Where(r => !string.Equals(r, InstallManifestFileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();
            orderedCopyList.Add(InstallManifestFileName);

            var obsoleteDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string obs in obsoleteFiles)
            {
                string fullObs = Path.GetFullPath(Path.Combine(targetDir, obs));
                string? p = Path.GetDirectoryName(fullObs);
                while (!string.IsNullOrEmpty(p) &&
                       p!.Length > targetDir.Length &&
                       p.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    obsoleteDirs.Add(p);
                    p = Path.GetDirectoryName(p);
                }
            }

            await Task.Run(() =>
            {
                targetMutated = true;
                EnsureDirectoryTracked(targetDir, createdDirs);

                int totalCopy = Math.Max(1, orderedCopyList.Count);
                int done = 0;

                foreach (string rel in orderedCopyList)
                {
                    ct.ThrowIfCancellationRequested();
                    done++;

                    string stagedSrc = Path.GetFullPath(Path.Combine(stagingDir, rel));
                    if (!File.Exists(stagedSrc))
                        throw new FileNotFoundException($"Staged file missing: {rel}", stagedSrc);

                    string destFull = Path.GetFullPath(Path.Combine(targetDir, rel));
                    if (!destFull.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Unsafe target path: {rel}");

                    string? parentDir = Path.GetDirectoryName(destFull);
                    if (!string.IsNullOrEmpty(parentDir))
                        EnsureDirectoryTracked(parentDir!, createdDirs);

                    // Track newly created or touched backed-up files BEFORE writing so rollback is exact.
                    if (!backedUpRelSet.Contains(rel))
                        newlyCreatedFiles.Add(rel);
                    else
                        touchedBackedUpRels.Add(rel);

                    CopyFileWithRetry(stagedSrc, destFull, ct);

                    if (done % 10 == 0 || done == totalCopy)
                    {
                        double pct = 76.0 + (14.0 * done / totalCopy);
                        progress.Report((ru ? $"Применение файлов ({done}/{totalCopy})..." : $"Applying files ({done}/{totalCopy})...", pct));
                    }
                }

                // Remove obsolete files from previous manifest (backed up in Phase 2).
                foreach (string obs in obsoleteFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    string obsPath = Path.GetFullPath(Path.Combine(targetDir, obs));
                    if (!obsPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (File.Exists(obsPath) && !SystemChecks.IsReparsePoint(obsPath))
                    {
                        if (backedUpRelSet.Contains(obs))
                            touchedBackedUpRels.Add(obs);
                        DeleteFileWithRetry(obsPath, attempts: 3, delayMs: 150);
                    }
                }

                // Prune only empty obsolete subdirectories.
                foreach (string sub in obsoleteDirs.OrderByDescending(d => d.Length))
                {
                    try
                    {
                        if (Directory.Exists(sub) && !SystemChecks.IsReparsePoint(sub) && !Directory.EnumerateFileSystemEntries(sub).Any())
                            Directory.Delete(sub, recursive: false);
                    }
                    catch (Exception ex)
                    {
                        WriteSetupLog(logPath, $"[INSTALL] Note: could not prune obsolete dir '{sub}': {ex.Message}");
                    }
                }

                string mainExeCheck = Path.Combine(targetDir, AppExeName);
                string manifestCheck = Path.Combine(targetDir, InstallManifestFileName);
                if (!File.Exists(mainExeCheck) || !File.Exists(manifestCheck))
                {
                    throw new IOException(ru
                        ? $"Проверка целостности не пройдена: отсутствует {AppExeName} или манифест."
                        : $"Integrity check failed: {AppExeName} or manifest missing.");
                }
            }, ct);
            WriteSetupLog(logPath, $"[INSTALL] Phase 3 commit complete: {orderedCopyList.Count} file(s) applied, {obsoleteFiles.Count} obsolete removed.");

            // Phase 4: Shortcuts, uninstall registration, autostart, initial settings, and UWP loopback.
            ct.ThrowIfCancellationRequested();
            progress.Report((ru ? "Создание ярлыков и регистрация в Windows..." : "Creating shortcuts and registering app...", 92));

            string mainExe = Path.Combine(targetDir, AppExeName);
            string uninstallExe = Path.Combine(targetDir, UninstallExeName);

            phase4Mutated = true;
            CreateShortcutsTracked(env, targetDir, mainExe, uninstallExe, createDesktopShortcut, createStartMenuShortcut, createdShortcutFiles, logPath);
            env.RegisterUninstallEntry(targetDir, mainExe, uninstallExe);

            var (autoOk, autoErr) = env.SetAutostart(mainExe, runAtStartup);
            autostartChanged = previousAutostartEnabled != runAtStartup;
            if (!autoOk && !string.IsNullOrWhiteSpace(autoErr))
                WriteSetupLog(logPath, $"[INSTALL] Autostart warning: {autoErr}");

            ApplyInitialAutostartSettings(
                startMinimizedToTray,
                autoConnectBypassOnStart,
                markAutostartOnboardingCompleted,
                env.SettingsFilePath,
                logPath);

            progress.Report((ru ? "Настройка доступа Unigram UWP к локальному прокси..." : "Configuring Unigram UWP localhost loopback...", 96));
            var (lbOk, lbDetail) = env.EnsureUnigramLoopback(ru);
            if (!lbOk)
                WriteSetupLog(logPath, $"[INSTALL] Unigram loopback warning: {lbDetail}");

            ct.ThrowIfCancellationRequested();
            committed = true;
            progress.Report((ru ? "Установка завершена." : "Installation completed.", 100));
            WriteSetupLog(logPath, $"[INSTALL] Success: v{AppVersion} committed to '{targetDir}'.");
            return new OperationResult(
                OperationOutcome.Success,
                ru ? "Zapret Mirrly GUI успешно установлен." : "Zapret Mirrly GUI installed successfully.",
                logFilePath: logPath);
        }
        catch (OperationCanceledException)
        {
            WriteSetupLog(logPath, "[INSTALL] Cancelled by user. Starting rollback...");
            var rollbackWarnings = new List<string>();
            if (targetMutated || phase4Mutated)
            {
                progress.Report((ru ? "Отмена установки — откат изменений..." : "Cancelling installation — rolling back...", 95));
                await Task.Run(() =>
                {
                    PerformRollback(
                        targetDir,
                        normalizedRoot,
                        newlyCreatedFiles,
                        backedUpFiles,
                        touchedBackedUpRels,
                        createdDirs,
                        phase4Mutated,
                        createdShortcutFiles,
                        previousSettingsExisted,
                        previousSettingsBytes,
                        previousUninstallReg,
                        autostartChanged,
                        previousAutostartEnabled,
                        env,
                        rollbackWarnings,
                        ru,
                        logPath);
                }, CancellationToken.None);
            }

            string msg;
            if (!targetMutated && !phase4Mutated)
            {
                msg = ru
                    ? "Установка отменена на этапе подготовки. Папка приложения не изменялась."
                    : "Installation cancelled during staging. Target folder was not modified.";
            }
            else if (rollbackWarnings.Count == 0)
            {
                msg = ru
                    ? "Установка отменена. Выполнен полный откат: предыдущее состояние папки восстановлено."
                    : "Installation cancelled. Full rollback completed: previous folder state restored.";
            }
            else
            {
                msg = ru
                    ? $"Установка отменена. Откат выполнен с предупреждениями ({rollbackWarnings.Count})."
                    : $"Installation cancelled. Rollback finished with warnings ({rollbackWarnings.Count}).";
            }

            WriteSetupLog(logPath, $"[INSTALL] Cancelled result: rolledBack={targetMutated || phase4Mutated}, warnings={rollbackWarnings.Count}");
            return new OperationResult(
                OperationOutcome.Cancelled,
                msg,
                details: rollbackWarnings,
                rolledBack: targetMutated || phase4Mutated,
                logFilePath: logPath);
        }
        catch (Exception ex)
        {
            WriteSetupLog(logPath, $"[INSTALL] ERROR: {ex}");
            var rollbackWarnings = new List<string>();
            if (targetMutated || phase4Mutated)
            {
                progress.Report((ru ? "Ошибка установки — откат изменений..." : "Installation error — rolling back...", 95));
                await Task.Run(() =>
                {
                    PerformRollback(
                        targetDir,
                        normalizedRoot,
                        newlyCreatedFiles,
                        backedUpFiles,
                        touchedBackedUpRels,
                        createdDirs,
                        phase4Mutated,
                        createdShortcutFiles,
                        previousSettingsExisted,
                        previousSettingsBytes,
                        previousUninstallReg,
                        autostartChanged,
                        previousAutostartEnabled,
                        env,
                        rollbackWarnings,
                        ru,
                        logPath);
                }, CancellationToken.None);
            }

            string msg;
            if (!targetMutated && !phase4Mutated)
            {
                msg = ru
                    ? $"Ошибка установки: {ex.Message}\nПапка приложения не изменялась."
                    : $"Installation failed: {ex.Message}\nTarget folder was not modified.";
            }
            else if (rollbackWarnings.Count == 0)
            {
                msg = ru
                    ? $"Ошибка установки: {ex.Message}\nВыполнен автоматический откат: предыдущая версия восстановлена."
                    : $"Installation failed: {ex.Message}\nAutomatic rollback completed: previous version restored.";
            }
            else
            {
                msg = ru
                    ? $"Ошибка установки: {ex.Message}\nАвтоматический откат выполнен с предупреждениями ({rollbackWarnings.Count})."
                    : $"Installation failed: {ex.Message}\nAutomatic rollback finished with warnings ({rollbackWarnings.Count}).";
            }

            return new OperationResult(
                OperationOutcome.Failed,
                msg,
                details: rollbackWarnings,
                rolledBack: targetMutated || phase4Mutated,
                logFilePath: logPath);
        }
        finally
        {
            if (!committed)
                WriteSetupLog(logPath, "[INSTALL] Transaction did not commit; cleaning up temporary staging/backup folder.");
            CleanupTempTxDir(txRoot, logPath);
        }
    }

    public static async Task<OperationResult> UninstallAsync(
        string installDir,
        bool removeUserData,
        bool ru,
        IProgress<(string Status, double Progress)> progress,
        InstallEnvironment? environment = null)
    {
        var env = environment ?? InstallEnvironment.Default;
        string logPath = env.LogFilePath;
        var failures = new List<string>();
        int preservedForeignCount = 0;

        try
        {
            var pathCheck = SystemChecks.ValidateInstallPath(installDir, ru);
            if (!pathCheck.IsValid)
            {
                string err = pathCheck.ErrorMessage ?? (ru
                    ? "Отказ от удаления: выбран защищённый или некорректный каталог."
                    : "Uninstall refused: target directory is protected or invalid.");
                WriteSetupLog(logPath, $"[UNINSTALL] Rejected path '{installDir}': {err}");
                return new OperationResult(OperationOutcome.Failed, err, logFilePath: logPath);
            }

            string targetDir = SystemChecks.NormalizeDirectoryPath(installDir);
            if (!HasAppInstallMarker(targetDir))
            {
                string err = ru
                    ? $"В каталоге '{targetDir}' не найдены файлы Zapret Mirrly GUI."
                    : $"No Zapret Mirrly GUI installation markers found in '{targetDir}'.";
                WriteSetupLog(logPath, $"[UNINSTALL] No markers in '{targetDir}'");
                return new OperationResult(OperationOutcome.Failed, err, logFilePath: logPath);
            }

            WriteSetupLog(logPath, $"[UNINSTALL] Starting uninstall from '{targetDir}' (removeUserData={removeUserData})");

            progress.Report((ru ? "Остановка приложения и служб..." : "Stopping application and services...", 20));
            await Task.Run(() =>
            {
                env.StopProcessesAndServices(ru, failures);
                env.DeleteService("zapret", ru, failures);
                env.DeleteService("WinDivert", ru, failures);
                env.DeleteService("WinDivert14", ru, failures);
            });

            progress.Report((ru ? "Удаление системных файлов службы..." : "Cleaning system service staging folder...", 45));
            await Task.Run(() =>
                DeleteDirectoryTracked(env.ProgramDataDir, "%ProgramData%\\ZapretMirrlyGUI", failures, ru, logPath));

            progress.Report((ru ? "Удаление ярлыков и записей реестра..." : "Removing shortcuts and registry keys...", 65));
            await Task.Run(() =>
                RemoveShortcutsAndRegistryTracked(failures, ru, env, logPath));

            if (removeUserData)
            {
                progress.Report((ru ? "Удаление пользовательских настроек и списков..." : "Removing user settings and lists...", 78));
                await Task.Run(() =>
                    DeleteDirectoryTracked(env.LocalAppDataDir, "%LocalAppData%\\ZapretMirrlyGUI", failures, ru, logPath));
            }

            progress.Report((ru ? "Удаление файлов программы..." : "Removing application files...", 90));
            int preservedLocal = 0;
            await Task.Run(() =>
                RemoveInstallDirectoryFilesTracked(targetDir, failures, out preservedLocal, ru, env, logPath));
            preservedForeignCount = preservedLocal;

            progress.Report((ru ? "Удаление завершено." : "Uninstallation finished.", 100));

            if (failures.Count == 0)
            {
                string okMsg;
                if (preservedForeignCount > 0)
                {
                    okMsg = ru
                        ? $"Zapret Mirrly GUI удалён. Посторонние файлы/папки в каталоге сохранены ({preservedForeignCount})."
                        : $"Zapret Mirrly GUI has been uninstalled. Unrelated files/folders in the directory were preserved ({preservedForeignCount}).";
                }
                else
                {
                    okMsg = ru
                        ? "Zapret Mirrly GUI удалён с компьютера."
                        : "Zapret Mirrly GUI has been uninstalled.";
                }

                WriteSetupLog(logPath, $"[UNINSTALL] Success: preservedForeign={preservedForeignCount}");
                return new OperationResult(
                    OperationOutcome.Success,
                    okMsg,
                    preservedForeignCount: preservedForeignCount,
                    logFilePath: logPath);
            }

            string partialMsg = ru
                ? $"Удаление выполнено частично: не удалось удалить объектов — {failures.Count}."
                : $"Uninstallation incomplete: failed to remove {failures.Count} item(s).";
            if (preservedForeignCount > 0)
            {
                partialMsg += ru
                    ? $" Посторонние файлы/папки сохранены ({preservedForeignCount})."
                    : $" Unrelated files/folders preserved ({preservedForeignCount}).";
            }
            partialMsg += ru
                ? " Закройте блокирующие программы и повторите удаление или удалите оставшиеся объекты вручную."
                : " Close locking applications and retry uninstall or remove the listed items manually.";

            WriteSetupLog(logPath, $"[UNINSTALL] PartialSuccess: failures={failures.Count}, preservedForeign={preservedForeignCount}");
            foreach (string f in failures)
                WriteSetupLog(logPath, $"[UNINSTALL]   - {f}");

            return new OperationResult(
                OperationOutcome.PartialSuccess,
                partialMsg,
                details: failures,
                preservedForeignCount: preservedForeignCount,
                logFilePath: logPath);
        }
        catch (Exception ex)
        {
            WriteSetupLog(logPath, $"[UNINSTALL] ERROR: {ex}");
            failures.Add(ex.Message);
            return new OperationResult(
                OperationOutcome.Failed,
                ru ? $"Ошибка удаления: {ex.Message}" : $"Uninstallation failed: {ex.Message}",
                details: failures,
                preservedForeignCount: preservedForeignCount,
                logFilePath: logPath);
        }
    }

    private static List<string> ExtractPayloadToStaging(
        string stagingDir,
        bool ru,
        IProgress<(string Status, double Progress)> progress,
        CancellationToken ct)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(PayloadResourceName);
        if (stream == null)
        {
            throw new InvalidOperationException(ru
                ? "Внутренний архив payload.zip не найден в установщике."
                : "Embedded payload.zip archive was not found.");
        }

        string normalizedRoot = stagingDir.EndsWith("\\", StringComparison.Ordinal) ? stagingDir : stagingDir + "\\";
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        int total = Math.Max(1, archive.Entries.Count);
        int done = 0;
        var extractedRelativePaths = new List<string>(archive.Entries.Count);

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            string destPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
            if (!destPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unsafe zip entry path: {entry.FullName}");

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(destPath, overwrite: true);
            extractedRelativePaths.Add(destPath.Substring(normalizedRoot.Length));

            if (done % 12 == 0 || done == total)
            {
                double pct = 36.0 + (28.0 * done / total);
                progress.Report((ru ? $"Распаковка ({done}/{total})..." : $"Extracting ({done}/{total})...", pct));
            }
        }

        return extractedRelativePaths;
    }

    private static void EnsureDirectoryTracked(string dirPath, List<string> createdDirs)
    {
        string normalized = SystemChecks.NormalizeDirectoryPath(dirPath);
        if (Directory.Exists(normalized))
            return;

        var missing = new Stack<string>();
        string? cur = normalized;
        while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
        {
            missing.Push(cur!);
            string? parent = Path.GetDirectoryName(cur!.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                break;
            cur = parent;
        }

        while (missing.Count > 0)
        {
            string d = missing.Pop();
            Directory.CreateDirectory(d);
            if (!createdDirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                createdDirs.Add(d);
        }
    }

    private static void CopyFileWithRetry(string sourcePath, string destPath, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(destPath))
                {
                    var attrs = File.GetAttributes(destPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(destPath, attrs & ~FileAttributes.ReadOnly);
                }
                File.Copy(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(150);
            }
            catch (UnauthorizedAccessException) when (attempt < maxAttempts)
            {
                Thread.Sleep(150);
            }
        }
    }

    private static void DeleteFileWithRetry(string filePath, int attempts = 2, int delayMs = 150)
    {
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (!File.Exists(filePath))
                    return;

                var attrs = File.GetAttributes(filePath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);

                File.Delete(filePath);
                if (!File.Exists(filePath))
                    return;
            }
            catch (IOException) when (attempt < attempts)
            {
                Thread.Sleep(delayMs);
            }
            catch (UnauthorizedAccessException) when (attempt < attempts)
            {
                Thread.Sleep(delayMs);
            }
        }

        if (File.Exists(filePath))
            throw new IOException($"File could not be deleted: {filePath}");
    }

    private static bool FilesAreByteIdentical(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (!infoA.Exists || !infoB.Exists || infoA.Length != infoB.Length)
                return false;

            using var streamA = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var streamB = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bufA = new byte[65536];
            var bufB = new byte[65536];
            while (true)
            {
                int readA = streamA.Read(bufA, 0, bufA.Length);
                int readB = streamB.Read(bufB, 0, bufB.Length);
                if (readA != readB)
                    return false;
                if (readA == 0)
                    return true;
                for (int i = 0; i < readA; i++)
                {
                    if (bufA[i] != bufB[i])
                        return false;
                }
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog("ROLLBACK", $"Failed to compare files '{pathA}' and '{pathB}'", ex);
            return false;
        }
    }

    private static void PerformRollback(
        string targetDir,
        string normalizedRoot,
        List<string> newlyCreatedFiles,
        List<(string RelPath, string BackupPath)> backedUpFiles,
        HashSet<string> touchedBackedUpRels,
        List<string> createdDirs,
        bool phase4Mutated,
        List<string> createdShortcutFiles,
        bool previousSettingsExisted,
        byte[]? previousSettingsBytes,
        UninstallRegistrySnapshot? previousUninstallReg,
        bool autostartChanged,
        bool previousAutostartEnabled,
        InstallEnvironment env,
        List<string> warnings,
        bool ru,
        string logPath)
    {
        // 1. Delete newly created files that did not exist before this install/update.
        foreach (string rel in newlyCreatedFiles)
        {
            try
            {
                string full = Path.GetFullPath(Path.Combine(targetDir, rel));
                if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.Exists(full) && !SystemChecks.IsReparsePoint(full))
                    DeleteFileWithRetry(full, attempts: 3, delayMs: 150);
            }
            catch (Exception ex)
            {
                string w = ru
                    ? $"Откат: не удалось удалить новый файл {rel}: {ex.Message}"
                    : $"Rollback: failed to delete new file {rel}: {ex.Message}";
                warnings.Add(w);
                WriteSetupLog(logPath, $"[ROLLBACK] {w}");
            }
        }

        // 2. Restore only touched backed-up files from previous version; skip untouched/byte-identical files.
        foreach (var (rel, backupPath) in backedUpFiles)
        {
            if (!touchedBackedUpRels.Contains(rel))
                continue;

            string full = "";
            try
            {
                if (!File.Exists(backupPath))
                    continue;
                full = Path.GetFullPath(Path.Combine(targetDir, rel));
                if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.Exists(full) && FilesAreByteIdentical(backupPath, full))
                    continue;
                string? parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                CopyFileWithRetry(backupPath, full, CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(full) && File.Exists(full) && FilesAreByteIdentical(backupPath, full))
                    continue;

                string w = ru
                    ? $"Откат: не удалось восстановить файл {rel}: {ex.Message}"
                    : $"Rollback: failed to restore file {rel}: {ex.Message}";
                warnings.Add(w);
                WriteSetupLog(logPath, $"[ROLLBACK] {w}");
            }
        }

        // 3. Remove empty directories created during this install (deepest first).
        foreach (string dir in createdDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && !SystemChecks.IsReparsePoint(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch (Exception ex)
            {
                string w = ru
                    ? $"Откат: не удалось удалить пустую папку {dir}: {ex.Message}"
                    : $"Rollback: failed to remove empty folder {dir}: {ex.Message}";
                warnings.Add(w);
                WriteSetupLog(logPath, $"[ROLLBACK] {w}");
            }
        }

        // 4. Roll back Phase 4 external mutations if Phase 4 started.
        if (phase4Mutated)
        {
            foreach (string lnk in createdShortcutFiles)
            {
                try
                {
                    if (File.Exists(lnk))
                        File.Delete(lnk);
                }
                catch (Exception ex)
                {
                    string w = ru
                        ? $"Откат: не удалось удалить ярлык {lnk}: {ex.Message}"
                        : $"Rollback: failed to remove shortcut {lnk}: {ex.Message}";
                    warnings.Add(w);
                    WriteSetupLog(logPath, $"[ROLLBACK] {w}");
                }
            }

            try
            {
                if (previousSettingsExisted && previousSettingsBytes != null)
                {
                    string? sDir = Path.GetDirectoryName(env.SettingsFilePath);
                    if (!string.IsNullOrEmpty(sDir))
                        Directory.CreateDirectory(sDir);
                    File.WriteAllBytes(env.SettingsFilePath, previousSettingsBytes);
                }
                else if (!previousSettingsExisted && File.Exists(env.SettingsFilePath))
                {
                    File.Delete(env.SettingsFilePath);
                }
            }
            catch (Exception ex)
            {
                string w = ru
                    ? $"Откат: не удалось восстановить settings.json: {ex.Message}"
                    : $"Rollback: failed to restore settings.json: {ex.Message}";
                warnings.Add(w);
                WriteSetupLog(logPath, $"[ROLLBACK] {w}");
            }

            if (previousUninstallReg != null)
            {
                try
                {
                    env.RestoreUninstallRegistry(previousUninstallReg);
                }
                catch (Exception ex)
                {
                    string w = ru
                        ? $"Откат: не удалось восстановить запись реестра: {ex.Message}"
                        : $"Rollback: failed to restore uninstall registry key: {ex.Message}";
                    warnings.Add(w);
                    WriteSetupLog(logPath, $"[ROLLBACK] {w}");
                }
            }

            if (autostartChanged)
            {
                try
                {
                    string mainExe = Path.Combine(targetDir, AppExeName);
                    if (previousAutostartEnabled && File.Exists(mainExe))
                    {
                        var (aOk, aErr) = env.SetAutostart(mainExe, true);
                        if (!aOk && !string.IsNullOrWhiteSpace(aErr))
                            warnings.Add(ru ? $"Откат автозапуска: {aErr}" : $"Rollback autostart: {aErr}");
                    }
                    else if (!previousAutostartEnabled)
                    {
                        var (aOk, aErr) = env.RemoveAutostart();
                        if (!aOk && !string.IsNullOrWhiteSpace(aErr))
                            warnings.Add(ru ? $"Откат автозапуска: {aErr}" : $"Rollback autostart: {aErr}");
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add(ru ? $"Откат автозапуска: {ex.Message}" : $"Rollback autostart: {ex.Message}");
                }
            }
        }

        WriteSetupLog(logPath, $"[ROLLBACK] Finished with {warnings.Count} warning(s).");
    }

    private static void CleanupTempTxDir(string txRoot, string logPath)
    {
        try
        {
            if (!Directory.Exists(txRoot))
                return;
            foreach (string file in Directory.GetFiles(txRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
                catch (Exception ex)
                {
                    WriteSetupLog(logPath, $"[CLEANUP] Could not clear ReadOnly attribute on '{file}': {ex.GetType().Name}: {ex.Message}");
                }
            }
            Directory.Delete(txRoot, recursive: true);
        }
        catch (Exception ex)
        {
            WriteSetupLog(logPath, $"[CLEANUP] Failed to delete temp tx folder '{txRoot}': {ex.Message}");
        }
    }

    private static void StopRunningProcessesAndServiceTracked(bool ru, List<string> failures)
    {
        var (stopCode, stopOut, stopErr) = RunSc("stop zapret");
        // 0 = stopped/pending, 1060 = service does not exist, 1062 = service not started.
        if (stopCode != 0 && stopCode != 1060 && stopCode != 1062)
        {
            string detail = FirstNonEmpty(stopErr, stopOut, $"exit code {stopCode}");
            failures.Add(ru
                ? $"Служба zapret (остановка): {detail}"
                : $"Service zapret (stop): {detail}");
        }

        int currentPid = Process.GetCurrentProcess().Id;
        foreach (string name in new[] { "ZapretMirrlyGUI", "winws2", "winws" })
        {
            Process[] procs;
            try
            {
                procs = Process.GetProcessesByName(name);
            }
            catch (Exception ex)
            {
                failures.Add(ru
                    ? $"Процесс {name} (поиск): {ex.Message}"
                    : $"Process {name} (enumerate): {ex.Message}");
                continue;
            }

            foreach (var proc in procs)
            {
                try
                {
                    if (proc.Id == currentPid)
                        continue;

                    proc.Kill();
                    if (!proc.WaitForExit(4000))
                    {
                        failures.Add(ru
                            ? $"Процесс {name} (PID {proc.Id}) не завершился за 4 секунды."
                            : $"Process {name} (PID {proc.Id}) did not exit within 4 seconds.");
                    }
                }
                catch (Exception ex)
                {
                    failures.Add(ru
                        ? $"Процесс {name}: {ex.Message}"
                        : $"Process {name}: {ex.Message}");
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
    }

    private static void DeleteWin32ServiceTracked(string serviceName, bool ru, List<string> failures)
    {
        var (stopCode, stopOut, stopErr) = RunSc($"stop {serviceName}");
        if (stopCode != 0 && stopCode != 1060 && stopCode != 1062)
        {
            string detail = FirstNonEmpty(stopErr, stopOut, $"exit code {stopCode}");
            failures.Add(ru
                ? $"Служба {serviceName} (остановка): {detail}"
                : $"Service {serviceName} (stop): {detail}");
        }

        var (delCode, delOut, delErr) = RunSc($"delete {serviceName}");
        // 0 = deleted, 1060 = does not exist. 1072 = marked for deletion (requires reboot).
        if (delCode != 0 && delCode != 1060)
        {
            string detail = delCode == 1072
                ? (ru ? "служба помечена на удаление, требуется перезагрузка (код 1072)" : "service marked for deletion, reboot required (code 1072)")
                : FirstNonEmpty(delErr, delOut, $"exit code {delCode}");
            failures.Add(ru
                ? $"Служба {serviceName} (удаление): {detail}"
                : $"Service {serviceName} (delete): {detail}");
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSc(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe"),
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var p = Process.Start(psi);
            if (p == null)
                return (-1, "", "Failed to start sc.exe");

            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            bool exited = p.WaitForExit(5000);
            if (!exited)
            {
                try { p.Kill(); }
                catch (Exception ex) { WriteDiagnosticLog("SC", $"Failed to kill timed-out sc.exe ({args})", ex); }
                return (-2, "", "sc.exe timed out");
            }

            string stdOut = "";
            string stdErr = "";
            try { if (stdoutTask.Wait(1500)) stdOut = stdoutTask.Result; }
            catch (Exception ex) { WriteDiagnosticLog("SC", $"Failed to drain sc.exe stdout ({args})", ex); }
            try { if (stderrTask.Wait(1500)) stdErr = stderrTask.Result; }
            catch (Exception ex) { WriteDiagnosticLog("SC", $"Failed to drain sc.exe stderr ({args})", ex); }
            return (p.ExitCode, stdOut.Trim(), stdErr.Trim());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    private static void CreateShortcutsTracked(
        InstallEnvironment env,
        string installDir,
        string mainExe,
        string uninstallExe,
        bool desktop,
        bool startMenu,
        List<string> createdShortcutFiles,
        string logPath)
    {
        if (desktop && !string.IsNullOrWhiteSpace(env.CommonDesktopDir))
        {
            try
            {
                string link = Path.Combine(env.CommonDesktopDir, $"{AppDisplayName}.lnk");
                bool existed = File.Exists(link);
                env.CreateShortcut(link, mainExe, installDir, "");
                if (!existed && File.Exists(link))
                    createdShortcutFiles.Add(link);
            }
            catch (Exception ex)
            {
                WriteSetupLog(logPath, $"[INSTALL] Desktop shortcut warning: {ex.Message}");
            }
        }

        if (startMenu && !string.IsNullOrWhiteSpace(env.CommonProgramsDir))
        {
            try
            {
                string smDir = Path.Combine(env.CommonProgramsDir, AppDisplayName);
                Directory.CreateDirectory(smDir);

                string mainLink = Path.Combine(smDir, $"{AppDisplayName}.lnk");
                bool mainExisted = File.Exists(mainLink);
                env.CreateShortcut(mainLink, mainExe, installDir, "");
                if (!mainExisted && File.Exists(mainLink))
                    createdShortcutFiles.Add(mainLink);

                if (File.Exists(uninstallExe))
                {
                    string uninstLink = Path.Combine(smDir, $"Uninstall {AppDisplayName}.lnk");
                    bool uninstExisted = File.Exists(uninstLink);
                    env.CreateShortcut(uninstLink, uninstallExe, installDir, "--uninstall");
                    if (!uninstExisted && File.Exists(uninstLink))
                        createdShortcutFiles.Add(uninstLink);
                }
            }
            catch (Exception ex)
            {
                WriteSetupLog(logPath, $"[INSTALL] Start Menu shortcut warning: {ex.Message}");
            }
        }
    }

    private static void CreateShortcutFile(string lnkPath, string targetExe, string workingDir, string arguments)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null)
            throw new InvalidOperationException("WScript.Shell COM object is unavailable.");

        object shell = Activator.CreateInstance(t)!;
        try
        {
            object shortcut = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath })!;
            try
            {
                var st = shortcut.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                if (!string.IsNullOrEmpty(arguments) && arguments.StartsWith("--", StringComparison.Ordinal))
                    st.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { $"{targetExe},0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shortcut);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void RegisterUninstallEntryCore(string installDir, string mainExe, string uninstallExe)
    {
        long bytes = 0;
        foreach (var fi in new DirectoryInfo(installDir).GetFiles("*", SearchOption.AllDirectories))
            bytes += fi.Length;

        using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
            .CreateSubKey(UninstallRegSubKey, writable: true);
        if (key == null)
            return;

        key.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", AppVersion, RegistryValueKind.String);
        key.SetValue("Publisher", AppPublisher, RegistryValueKind.String);
        key.SetValue("DisplayIcon", mainExe, RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninstallExe}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" --uninstall --silent", RegistryValueKind.String);
        key.SetValue("EstimatedSize", (int)Math.Max(1, bytes / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("URLInfoAbout", "https://github.com/MirrlyDev/zapret-mirrly-gui", RegistryValueKind.String);
    }

    private static UninstallRegistrySnapshot SnapshotUninstallRegistryCore()
    {
        var snapshot = new UninstallRegistrySnapshot();
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(UninstallRegSubKey, writable: false);
            if (key == null)
                return snapshot;

            snapshot.Existed = true;
            foreach (string name in key.GetValueNames())
            {
                object? val = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (val != null)
                    snapshot.Values[name] = (val, key.GetValueKind(name));
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog("INSTALL", "Failed to snapshot uninstall registry key", ex);
        }
        return snapshot;
    }

    private static void RestoreUninstallRegistryCore(UninstallRegistrySnapshot snapshot)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        if (!snapshot.Existed)
        {
            hklm.DeleteSubKeyTree(UninstallRegSubKey, throwOnMissingSubKey: false);
            return;
        }

        hklm.DeleteSubKeyTree(UninstallRegSubKey, throwOnMissingSubKey: false);
        using var key = hklm.CreateSubKey(UninstallRegSubKey, writable: true);
        if (key == null)
            return;

        foreach (var kv in snapshot.Values)
            key.SetValue(kv.Key, kv.Value.Value, kv.Value.Kind);
    }

    private static void RemoveUninstallRegistryTracked(bool ru, List<string> failures)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            hklm.DeleteSubKeyTree(UninstallRegSubKey, throwOnMissingSubKey: false);

            using var verify = hklm.OpenSubKey(UninstallRegSubKey, writable: false);
            if (verify != null)
            {
                failures.Add(ru
                    ? $"Запись реестра HKLM\\{UninstallRegSubKey} не была удалена."
                    : $"Registry key HKLM\\{UninstallRegSubKey} still exists after deletion.");
            }
        }
        catch (Exception ex)
        {
            failures.Add(ru
                ? $"Реестр HKLM\\{UninstallRegSubKey}: {ex.Message}"
                : $"Registry HKLM\\{UninstallRegSubKey}: {ex.Message}");
        }
    }

    internal static string MergeAutostartSettingsJson(
        string? existingJson,
        bool startMinimizedToTray,
        bool autoConnectBypassOnStart,
        bool markOnboardingCompleted)
    {
        var updates = new List<KeyValuePair<string, bool>>
        {
            new KeyValuePair<string, bool>("StartMinimizedToTray", startMinimizedToTray),
            new KeyValuePair<string, bool>("AutoConnectBypassOnStart", autoConnectBypassOnStart)
        };
        if (markOnboardingCompleted)
            updates.Add(new KeyValuePair<string, bool>("AutostartOnboardingCompleted", true));

        string content = (existingJson ?? "").Trim();
        if (string.IsNullOrEmpty(content) || !content.StartsWith("{", StringComparison.Ordinal) || !content.EndsWith("}", StringComparison.Ordinal))
        {
            var sbNew = new StringBuilder();
            sbNew.AppendLine("{");
            for (int i = 0; i < updates.Count; i++)
            {
                string val = updates[i].Value ? "true" : "false";
                string comma = i < updates.Count - 1 ? "," : "";
                sbNew.AppendLine($"  \"{updates[i].Key}\": {val}{comma}");
            }
            sbNew.Append("}");
            return sbNew.ToString();
        }

        // Preserve all existing top-level properties verbatim; replace matching boolean keys or append missing ones.
        foreach (var kv in updates)
        {
            string boolLiteral = kv.Value ? "true" : "false";
            var match = FindTopLevelProperty(content, kv.Key);
            if (match.Success)
            {
                content = content.Substring(0, match.ValueStart) + boolLiteral + content.Substring(match.ValueEnd);
            }
            else if (Regex.IsMatch(content, @"^\{\s*\}$"))
            {
                content = $"{{\n  \"{kv.Key}\": {boolLiteral}\n}}";
            }
            else
            {
                int closeIdx = content.LastIndexOf('}');
                string before = content.Substring(0, closeIdx).TrimEnd();
                string sep = before.EndsWith("{", StringComparison.Ordinal) || before.EndsWith(",", StringComparison.Ordinal) ? "" : ",";
                content = $"{before}{sep}\n  \"{kv.Key}\": {boolLiteral}\n}}";
            }
        }

        return content;
    }

    private struct JsonPropertySpan
    {
        public bool Success;
        public int ValueStart;
        public int ValueEnd;
    }

    private static JsonPropertySpan FindTopLevelProperty(string json, string propertyName)
    {
        int i = 0;
        int depth = 0;
        bool inString = false;
        bool escaped = false;

        while (i < json.Length)
        {
            char c = json[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                i++;
                continue;
            }

            if (c == '{' || c == '[')
            {
                depth++;
                i++;
                continue;
            }
            if (c == '}' || c == ']')
            {
                depth--;
                i++;
                continue;
            }
            if (c == '"')
            {
                if (depth == 1)
                {
                    int strStart = i + 1;
                    int j = strStart;
                    bool keyEsc = false;
                    while (j < json.Length)
                    {
                        if (keyEsc) { keyEsc = false; j++; continue; }
                        if (json[j] == '\\') { keyEsc = true; j++; continue; }
                        if (json[j] == '"') break;
                        j++;
                    }
                    if (j < json.Length)
                    {
                        string key = json.Substring(strStart, j - strStart);
                        int k = j + 1;
                        while (k < json.Length && char.IsWhiteSpace(json[k])) k++;
                        if (k < json.Length && json[k] == ':' && string.Equals(key, propertyName, StringComparison.Ordinal))
                        {
                            int valStart = k + 1;
                            while (valStart < json.Length && char.IsWhiteSpace(json[valStart])) valStart++;
                            int valEnd = valStart;
                            if (valStart < json.Length && json[valStart] == '"')
                            {
                                valEnd++;
                                bool valEsc = false;
                                while (valEnd < json.Length)
                                {
                                    if (valEsc) { valEsc = false; valEnd++; continue; }
                                    if (json[valEnd] == '\\') { valEsc = true; valEnd++; continue; }
                                    if (json[valEnd] == '"') { valEnd++; break; }
                                    valEnd++;
                                }
                            }
                            else
                            {
                                while (valEnd < json.Length && json[valEnd] != ',' && json[valEnd] != '}' && !char.IsWhiteSpace(json[valEnd]))
                                    valEnd++;
                            }
                            return new JsonPropertySpan { Success = true, ValueStart = valStart, ValueEnd = valEnd };
                        }
                        i = j + 1;
                        continue;
                    }
                }
                inString = true;
                i++;
                continue;
            }
            i++;
        }

        return default;
    }

    private static void ApplyInitialAutostartSettings(
        bool startMinimizedToTray,
        bool autoConnectBypassOnStart,
        bool markOnboardingCompleted,
        string settingsPath,
        string logPath)
    {
        if (!markOnboardingCompleted && !startMinimizedToTray && !autoConnectBypassOnStart)
            return;

        try
        {
            string? settingsDir = Path.GetDirectoryName(settingsPath);
            string? existingJson = File.Exists(settingsPath)
                ? File.ReadAllText(settingsPath, Encoding.UTF8)
                : null;

            string outputJson = MergeAutostartSettingsJson(
                existingJson,
                startMinimizedToTray,
                autoConnectBypassOnStart,
                markOnboardingCompleted);

            if (!string.IsNullOrEmpty(settingsDir))
                Directory.CreateDirectory(settingsDir);
            File.WriteAllText(settingsPath, outputJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            WriteSetupLog(logPath, $"[INSTALL] Settings merge warning: {ex.Message}");
        }
    }

    private static void RemoveShortcutsAndRegistryTracked(
        List<string> failures,
        bool ru,
        InstallEnvironment env,
        string logPath)
    {
        void TryDeleteShortcut(string path, string label)
        {
            try
            {
                if (File.Exists(path) && !SystemChecks.IsReparsePoint(path))
                    DeleteFileWithRetry(path, attempts: 2, delayMs: 120);
            }
            catch (Exception ex)
            {
                string msg = ru ? $"Ярлык {label}: {ex.Message}" : $"Shortcut {label}: {ex.Message}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }

        if (!string.IsNullOrWhiteSpace(env.CommonDesktopDir))
            TryDeleteShortcut(Path.Combine(env.CommonDesktopDir, $"{AppDisplayName}.lnk"), $"{AppDisplayName}.lnk (All Users Desktop)");

        if (!string.IsNullOrWhiteSpace(env.UserDesktopDir))
            TryDeleteShortcut(Path.Combine(env.UserDesktopDir, $"{AppDisplayName}.lnk"), $"{AppDisplayName}.lnk (Desktop)");

        if (!string.IsNullOrWhiteSpace(env.CommonProgramsDir))
        {
            string smDir = Path.Combine(env.CommonProgramsDir, AppDisplayName);
            if (Directory.Exists(smDir) && !SystemChecks.IsReparsePoint(smDir))
            {
                foreach (string name in OwnedStartMenuShortcutNames)
                {
                    TryDeleteShortcut(Path.Combine(smDir, name), $"Start Menu\\{name}");
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(smDir).Any())
                        Directory.Delete(smDir, recursive: false);
                }
                catch (Exception ex)
                {
                    string msg = ru ? $"Папка меню Пуск {smDir}: {ex.Message}" : $"Start Menu folder {smDir}: {ex.Message}";
                    failures.Add(msg);
                    WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
                }
            }
        }

        try
        {
            var (autoOk, autoErr) = env.RemoveAutostart();
            if (!autoOk)
            {
                string msg = ru
                    ? $"Автозапуск Windows: {autoErr ?? "не удалось удалить задачу"}"
                    : $"Windows autostart: {autoErr ?? "failed to remove task"}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }
        catch (Exception ex)
        {
            string msg = ru ? $"Автозапуск Windows: {ex.Message}" : $"Windows autostart: {ex.Message}";
            failures.Add(msg);
            WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
        }

        env.RemoveUninstallRegistry(ru, failures);
    }

    private static void WriteInstallManifest(string targetDir, IEnumerable<string> relativePaths)
    {
        var normalized = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in relativePaths)
        {
            if (TryNormalizeRelativeManifestEntry(raw, out string clean))
                normalized.Add(clean);
        }

        string manifestPath = Path.Combine(targetDir, InstallManifestFileName);
        File.WriteAllLines(manifestPath, normalized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static bool TryNormalizeRelativeManifestEntry(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string candidate = raw!.Trim().Replace('/', '\\');
        if (string.IsNullOrEmpty(candidate) || Path.IsPathRooted(candidate))
            return false;

        var parts = candidate.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == "." || p == ".."))
            return false;

        normalized = string.Join("\\", parts);
        return true;
    }

    private static HashSet<string> ReadStrictManifestEntries(string installDir)
    {
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string manifestPath = Path.Combine(installDir, InstallManifestFileName);
        if (!File.Exists(manifestPath) || SystemChecks.IsReparsePoint(manifestPath))
            return entries;

        try
        {
            foreach (string line in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                if (TryNormalizeRelativeManifestEntry(line, out string clean))
                    entries.Add(clean);
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog("MANIFEST", $"Failed to read install manifest '{manifestPath}'", ex);
        }

        return entries;
    }

    private static HashSet<string> CollectAppOwnedRelativeFiles(string installDir, string logPath)
    {
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AppExeName,
            UninstallExeName,
            InstallManifestFileName
        };

        var manifestEntries = ReadStrictManifestEntries(installDir);
        if (manifestEntries.Count > 0)
        {
            foreach (string rel in manifestEntries)
                owned.Add(rel);
            return owned;
        }

        // Legacy fallback when no manifest file exists: use embedded payload entries strictly.
        WriteSetupLog(logPath, "[UNINSTALL] Install manifest missing or empty; falling back to embedded payload file list.");
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(PayloadResourceName);
            if (stream != null)
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;
                    if (TryNormalizeRelativeManifestEntry(entry.FullName, out string clean))
                        owned.Add(clean);
                }
            }
        }
        catch (Exception ex)
        {
            WriteSetupLog(logPath, $"[UNINSTALL] Payload fallback read error: {ex.Message}");
        }

        return owned;
    }

    private static void RemoveInstallDirectoryFilesTracked(
        string installDir,
        List<string> failures,
        out int preservedForeignCount,
        bool ru,
        InstallEnvironment env,
        string logPath)
    {
        preservedForeignCount = 0;

        var check = SystemChecks.ValidateInstallPath(installDir, ru);
        if (!check.IsValid)
        {
            failures.Add(check.ErrorMessage ?? (ru ? "Недопустимый каталог удаления." : "Invalid uninstall directory."));
            return;
        }
        if (!Directory.Exists(installDir))
            return;
        if (SystemChecks.IsReparsePoint(installDir))
        {
            failures.Add(ru
                ? $"Каталог установки '{installDir}' является ссылкой/точкой соединения."
                : $"Install directory '{installDir}' is a symbolic link/junction.");
            return;
        }

        string normalizedRoot = installDir.EndsWith("\\", StringComparison.Ordinal) ? installDir : installDir + "\\";
        string currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? "";
        bool runningFromTarget = !string.IsNullOrEmpty(currentExe) &&
                                 currentExe.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);

        var ownedRelativeFiles = CollectAppOwnedRelativeFiles(installDir, logPath);
        var candidateSubDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedRelativeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rel in ownedRelativeFiles.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.Combine(installDir, rel));
            }
            catch (Exception ex)
            {
                failedRelativeFiles.Add(rel);
                failures.Add(ru ? $"Путь {rel}: {ex.Message}" : $"Path {rel}: {ex.Message}");
                continue;
            }

            if (!fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            string? parent = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(parent) &&
                   parent!.Length > installDir.Length &&
                   parent.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                candidateSubDirs.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }

            if (runningFromTarget && string.Equals(fullPath, currentExe, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!File.Exists(fullPath))
                continue;

            if (SystemChecks.HasReparsePointInPath(installDir, fullPath))
            {
                failedRelativeFiles.Add(rel);
                string msg = ru
                    ? $"Файл {rel}: пропущен (символическая ссылка или точка соединения)"
                    : $"File {rel}: skipped (symbolic link or junction point)";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
                continue;
            }

            try
            {
                DeleteFileWithRetry(fullPath, attempts: 2, delayMs: 150);
            }
            catch (Exception ex)
            {
                failedRelativeFiles.Add(rel);
                string msg = ru ? $"Файл {rel}: {ex.Message}" : $"File {rel}: {ex.Message}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }

        // Prune only subdirectories that were created for app files and are now completely empty.
        foreach (string subDir in candidateSubDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(subDir) && !SystemChecks.IsReparsePoint(subDir) && !Directory.EnumerateFileSystemEntries(subDir).Any())
                    Directory.Delete(subDir, recursive: false);
            }
            catch (Exception ex)
            {
                string msg = ru ? $"Папка {subDir}: {ex.Message}" : $"Folder {subDir}: {ex.Message}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }

        // Count remaining non-owned entries inside installDir (intentionally preserved user files).
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(installDir))
            {
                string name = Path.GetFileName(entry);
                if (runningFromTarget && string.Equals(entry, currentExe, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ownedRelativeFiles.Contains(name))
                    continue;
                if (candidateSubDirs.Contains(entry))
                {
                    // Only skip if every remaining file inside is a failed owned file; otherwise foreign files remain inside.
                    try
                    {
                        bool hasForeignInside = Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories)
                            .Any(f =>
                            {
                                string relInside = f.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                                    ? f.Substring(normalizedRoot.Length)
                                    : f;
                                return !ownedRelativeFiles.Contains(relInside) && !failedRelativeFiles.Contains(relInside);
                            });
                        if (hasForeignInside)
                            preservedForeignCount++;
                    }
                    catch (Exception ex)
                    {
                        // Leave count unchanged if unreadable.
                        WriteSetupLog(logPath, $"[UNINSTALL] Could not inspect remaining entries in '{entry}': {ex.GetType().Name}: {ex.Message}");
                    }
                    continue;
                }
                preservedForeignCount++;
            }
        }
        catch (Exception ex)
        {
            WriteSetupLog(logPath, $"[UNINSTALL] Failed to count remaining entries: {ex.Message}");
        }

        if (runningFromTarget)
        {
            // Keep Uninstall.exe when failures occurred so user can retry; otherwise schedule non-recursive self-delete.
            if (failures.Count == 0)
                env.RunDeferredSelfDelete(currentExe, installDir, ru, failures);
            else
                WriteSetupLog(logPath, "[UNINSTALL] Keeping Uninstall.exe because uninstall reported failures.");
        }
        else if (Directory.Exists(installDir))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(installDir).Any())
                    Directory.Delete(installDir, recursive: false);
            }
            catch (Exception ex)
            {
                string msg = ru ? $"Каталог {installDir}: {ex.Message}" : $"Directory {installDir}: {ex.Message}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }
    }

    private static void RunDeferredSelfDeleteCore(string currentExe, string installDir, bool ru, List<string> failures)
    {
        // Delete only Uninstall.exe and remove installDir ONLY if completely empty (never rmdir /s /q).
        try
        {
            string cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            var proc = Process.Start(new ProcessStartInfo
            {
                FileName = cmdExe,
                Arguments = $"/C ping -n 3 127.0.0.1 > nul & del /f /q \"{currentExe}\" & rmdir \"{installDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc == null)
            {
                failures.Add(ru
                    ? $"Не удалось запланировать самоудаление {UninstallExeName}."
                    : $"Failed to schedule self-deletion of {UninstallExeName}.");
            }
        }
        catch (Exception ex)
        {
            failures.Add(ru
                ? $"Самоудаление {UninstallExeName}: {ex.Message}"
                : $"Self-deletion of {UninstallExeName}: {ex.Message}");
        }
    }

    private static void DeleteDirectoryTracked(
        string path,
        string displayLabel,
        List<string> failures,
        bool ru,
        string logPath)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        if (SystemChecks.IsReparsePoint(path))
        {
            string msg = ru
                ? $"Папка {displayLabel}: пропущена (символическая ссылка или точка соединения)"
                : $"Folder {displayLabel}: skipped (symbolic link or junction point)";
            failures.Add(msg);
            WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            return;
        }

        string normRoot = SystemChecks.NormalizeDirectoryPath(path);
        string rootPrefix = normRoot.EndsWith("\\", StringComparison.Ordinal) ? normRoot : normRoot + "\\";

        string[] files;
        try
        {
            files = Directory.GetFiles(normRoot, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            string msg = ru ? $"Папка {displayLabel}: {ex.Message}" : $"Folder {displayLabel}: {ex.Message}";
            failures.Add(msg);
            WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            return;
        }

        foreach (string file in files)
        {
            try
            {
                if (SystemChecks.HasReparsePointInPath(normRoot, file))
                {
                    string relSkip = file.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                        ? file.Substring(rootPrefix.Length)
                        : file;
                    failures.Add(ru
                        ? $"{displayLabel}\\{relSkip}: пропущен (ссылка/точка соединения)"
                        : $"{displayLabel}\\{relSkip}: skipped (reparse point)");
                    continue;
                }
                DeleteFileWithRetry(file, attempts: 2, delayMs: 150);
            }
            catch (Exception ex)
            {
                string rel = file.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                    ? file.Substring(rootPrefix.Length)
                    : file;
                string msg = $"{displayLabel}\\{rel}: {ex.Message}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }

        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(normRoot, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            string msg = ru ? $"Папка {displayLabel}: {ex.Message}" : $"Folder {displayLabel}: {ex.Message}";
            failures.Add(msg);
            WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            return;
        }

        foreach (string dir in dirs.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && !SystemChecks.IsReparsePoint(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch (Exception ex)
            {
                string rel = dir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                    ? dir.Substring(rootPrefix.Length)
                    : dir;
                string msg = $"{displayLabel}\\{rel}: {ex.Message}";
                failures.Add(msg);
                WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
            }
        }

        try
        {
            if (Directory.Exists(normRoot) && !Directory.EnumerateFileSystemEntries(normRoot).Any())
                Directory.Delete(normRoot, recursive: false);
        }
        catch (Exception ex)
        {
            string msg = $"{displayLabel}: {ex.Message}";
            failures.Add(msg);
            WriteSetupLog(logPath, $"[UNINSTALL] {msg}");
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v!.Trim();
        }
        return "Unknown error";
    }
}
