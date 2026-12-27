using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ZapretMirrlyGUI.Services;

public enum ListsMigrationAction
{
    KeepAllExisting,
    UpdateSystemKeepUser,
    ReplaceAllWithNew
}

public sealed record PendingListsMigrationInfo(
    string PreviousVersion,
    string CurrentVersion,
    string TargetListsDirectory,
    List<string> DifferingSystemLists,
    List<string> ExistingUserLists,
    List<string> DifferingUserLists);

public sealed record ReinstallResult(
    string BackupDirectory,
    int BackedUpListFiles,
    int BackedUpCustomBats,
    int RestoredListFiles,
    int RestoredCustomBats,
    IReadOnlyList<string> RestoreErrors)
{
    public bool IsPartialRestore => RestoreErrors.Count > 0;
}

public static class AssetsExtractor
{
    private const string EmbeddedZapretResource = "ZapretMirrlyGUI.Assets.zapret.zip";
    private const string ManagedBatsManifestFile = "managed_bats.json";

    private static readonly string[] KnownLegacyStockBatFiles =
    {
        "service.bat",
        "general.bat",
        "general (ALT).bat",
        "general (ALT2).bat",
        "general (ALT3).bat",
        "general (ALT4).bat",
        "general (ALT5).bat",
        "general (ALT6).bat",
        "general (ALT7).bat",
        "general (ALT8).bat",
        "general (ALT9).bat",
        "general (ALT10).bat",
        "general (ALT11).bat",
        "general (ALT12).bat",
        "general (ALT13).bat",
        "general (ALT14).bat",
        "general (EXP).bat",
        "general (FAKE TLS AUTO).bat",
        "general (FAKE TLS AUTO ALT).bat",
        "general (FAKE TLS AUTO ALT2).bat",
        "general (FAKE TLS AUTO ALT3).bat",
        "general (FAKE TLS AUTO ALT4).bat",
        "general (FAKE TLS AUTO ALT5).bat",
        "general (SIMPLE FAKE).bat",
        "general (SIMPLE FAKE ALT).bat",
        "general (SIMPLE FAKE ALT2).bat",
        "general (SIMPLE FAKE ALT3).bat",
        "general (MGTS).bat",
        "general (MGTS2).bat",
        "general (MGTS3).bat",
        "general (FAKE TLS).bat",
        "general (FAKE TLS MOD).bat",
        "general (FAKE TLS ALT).bat",
        "discord.bat",
        "cloudflare_switch.bat"
    };

    public static event Action? ListsUpdatedExternally;

    public static void NotifyListsUpdatedExternally()
    {
        ListsUpdatedExternally?.Invoke();
    }

    public static string GetAppDataRoot()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretMirrlyGUI");
    }

    public static string GetAssetsPath()
    {
        return Path.Combine(GetAppDataRoot(), "Assets");
    }

    public static string GetNativePath()
    {
        return Path.Combine(GetAppDataRoot(), "native");
    }

    public static string GetMirrlyEngineDllPath()
    {
        return Path.Combine(GetNativePath(), "mirrlyengine.dll");
    }

    public static string GetZapretPath()
    {
        return Path.Combine(GetAppDataRoot(), "zapret");
    }

    private static bool DirectoryHasAnyTxtLists(string? listsDir)
    {
        if (string.IsNullOrWhiteSpace(listsDir) || !Directory.Exists(listsDir))
            return false;

        try
        {
            return Directory.EnumerateFiles(listsDir, "*.txt").Any();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AssetsExtractor", $"Не удалось проверить наличие .txt списков в {listsDir}", ex);
            return false;
        }
    }

    public static bool HasAnyPresetBatFiles(string? zapretDir)
    {
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            return false;

        try
        {
            return Directory.EnumerateFiles(zapretDir, "*.bat")
                .Select(Path.GetFileName)
                .Any(name => !string.IsNullOrEmpty(name) &&
                             !name.StartsWith("service", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AssetsExtractor", $"Не удалось проверить наличие .bat пресетов в {zapretDir}", ex);
            return false;
        }
    }

    public static bool IsZapretCoreComplete(string? zapretDir)
    {
        if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            return false;

        return File.Exists(Path.Combine(zapretDir, "bin", "winws2.exe")) &&
               File.Exists(Path.Combine(zapretDir, "lua", "blobs.lua")) &&
               File.Exists(Path.Combine(zapretDir, "service.bat")) &&
               HasAnyPresetBatFiles(zapretDir);
    }

    public static Microsoft.UI.Xaml.Media.Imaging.BitmapImage? LoadBitmapWithoutFileLock(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            bmp.SetSource(ms.AsRandomAccessStream());
            return bmp;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AssetsExtractor", $"Не удалось загрузить изображение из памяти ({filePath}), откат на URI", ex);
            try
            {
                return new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(filePath));
            }
            catch (Exception fallbackEx)
            {
                AppLogger.Warn("AssetsExtractor", $"Не удалось загрузить изображение по URI ({filePath})", fallbackEx);
                return null;
            }
        }
    }

    internal static bool ExtractUiAssetBytesSafe(byte[] bytes, string destPath, bool overwrite)
    {
        try
        {
            if (File.Exists(destPath))
            {
                if (!overwrite)
                    return false;

                try
                {
                    var info = new FileInfo(destPath);
                    if (info.Length == bytes.Length && File.ReadAllBytes(destPath).AsSpan().SequenceEqual(bytes))
                        return false;
                }
                catch (Exception readEx)
                {
                    AppLogger.Debug("AssetsExtractor", $"Не удалось сравнить существующий UI-ресурс {Path.GetFileName(destPath)}", readEx);
                }
            }

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            File.WriteAllBytes(destPath, bytes);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AssetsExtractor", $"Не удалось обновить UI-ресурс {Path.GetFileName(destPath)}", ex);
            return false;
        }
    }

    private static void ExtractUiAssetSafe(Assembly assembly, string resourceName, string destPath, bool overwrite)
    {
        try
        {
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null) return;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ExtractUiAssetBytesSafe(ms.ToArray(), destPath, overwrite);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AssetsExtractor", $"Не удалось прочитать встроенный UI-ресурс {resourceName}", ex);
        }
    }

    public static void ExtractEverythingIfNeeded(bool force = false, bool throwOnExtractErrors = false)
    {
        var appDataRoot = GetAppDataRoot();
        if (!Directory.Exists(appDataRoot))
        {
            Directory.CreateDirectory(appDataRoot);
        }

        var versionFile = Path.Combine(appDataRoot, "gui_version.txt");
        var currentVersion = AppUpdateService.CurrentGuiVersion;
        string savedVersion = "";
        bool versionFileExists = File.Exists(versionFile);
        bool versionChanged = true;

        if (versionFileExists)
        {
            try
            {
                savedVersion = File.ReadAllText(versionFile).Trim();
                if (string.Equals(savedVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
                {
                    versionChanged = false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("AssetsExtractor", $"Не удалось прочитать {versionFile}", ex);
            }
        }

        var activeListsDir = ZapretService.FindListsDirectory();
        var zapretDir = GetZapretPath();
        var zapretListsDir = Path.Combine(zapretDir, "lists");
        bool hadExistingLists = DirectoryHasAnyTxtLists(activeListsDir) || DirectoryHasAnyTxtLists(zapretListsDir);

        var assembly = Assembly.GetExecutingAssembly();

        // 1. Extract UI Assets (never throw or block core zapret extraction if an icon/PNG is locked)
        var assetsDir = GetAssetsPath();
        Directory.CreateDirectory(assetsDir);

        string[] assets = { "AppIcon.ico", "AppIconMonoLight.ico", "AppIconMonoDark.ico", "SidebarLogoNav.png", "cloudtips-qr-code.png", "app_proxy.png", "app_mirrlygram.png", "app_tgproxy.png", "app_mirrly.png", "app_bench.png", "app_engine.png" };
        foreach (var asset in assets)
        {
            string destPath = Path.Combine(assetsDir, asset);
            string resourceName = $"ZapretMirrlyGUI.Assets.{asset}";
            ExtractUiAssetSafe(assembly, resourceName, destPath, overwrite: versionChanged || force);
        }

        // 2. Extract mirrlyengine.dll native binary
        ExtractMirrlyEngineDll(assembly, versionChanged || force);

        // 3. Extract Zapret archive without overwriting any existing lists before user choice
        bool needsZapretExtract = !IsZapretCoreComplete(zapretDir) || versionChanged || force;
        string staleWssizeCompensate = Path.Combine(zapretDir, "lua", "wssize-compensate.lua");

        if (needsZapretExtract)
        {
            bool hasEmbeddedZapret = assembly.GetManifestResourceInfo(EmbeddedZapretResource) != null;
            if (!hasEmbeddedZapret)
            {
                if (throwOnExtractErrors)
                    throw new InvalidOperationException($"Встроенный ресурс {EmbeddedZapretResource} не найден.");
                ZapretService.LogExternal($"[ASSETS ERROR] Встроенный ресурс {EmbeddedZapretResource} не найден.");
            }
            else
            {
                if (versionChanged || force)
                {
                    CleanupLegacyZapretFiles(appDataRoot);
                }

                ExtractZapretArchive(
                    assembly,
                    zapretDir,
                    overwriteSystemLists: false,
                    overwriteUserLists: false,
                    preserveUtilsFlags: !force,
                    throwOnErrors: throwOnExtractErrors);
                SavePersistedManagedBatNames(appDataRoot, GetBundledBatNames(assembly));
            }
        }
        else if (File.Exists(staleWssizeCompensate))
        {
            try { File.Delete(staleWssizeCompensate); }
            catch (Exception ex) { ZapretService.LogExternal($"[ASSETS WARNING] Не удалось удалить устаревший {staleWssizeCompensate}: {ex.Message}"); }
        }

        // 4. Heal any existing CR-only or BOM-corrupted list and utils flag files without touching user content
        ListFileHelper.RepairAllListsInDirectory(activeListsDir);
        if (!string.Equals(Path.GetFullPath(activeListsDir), Path.GetFullPath(zapretListsDir), StringComparison.OrdinalIgnoreCase))
        {
            ListFileHelper.RepairAllListsInDirectory(zapretListsDir);
        }
        PresetManager.RepairUtilsFlagFiles(zapretDir);

        // 5. Record upgrade-triggered list migration state for UI prompt
        string lastSeen = SettingsManager.Instance.LastSeenVersion ?? "";
        string previousVersion = !string.IsNullOrWhiteSpace(savedVersion) &&
                                 !string.Equals(savedVersion, currentVersion, StringComparison.OrdinalIgnoreCase)
            ? savedVersion
            : (!string.IsNullOrWhiteSpace(lastSeen) &&
               !string.Equals(lastSeen, currentVersion, StringComparison.OrdinalIgnoreCase)
                ? lastSeen
                : "");

        if (!force && hadExistingLists && (!string.IsNullOrEmpty(previousVersion) || (versionChanged && versionFileExists)))
        {
            SettingsManager.Instance.PendingListsMigrationFromVersion = string.IsNullOrEmpty(previousVersion)
                ? "previous"
                : previousVersion;
            SettingsManager.Instance.PendingListsMigrationToVersion = currentVersion;
        }

        if (!string.Equals(lastSeen, currentVersion, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(SettingsManager.Instance.PendingListsMigrationFromVersion))
        {
            SettingsManager.Instance.LastSeenVersion = currentVersion;
            SettingsManager.Save();
        }

        if ((versionChanged || force) && IsZapretCoreComplete(zapretDir))
        {
            try
            {
                File.WriteAllText(versionFile, currentVersion);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("AssetsExtractor", $"Не удалось записать {versionFile}", ex);
            }
        }
    }

    private static void ExtractMirrlyEngineDll(Assembly assembly, bool overwrite)
    {
        var nativeDir = GetNativePath();
        Directory.CreateDirectory(nativeDir);

        var destDll = GetMirrlyEngineDllPath();
        if (File.Exists(destDll) && !overwrite)
        {
            return;
        }

        const string resourceName = "ZapretMirrlyGUI.Assets.mirrlyengine.dll";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null) return;

        try
        {
            using var fileStream = File.Create(destDll);
            stream.CopyTo(fileStream);
        }
        catch (Exception ex)
        {
            // DLL may already be loaded in-process during forced reset; keep existing loaded binary.
            AppLogger.Warn("AssetsExtractor", $"Не удалось перезаписать {destDll} (возможно, библиотека уже загружена)", ex);
        }
    }

    private static string ReadZipEntryUtf8(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static HashSet<string> GetBundledBatNames(Assembly? assembly)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (assembly == null) return names;

        try
        {
            using var stream = assembly.GetManifestResourceStream(EmbeddedZapretResource);
            if (stream == null) return names;

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (!normalized.Contains('/') && normalized.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(normalized);
                }
            }
        }
        catch (Exception ex)
        {
            ZapretService.LogExternal($"[ASSETS WARNING] Не удалось прочитать манифест .bat из архива: {ex.Message}");
        }

        return names;
    }

    private static HashSet<string> LoadPersistedManagedBatNames(string? appDataRoot)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(appDataRoot)) return names;

        var manifestPath = Path.Combine(appDataRoot, ManagedBatsManifestFile);
        if (!File.Exists(manifestPath)) return names;

        try
        {
            var json = File.ReadAllText(manifestPath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<string>>(json);
            if (list != null)
            {
                foreach (var item in list)
                {
                    if (!string.IsNullOrWhiteSpace(item) &&
                        item.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                    {
                        names.Add(Path.GetFileName(item));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ZapretService.LogExternal($"[ASSETS WARNING] Не удалось прочитать {ManagedBatsManifestFile}: {ex.Message}");
        }

        return names;
    }

    private static void SavePersistedManagedBatNames(string appDataRoot, IEnumerable<string> batNames)
    {
        try
        {
            var clean = batNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (clean.Count == 0) return;

            var manifestPath = Path.Combine(appDataRoot, ManagedBatsManifestFile);
            var json = JsonSerializer.Serialize(clean, new JsonSerializerOptions { WriteIndented = true });
            ListFileHelper.WriteNormalizedText(manifestPath, json);
        }
        catch (Exception ex)
        {
            ZapretService.LogExternal($"[ASSETS WARNING] Не удалось сохранить {ManagedBatsManifestFile}: {ex.Message}");
        }
    }

    public static HashSet<string> GetKnownManagedBatNames(Assembly? assembly = null, string? appDataRoot = null)
    {
        var result = new HashSet<string>(KnownLegacyStockBatFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var persisted in LoadPersistedManagedBatNames(appDataRoot))
            result.Add(persisted);
        foreach (var bundled in GetBundledBatNames(assembly))
            result.Add(bundled);
        return result;
    }

    private static void ExtractZapretArchive(
        Assembly assembly,
        string zapretDir,
        bool overwriteSystemLists,
        bool overwriteUserLists = false,
        bool preserveUtilsFlags = true,
        bool throwOnErrors = false)
    {
        using var stream = assembly.GetManifestResourceStream(EmbeddedZapretResource);
        if (stream == null)
        {
            if (throwOnErrors)
                throw new InvalidOperationException($"Встроенный ресурс {EmbeddedZapretResource} не найден.");
            return;
        }

        string zapretPrefix = Path.GetFullPath(zapretDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var extractErrors = new List<string>();
        using var archive = new ZipArchive(stream);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var normalizedEntry = entry.FullName.Replace('\\', '/').TrimStart('/');
            var destPath = Path.GetFullPath(Path.Combine(zapretDir, normalizedEntry.Replace('/', Path.DirectorySeparatorChar)));
            if (!destPath.StartsWith(zapretPrefix, StringComparison.OrdinalIgnoreCase)) continue;

            var fileName = Path.GetFileName(destPath);
            bool isListEntry = normalizedEntry.StartsWith("lists/", StringComparison.OrdinalIgnoreCase);
            bool isUserList = ListFileHelper.IsUserListFileName(fileName);

            if (isListEntry && File.Exists(destPath))
            {
                if (isUserList ? !overwriteUserLists : !overwriteSystemLists)
                    continue;
            }

            if (preserveUtilsFlags &&
                normalizedEntry.StartsWith("utils/", StringComparison.OrdinalIgnoreCase) &&
                fileName.EndsWith(".enabled", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(destPath))
            {
                continue;
            }

            var parentDir = Path.GetDirectoryName(destPath);
            if (parentDir != null && !Directory.Exists(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            try
            {
                if (isListEntry && fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    var text = ReadZipEntryUtf8(entry);
                    ListFileHelper.WriteNormalizedText(destPath, text);
                }
                else
                {
                    entry.ExtractToFile(destPath, true);
                }
            }
            catch (Exception ex)
            {
                extractErrors.Add($"{normalizedEntry}: {ex.Message}");
                ZapretService.LogExternal($"[ASSETS ERROR] Не удалось распаковать {normalizedEntry}: {ex.Message}");
            }
        }

        if (throwOnErrors && extractErrors.Count > 0)
        {
            throw new IOException($"Ошибки распаковки архива ядра ({extractErrors.Count}): {string.Join("; ", extractErrors.Take(5))}");
        }
    }

    public static PendingListsMigrationInfo? GetPendingListsMigration()
    {
        var fromVer = SettingsManager.Instance.PendingListsMigrationFromVersion;
        if (string.IsNullOrWhiteSpace(fromVer))
            return null;

        var toVer = string.IsNullOrWhiteSpace(SettingsManager.Instance.PendingListsMigrationToVersion)
            ? AppUpdateService.CurrentGuiVersion
            : SettingsManager.Instance.PendingListsMigrationToVersion;

        var targetListsDir = ZapretService.FindListsDirectory();
        var differingSystem = new List<string>();
        var existingUser = new List<string>();
        var differingUser = new List<string>();

        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream(EmbeddedZapretResource);
            if (stream == null)
                return null;

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;

                var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (!normalized.StartsWith("lists/", StringComparison.OrdinalIgnoreCase)) continue;

                var fileName = Path.GetFileName(normalized);
                if (!fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(fileName, "autohostlist.txt", StringComparison.OrdinalIgnoreCase)) continue;

                string localPath = Path.Combine(targetListsDir, fileName);
                bool isUser = ListFileHelper.IsUserListFileName(fileName);
                bool existsLocally = File.Exists(localPath);

                bool differs;
                if (!existsLocally)
                {
                    differs = true;
                }
                else
                {
                    long localSize = 0;
                    try
                    {
                        localSize = new FileInfo(localPath).Length;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("AssetsExtractor", $"Не удалось получить размер файла {localPath}", ex);
                    }

                    if (localSize > Math.Max(entry.Length * 4L + 4096L, 262_144L))
                    {
                        differs = true;
                    }
                    else
                    {
                        string bundledText = ReadZipEntryUtf8(entry);
                        string localText = "";
                        try
                        {
                            localText = ListFileHelper.ReadNormalizedText(localPath);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("AssetsExtractor", $"Не удалось прочитать локальный список {localPath}", ex);
                        }
                        differs = !ListFileHelper.AreContentsEquivalent(localText, bundledText);
                    }
                }
                if (isUser)
                {
                    if (existsLocally && !existingUser.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                        existingUser.Add(fileName);
                    if (differs)
                        differingUser.Add(fileName);
                }
                else if (differs)
                {
                    differingSystem.Add(fileName);
                }
            }

            if (Directory.Exists(targetListsDir))
            {
                foreach (var userFile in Directory.GetFiles(targetListsDir, "*-user.txt"))
                {
                    var name = Path.GetFileName(userFile);
                    if (!string.IsNullOrEmpty(name) && !existingUser.Contains(name, StringComparer.OrdinalIgnoreCase))
                        existingUser.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("AssetsExtractor", "Ошибка проверки отложенной миграции списков", ex);
            return null;
        }

        if (differingSystem.Count == 0 && differingUser.Count == 0)
        {
            SettingsManager.Instance.PendingListsMigrationFromVersion = "";
            SettingsManager.Instance.PendingListsMigrationToVersion = "";
            SettingsManager.Save();
            return null;
        }

        return new PendingListsMigrationInfo(
            fromVer,
            toVer,
            targetListsDir,
            differingSystem,
            existingUser,
            differingUser);
    }

    public static bool ApplyListsMigration(
        ListsMigrationAction action,
        out string? backupFolderPath,
        out string? error)
    {
        backupFolderPath = null;
        error = null;

        try
        {
            var targetListsDir = ZapretService.FindListsDirectory();
            Directory.CreateDirectory(targetListsDir);

            if (action != ListsMigrationAction.KeepAllExisting)
            {
                string backupRoot = Path.Combine(
                    GetAppDataRoot(),
                    "backups",
                    $"lists-before-v{AppUpdateService.CurrentGuiVersion}-{DateTime.Now:yyyyMMdd-HHmmss}");
                Directory.CreateDirectory(backupRoot);

                foreach (var existingFile in Directory.GetFiles(targetListsDir))
                {
                    var attrs = File.GetAttributes(existingFile);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;

                    var fileName = Path.GetFileName(existingFile);
                    if (string.IsNullOrEmpty(fileName)) continue;

                    File.Copy(existingFile, Path.Combine(backupRoot, fileName), overwrite: true);
                }

                backupFolderPath = backupRoot;
            }

            if (action == ListsMigrationAction.KeepAllExisting)
            {
                ListFileHelper.RepairAllListsInDirectory(targetListsDir);
            }
            else
            {
                bool replaceUser = action == ListsMigrationAction.ReplaceAllWithNew;
                var assembly = Assembly.GetExecutingAssembly();
                using var stream = assembly.GetManifestResourceStream(EmbeddedZapretResource)
                    ?? throw new InvalidOperationException($"Встроенный ресурс {EmbeddedZapretResource} не найден.");
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

                string targetPrefix = Path.GetFullPath(targetListsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (!normalized.StartsWith("lists/", StringComparison.OrdinalIgnoreCase)) continue;

                    var relInLists = normalized.Substring("lists/".Length);
                    if (string.IsNullOrEmpty(relInLists) || relInLists.Contains('/')) continue;

                    if (!replaceUser && ListFileHelper.IsUserListFileName(relInLists))
                        continue;

                    var destPath = Path.GetFullPath(Path.Combine(targetListsDir, relInLists));
                    if (!destPath.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                    if (relInLists.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        var text = ReadZipEntryUtf8(entry);
                        ListFileHelper.WriteNormalizedText(destPath, text);
                    }
                    else
                    {
                        entry.ExtractToFile(destPath, overwrite: true);
                    }
                }

                ListFileHelper.RepairAllListsInDirectory(targetListsDir);
            }

            SettingsManager.Instance.PendingListsMigrationFromVersion = "";
            SettingsManager.Instance.PendingListsMigrationToVersion = "";
            SettingsManager.Instance.LastSeenVersion = AppUpdateService.CurrentGuiVersion;
            SettingsManager.Save();

            var applyResult = ZapretService.ApplyListChangesToActiveBypass();
            ListsUpdatedExternally?.Invoke();

            if (!string.IsNullOrEmpty(applyResult.Error))
            {
                error = applyResult.Error;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void CleanupLegacyZapretFiles(string appDataRoot, string? zapretDirOverride = null, HashSet<string>? knownStockBatsOverride = null)
    {
        try
        {
            var zapretDir = zapretDirOverride ?? Path.Combine(appDataRoot, "zapret");
            var knownStockBats = knownStockBatsOverride ?? GetKnownManagedBatNames(Assembly.GetExecutingAssembly(), appDataRoot);

            var legacyWinws = Path.Combine(zapretDir, "bin", "winws.exe");
            if (File.Exists(legacyWinws))
            {
                try { File.Delete(legacyWinws); }
                catch (Exception ex) { ZapretService.LogExternal($"[ASSETS WARNING] Не удалось удалить {legacyWinws}: {ex.Message}"); }
            }

            var legacyWssizeCompensate = Path.Combine(zapretDir, "lua", "wssize-compensate.lua");
            if (File.Exists(legacyWssizeCompensate))
            {
                try { File.Delete(legacyWssizeCompensate); }
                catch (Exception ex) { ZapretService.LogExternal($"[ASSETS WARNING] Не удалось удалить {legacyWssizeCompensate}: {ex.Message}"); }
            }

            // Remove only known stock/legacy bat files in extracted zapret root; preserve user-created .bat files.
            if (Directory.Exists(zapretDir))
            {
                foreach (var file in Directory.GetFiles(zapretDir, "*.bat"))
                {
                    var name = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(name) || !knownStockBats.Contains(name))
                        continue;

                    try { File.Delete(file); }
                    catch (Exception ex) { ZapretService.LogExternal($"[ASSETS WARNING] Не удалось удалить устаревший {name}: {ex.Message}"); }
                }
            }

            var legacyQr = Path.Combine(GetAssetsPath(), "dalink-qr-code.png");
            if (File.Exists(legacyQr))
            {
                try { File.Delete(legacyQr); }
                catch (Exception ex) { ZapretService.LogExternal($"[ASSETS WARNING] Не удалось удалить {legacyQr}: {ex.Message}"); }
            }

            // Clean up old incorrect extraction paths directly in appDataRoot
            var oldBin = Path.Combine(appDataRoot, "bin");
            if (Directory.Exists(oldBin)) Directory.Delete(oldBin, true);

            var oldLists = Path.Combine(appDataRoot, "lists");
            if (Directory.Exists(oldLists)) Directory.Delete(oldLists, true);

            var oldUtils = Path.Combine(appDataRoot, "utils");
            if (Directory.Exists(oldUtils)) Directory.Delete(oldUtils, true);

            var oldServiceBat = Path.Combine(appDataRoot, "service.bat");
            if (File.Exists(oldServiceBat)) File.Delete(oldServiceBat);

            foreach (var file in Directory.GetFiles(appDataRoot, "*.bat"))
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name) || !knownStockBats.Contains(name))
                    continue;

                try { File.Delete(file); }
                catch (Exception ex) { ZapretService.LogExternal($"[ASSETS WARNING] Не удалось удалить {file}: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            ZapretService.LogExternal($"[ASSETS WARNING] Ошибка очистки устаревших файлов: {ex.Message}");
        }
    }

    private static bool PathsEqual(string pathA, string pathB)
    {
        var fullA = Path.GetFullPath(pathA).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullB = Path.GetFullPath(pathB).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSubPathOf(string candidatePath, string parentPath)
    {
        var fullCandidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullParent = Path.GetFullPath(parentPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("AssetsExtractor", $"Не удалось прочитать атрибуты {path}", ex);
            return false;
        }
    }

    private static void CopyDirectoryTreeVerified(
        string sourceDir,
        string destDir,
        List<string> backedUpRelPaths,
        List<string> errors)
    {
        if (!Directory.Exists(sourceDir)) return;
        if (IsReparsePoint(sourceDir))
        {
            ZapretService.LogExternal($"[REINSTALL WARNING] Пропущена символическая ссылка/junction: {sourceDir}");
            return;
        }

        string sourcePrefix = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(sourceDir);

        while (pendingDirs.Count > 0)
        {
            var currentDir = pendingDirs.Pop();
            string relDir = Path.GetRelativePath(sourceDir, currentDir);
            string targetDir = relDir == "." ? destDir : Path.Combine(destDir, relDir);

            try
            {
                Directory.CreateDirectory(targetDir);
            }
            catch (Exception ex)
            {
                errors.Add($"{relDir}: {ex.Message}");
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex)
            {
                errors.Add($"{relDir}: {ex.Message}");
                continue;
            }

            foreach (var sub in subDirs)
            {
                if (IsReparsePoint(sub))
                {
                    ZapretService.LogExternal($"[REINSTALL WARNING] Пропущена подпапка-ссылка: {sub}");
                    continue;
                }
                pendingDirs.Push(sub);
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex)
            {
                errors.Add($"{relDir}: {ex.Message}");
                continue;
            }

            foreach (var file in files)
            {
                var fullFile = Path.GetFullPath(file);
                if (!fullFile.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var relFile = Path.GetRelativePath(sourceDir, fullFile);
                if (IsReparsePoint(fullFile))
                {
                    ZapretService.LogExternal($"[REINSTALL WARNING] Пропущен файл-ссылка: {relFile}");
                    continue;
                }

                try
                {
                    var destFile = Path.Combine(destDir, relFile);
                    var destParent = Path.GetDirectoryName(destFile);
                    if (!string.IsNullOrEmpty(destParent))
                        Directory.CreateDirectory(destParent);

                    long expectedLen = new FileInfo(fullFile).Length;
                    File.Copy(fullFile, destFile, overwrite: true);

                    if (!File.Exists(destFile))
                        throw new IOException("Резервная копия не создана на диске.");

                    long actualLen = new FileInfo(destFile).Length;
                    if (actualLen != expectedLen)
                        throw new IOException($"Несовпадение размера резервной копии ({actualLen} != {expectedLen}).");

                    backedUpRelPaths.Add(relFile);
                }
                catch (Exception ex)
                {
                    errors.Add($"{relFile}: {ex.Message}");
                }
            }
        }
    }

    private static void BackupCustomBatFilesVerified(
        string zapretDir,
        string backupBatsDir,
        HashSet<string> knownStockBats,
        List<string> backedUpRelPaths,
        List<string> errors)
    {
        if (!Directory.Exists(zapretDir) || IsReparsePoint(zapretDir)) return;

        var pendingDirs = new Stack<string>();
        pendingDirs.Push(zapretDir);

        while (pendingDirs.Count > 0)
        {
            var currentDir = pendingDirs.Pop();
            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetRelativePath(zapretDir, currentDir)}: {ex.Message}");
                continue;
            }

            foreach (var sub in subDirs)
            {
                if (IsReparsePoint(sub)) continue;
                pendingDirs.Push(sub);
            }

            string[] batFiles;
            try
            {
                batFiles = Directory.GetFiles(currentDir, "*.bat");
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetRelativePath(zapretDir, currentDir)}: {ex.Message}");
                continue;
            }

            foreach (var bat in batFiles)
            {
                var relPath = Path.GetRelativePath(zapretDir, bat);
                bool isTopLevel = !relPath.Contains(Path.DirectorySeparatorChar) && !relPath.Contains(Path.AltDirectorySeparatorChar);
                if (isTopLevel && knownStockBats.Contains(Path.GetFileName(bat)))
                    continue;
                if (IsReparsePoint(bat))
                    continue;

                try
                {
                    var destPath = Path.Combine(backupBatsDir, relPath);
                    var destParent = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destParent))
                        Directory.CreateDirectory(destParent);

                    long expectedLen = new FileInfo(bat).Length;
                    File.Copy(bat, destPath, overwrite: true);

                    if (!File.Exists(destPath) || new FileInfo(destPath).Length != expectedLen)
                        throw new IOException("Ошибка верификации резервной копии .bat файла.");

                    backedUpRelPaths.Add(relPath);
                }
                catch (Exception ex)
                {
                    errors.Add($"{relPath}: {ex.Message}");
                }
            }
        }
    }

    private static int RestoreFilesFromBackup(
        string backupSubDir,
        string targetDir,
        IEnumerable<string> relPaths,
        bool normalizeTxtFiles,
        List<string> restoreErrors)
    {
        int restored = 0;
        string targetPrefix = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var relPath in relPaths)
        {
            var srcFile = Path.Combine(backupSubDir, relPath);
            var destFile = Path.GetFullPath(Path.Combine(targetDir, relPath));
            if (!destFile.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                restoreErrors.Add($"{relPath}: небезопасный путь восстановления.");
                continue;
            }

            try
            {
                var destParent = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);

                if (normalizeTxtFiles && relPath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = ListFileHelper.ReadNormalizedText(srcFile);
                    ListFileHelper.WriteNormalizedText(destFile, normalized);
                    if (!File.Exists(destFile))
                        throw new IOException("Восстановленный файл отсутствует после записи.");
                }
                else
                {
                    long expectedLen = new FileInfo(srcFile).Length;
                    File.Copy(srcFile, destFile, overwrite: true);
                    if (!File.Exists(destFile) || new FileInfo(destFile).Length != expectedLen)
                        throw new IOException("Несовпадение размера после восстановления.");
                }

                restored++;
            }
            catch (Exception ex)
            {
                restoreErrors.Add($"{relPath}: {ex.Message}");
            }
        }

        return restored;
    }

    public static ReinstallResult CleanAndReinstall()
    {
        return CleanAndReinstallCore(
            zapretDir: GetZapretPath(),
            activeListsDir: ZapretService.FindListsDirectory(),
            appDataRoot: GetAppDataRoot(),
            knownStockBats: GetKnownManagedBatNames(Assembly.GetExecutingAssembly(), GetAppDataRoot()),
            stopBypassAction: () =>
            {
                ZapretService.StopBypass();
                System.Threading.Thread.Sleep(800);
            },
            extractCoreAction: () => ExtractEverythingIfNeeded(force: true, throwOnExtractErrors: true),
            syncServiceListsAction: () =>
            {
                return ServiceStagingManager.SyncListsIfServiceInstalled(out var syncErr) ? null : syncErr;
            });
    }

    public static ReinstallResult CleanAndReinstallCore(
        string zapretDir,
        string activeListsDir,
        string appDataRoot,
        HashSet<string> knownStockBats,
        Action? stopBypassAction,
        Action extractCoreAction,
        Func<string?>? syncServiceListsAction)
    {
        // 1. Stop bypass and clean winws/winws2/WinDivert instances
        try
        {
            stopBypassAction?.Invoke();
        }
        catch (Exception ex)
        {
            ZapretService.LogExternal($"[REINSTALL WARNING] Ошибка остановки обхода перед переустановкой: {ex.Message}");
        }

        var zapretListsDir = Path.Combine(zapretDir, "lists");
        bool hasSeparateCustomListsDir = !PathsEqual(activeListsDir, zapretListsDir);
        bool customListsInsideZapret = hasSeparateCustomListsDir && IsSubPathOf(activeListsDir, zapretDir);

        // 2. Create verified disk backup BEFORE deleting anything
        var backupRoot = Path.Combine(
            appDataRoot,
            "backups",
            $"reinstall-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        var backupZapretListsDir = Path.Combine(backupRoot, "zapret-lists");
        var backupCustomListsDir = Path.Combine(backupRoot, "custom-lists");
        var backupBatsDir = Path.Combine(backupRoot, "user-bats");

        var backedUpZapretLists = new List<string>();
        var backedUpCustomLists = new List<string>();
        var backedUpCustomBats = new List<string>();
        var backupErrors = new List<string>();

        Directory.CreateDirectory(backupRoot);
        CopyDirectoryTreeVerified(zapretListsDir, backupZapretListsDir, backedUpZapretLists, backupErrors);

        if (hasSeparateCustomListsDir && Directory.Exists(activeListsDir))
        {
            CopyDirectoryTreeVerified(activeListsDir, backupCustomListsDir, backedUpCustomLists, backupErrors);
        }

        BackupCustomBatFilesVerified(zapretDir, backupBatsDir, knownStockBats, backedUpCustomBats, backupErrors);

        if (backupErrors.Count > 0)
        {
            var summary = string.Join("; ", backupErrors.Take(8));
            throw new IOException(
                $"Переустановка отменена до удаления файлов: не удалось создать полную резервную копию ({backupErrors.Count} ош.): {summary}. " +
                $"Папка zapret не удалена. Частичная копия: {backupRoot}");
        }

        // 3. Delete directory zapret only after verified disk backup
        if (Directory.Exists(zapretDir))
        {
            try
            {
                Directory.Delete(zapretDir, true);
            }
            catch (Exception ex)
            {
                var deleteErrors = new List<string>();
                DeleteDirectoryContentsSafely(zapretDir, deleteErrors);
                if (deleteErrors.Count > 0)
                {
                    throw new IOException(
                        $"Не удалось полностью пересоздать папку zapret ({deleteErrors.Count} ош.: {string.Join("; ", deleteErrors.Take(5))}). " +
                        $"Резервная копия сохранена в: {backupRoot}. Детали: {ex.Message}",
                        ex);
                }
            }
        }

        // 4. Force extract everything
        try
        {
            extractCoreAction();
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Ошибка распаковки ядра zapret: {ex.Message}. Резервная копия пользовательских данных сохранена в: {backupRoot}",
                ex);
        }

        // 5. Restore verified backup from disk with explicit error reporting
        var restoreErrors = new List<string>();
        int restoredLists = 0;
        if (backedUpZapretLists.Count > 0)
        {
            restoredLists += RestoreFilesFromBackup(
                backupZapretListsDir,
                Path.Combine(zapretDir, "lists"),
                backedUpZapretLists,
                normalizeTxtFiles: true,
                restoreErrors);
        }

        if (customListsInsideZapret && backedUpCustomLists.Count > 0)
        {
            restoredLists += RestoreFilesFromBackup(
                backupCustomListsDir,
                activeListsDir,
                backedUpCustomLists,
                normalizeTxtFiles: true,
                restoreErrors);
        }

        int restoredBats = 0;
        if (backedUpCustomBats.Count > 0)
        {
            restoredBats = RestoreFilesFromBackup(
                backupBatsDir,
                zapretDir,
                backedUpCustomBats,
                normalizeTxtFiles: false,
                restoreErrors);
        }

        if (syncServiceListsAction != null)
        {
            try
            {
                var syncErr = syncServiceListsAction();
                if (!string.IsNullOrWhiteSpace(syncErr))
                    restoreErrors.Add($"sync-service-lists: {syncErr}");
            }
            catch (Exception ex)
            {
                restoreErrors.Add($"sync-service-lists: {ex.Message}");
            }
        }

        ListsUpdatedExternally?.Invoke();

        return new ReinstallResult(
            BackupDirectory: backupRoot,
            BackedUpListFiles: backedUpZapretLists.Count + (customListsInsideZapret ? backedUpCustomLists.Count : 0),
            BackedUpCustomBats: backedUpCustomBats.Count,
            RestoredListFiles: restoredLists,
            RestoredCustomBats: restoredBats,
            RestoreErrors: restoreErrors);
    }

    private static void DeleteDirectoryContentsSafely(string path, List<string> errors)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.GetFiles(path))
        {
            try { File.Delete(file); }
            catch (Exception ex) { errors.Add($"{file}: {ex.Message}"); }
        }
        foreach (var dir in Directory.GetDirectories(path))
        {
            try
            {
                DeleteDirectoryContentsSafely(dir, errors);
                Directory.Delete(dir, true);
            }
            catch (Exception ex) { errors.Add($"{dir}: {ex.Message}"); }
        }
    }
}
