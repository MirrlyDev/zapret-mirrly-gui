using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretMirrlyGUI.Services;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Error
}

public class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("draft")]
    public bool IsDraft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool IsPrerelease { get; set; }

    [JsonPropertyName("body")]
    public string Body { get; set; } = "";

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = "";
}

public class GuiUpdateResult
{
    public UpdateCheckStatus Status { get; set; } = UpdateCheckStatus.UpToDate;
    public bool IsError => Status == UpdateCheckStatus.Error;
    public string ErrorMessage { get; set; } = "";
    public string Channel { get; set; } = AppUpdateService.UpdateChannelStable;
    public bool NoEligibleReleases { get; set; }
    public bool UpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public bool IsPrerelease { get; set; }
    public string Changelog { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string StatusText { get; set; } = "";
}

public static class AppUpdateService
{
    public const string CurrentGuiVersion = "2.1.5";
    public const string UpdateChannelStable = "stable";
    public const string UpdateChannelPrerelease = "prerelease";

    private const string ReleasesUrl = "https://api.github.com/repos/MirrlyDev/zapret-mirrly-gui/releases?per_page=30";
    private const string ReleasesPageUrl = "https://github.com/MirrlyDev/zapret-mirrly-gui/releases";

    private static int _networkRequestCount;
    public static int NetworkRequestCount => Volatile.Read(ref _networkRequestCount);

    public static GuiUpdateResult? LastCheckResult { get; set; }

    public static string NormalizeUpdateChannel(string? channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return UpdateChannelStable;

        var value = channel.Trim().ToLowerInvariant();
        return value is "prerelease" or "pre-release" or "beta" or "experimental"
            ? UpdateChannelPrerelease
            : UpdateChannelStable;
    }

    public static async Task<GuiUpdateResult> CheckForGuiUpdatesAsync(string? updateChannel = null)
    {
        string effectiveChannel = NormalizeUpdateChannel(updateChannel ?? SettingsManager.Instance.UpdateChannel);
        var result = new GuiUpdateResult
        {
            Status = UpdateCheckStatus.Error,
            UpdateAvailable = false,
            Channel = effectiveChannel,
            CurrentVersion = CurrentGuiVersion,
            LatestVersion = CurrentGuiVersion,
            DownloadUrl = ReleasesPageUrl
        };

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZapretMirrlyGUIUpdateChecker");

            Interlocked.Increment(ref _networkRequestCount);
            using var response = await client.GetAsync(ReleasesUrl);
            if (!response.IsSuccessStatusCode)
            {
                string bodySnippet = "";
                try { bodySnippet = await response.Content.ReadAsStringAsync(); }
                catch (Exception ex) { AppLogger.Debug("AppUpdateService", "Не удалось прочитать тело ответа GitHub API при ошибке", ex); }

                bool isRateLimit = IsRateLimitResponse(response, bodySnippet);
                string errMsg = isRateLimit
                    ? LocalizationService.T(
                        $"Превышен лимит запросов GitHub API (HTTP {(int)response.StatusCode}). Повторите позже.",
                        $"GitHub API rate limit exceeded (HTTP {(int)response.StatusCode}). Try again later.")
                    : LocalizationService.T(
                        $"Ошибка подключения к серверу обновлений (HTTP {(int)response.StatusCode}).",
                        $"Update server connection failed (HTTP {(int)response.StatusCode}).");

                result.Status = UpdateCheckStatus.Error;
                result.ErrorMessage = errMsg;
                result.StatusText = errMsg;
                ZapretService.Log($"[UPDATER ERROR] {errMsg}");
                LastCheckResult = result;
                return result;
            }

            var json = await response.Content.ReadAsStringAsync();
            GitHubRelease[]? releases;
            try
            {
                releases = JsonSerializer.Deserialize<GitHubRelease[]>(json);
            }
            catch (JsonException ex)
            {
                string errMsg = LocalizationService.T(
                    $"Не удалось разобрать ответ сервера обновлений: {ex.Message}",
                    $"Failed to parse update server response: {ex.Message}");
                result.Status = UpdateCheckStatus.Error;
                result.ErrorMessage = errMsg;
                result.StatusText = errMsg;
                ZapretService.Log($"[UPDATER ERROR] {errMsg}");
                LastCheckResult = result;
                return result;
            }

            if (releases == null)
            {
                string errMsg = LocalizationService.T(
                    "Некорректный ответ сервера обновлений (пустой JSON).",
                    "Invalid update server response (null JSON).");
                result.Status = UpdateCheckStatus.Error;
                result.ErrorMessage = errMsg;
                result.StatusText = errMsg;
                ZapretService.Log($"[UPDATER ERROR] {errMsg}");
                LastCheckResult = result;
                return result;
            }

            result = EvaluateReleases(releases, CurrentGuiVersion, effectiveChannel);
            ZapretService.Log(
                $"[UPDATER] Канал: {effectiveChannel}, текущая: v{CurrentGuiVersion}, найдена: {result.LatestVersion}, статус: {result.Status}");
        }
        catch (TaskCanceledException)
        {
            string errMsg = LocalizationService.T(
                "Превышено время ожидания ответа от GitHub.",
                "Timed out waiting for a response from GitHub.");
            result.Status = UpdateCheckStatus.Error;
            result.ErrorMessage = errMsg;
            result.StatusText = errMsg;
            ZapretService.Log($"[UPDATER ERROR] {errMsg}");
        }
        catch (TimeoutException)
        {
            string errMsg = LocalizationService.T(
                "Превышено время ожидания ответа от GitHub.",
                "Timed out waiting for a response from GitHub.");
            result.Status = UpdateCheckStatus.Error;
            result.ErrorMessage = errMsg;
            result.StatusText = errMsg;
            ZapretService.Log($"[UPDATER ERROR] {errMsg}");
        }
        catch (HttpRequestException ex)
        {
            string errMsg = LocalizationService.T(
                $"Нет подключения к GitHub: {ex.Message}",
                $"Unable to connect to GitHub: {ex.Message}");
            result.Status = UpdateCheckStatus.Error;
            result.ErrorMessage = errMsg;
            result.StatusText = errMsg;
            ZapretService.Log($"[UPDATER ERROR] {errMsg}");
        }
        catch (Exception ex)
        {
            string errMsg = LocalizationService.T(
                $"Не удалось проверить обновления: {ex.Message}",
                $"Failed to check updates: {ex.Message}");
            result.Status = UpdateCheckStatus.Error;
            result.ErrorMessage = errMsg;
            result.StatusText = errMsg;
            ZapretService.Log($"[UPDATER ERROR] {errMsg}");
        }

        LastCheckResult = result;
        return result;
    }

    public static bool IsRateLimitResponse(HttpResponseMessage response, string? body)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return true;

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) &&
                values.Any(v => string.Equals(v?.Trim(), "0", StringComparison.Ordinal)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(body) &&
                body.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static GuiUpdateResult EvaluateReleases(GitHubRelease[] releases, string currentVersion, string? updateChannel)
    {
        string channel = NormalizeUpdateChannel(updateChannel);
        bool includePrereleases = channel == UpdateChannelPrerelease;

        var result = new GuiUpdateResult
        {
            Status = UpdateCheckStatus.UpToDate,
            UpdateAvailable = false,
            Channel = channel,
            CurrentVersion = currentVersion,
            LatestVersion = currentVersion,
            DownloadUrl = ReleasesPageUrl
        };

        GitHubRelease? bestRelease = null;
        bool bestIsPrerelease = false;

        foreach (var release in releases)
        {
            if (release == null || release.IsDraft || string.IsNullOrWhiteSpace(release.TagName))
                continue;

            bool isPrerelease = release.IsPrerelease || IsPrereleaseTag(release.TagName);
            if (!includePrereleases && isPrerelease)
                continue;

            if (bestRelease == null)
            {
                bestRelease = release;
                bestIsPrerelease = isPrerelease;
                continue;
            }

            int cmp = CompareVersions(release.TagName, bestRelease.TagName);
            if (cmp > 0 || (cmp == 0 && bestIsPrerelease && !isPrerelease))
            {
                bestRelease = release;
                bestIsPrerelease = isPrerelease;
            }
        }

        if (bestRelease == null)
        {
            result.NoEligibleReleases = true;
            result.StatusText = channel == UpdateChannelStable
                ? LocalizationService.T("Стабильных выпусков на сервере не найдено.", "No stable releases found on server.")
                : LocalizationService.T("На сервере обновлений не найдено выпусков.", "No releases found on update server.");
            return result;
        }

        result.LatestVersion = bestRelease.TagName.Trim();
        result.IsPrerelease = bestIsPrerelease;
        result.DownloadUrl = string.IsNullOrWhiteSpace(bestRelease.HtmlUrl) ? ReleasesPageUrl : bestRelease.HtmlUrl;
        result.Changelog = CleanChangelog(bestRelease.Body);

        if (IsNewerVersion(currentVersion, result.LatestVersion))
        {
            result.Status = UpdateCheckStatus.UpdateAvailable;
            result.UpdateAvailable = true;
            result.StatusText = result.IsPrerelease
                ? LocalizationService.T($"Доступно экспериментальное обновление: {result.LatestVersion}", $"Pre-release update available: {result.LatestVersion}")
                : LocalizationService.T($"Доступно стабильное обновление: {result.LatestVersion}", $"Stable update available: {result.LatestVersion}");
        }
        else
        {
            result.Status = UpdateCheckStatus.UpToDate;
            result.UpdateAvailable = false;
            result.StatusText = LocalizationService.T(
                "У вас установлена самая последняя версия приложения.",
                "You are running the latest version.");
        }

        return result;
    }

    public readonly struct SemanticVersion : IComparable<SemanticVersion>
    {
        public int[] CoreParts { get; }
        public string CoreSuffix { get; }
        public string[] PrereleaseParts { get; }
        public bool IsPrerelease => PrereleaseParts.Length > 0;

        public SemanticVersion(int[] coreParts, string coreSuffix, string[] prereleaseParts)
        {
            CoreParts = coreParts;
            CoreSuffix = coreSuffix;
            PrereleaseParts = prereleaseParts;
        }

        public int CompareTo(SemanticVersion other)
        {
            int maxCore = Math.Max(CoreParts.Length, other.CoreParts.Length);
            for (int i = 0; i < maxCore; i++)
            {
                int a = i < CoreParts.Length ? CoreParts[i] : 0;
                int b = i < other.CoreParts.Length ? other.CoreParts[i] : 0;
                int cmp = a.CompareTo(b);
                if (cmp != 0)
                    return cmp;
            }

            // Compatibility for tags like Flowseal 1.9.9 < 1.9.9a < 1.9.9b < 1.9.10
            int suffixCmp = string.Compare(CoreSuffix, other.CoreSuffix, StringComparison.OrdinalIgnoreCase);
            if (suffixCmp != 0)
                return suffixCmp;

            // SemVer 2.0.0 §11: normal release > pre-release with equal core
            if (!IsPrerelease && !other.IsPrerelease)
                return 0;
            if (!IsPrerelease)
                return 1;
            if (!other.IsPrerelease)
                return -1;

            int minPre = Math.Min(PrereleaseParts.Length, other.PrereleaseParts.Length);
            for (int i = 0; i < minPre; i++)
            {
                int cmp = ComparePrereleaseIdentifier(PrereleaseParts[i], other.PrereleaseParts[i]);
                if (cmp != 0)
                    return cmp;
            }

            return PrereleaseParts.Length.CompareTo(other.PrereleaseParts.Length);
        }

        private static int ComparePrereleaseIdentifier(string left, string right)
        {
            bool leftNum = IsAsciiDigits(left);
            bool rightNum = IsAsciiDigits(right);

            if (leftNum && rightNum)
            {
                string ln = left.TrimStart('0');
                string rn = right.TrimStart('0');
                if (ln.Length == 0) ln = "0";
                if (rn.Length == 0) rn = "0";

                int lenCmp = ln.Length.CompareTo(rn.Length);
                return lenCmp != 0 ? lenCmp : string.Compare(ln, rn, StringComparison.Ordinal);
            }

            // SemVer 2.0.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric
            if (leftNum)
                return -1;
            if (rightNum)
                return 1;

            return string.Compare(left, right, StringComparison.Ordinal);
        }

        private static bool IsAsciiDigits(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < '0' || c > '9')
                    return false;
            }
            return true;
        }
    }

    public static bool TryParseSemVer(string? versionText, out SemanticVersion parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(versionText))
            return false;

        string s = versionText.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(1);

        // Strip build metadata (+...) per SemVer 2.0.0 §10
        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
            s = s.Substring(0, plusIdx);

        if (s.Length == 0)
            return false;

        string corePart = s;
        string[] prereleaseParts = Array.Empty<string>();
        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            corePart = s.Substring(0, dashIdx);
            string prePart = s.Substring(dashIdx + 1);
            if (string.IsNullOrEmpty(prePart))
                return false;

            prereleaseParts = prePart.Split('.');
            if (prereleaseParts.Any(string.IsNullOrEmpty))
                return false;
        }

        if (string.IsNullOrEmpty(corePart))
            return false;

        string[] rawCore = corePart.Split('.');
        if (rawCore.Length == 0 || rawCore.Length > 4)
            return false;

        var coreNumbers = new int[rawCore.Length];
        string coreSuffix = "";

        for (int i = 0; i < rawCore.Length; i++)
        {
            string seg = rawCore[i];
            if (string.IsNullOrEmpty(seg))
                return false;

            if (i == rawCore.Length - 1)
            {
                int digitEnd = 0;
                while (digitEnd < seg.Length && seg[digitEnd] >= '0' && seg[digitEnd] <= '9')
                    digitEnd++;

                if (digitEnd == 0)
                    return false;

                string numStr = seg.Substring(0, digitEnd);
                string suffix = seg.Substring(digitEnd);
                if (suffix.Length > 0 && !suffix.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')))
                    return false;

                if (!int.TryParse(numStr, out coreNumbers[i]) || coreNumbers[i] < 0)
                    return false;

                coreSuffix = suffix;
            }
            else
            {
                if (!seg.All(c => c >= '0' && c <= '9') || !int.TryParse(seg, out coreNumbers[i]) || coreNumbers[i] < 0)
                    return false;
            }
        }

        parsed = new SemanticVersion(coreNumbers, coreSuffix, prereleaseParts);
        return true;
    }

    public static bool IsPrereleaseTag(string? versionText)
    {
        return TryParseSemVer(versionText, out var semVer) && semVer.IsPrerelease;
    }

    public static int CompareVersions(string? leftVer, string? rightVer)
    {
        bool leftOk = TryParseSemVer(leftVer, out var leftSemVer);
        bool rightOk = TryParseSemVer(rightVer, out var rightSemVer);

        if (leftOk && rightOk)
            return leftSemVer.CompareTo(rightSemVer);

        string cleanLeft = (leftVer ?? "").Trim().TrimStart('v', 'V');
        string cleanRight = (rightVer ?? "").Trim().TrimStart('v', 'V');
        return string.Compare(cleanLeft, cleanRight, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewerVersion(string currentVer, string latestVer)
    {
        return CompareVersions(latestVer, currentVer) > 0;
    }

    public static string CleanChangelog(string rawBody)
    {
        if (string.IsNullOrEmpty(rawBody))
            return LocalizationService.T("Описание изменений отсутствует.", "No changelog provided.");

        var lines = rawBody.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = lines[i].Trim();
        }

        return string.Join(Environment.NewLine, lines).Trim();
    }
}
