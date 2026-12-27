using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace ZapretMirrlyGUI.Services;

public class AppSettings
{
    public string LastSelectedPreset { get; set; } = "general.bat";
    // Diagnostics & network privacy settings
    public bool AutoDetectIsp { get; set; } = true;
    public string DiagnosticsTestType { get; set; } = "standard";
    public string DiagnosticsRunMode { get; set; } = "all";
    public string DiagnosticsTimeout { get; set; } = "5";
    public string DiagnosticsCustomDpiHost { get; set; } = "";
    public List<string> DiagnosticsSelectedPresets { get; set; } = new();
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MinimizeToTrayOnMinimize { get; set; } = true;
    public bool StartMinimizedToTray { get; set; } = false;
    public bool AutoConnectBypassOnStart { get; set; } = false;
    public bool AutostartOnboardingCompleted { get; set; } = false;
    public bool AskBeforeClosing { get; set; } = false;
    public bool MonochromeTrayIcon { get; set; } = false;

    // mirrlyengine Telegram Proxy settings
    public bool TgWsProxyEnabled { get; set; } = false;
    public bool TgWsProxyAutoStart { get; set; } = true;
    public string ProxyMode { get; set; } = "MTPROTO"; // MTPROTO | SOCKS5
    public int TgWsProxyPort { get; set; } = 1443;
    public int Socks5ProxyPort { get; set; } = 10808;
    public string TgWsProxyHost { get; set; } = "127.0.0.1";
    public string TgWsProxySecret { get; set; } = "2924fc12c2c0e18a00cd7ddf5a5e5db6";
    public int AutoPilotMode { get; set; } = 1; // 0 = OFF, 1 = FULL_AUTO, 2 = EMERGENCY_RESCUE
    public bool TgWsProxyCfProxy { get; set; } = true;
    public string TgWsProxyWorkerDomains { get; set; } = "";
    public string ProxyDohMode { get; set; } = "auto"; // auto | system_only | yandex | adguard | cloudflare_clean | comss
    public string ProxySpeedPreset { get; set; } = "TURBO"; // ECO | BALANCED | TURBO | ULTRA
    public int ProxySocks5UplinkMode { get; set; } = 1; // 0 = Worker, 1 = Flowseal CDN
    public bool ProxySocks5Optimistic { get; set; } = true;
    public string ProxySocks5Username { get; set; } = "";
    public string ProxySocks5Password { get; set; } = "";
    public bool ProxyTlsEnabled { get; set; } = false;
    public string ProxyTlsFingerprint { get; set; } = "chrome"; // chrome | firefox | safari | ios | randomized
    public bool ProxyTlsClientHelloSplit { get; set; } = true;
    public bool ProxyTlsSplitAllDomains { get; set; } = true;
    public string ProxyTlsSplitMode { get; set; } = "sni_mid"; // sni_mid | byte_2 | byte_5 | multisplit
    public int ProxyTlsSplitDelayMs { get; set; } = 0;
    public bool ProxyTlsRecordFragment { get; set; } = false;
    public bool ProxyTlsRecordPadding { get; set; } = true;
    public bool ProxyWsHttpFallback { get; set; } = true;
    public int ProxyMediaGatewayMode { get; set; } = 0; // 0 = Default, 1 = Flowseal 220, 2 = Passthrough
    public bool ProxySocks5SafeMediaHandshake { get; set; } = true;
    public bool ProxyMediaCdnStripe { get; set; } = true;
    public bool ProxyFlowsealPerDc { get; set; } = true;
    public bool ProxyTcpNoDelay { get; set; } = true;

    // GUI update settings
    public bool AutoCheckGuiUpdates { get; set; } = true;
    public string UpdateChannel { get; set; } = "stable"; // stable | prerelease
    public string SkippedGuiVersion { get; set; } = "";
    public DateTime SkippedGuiVersionTime { get; set; } = DateTime.MinValue;

    // Custom launch parameters
    public string CustomWinwsArgs { get; set; } = "";

    // Traffic Filter settings
    public bool AutoHostlist { get; set; } = false;
    public string BindInterface { get; set; } = "default";
    public string IpProtocolMode { get; set; } = "ipv4";
    public string GameFilterCustomTcpPorts { get; set; } = "";
    public string GameFilterCustomUdpPorts { get; set; } = "";

    // Folders & Files settings
    public bool UseAutoPaths { get; set; } = true;
    public string CustomZapretRoot { get; set; } = "";
    public string CustomListsPath { get; set; } = "";
    public string CustomBackupPath { get; set; } = "";

    // Databases & lists auto update settings
    public bool AutoUpdateDatabase { get; set; } = false;

    // Window Backdrops
    public string AppBackdropType { get; set; } = "Mica"; // Mica, Acrylic, None
    public string TrayBackdropType { get; set; } = "Acrylic"; // Mica, Acrylic, None

    // Themes & Localization
    public string AppTheme { get; set; } = "Dark"; // Dark, Light, Amoled (Standard treated as Dark)
    public string AppLanguage { get; set; } = "auto"; // auto | ru | en

    // Global HotKeys
    public bool HotKeysEnabled { get; set; } = true;
    public string HotKeyToggleDpi { get; set; } = "Ctrl+Alt+Z";
    public string HotKeyToggleTg { get; set; } = "Ctrl+Alt+X";
    public string HotKeyToggleAll { get; set; } = "Ctrl+Alt+C";

    // System DNS & DoH settings
    public string SelectedDnsAdapterGuid { get; set; } = "";
    public string SelectedDohProviderId { get; set; } = "quad9";
    public Dictionary<string, AdapterDnsBackup> DnsAdapterBackups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Version tracking
    public string LastSeenVersion { get; set; } = "";
    public string PendingListsMigrationFromVersion { get; set; } = "";
    public string PendingListsMigrationToVersion { get; set; } = "";
}

public static class SettingsManager
{
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZapretMirrlyGUI"
    );
    private static readonly string FilePath = Path.Combine(FolderPath, "settings.json");
    private static readonly HashSet<string> KnownPropertyNames = new(
        typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name),
        StringComparer.OrdinalIgnoreCase);

    private static AppSettings _settings = new();

    static SettingsManager()
    {
        Load();
    }

    public static string SettingsFilePath => FilePath;
    public static AppSettings Instance => _settings;

    private static Dictionary<string, AdapterDnsBackup> NormalizeDnsBackups(Dictionary<string, AdapterDnsBackup>? raw)
    {
        var normalized = new Dictionary<string, AdapterDnsBackup>(StringComparer.OrdinalIgnoreCase);
        if (raw == null) return normalized;

        foreach (var kvp in raw)
        {
            if (kvp.Value == null) continue;
            string guid = DnsProbeService.NormalizeInterfaceGuid(
                string.IsNullOrWhiteSpace(kvp.Value.InterfaceGuid) ? kvp.Key : kvp.Value.InterfaceGuid);
            if (string.IsNullOrEmpty(guid)) continue;

            kvp.Value.InterfaceGuid = guid;
            kvp.Value.Ipv4StaticServers ??= new List<string>();
            kvp.Value.Ipv6StaticServers ??= new List<string>();
            normalized[guid] = kvp.Value;
        }
        return normalized;
    }

    public static void AtomicReplaceFile(string tmpPath, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            try
            {
                File.Replace(tmpPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (FileNotFoundException ex)
            {
                // Target file disappeared concurrently; fall back to overwrite move.
                AppLogger.Debug("SettingsManager", $"AtomicReplaceFile target vanished before replace: {targetPath}", ex);
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070001) || ex.HResult == unchecked((int)0x80070032))
            {
                // Filesystem does not support File.Replace (ERROR_INVALID_FUNCTION / ERROR_NOT_SUPPORTED).
                AppLogger.Debug("SettingsManager", $"AtomicReplaceFile falling back to File.Move for {targetPath}", ex);
            }
        }

        File.Move(tmpPath, targetPath, overwrite: true);
    }

    public static bool TryValidateSettingsJson(string? json, out AppSettings? parsed, out string error)
    {
        parsed = null;
        error = "";

        if (string.IsNullOrWhiteSpace(json))
        {
            error = LocalizationService.T(
                "Файл settings.json пуст.",
                "settings.json is empty.");
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = LocalizationService.T(
                    "Файл settings.json должен содержать JSON-объект.",
                    "settings.json must contain a JSON object.");
                return false;
            }

            bool hasKnownProperty = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (KnownPropertyNames.Contains(prop.Name))
                {
                    hasKnownProperty = true;
                    break;
                }
            }

            if (!hasKnownProperty)
            {
                error = LocalizationService.T(
                    "Файл settings.json не содержит известных параметров приложения.",
                    "settings.json does not contain any recognized application settings.");
                return false;
            }
        }
        catch (JsonException ex)
        {
            error = LocalizationService.T(
                $"Повреждённый JSON в settings.json: {ex.Message}",
                $"Invalid JSON in settings.json: {ex.Message}");
            return false;
        }

        try
        {
            var candidate = JsonSerializer.Deserialize<AppSettings>(json);
            if (candidate == null)
            {
                error = LocalizationService.T(
                    "Не удалось десериализовать settings.json.",
                    "Failed to deserialize settings.json.");
                return false;
            }

            candidate.UpdateChannel = AppUpdateService.NormalizeUpdateChannel(candidate.UpdateChannel);
            candidate.DnsAdapterBackups = NormalizeDnsBackups(candidate.DnsAdapterBackups);
            candidate.SelectedDnsAdapterGuid = DnsProbeService.NormalizeInterfaceGuid(candidate.SelectedDnsAdapterGuid);
            candidate.SelectedDohProviderId = DnsProbeService.GetProvider(candidate.SelectedDohProviderId).Id;
            parsed = candidate;
            return true;
        }
        catch (JsonException ex)
        {
            error = LocalizationService.T(
                $"Несовместимые значения в settings.json: {ex.Message}",
                $"Incompatible values in settings.json: {ex.Message}");
            return false;
        }
    }

    public static bool TryValidateSettingsFile(string filePath, out AppSettings? parsed, out string error)
    {
        parsed = null;
        error = "";

        try
        {
            if (!File.Exists(filePath))
            {
                error = LocalizationService.T(
                    "Файл settings.json не найден.",
                    "settings.json file not found.");
                return false;
            }

            var json = File.ReadAllText(filePath, ListFileHelper.Utf8NoBom);
            return TryValidateSettingsJson(json, out parsed, out error);
        }
        catch (Exception ex)
        {
            error = LocalizationService.T(
                $"Ошибка чтения settings.json: {ex.Message}",
                $"Failed to read settings.json: {ex.Message}");
            return false;
        }
    }

    public static bool TryReplaceSettingsFromValidatedFile(string stagedTempFilePath, out string error, string? targetFilePathOverride = null)
    {
        if (!TryValidateSettingsFile(stagedTempFilePath, out var parsed, out error) || parsed == null)
            return false;

        string targetPath = targetFilePathOverride ?? FilePath;
        string? targetDir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(targetDir))
            targetDir = FolderPath;

        string tmpPath = Path.Combine(targetDir, $"{Path.GetFileName(targetPath)}.tmp.{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(targetDir);
            var normalizedJson = JsonSerializer.Serialize(parsed, new JsonSerializerOptions { WriteIndented = true });
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var sw = new StreamWriter(fs, ListFileHelper.Utf8NoBom, 4096, leaveOpen: true))
                {
                    sw.Write(normalizedJson);
                    sw.Flush();
                }
                fs.Flush(flushToDisk: true);
            }

            AtomicReplaceFile(tmpPath, targetPath);
            if (targetFilePathOverride == null)
            {
                _settings = parsed;
            }
            return true;
        }
        catch (Exception ex)
        {
            CleanupTempFile(tmpPath, "TryReplaceSettingsFromValidatedFile");
            error = LocalizationService.T(
                $"Не удалось заменить рабочий settings.json: {ex.Message}",
                $"Failed to replace working settings.json: {ex.Message}");
            AppLogger.Error("SettingsManager", $"Не удалось заменить рабочий settings.json ({targetPath})", ex);
            return false;
        }
    }

    public static void Load()
    {
        if (!File.Exists(FilePath))
            return;

        if (TryValidateSettingsFile(FilePath, out var loaded, out var error) && loaded != null)
        {
            _settings = loaded;
        }
        else
        {
            AppLogger.Error("SettingsManager", $"Не удалось загрузить {FilePath}: {error}");
        }
    }

    public static bool TrySave(out string? error)
    {
        error = null;
        string tmpPath = Path.Combine(FolderPath, $"settings.json.tmp.{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(FolderPath);
            _settings.UpdateChannel = AppUpdateService.NormalizeUpdateChannel(_settings.UpdateChannel);
            _settings.DnsAdapterBackups = NormalizeDnsBackups(_settings.DnsAdapterBackups);
            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var sw = new StreamWriter(fs, ListFileHelper.Utf8NoBom, 4096, leaveOpen: true))
                {
                    sw.Write(json);
                    sw.Flush();
                }
                fs.Flush(flushToDisk: true);
            }

            AtomicReplaceFile(tmpPath, FilePath);
            return true;
        }
        catch (Exception ex)
        {
            CleanupTempFile(tmpPath, "TrySave");
            error = $"{ex.GetType().Name}: {ex.Message}";
            AppLogger.Error("SettingsManager", $"Не удалось сохранить {FilePath}", ex);
            return false;
        }
    }

    public static void Save()
    {
        _ = TrySave(out _);
    }

    private static void CleanupTempFile(string tmpPath, string operation)
    {
        try
        {
            if (File.Exists(tmpPath))
                File.Delete(tmpPath);
        }
        catch (Exception cleanupEx)
        {
            AppLogger.Warn("SettingsManager", $"Не удалось удалить временный файл {tmpPath} ({operation})", cleanupEx);
        }
    }
}
