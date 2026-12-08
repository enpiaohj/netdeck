namespace NetDeck.Application;

/// <summary>
/// 监测告警规则（可在设置中调整）。默认值即整合方案 v1.2 第 4.2 节的规则：
/// 连续 3 次连接未成功记为“中断”；连续 3 次时延高于基线 2 倍且至少高 10 ms 记为“时延升高”。
/// 单次失败只记录，不通知。
/// </summary>
public sealed record MonitorRules
{
    /// <summary>连续多少次未成功判定为中断（2–10）。</summary>
    public int ConsecutiveFailures { get; init; } = 3;

    /// <summary>时延升高相对基线的倍数（1.2–10）。</summary>
    public double LatencyFactor { get; init; } = 2;

    /// <summary>时延升高至少高出基线的毫秒数（0–5000）。</summary>
    public int MinLatencyDeltaMs { get; init; } = 10;

    /// <summary>基线取样窗口（最近多少次成功采样，10–200）。</summary>
    public int BaselineWindow { get; init; } = 30;

    /// <summary>计算基线所需的最少成功采样次数（3–100）。</summary>
    public int MinBaselineSamples { get; init; } = 5;

    public static MonitorRules Normalize(MonitorRules rules) => new()
    {
        ConsecutiveFailures = Math.Clamp(rules.ConsecutiveFailures, 2, 10),
        LatencyFactor = double.IsFinite(rules.LatencyFactor) ? Math.Clamp(rules.LatencyFactor, 1.2, 10) : 2,
        MinLatencyDeltaMs = Math.Clamp(rules.MinLatencyDeltaMs, 0, 5000),
        BaselineWindow = Math.Clamp(rules.BaselineWindow, 10, 200),
        MinBaselineSamples = Math.Clamp(rules.MinBaselineSamples, 3, 100),
    };

    /// <summary>规则说明，用于界面提示，如“连续 3 次未成功记为中断”。</summary>
    public string Description =>
        $"连续 {ConsecutiveFailures} 次未成功记为中断；连续 {ConsecutiveFailures} 次时延高于基线 {LatencyFactor:0.#} 倍且至少高 {MinLatencyDeltaMs} ms 记为时延升高。";
}
