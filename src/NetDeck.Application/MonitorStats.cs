using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>监测目标的当前状态（整合方案 v1.2 第 4.2 节）。</summary>
public enum MonitorState
{
    /// <summary>已启动，尚无采样。</summary>
    Waiting,

    /// <summary>最近一次采样连接成功，时延未升高。</summary>
    Normal,

    /// <summary>连续 3 次时延高于基线 2 倍（且至少高 10 ms）。</summary>
    LatencyElevated,

    /// <summary>连续 3 次采样未成功。</summary>
    Interrupted,

    /// <summary>最近一次采样未成功，但未达到“中断”。单次失败只记录，不通知。</summary>
    RecentFailure,

    /// <summary>监测已停止。</summary>
    Stopped,
}

public sealed record MonitorStatus(
    MonitorState State,
    int Samples,
    int Successes,
    int Gaps,
    int? CurrentRttMs,
    int? BaselineMs)
{
    /// <summary>连通率 = 成功次数 / 采样次数（采样缺口不计入）；无采样时为 null。</summary>
    public double? SuccessRate => Samples == 0 ? null : (double)Successes / Samples;
}

/// <summary>一段连续未成功的时段；仍在进行时 EndUtc 为 null。</summary>
public sealed record MonitorOutage(DateTimeOffset StartUtc, DateTimeOffset? EndUtc, TimeSpan Duration, int FailedSamples);

public static class MonitorStats
{
    public const int Consecutive = 3;
    public const double ElevatedFactor = 2;
    public const int ElevatedMinDeltaMs = 10;
    public const int BaselineWindow = 30;
    public const int MinBaselineSamples = 5;

    public static bool IsSuccess(MonitorSample s) => s.Level is ConclusionLevel.Pass or ConclusionLevel.Warning;

    public static bool IsGap(MonitorSample s) => s.Level == ConclusionLevel.Skipped;

    /// <summary>
    /// 基线：最近一段成功采样时延的中位数；不含最后若干次采样（数量取告警规则的连续失败次数），
    /// 避免正在升高的时延拉高基线。成功采样少于规则要求的次数时没有基线。
    /// </summary>
    public static int? Baseline(IReadOnlyList<MonitorSample> samples, MonitorRules? rules = null)
    {
        rules = MonitorRules.Normalize(rules ?? new MonitorRules());
        var real = samples.Where(s => !IsGap(s)).ToList();
        var history = real.Take(Math.Max(0, real.Count - rules.ConsecutiveFailures))
            .Where(s => IsSuccess(s) && s.RttMs is not null)
            .TakeLast(rules.BaselineWindow)
            .Select(s => s.RttMs!.Value)
            .Order()
            .ToList();
        if (history.Count < rules.MinBaselineSamples) return null;
        var mid = history.Count / 2;
        return history.Count % 2 == 1 ? history[mid] : (history[mid - 1] + history[mid]) / 2;
    }

    public static MonitorStatus Compute(
        IReadOnlyList<MonitorSample> samples, bool running, int? currentRunSamples = null,
        MonitorRules? rules = null)
    {
        rules = MonitorRules.Normalize(rules ?? new MonitorRules());
        var real = samples.Where(s => !IsGap(s)).ToList();
        var gaps = samples.Count - real.Count;
        var successes = real.Count(IsSuccess);
        var last = real.LastOrDefault();
        var current = last is not null && IsSuccess(last) ? last.RttMs : null;
        var baseline = Baseline(samples, rules);
        var consecutive = rules.ConsecutiveFailures;

        MonitorState state;
        var tail = real.TakeLast(Math.Min(consecutive, currentRunSamples ?? consecutive)).ToList();
        if (!running) state = MonitorState.Stopped;
        else if (tail.Count == 0) state = MonitorState.Waiting;
        else if (tail.Count == consecutive && tail.All(s => !IsSuccess(s))) state = MonitorState.Interrupted;
        else if (!IsSuccess(tail[^1])) state = MonitorState.RecentFailure;
        else if (baseline is { } b && tail.Count == consecutive && tail.All(s =>
                     IsSuccess(s) && s.RttMs is { } rtt && rtt > b * rules.LatencyFactor && rtt - b >= rules.MinLatencyDeltaMs))
            state = MonitorState.LatencyElevated;
        else state = MonitorState.Normal;

        return new MonitorStatus(state, real.Count, successes, gaps, current, baseline);
    }

    /// <summary>
    /// 连续未成功的时段（采样缺口不算失败，也不打断失败时段；跨缺口的连续失败仍视为同一段）。
    /// 时段从第一次未成功的采样开始，到下一次成功采样（或最后采样）结束。
    /// 恢复采样时开始新的连续区间，暂停时间不计入中断时长。
    /// </summary>
    public static IReadOnlyList<MonitorOutage> Outages(
        IReadOnlyList<MonitorSample> samples, int minFailedSamples = 1)
    {
        var result = new List<MonitorOutage>();
        DateTimeOffset? start = null;
        var failed = 0;
        DateTimeOffset? lastTime = null;
        foreach (var sample in samples)
        {
            if (IsGap(sample)) continue;
            if (sample.StartsSession)
            {
                if (start is { } previous && lastTime is { } last && failed >= minFailedSamples)
                    result.Add(new MonitorOutage(previous, last, last - previous, failed));
                start = null;
                failed = 0;
            }
            lastTime = sample.TimeUtc;
            if (IsSuccess(sample))
            {
                if (start is { } s && failed >= minFailedSamples)
                    result.Add(new MonitorOutage(s, sample.TimeUtc, sample.TimeUtc - s, failed));
                start = null;
                failed = 0;
            }
            else
            {
                start ??= sample.TimeUtc;
                failed++;
            }
        }
        if (start is { } open && failed >= minFailedSamples)
            result.Add(new MonitorOutage(open, null, (lastTime ?? open) - open, failed));
        return result;
    }

    public static string Label(MonitorState state) => state switch
    {
        MonitorState.Waiting => "等待首次采样",
        MonitorState.Normal => "连接正常",
        MonitorState.LatencyElevated => "时延升高",
        MonitorState.Interrupted => "中断",
        MonitorState.RecentFailure => "最近一次未成功",
        MonitorState.Stopped => "已停止",
        _ => state.ToString(),
    };
}
