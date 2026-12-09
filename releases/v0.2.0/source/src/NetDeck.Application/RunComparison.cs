using NetDeck.Domain;
using NetDeck.Reporting;

namespace NetDeck.Application;

/// <summary>两项任务的对比结果类型。</summary>
public enum ComparisonKind
{
    /// <summary>结论与耗时基本一致。</summary>
    Same,

    /// <summary>结论变好（失败 → 通过等）。</summary>
    Improved,

    /// <summary>结论变差。</summary>
    Worsened,

    /// <summary>结论相同但耗时变化明显。</summary>
    Changed,

    /// <summary>只在后一次任务中出现。</summary>
    Added,

    /// <summary>只在前一次任务中出现。</summary>
    Removed,
}

/// <summary>一个检查项的对比行。</summary>
public sealed record ComparisonRow(
    string Target,
    string Check,
    ComparisonKind Kind,
    string Before,
    string After,
    int? BeforeMs,
    int? AfterMs,
    string Note);

/// <summary>两项任务的对比结果。</summary>
public sealed record RunComparisonResult(
    DiagnosisRun BeforeRun,
    DiagnosisRun AfterRun,
    IReadOnlyList<ComparisonRow> Rows)
{
    public int Count(ComparisonKind kind) => Rows.Count(r => r.Kind == kind);

    /// <summary>一句话摘要，直接显示在界面与报告标题下。</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            void Add(int count, string text)
            {
                if (count > 0) parts.Add($"{text} {count} 项");
            }
            Add(Count(ComparisonKind.Improved), "改善");
            Add(Count(ComparisonKind.Worsened), "变差");
            Add(Count(ComparisonKind.Changed), "耗时变化");
            Add(Count(ComparisonKind.Added), "新增");
            Add(Count(ComparisonKind.Removed), "消失");
            parts.Add($"相同 {Count(ComparisonKind.Same)} 项");
            return string.Join("，", parts);
        }
    }
}

/// <summary>两项诊断记录的逐项对比：按“目标 + 检查项 + 端口”匹配，判断结论升降与耗时变化。</summary>
public static class RunComparison
{
    /// <summary>耗时变化的最小判定：相对变化超过 20% 且绝对值超过 20 ms。</summary>
    public const double LatencyRatio = 0.2;

    public const int LatencyDeltaMs = 20;

    public static RunComparisonResult Compare(DiagnosisRun before, DiagnosisRun after)
    {
        var beforeGroups = Group(before);
        var afterGroups = Group(after);
        var rows = new List<ComparisonRow>();

        foreach (var key in beforeGroups.Keys.Union(afterGroups.Keys, StringComparer.Ordinal))
        {
            var b = beforeGroups.GetValueOrDefault(key) ?? [];
            var a = afterGroups.GetValueOrDefault(key) ?? [];
            var count = Math.Max(b.Count, a.Count);
            for (var i = 0; i < count; i++)
            {
                var bp = i < b.Count ? b[i] : null;
                var ap = i < a.Count ? a[i] : null;
                rows.Add(CompareOne(bp, ap));
            }
        }

        // 有变化的排在前面，便于直接看差异
        return new RunComparisonResult(before, after,
            rows.OrderBy(r => r.Kind == ComparisonKind.Same ? 1 : 0)
                .ThenBy(r => r.Target, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Check, StringComparer.Ordinal)
                .ToList());
    }

    private static ComparisonRow CompareOne(ProbeRun? before, ProbeRun? after)
    {
        var sample = after ?? before!;
        var target = sample.Parameters.RequestedTarget;
        var check = DisplayText.ProbeTitle(sample);
        var beforeText = before is null ? "—" : LevelText(before);
        var afterText = after is null ? "—" : LevelText(after);
        var beforeMs = before?.Elapsed is { } be ? (int)be.TotalMilliseconds : (int?)null;
        var afterMs = after?.Elapsed is { } ae ? (int)ae.TotalMilliseconds : (int?)null;

        if (before is null)
            return new ComparisonRow(target, check, ComparisonKind.Added, "—", afterText, null, afterMs, "本次新增的检查项。");
        if (after is null)
            return new ComparisonRow(target, check, ComparisonKind.Removed, beforeText, "—", beforeMs, null, "本次未执行该检查项。");

        var bLevel = LevelOf(before);
        var aLevel = LevelOf(after);
        if (aLevel != bLevel)
        {
            var better = aLevel < bLevel;
            return new ComparisonRow(target, check, better ? ComparisonKind.Improved : ComparisonKind.Worsened,
                beforeText, afterText, beforeMs, afterMs,
                better ? "结论较上次变好。" : "结论较上次变差，请查看本次报告。");
        }

        // 同为“未确认”时不比较耗时（耗时没有诊断意义）
        if (bLevel is ConclusionLevel.Unconfirmed or ConclusionLevel.NotChecked)
            return new ComparisonRow(target, check, ComparisonKind.Same, beforeText, afterText,
                beforeMs, afterMs, "两次均为未确认。");

        if (beforeMs is { } bms && afterMs is { } ams && bms > 0)
        {
            var delta = ams - bms;
            var ratio = (double)Math.Abs(delta) / bms;
            if (ratio > LatencyRatio && Math.Abs(delta) > LatencyDeltaMs)
            {
                return new ComparisonRow(target, check, ComparisonKind.Changed, beforeText, afterText,
                    beforeMs, afterMs, delta > 0 ? $"耗时增加 {delta} ms。" : $"耗时减少 {-delta} ms。");
            }
        }

        return new ComparisonRow(target, check, ComparisonKind.Same, beforeText, afterText, beforeMs, afterMs, "与上次一致。");
    }

    private static string LevelText(ProbeRun probe) => DisplayText.Level(LevelOf(probe));

    private static ConclusionLevel LevelOf(ProbeRun probe) =>
        ConclusionEvaluator.Evaluate(probe).Level;

    /// <summary>按目标 + 检查项 + 端口分组，保持原有顺序，用于处理同一目标的重复检查项。</summary>
    private static Dictionary<string, List<ProbeRun>> Group(DiagnosisRun run)
    {
        var map = new Dictionary<string, List<ProbeRun>>(StringComparer.Ordinal);
        foreach (var probe in run.Probes)
        {
            var key = string.Join('|',
                probe.Parameters.ProbeType.ToString(),
                probe.Parameters.RequestedTarget,
                probe.Parameters.Port?.ToString() ?? "");
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(probe);
        }
        return map;
    }

    public static string KindText(ComparisonKind kind) => kind switch
    {
        ComparisonKind.Improved => "改善",
        ComparisonKind.Worsened => "变差",
        ComparisonKind.Changed => "耗时变化",
        ComparisonKind.Added => "新增",
        ComparisonKind.Removed => "消失",
        _ => "相同",
    };
}
