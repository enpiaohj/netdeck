using NetDeck.Domain;

namespace NetDeck.Reporting;

/// <summary>
/// 面向用户的中文用词（界面、报告、剪贴板文本共用同一份，避免多处实现漂移）。
/// 内部枚举名只保留在 JSON 等机器可读输出中。
/// </summary>
public static class DisplayText
{
    public static string Level(ConclusionLevel level) => level switch
    {
        ConclusionLevel.Pass => "通过",
        ConclusionLevel.Warning => "警告",
        ConclusionLevel.Fail => "失败",
        ConclusionLevel.Unconfirmed => "未确认",
        ConclusionLevel.NotChecked => "未检查",
        ConclusionLevel.Skipped => "跳过",
        ConclusionLevel.Canceled => "已取消",
        _ => level.ToString(),
    };

    /// <summary>结果分级的显示名称（“可用”与“可连接”分开）。</summary>
    public static string Grade(ResultGrade grade) => grade switch
    {
        ResultGrade.Usable => "可用",
        ResultGrade.Connectable => "可连接",
        ResultGrade.Warning => "警告",
        ResultGrade.Fail => "失败",
        ResultGrade.Unconfirmed => "未确认",
        ResultGrade.NotChecked => "未检查",
        _ => grade.ToString(),
    };

    /// <summary>
    /// 结果分级的一句话说明：说明“能不能用、是不是失败”，界面图例与详情共用。
    /// 只描述已确认的事实，不推断原因。
    /// </summary>
    public static string GradeHint(ResultGrade grade) => grade switch
    {
        ResultGrade.Usable => "本次所选应用协议检查通过。",
        ResultGrade.Connectable => "端口可连接；应用协议未验证，服务是否可用尚未确认。",
        ResultGrade.Warning => "对端有响应，但存在异常，需要关注。",
        ResultGrade.Fail => "检查未通过，具体原因见观察事实。",
        ResultGrade.Unconfirmed => "本次证据不足，目标状态未确认。",
        ResultGrade.NotChecked => "检查未执行或未完成。",
        _ => "",
    };

    public static string Transport(TransportOutcome t) => t switch
    {
        TransportOutcome.NotExecuted => "未执行",
        TransportOutcome.Success => "成功",
        TransportOutcome.Refused => "被拒绝",
        TransportOutcome.Timeout => "超时",
        TransportOutcome.Unreachable => "不可达",
        TransportOutcome.NameResolutionFailed => "名称解析失败",
        TransportOutcome.LocalError => "本机错误",
        TransportOutcome.Inconclusive => "未确认",
        _ => t.ToString(),
    };

    public static string Protocol(ProtocolOutcome p) => p switch
    {
        ProtocolOutcome.NotExecuted => "未执行",
        ProtocolOutcome.NotSupported => "未支持",
        ProtocolOutcome.Success => "成功",
        ProtocolOutcome.ProtocolError => "协议错误",
        ProtocolOutcome.ServiceError => "服务返回错误",
        ProtocolOutcome.NoResponse => "无应答",
        _ => p.ToString(),
    };

    public static string Protocol(ProbeRun run) => (run.Parameters.ProbeType, run.ErrorCode) switch
    {
        (ProbeType.Dns, "DNS_NODATA") => "没有匹配记录",
        (ProbeType.Dns, "DNS_NXDOMAIN") => "名称不存在",
        (ProbeType.Dns, "DNS_SERVFAIL") => "解析未完成",
        (ProbeType.Dns, "DNS_REFUSED") => "查询被拒绝",
        _ => Protocol(run.Protocol),
    };

    public static string ProbeName(ProbeType t) => t switch
    {
        ProbeType.Dns => "DNS 解析",
        ProbeType.TcpConnect => "TCP 连接",
        ProbeType.UdpDatagram => "UDP 数据报",
        ProbeType.IcmpPing => "ICMP Ping",
        ProbeType.TraceRoute => "路径追踪",
        ProbeType.Ntp => "NTP 时间同步",
        ProbeType.Http => "HTTP 请求",
        ProbeType.Tls => "TLS 证书",
        ProbeType.Smtp => "SMTP",
        ProbeType.Ldap => "LDAP",
        ProbeType.SqlServer => "SQL Server",
        ProbeType.Smb => "SMB",
        ProbeType.Rdp => "远程桌面 RDP",
        ProbeType.WinRm => "WinRM",
        ProbeType.Ssh => "SSH",
        ProbeType.LocalSystemSnapshot => "本机快照",
        ProbeType.RemoteServiceQuery => "远程服务查询",
        ProbeType.PacketCapture => "抓包",
        _ => t.ToString(),
    };

    /// <summary>结果行标题：探针名称 + 端口（如“TCP 连接 445”）。</summary>
    public static string ProbeTitle(ProbeRun run) =>
        run.Parameters.ProbeType == ProbeType.Dns && run.Parameters.Extra?.GetValueOrDefault("recordType") is { } recordType
            ? $"DNS 解析 · {recordType}"
            : run.Parameters.Port is { } port
            ? $"{ProbeName(run.Parameters.ProbeType)} {port}"
            : ProbeName(run.Parameters.ProbeType);

    /// <summary>耗时显示：null/未完成一律“—”，不伪造 0 ms。</summary>
    public static string Elapsed(TimeSpan? elapsed) =>
        elapsed is { } e ? $"{(int)e.TotalMilliseconds} ms" : "—";

    public static ConclusionLevel LevelOf(ProbeRun run) =>
        ConclusionEvaluator.Evaluate(run).Level;

    public static string EvidenceKind(EvidenceKind kind) => kind switch
    {
        Domain.EvidenceKind.ProbeRawOutput => "检查项观察记录",
        Domain.EvidenceKind.DnsWireMessage => "DNS 报文",
        Domain.EvidenceKind.TlsCertificate => "TLS 证书",
        Domain.EvidenceKind.HttpResponse => "HTTP 响应",
        Domain.EvidenceKind.PacketCaptureFile => "抓包文件",
        Domain.EvidenceKind.CaptureSummary => "抓包摘要",
        Domain.EvidenceKind.SystemStateSnapshot => "系统状态快照",
        Domain.EvidenceKind.EventLogEntries => "事件日志",
        Domain.EvidenceKind.ExternalToolOutput => "外部工具输出",
        Domain.EvidenceKind.ImportedFile => "导入文件",
        _ => kind.ToString(),
    };

    public static string Side(SourceSide side) => side switch
    {
        SourceSide.Local => "本机",
        SourceSide.Remote => "远端",
        SourceSide.Imported => "导入",
        _ => side.ToString(),
    };

    public static string Redaction(RedactionLevel level) => level switch
    {
        RedactionLevel.Raw => "原始",
        RedactionLevel.Redacted => "已脱敏",
        _ => level.ToString(),
    };

    public static string Severity(Severity severity) => severity switch
    {
        Domain.Severity.Info => "提示",
        Domain.Severity.Warning => "警告",
        Domain.Severity.Error => "错误",
        Domain.Severity.Critical => "严重",
        _ => severity.ToString(),
    };

    /// <summary>检查项参数的一行可读描述（目标、端口、超时及专属参数）。</summary>
    public static string Parameters(ProbeParameters p)
    {
        var parts = new List<string> { $"目标 {p.RequestedTarget}" };
        if (p.Port is { } port) parts.Add($"端口 {port}");
        parts.Add($"超时 {p.Timeout.TotalSeconds:0.##} 秒");
        foreach (var (key, value) in p.Extra)
        {
            // 以“__”开头的是内部标记（如 __stepName），不面向用户
            if (key.StartsWith("__", StringComparison.Ordinal)) continue;
            parts.Add($"{key} {value}");
        }
        return string.Join("；", parts);
    }

    public static string ProbeState(ProbeState state) => state switch
    {
        Domain.ProbeState.NotRun => "未运行",
        Domain.ProbeState.Running => "运行中",
        Domain.ProbeState.Completed => "已完成",
        Domain.ProbeState.Canceled => "已取消",
        Domain.ProbeState.Failed => "失败",
        _ => state.ToString(),
    };
}
