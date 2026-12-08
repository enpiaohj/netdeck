namespace NetDeck.Domain;

/// <summary>
/// 结果分级（整合方案 v1.2 第 4.1 节）。在 <see cref="ConclusionLevel"/> 之上把“通过”拆为
/// “可用”（应用协议已验证）与“可连接”（只验证到传输层），遵守“端口可连 ≠ 服务可用”。
/// </summary>
public enum ResultGrade
{
    /// <summary>传输层与应用协议均已验证。</summary>
    Usable,

    /// <summary>只验证到传输层（如 TCP 连接成功），服务可用性未检查。</summary>
    Connectable,

    /// <summary>可用但有需要注意的观察。</summary>
    Warning,

    /// <summary>有明确的失败事实。</summary>
    Fail,

    /// <summary>时限内无任何反馈，原因未确认。</summary>
    Unconfirmed,

    /// <summary>未执行（已停止、条件不满足、已跳过）。</summary>
    NotChecked,
}

public static class ResultGrading
{
    public static ResultGrade Of(ConclusionLevel level, ProtocolOutcome protocol) => level switch
    {
        ConclusionLevel.Pass => protocol == ProtocolOutcome.Success ? ResultGrade.Usable : ResultGrade.Connectable,
        ConclusionLevel.Warning => ResultGrade.Warning,
        ConclusionLevel.Fail => ResultGrade.Fail,
        ConclusionLevel.Unconfirmed => ResultGrade.Unconfirmed,
        _ => ResultGrade.NotChecked,
    };

    public static ResultGrade Of(TransportOutcome transport, ProtocolOutcome protocol) =>
        Of(ConclusionEvaluator.Evaluate(transport, protocol).Level, protocol);

    public static ResultGrade Of(ProbeRun run) => Of(ConclusionEvaluator.Evaluate(run).Level, run.Protocol);

    /// <summary>需要关注：除“可用”“可连接”以外的全部等级。</summary>
    public static bool NeedsAttention(ResultGrade grade) =>
        grade is not (ResultGrade.Usable or ResultGrade.Connectable);

    /// <summary>
    /// 下一步建议：只依据已观察到的事实给出可执行的检查方向，不推断原因
    /// （如不把“无应答”说成“被防火墙阻断”）。
    /// </summary>
    public static string NextStep(TransportOutcome transport, ProtocolOutcome protocol) =>
        (transport, protocol) switch
        {
            (TransportOutcome.Success, ProtocolOutcome.Success) => "无需处理。",
            (TransportOutcome.Success, ProtocolOutcome.ServiceError) =>
                "服务有响应但返回错误。请检查服务端配置与日志。",
            (TransportOutcome.Success, ProtocolOutcome.ProtocolError) =>
                "对端响应不符合协议预期。请确认该端口运行的是预期服务。",
            (TransportOutcome.Success, ProtocolOutcome.NoResponse) =>
                "请查看协议阶段的证据，必要时延长超时，或在目标端核对服务日志。",
            (TransportOutcome.Success, _) =>
                "如需确认服务可用，请执行对应的协议检查。",
            (TransportOutcome.Refused, _) =>
                "请确认服务在对应的 TCP 或 UDP 端口监听，并检查网络访问规则。",
            (TransportOutcome.Timeout, _) =>
                "原因未确认。可延长超时后重试，或在两端抓包核对请求与应答。",
            (TransportOutcome.Inconclusive, _) =>
                "请查看本次已取得的观察记录，核对目标地址与源网卡后重试。",
            (TransportOutcome.Unreachable, _) =>
                "收到网络不可达反馈。请检查源网卡路由、网关与中间网络设备。",
            (TransportOutcome.NameResolutionFailed, _) =>
                "请检查完整主机名和 DNS 服务器。明确目标 IP 时，可先直接检查该地址。",
            (TransportOutcome.LocalError, _) =>
                "本机发生错误，未能完成检查。请查看观察事实中的错误信息。",
            _ => "未执行此项。请排除原因后重新运行。",
        };

    public static string NextStep(ProbeRun run)
    {
        if (run.State == ProbeState.Canceled)
            return "可重新运行此项，补齐未完成的检查。";

        return (run.Parameters.ProbeType, run.Transport, run.Protocol) switch
        {
            (ProbeType.TcpConnect, TransportOutcome.Refused, _) when run.Parameters.Port is { } tcpPort =>
                $"请在目标主机上确认 TCP {tcpPort} 有服务监听，并核对访问规则。",
            (ProbeType.UdpDatagram, TransportOutcome.Refused, _) when run.Parameters.Port is { } udpPort =>
                $"请在目标主机上确认 UDP {udpPort} 有服务监听，并核对访问规则。",
            (ProbeType.IcmpPing or ProbeType.TraceRoute, TransportOutcome.Success, _) =>
                "如需确认应用服务，请另做对应的端口或协议检查。",
            (ProbeType.IcmpPing or ProbeType.TraceRoute, TransportOutcome.Timeout or TransportOutcome.Inconclusive, _) =>
                "可增加等待时间重试。需要确认应用能否访问时，请直接检查对应的端口或协议。",
            (ProbeType.Dns, TransportOutcome.Success, ProtocolOutcome.ServiceError) => run.ErrorCode switch
            {
                "DNS_NODATA" => "请查看另一种地址记录的结果。仅配置 IPv4 的主机可能没有 AAAA 记录。",
                "DNS_NXDOMAIN" => "请核对完整域名，并向应负责该域名的 DNS 服务器查询。",
                "DNS_REFUSED" => "请确认该 DNS 服务器允许来自当前源网卡的查询。",
                _ => "请查看 DNS 应答代码，核对服务器日志及该名称所属区域的配置。",
            },
            (ProbeType.Tls, TransportOutcome.Success, ProtocolOutcome.ProtocolError) =>
                "请先查看握手失败阶段。证书校验失败时，核对访问名称、证书有效期与信任链。",
            (ProbeType.Http, TransportOutcome.Success, ProtocolOutcome.ProtocolError) when run.ErrorCode == "HTTP_TLS_HANDSHAKE" =>
                "请对失败的请求地址单独执行 TLS 检查，核对 HTTPS 端口和证书。",
            (ProbeType.Http, TransportOutcome.Success, ProtocolOutcome.ServiceError) =>
                "请查看 HTTP 状态码及重定向记录。若需定位服务端原因，可核对应用日志。",
            _ => NextStep(run.Transport, run.Protocol),
        };
    }
}
