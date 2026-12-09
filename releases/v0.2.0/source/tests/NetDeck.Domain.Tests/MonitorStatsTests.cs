using NetDeck.Application;

namespace NetDeck.Domain.Tests;

/// <summary>持续监测的基线、连通率与状态判定。</summary>
public class MonitorStatsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    private static List<MonitorSample> Samples(params (ConclusionLevel Level, int? Rtt)[] items) =>
        items.Select((x, i) => new MonitorSample { TimeUtc = T0.AddMinutes(i), Level = x.Level, RttMs = x.Rtt }).ToList();

    private static (ConclusionLevel, int?) Ok(int rtt) => (ConclusionLevel.Pass, rtt);
    private static readonly (ConclusionLevel, int?) Fail = (ConclusionLevel.Fail, null);
    private static readonly (ConclusionLevel, int?) NoReply = (ConclusionLevel.Unconfirmed, null);
    private static readonly (ConclusionLevel, int?) Gap = (ConclusionLevel.Skipped, null);

    [Fact]
    public void 无采样时为等待且没有连通率()
    {
        var s = MonitorStats.Compute([], running: true);
        Assert.Equal(MonitorState.Waiting, s.State);
        Assert.Null(s.SuccessRate);
    }

    [Fact]
    public void 采样缺口不计入连通率()
    {
        var s = MonitorStats.Compute(Samples(Ok(5), Gap, Gap, Ok(6), Fail, Ok(5)), running: true);
        Assert.Equal(4, s.Samples);
        Assert.Equal(2, s.Gaps);
        Assert.Equal(0.75, s.SuccessRate);
    }

    [Fact]
    public void 单次失败不算中断()
    {
        var s = MonitorStats.Compute(Samples(Ok(5), Ok(5), Fail), running: true);
        Assert.Equal(MonitorState.RecentFailure, s.State);
    }

    [Fact]
    public void 连续三次未成功为中断_缺口不打断连续()
    {
        var s = MonitorStats.Compute(Samples(Ok(5), Fail, Gap, NoReply, Fail), running: true);
        Assert.Equal(MonitorState.Interrupted, s.State);
    }

    [Fact]
    public void 基线为中位数且不含最近三次()
    {
        var s = Samples(Ok(4), Ok(5), Ok(6), Ok(5), Ok(100), Ok(200), Ok(300), Ok(400));
        Assert.Equal(5, MonitorStats.Baseline(s));
    }

    [Fact]
    public void 成功采样不足时没有基线()
    {
        Assert.Null(MonitorStats.Baseline(Samples(Ok(5), Ok(5), Ok(5), Ok(5), Ok(5))));
    }

    [Fact]
    public void 连续三次高于基线两倍为时延升高()
    {
        var s = MonitorStats.Compute(Samples(Ok(5), Ok(5), Ok(6), Ok(5), Ok(5), Ok(40), Ok(45), Ok(50)), running: true);
        Assert.Equal(MonitorState.LatencyElevated, s.State);
        Assert.Equal(50, s.CurrentRttMs);
    }

    [Fact]
    public void 小幅波动不算时延升高()
    {
        // 1 ms → 3 ms 虽超过 2 倍，但增幅不足 10 ms
        var s = MonitorStats.Compute(Samples(Ok(1), Ok(1), Ok(1), Ok(1), Ok(1), Ok(3), Ok(3), Ok(3)), running: true);
        Assert.Equal(MonitorState.Normal, s.State);
    }

    [Fact]
    public void 继续时保留历史但旧失败不参与新一轮阈值()
    {
        var samples = Samples(Fail, Fail, Fail, Gap, Fail);
        Assert.Equal(MonitorState.Waiting, MonitorStats.Compute(samples, running: true, currentRunSamples: 0).State);
        var resumed = MonitorStats.Compute(samples, running: true, currentRunSamples: 1);
        Assert.Equal(MonitorState.RecentFailure, resumed.State);
        Assert.Equal(4, resumed.Samples);
        Assert.Equal(1, resumed.Gaps);
    }

    [Fact]
    public void 导出按当前阈值区分零星失败与中断()
    {
        var samples = Samples(Ok(5), Fail, Ok(5), Fail, NoReply, Ok(5));
        var task = new MonitorTask { Id = "sample", Target = "sample.example.com", Port = 443 };
        var target = new MonitorReportTarget(task, samples, MonitorStats.Compute(samples, running: true), true);
        Assert.Equal("0", MonitorReportBuilder.BuildCsv([target]).Split('\n')[1].Split(',')[8]);

        var lowerThreshold = task with { Rules = new MonitorRules { ConsecutiveFailures = 2 } };
        var result = MonitorReportBuilder.BuildCsv([target with { Task = lowerThreshold }]);
        Assert.Equal("1", result.Split('\n')[1].Split(',')[8]);
    }

    [Fact]
    public void 暂停前后失败样本分段统计()
    {
        var samples = Samples(Fail, Fail, Fail, Gap, Fail, Fail);
        samples[4] = samples[4] with { StartsSession = true, TimeUtc = T0.AddHours(1) };
        samples[5] = samples[5] with { TimeUtc = T0.AddHours(1).AddMinutes(1) };

        var outage = Assert.Single(MonitorStats.Outages(samples, 3));
        Assert.Equal(3, outage.FailedSamples);
        Assert.Equal(T0.AddMinutes(2), outage.EndUtc);
        Assert.Equal(TimeSpan.FromMinutes(2), outage.Duration);
    }

    [Fact]
    public void 状态变化只通知一次_暂态不触发恢复或重复告警()
    {
        var alerts = new MonitorAlertTracker();
        Assert.Null(alerts.Observe(MonitorState.Waiting));
        Assert.Null(alerts.Observe(MonitorState.Normal));
        Assert.Null(alerts.Observe(MonitorState.RecentFailure));
        Assert.Equal(MonitorAlertKind.LatencyElevated, alerts.Observe(MonitorState.LatencyElevated));
        Assert.Null(alerts.Observe(MonitorState.RecentFailure));
        Assert.Null(alerts.Observe(MonitorState.LatencyElevated));
        Assert.Equal(MonitorAlertKind.Interrupted, alerts.Observe(MonitorState.Interrupted));
        Assert.Null(alerts.Observe(MonitorState.Stopped));
        Assert.Null(alerts.Observe(MonitorState.Interrupted));
        Assert.Equal(MonitorAlertKind.Recovered, alerts.Observe(MonitorState.Normal));
        Assert.Null(alerts.Observe(MonitorState.Normal));
    }

    [Fact]
    public void 停止后状态为已停止且保留统计()
    {
        var s = MonitorStats.Compute(Samples(Ok(5), Fail), running: false);
        Assert.Equal(MonitorState.Stopped, s.State);
        Assert.Equal(2, s.Samples);
    }
}
