using System.Net;
using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>
/// 把界面直接执行的检查（快速测试、批量任务）整理成与场景诊断同构的任务记录，
/// 使其能写入历史、生成报告、被汇总导出。
/// </summary>
public static class FreeRunFactory
{
    /// <summary>取消标记：与编排器的终止原因保持一致，报告中显示为“用户取消”。</summary>
    public const string CanceledReason = "用户取消";

    /// <summary>主机:端口 的显示形式；IPv6 地址加方括号，避免与端口分隔符混淆。</summary>
    public static string FormatEndpoint(string host, int? port) =>
        port is null ? host : host.Contains(':') && !host.StartsWith('[') ? $"[{host}]:{port}" : $"{host}:{port}";

    /// <summary>批量任务目标概述：≤3 台逐个列出，更多则“甲、乙 等 N 台主机”。</summary>
    public static string SummarizeHosts(IReadOnlyList<string> hosts) => hosts.Count switch
    {
        0 => "—",
        <= 3 => string.Join("、", hosts),
        _ => $"{hosts[0]}、{hosts[1]} 等 {hosts.Count} 台主机",
    };

    /// <param name="id">任务 ID。必须与各检查项请求中使用的 RunId 相同。</param>
    /// <param name="label">任务类别，见 <see cref="RunLabels"/>。</param>
    /// <param name="requestedTarget">任务目标（如 192.0.2.15:445；批量任务为概述文字）。</param>
    /// <param name="probes">已完成的检查项结果，按执行顺序。</param>
    /// <param name="sourceAddress">所选源网卡对应的源地址。</param>
    /// <param name="startUtc">任务开始时间。</param>
    /// <param name="terminationReason">未正常结束的原因（取消、异常）；正常结束为 null。</param>
    public static DiagnosisRun Create(
        RunId id,
        string label,
        string requestedTarget,
        IEnumerable<ProbeRun> probes,
        IPAddress? sourceAddress,
        DateTimeOffset startUtc,
        string? terminationReason = null)
    {
        var run = new DiagnosisRun
        {
            Id = id,
            Label = label,
            SourceHost = Environment.MachineName,
            RequestedSourceAddress = sourceAddress?.ToString(),
            RequestedTarget = requestedTarget,
            AppVersion = NetDeckInfo.Version,
            Adapter = NetworkInterfaceHelper.GetPreferredAdapterName(sourceAddress),
            Elevated = NetworkInterfaceHelper.IsElevated(),
            StartUtc = startUtc,
            EndUtc = DateTimeOffset.UtcNow,
            TerminationReason = terminationReason,
            State = terminationReason is null ? RunState.Completed : RunState.Canceled,
        };

        foreach (var probe in probes)
        {
            run.Probes.Add(probe);
            run.Evidences.Add(EvidenceFactory.FromProbe(run.Id, probe));
        }

        run.ResolvedAddresses = [.. run.Probes
            .SelectMany(p => p.ResolvedAddresses)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

        run.Findings.AddRange(FindingFactory.CreateFindings(
            run, template: null, canceled: terminationReason == CanceledReason));
        return run;
    }
}
