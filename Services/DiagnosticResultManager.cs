using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ZapretMirrlyGUI.Services;

public class DiagnosticPresetScore
{
    private int _explicitTotalCount;

    public string PresetName { get; set; } = "";
    public int SuccessCount { get; set; }
    public int FailCount { get; set; }
    public int BlockedCount { get; set; }
    public int UnsupCount { get; set; }
    public int ExpectedChecks { get; set; }
    public int PingMeasuredCount { get; set; }
    public int ExpectedPingCount { get; set; }
    public long AvgPingMs { get; set; } = -1;
    public bool IsDpi { get; set; }
    public bool IsWinner { get; set; }

    public int EvaluatedChecks => SuccessCount + FailCount + BlockedCount;
    public int ExecutedChecks => EvaluatedChecks + UnsupCount;
    public int TotalCount
    {
        get => _explicitTotalCount > 0 ? _explicitTotalCount : EvaluatedChecks;
        set => _explicitTotalCount = value;
    }

    public int EffectiveExpectedChecks => Math.Max(ExpectedChecks, ExecutedChecks);
    public double SuccessRate => EvaluatedChecks > 0 ? ((double)SuccessCount / EvaluatedChecks) * 100.0 : 0.0;
    public double CompletenessRate => EffectiveExpectedChecks > 0
        ? Math.Clamp((double)ExecutedChecks / EffectiveExpectedChecks, 0.0, 1.0) * 100.0
        : 0.0;
    public double UnsupRate => ExecutedChecks > 0 ? ((double)UnsupCount / ExecutedChecks) * 100.0 : 0.0;

    public double RawCompositeScore => DiagnosticStrategyEvaluator.ComputeRawScore(this);
    public double CompositeScore => Math.Round(RawCompositeScore, 1);

    public string SuccessText => $"{Math.Round(SuccessRate)}% ({SuccessCount}/{EvaluatedChecks})";

    public string PingText => AvgPingMs >= 0
        ? LocalizationService.T($"{AvgPingMs} мс", $"{AvgPingMs} ms")
        : (IsDpi && ExpectedPingCount == 0
            ? LocalizationService.T("н/д", "n/a")
            : LocalizationService.T("таймаут", "timeout"));

    public string SummaryText
    {
        get
        {
            var parts = new List<string> { SuccessText };
            if (!IsDpi || ExpectedPingCount > 0 || AvgPingMs >= 0)
            {
                parts.Add(LocalizationService.T($"Пинг: {PingText}", $"Ping: {PingText}"));
            }
            if (EffectiveExpectedChecks > ExecutedChecks)
            {
                parts.Add(LocalizationService.T(
                    $"Полнота: {Math.Round(CompletenessRate)}%",
                    $"Coverage: {Math.Round(CompletenessRate)}%"));
            }
            parts.Add(LocalizationService.T(
                $"Оценка: {CompositeScore.ToString("F1", CultureInfo.InvariantCulture)}/100",
                $"Score: {CompositeScore.ToString("F1", CultureInfo.InvariantCulture)}/100"));
            return string.Join("  •  ", parts);
        }
    }

    public static DiagnosticPresetScore FromPresetResult(PresetResult result, bool ensureBatSuffix = false)
    {
        string name = result.PresetName ?? "";
        if (ensureBatSuffix && !string.IsNullOrWhiteSpace(name) &&
            !name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            name += ".bat";
        }

        return new DiagnosticPresetScore
        {
            PresetName = name,
            SuccessCount = result.Ok,
            FailCount = result.Fail,
            BlockedCount = result.Blocked,
            UnsupCount = result.Unsup,
            ExpectedChecks = result.ExpectedChecks,
            PingMeasuredCount = result.PingMeasuredCount,
            ExpectedPingCount = result.ExpectedPingCount,
            AvgPingMs = result.AvgPingMs,
            IsDpi = result.IsDpi
        };
    }
}

public static class DiagnosticStrategyEvaluator
{
    private const double ScoreEpsilon = 1e-9;

    public static double ComputeRawScore(DiagnosticPresetScore s)
    {
        if (s == null || s.SuccessCount <= 0 || s.ExecutedChecks <= 0)
            return 0.0;

        int evaluated = s.EvaluatedChecks;
        int executed = s.ExecutedChecks;
        int expected = s.EffectiveExpectedChecks;

        double evaluatedSuccess = evaluated > 0 ? (double)s.SuccessCount / evaluated : 0.0;
        double overallPass = expected > 0 ? (double)s.SuccessCount / expected : 0.0;
        double completeness = expected > 0 ? Math.Clamp((double)executed / expected, 0.0, 1.0) : 0.0;
        double unsupRatio = executed > 0 ? (double)s.UnsupCount / executed : 0.0;
        double weightedErrorRate = evaluated > 0
            ? Math.Min(1.0, (s.FailCount + s.BlockedCount * 1.25) / evaluated)
            : 1.0;
        double pingScore = s.AvgPingMs >= 0
            ? Math.Clamp(1.0 - (s.AvgPingMs / 500.0), 0.0, 1.0)
            : 0.0;
        bool hasLatencyComponent = !s.IsDpi || s.ExpectedPingCount > 0 || s.AvgPingMs >= 0;

        double rawScore = hasLatencyComponent
            ? 40.0 * evaluatedSuccess
              + 25.0 * overallPass
              + 10.0 * (1.0 - weightedErrorRate)
              + 10.0 * (1.0 - unsupRatio)
              + 5.0 * completeness
              + 10.0 * pingScore
            : 45.0 * evaluatedSuccess
              + 28.0 * overallPass
              + 12.0 * (1.0 - weightedErrorRate)
              + 10.0 * (1.0 - unsupRatio)
              + 5.0 * completeness;

        double completenessGate = 0.25 + 0.75 * completeness;
        return Math.Clamp(rawScore * completenessGate, 0.0, 100.0);
    }

    public static int Compare(DiagnosticPresetScore? a, DiagnosticPresetScore? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return 1;
        if (b is null) return -1;

        bool aHasSuccess = a.SuccessCount > 0;
        bool bHasSuccess = b.SuccessCount > 0;
        if (aHasSuccess != bHasSuccess)
            return bHasSuccess.CompareTo(aHasSuccess);

        double scoreDiff = b.RawCompositeScore - a.RawCompositeScore;
        if (Math.Abs(scoreDiff) > ScoreEpsilon)
            return scoreDiff > 0 ? 1 : -1;

        int cmp = b.SuccessCount.CompareTo(a.SuccessCount);
        if (cmp != 0) return cmp;

        double rateDiff = b.SuccessRate - a.SuccessRate;
        if (Math.Abs(rateDiff) > ScoreEpsilon)
            return rateDiff > 0 ? 1 : -1;

        cmp = a.BlockedCount.CompareTo(b.BlockedCount);
        if (cmp != 0) return cmp;

        cmp = a.FailCount.CompareTo(b.FailCount);
        if (cmp != 0) return cmp;

        cmp = a.UnsupCount.CompareTo(b.UnsupCount);
        if (cmp != 0) return cmp;

        double compDiff = b.CompletenessRate - a.CompletenessRate;
        if (Math.Abs(compDiff) > ScoreEpsilon)
            return compDiff > 0 ? 1 : -1;

        long aPing = a.AvgPingMs >= 0 ? a.AvgPingMs : long.MaxValue;
        long bPing = b.AvgPingMs >= 0 ? b.AvgPingMs : long.MaxValue;
        cmp = aPing.CompareTo(bPing);
        if (cmp != 0) return cmp;

        return StringComparer.OrdinalIgnoreCase.Compare(a.PresetName, b.PresetName);
    }

    public static List<DiagnosticPresetScore> Rank(IEnumerable<DiagnosticPresetScore> scores)
    {
        var list = scores?.Where(s => s != null).ToList() ?? new List<DiagnosticPresetScore>();
        list.Sort(Compare);
        return list;
    }

    public static DiagnosticPresetScore? SelectBest(IEnumerable<DiagnosticPresetScore> scores)
    {
        var ranked = Rank(scores);
        return ranked.FirstOrDefault(s => s.SuccessCount > 0);
    }
}

public static class DiagnosticResultManager
{
    private static readonly object _sync = new();

    public static bool HasUnseenResults { get; set; } = false;
    public static DateTime LastRunTime { get; set; } = DateTime.MinValue;
    public static IReadOnlyList<DiagnosticPresetScore> AllRankedPresets { get; private set; } = Array.Empty<DiagnosticPresetScore>();
    public static List<DiagnosticPresetScore> BestPresets { get; private set; } = new();
    public static List<DiagnosticPresetScore> WorstPresets { get; private set; } = new();

    public static void SaveResults(IEnumerable<DiagnosticPresetScore> scores)
    {
        if (scores == null) return;

        var material = scores.Where(s => s != null).ToList();
        if (material.Count == 0) return;

        lock (_sync)
        {
            foreach (var item in material)
            {
                item.IsWinner = false;
            }

            var ordered = DiagnosticStrategyEvaluator.Rank(material);
            if (ordered.Count > 0 && ordered[0].SuccessCount > 0)
            {
                ordered[0].IsWinner = true;
            }

            AllRankedPresets = ordered;
            BestPresets = ordered.Where(s => s.SuccessCount > 0).Take(4).ToList();
            WorstPresets = ordered.Where(s => s.SuccessCount == 0).Take(4).ToList();

            HasUnseenResults = BestPresets.Count > 0;
            LastRunTime = DateTime.Now;
        }
    }

    public static void MarkAsSeen()
    {
        lock (_sync)
        {
            HasUnseenResults = false;
        }
    }
}
