namespace NetDeck.Domain;

/// <summary>状态判定结果。</summary>
public sealed record ConclusionVerdict
{
    public required ConclusionLevel Level { get; init; }

    /// <summary>判定说明：区分"观察事实"与"可支持的推断"，不可混写。</summary>
    public required string Rationale { get; init; }

    /// <summary>本机观察范围声明（视角限制）。</summary>
    public IReadOnlyList<string> Limitations { get; init; } = [];
}

/// <summary>
/// 统一状态判定矩阵（设计文档 5.2）。
/// 输入传输/协议观察，输出对外状态。纯函数、可单元验证、带规则版本。
/// </summary>
public static class ConclusionEvaluator
{
    /// <summary>规则版本。与 Finding.RuleVersion 和报告绑定。</summary>
    public const string RuleVersion = "rules/2026-12-06-v1.1";

    public static ConclusionVerdict Evaluate(ProbeRun run)
    {
        if (run.State == ProbeState.Canceled)
            return new ConclusionVerdict
            {
                Level = ConclusionLevel.Canceled,
                Rationale = "检查已取消，已记录的观察仍可查看。",
            };

        var verdict = Evaluate(run.Transport, run.Protocol);
        if (run.Parameters.ProbeType is not (ProbeType.IcmpPing or ProbeType.TraceRoute))
            return verdict;

        return verdict with
        {
            Rationale = run.TransportDetail ?? (run.Transport == TransportOutcome.Success
                ? "收到目标的 ICMP 回显应答。"
                : verdict.Rationale),
            Limitations = ["仅反映本机在本次采样中的观察，未验证应用服务。"],
        };
    }

    public static ConclusionVerdict Evaluate(
        TransportOutcome transport, ProtocolOutcome protocol) =>
        (transport, protocol) switch
        {
            // TCP 三次握手完成，协议未执行：端口连接成功，协议待检查
            (TransportOutcome.Success, ProtocolOutcome.NotExecuted) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Pass,
                Rationale = "传输层检查成功，服务可用性待应用协议验证。",
                Limitations = ["仅本机视角", "未执行协议级验证"],
            },

            (TransportOutcome.Success, ProtocolOutcome.NotSupported) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Pass,
                Rationale = "传输层检查成功，此端口暂未提供应用协议验证。",
                Limitations = ["仅本机视角", "应用协议未支持"],
            },

            // 传输成功 + 协议成功
            (TransportOutcome.Success, ProtocolOutcome.Success) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Pass,
                Rationale = "传输层建立且协议交互符合所选预期。",
                Limitations = ["仅本机视角"],
            },

            // 传输成功但协议报错（如 HTTP 503、LDAP 拒绝绑定）：网络通，服务层问题
            (TransportOutcome.Success, ProtocolOutcome.ServiceError) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Warning,
                Rationale = "已收到有效响应，结果未达到本次检查的预期。",
                Limitations = ["仅本机视角", "服务层错误按所选预期规则判定"],
            },

            // 传输成功但协议不符合预期
            (TransportOutcome.Success, ProtocolOutcome.ProtocolError) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Fail,
                Rationale = "传输层已取得响应，但所选协议检查失败。",
                Limitations = ["仅本机视角"],
            },

            // 传输成功但协议无响应（UDP 场景为主）
            (TransportOutcome.Success, ProtocolOutcome.NoResponse) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Unconfirmed,
                Rationale = "传输层已确认，协议检查未在时限内完成。服务状态未确认。",
                Limitations = ["仅本机视角", "可结合服务日志或两端抓包核实请求和应答"],
            },

            // 明确拒绝
            (TransportOutcome.Refused, _) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Fail,
                Rationale = "收到明确的拒绝反馈。原因需要结合目标服务与网络路径排查。",
                Limitations = ["仅本机视角", "拒绝可能来自目标主机或路径上的过滤设备，本观察不能区分二者"],
            },

            // 超时：未确认，严禁归因防火墙
            (TransportOutcome.Timeout, _) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Unconfirmed,
                Rationale = "本次操作在时限内未完成，原因未确认。",
                Limitations = [
                    "仅本机视角",
                    "无响应不能判定端口关闭，也不能判定被防火墙丢包——两种情况在本机观察上不可区分",
                ],
            },

            (TransportOutcome.Inconclusive, _) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Unconfirmed,
                Rationale = "已获得部分观察，目标状态仍未确认。",
                Limitations = ["仅本机视角"],
            },

            (TransportOutcome.Unreachable, _) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Fail,
                Rationale = "本次检查收到不可达状态。",
                Limitations = ["仅本机视角"],
            },

            (TransportOutcome.NameResolutionFailed, _) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Fail,
                Rationale = "名称解析未取得可用的目标地址，未向目标发起连接。",
                Limitations = ["仅反映本次所用解析方式，不能判断目标服务或端口状态"],
            },

            (TransportOutcome.LocalError, _) => new ConclusionVerdict
            {
                Level = ConclusionLevel.Fail,
                Rationale = "本机环境或参数错误，检查未能完成。",
                Limitations = ["属于本机环境问题，非目标侧观察"],
            },

            _ => new ConclusionVerdict
            {
                Level = ConclusionLevel.NotChecked,
                Rationale = "未执行或观察不完整。",
                Limitations = ["无网络观察"],
            },
        };

    /// <summary>权限受限场景专用：网络可能可达但服务查询未执行 —— 未检查，不判服务停止。</summary>
    public static ConclusionVerdict NotChecked(string reason) => new()
    {
        Level = ConclusionLevel.NotChecked,
        Rationale = $"未检查：{reason}",
        Limitations = ["缺少该检查视角的授权或能力，状态未知"],
    };
}
