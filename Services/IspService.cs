using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretMirrlyGUI.Services;

public static class IspService
{
    private static readonly HttpClient _httpClient = CreateSecureHttpClient();
    private static int _isFetchingFlag;
    public static string CachedIspName { get; private set; } = "";

    public static event Action? IspStateChanged;

    public static bool IsUnknownIsp(string? val) =>
        string.IsNullOrWhiteSpace(val) ||
        string.Equals(val, "Не определен", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(val, "Unknown", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(val, "отключено", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(val, "disabled", StringComparison.OrdinalIgnoreCase);

    public static string GetDisabledLabel() => LocalizationService.T("отключено", "disabled");
    public static string GetUnknownLabel() => LocalizationService.T("Не определен", "Unknown");

    public static void ClearCache()
    {
        CachedIspName = "";
        IspStateChanged?.Invoke();
    }

    public static void NotifyStateChanged()
    {
        IspStateChanged?.Invoke();
    }

    private static HttpClient CreateSecureHttpClient()
    {
        // Strict default OS TLS validation and disabled auto-redirects to prevent HTTP downgrade.
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(3.5)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretMirrlyGUI/2.1.5");
        return client;
    }

    public static async Task<string> GetIspNameAsync()
    {
        if (!SettingsManager.Instance.AutoDetectIsp)
        {
            CachedIspName = "";
            AppLogger.Info("ISP", "Автоопределение провайдера отключено в настройках; запросы к ipwho.is, ipinfo.io и speed.yandex.ru не выполнялись.");
            return GetDisabledLabel();
        }

        if (!IsUnknownIsp(CachedIspName))
            return CachedIspName;

        if (Interlocked.CompareExchange(ref _isFetchingFlag, 1, 0) != 0)
            return IsUnknownIsp(CachedIspName) ? GetUnknownLabel() : CachedIspName;

        try
        {
            if (!SettingsManager.Instance.AutoDetectIsp)
            {
                CachedIspName = "";
                return GetDisabledLabel();
            }

            string? resolved = await TryIpWhoIsAsync()
                ?? await TryIpInfoAsync()
                ?? await TryYandexAsync();

            if (!SettingsManager.Instance.AutoDetectIsp)
            {
                CachedIspName = "";
                return GetDisabledLabel();
            }

            if (!string.IsNullOrWhiteSpace(resolved))
            {
                CachedIspName = CleanIspName(resolved);
                AppLogger.Info("ISP", $"Провайдер определён: {CachedIspName}");
                IspStateChanged?.Invoke();
            }
            else
            {
                AppLogger.Warn("ISP", "Не удалось определить провайдера через ipwho.is, ipinfo.io и speed.yandex.ru.");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isFetchingFlag, 0);
        }

        if (!SettingsManager.Instance.AutoDetectIsp)
            return GetDisabledLabel();

        return IsUnknownIsp(CachedIspName) ? GetUnknownLabel() : CachedIspName;
    }

    private static async Task<string?> TryIpWhoIsAsync()
    {
        if (!SettingsManager.Instance.AutoDetectIsp)
            return null;

        try
        {
            var response = await _httpClient.GetStringAsync("https://ipwho.is/?fields=success,connection");
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.TryGetProperty("success", out var successProp) &&
                successProp.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("connection", out var conn))
            {
                string isp = conn.TryGetProperty("isp", out var ispProp) ? ispProp.GetString() ?? "" : "";
                string org = conn.TryGetProperty("org", out var orgProp) ? orgProp.GetString() ?? "" : "";
                string candidate = !string.IsNullOrWhiteSpace(isp) ? isp : org;
                if (!string.IsNullOrWhiteSpace(candidate))
                    return candidate;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ISP", "Запрос к ipwho.is не удался", ex);
        }

        return null;
    }

    private static async Task<string?> TryIpInfoAsync()
    {
        if (!SettingsManager.Instance.AutoDetectIsp)
            return null;

        try
        {
            var response = await _httpClient.GetStringAsync("https://ipinfo.io/json");
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.TryGetProperty("org", out var orgProp))
            {
                string org = orgProp.GetString() ?? "";
                string stripped = Regex.Replace(org, @"^AS\d+\s+", "", RegexOptions.IgnoreCase).Trim();
                if (!string.IsNullOrWhiteSpace(stripped))
                    return stripped;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ISP", "Запрос к ipinfo.io не удался", ex);
        }

        return null;
    }

    private static async Task<string?> TryYandexAsync()
    {
        if (!SettingsManager.Instance.AutoDetectIsp)
            return null;

        try
        {
            var yndxRes = await _httpClient.GetStringAsync("https://speed.yandex.ru/api/v2/as_info");
            using var doc = JsonDocument.Parse(yndxRes);
            if (doc.RootElement.TryGetProperty("name", out var yndxName))
            {
                string name = yndxName.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ISP", "Запрос к speed.yandex.ru не удался", ex);
        }

        return null;
    }

    private static string CleanIspName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return GetUnknownLabel();

        var printable = new string(raw.Where(c => !char.IsControl(c)).ToArray());

        // Remove common corporate abbreviations for cleaner UI rendering
        string cleaned = Regex.Replace(
                printable,
                @"\b(PJSC|JSC|LLC|ПАО|ООО|АО)\b",
                "",
                RegexOptions.IgnoreCase)
            .Trim();

        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ");
        if (cleaned.Length > 64)
            cleaned = cleaned.Substring(0, 64).TrimEnd();

        return string.IsNullOrWhiteSpace(cleaned) ? printable.Trim() : cleaned;
    }
}
