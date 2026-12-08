using System.Text;
using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>
/// 报告文件夹与文件的命名：<c>日期_时间_源→目标_协议端口</c>，如
/// <c>2026-09-29_153012_192.0.2.100→192.0.2.15_TCP-445</c>。按时间排序，名称本身即可看出从哪台机器测了什么。
/// 使用全角箭头而不是 <c>-&gt;</c>：<c>&gt;</c> 是 Windows 文件名非法字符。
/// </summary>
public static class ReportNaming
{
    /// <summary>基础名最大长度，为目录层级与扩展名留出 Windows 路径长度余量。</summary>
    public const int MaxBaseNameLength = 96;

    /// <summary>单个任务的报告基础名。</summary>
    public static string BuildBaseName(DiagnosisRun run)
    {
        var time = (run.StartUtc ?? DateTimeOffset.UtcNow).ToLocalTime().ToString("yyyy-MM-dd_HHmmss");
        var hosts = HostsOf(run);
        var hostPart = hosts.Count == 1 ? hosts[0] : $"{hosts.Count}台主机";
        return Compose($"{time}_{SourceOf(run)}→{hostPart}_{KindOf(run)}");
    }

    /// <summary>源：实际源地址（最直观）；没有时用源主机名；源地址对比是多网卡同时发起。</summary>
    private static string SourceOf(DiagnosisRun run)
    {
        if (run.Label == RunLabels.SourceCompare) return "多网卡";
        if (!string.IsNullOrWhiteSpace(run.RequestedSourceAddress)) return run.RequestedSourceAddress;
        if (!string.IsNullOrWhiteSpace(run.SourceHost)) return run.SourceHost;
        return "本机";
    }

    /// <summary>多个任务汇总导出的基础名。</summary>
    public static string BuildSummaryBaseName(IReadOnlyList<DiagnosisRun> runs, DateTimeOffset now)
    {
        var hostCount = runs.SelectMany(HostsOf).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var time = now.ToLocalTime().ToString("yyyy-MM-dd_HHmmss");
        return Compose($"{time}_汇总_{hostCount}台主机_{runs.Count}项任务");
    }

    /// <summary>从“host:port”“[ipv6]:port”“https://host/path”等目标中取出主机部分。</summary>
    public static string HostOf(string target) => TargetHost.Of(target);

    /// <summary>去掉 Windows 文件名非法字符，空白与冒号换成连字符。</summary>
    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        var lastDash = false;
        foreach (var ch in name.Trim())
        {
            var c = char.IsWhiteSpace(ch) || ch == ':' || Array.IndexOf(invalid, ch) >= 0 ? '-' : ch;
            if (c == '-' && lastDash) continue;
            sb.Append(c);
            lastDash = c == '-';
        }
        return sb.ToString().Trim('-', '.', ' ');
    }

    // ---- 内部 ----

    private static IReadOnlyList<string> HostsOf(DiagnosisRun run)
    {
        // 批量任务与源地址对比的每个检查项各有主机；其余任务只有一个目标
        if (run.Label is RunLabels.Batch or RunLabels.SourceCompare)
        {
            var hosts = run.Probes
                .Select(p => HostOf(p.Parameters.RequestedTarget))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (hosts.Count > 0) return hosts;
        }
        return [HostOf(run.RequestedTarget)];
    }

    /// <summary>协议端口或场景名：TCP-445、UDP-123、SQL-Server、Ping、DNS……</summary>
    private static string KindOf(DiagnosisRun run)
    {
        if (run.Scenario is { } scenario) return scenario.TemplateName;
        if (run.Label == RunLabels.Batch) return $"批量-{run.Probes.Count}项";
        if (run.Label == RunLabels.SourceCompare) return "源地址对比";
        if (run.Label == RunLabels.PortTest)
        {
            if (run.Probes is not [var only] || only.Parameters.Port is not { } port) return $"端口-{run.Probes.Count}项";
            var udp = only.Parameters.ProbeType is ProbeType.UdpDatagram or ProbeType.Ntp;
            return $"{(udp ? "UDP" : "TCP")}-{port}";
        }

        var endpoints = run.Probes
            .Where(p => p.Parameters.Port is not null &&
                        p.Parameters.ProbeType is ProbeType.TcpConnect or ProbeType.UdpDatagram or ProbeType.Ntp)
            .Select(p => $"{(p.Parameters.ProbeType == ProbeType.TcpConnect ? "TCP" : "UDP")}-{p.Parameters.Port}")
            .Distinct()
            .ToList();
        if (endpoints.Count == 1) return endpoints[0];
        if (endpoints.Count > 1) return "多端口";

        // 无端口的检查：按类型取短名并拼接（Ping-路径、HTTP-TLS）；超过两种则用类别名
        var labels = run.Probes.Select(p => ShortLabel(p.Parameters.ProbeType)).Distinct().ToList();
        return labels.Count is >= 1 and <= 2 ? string.Join('-', labels) : RunLabels.QuickTest;
    }

    private static string ShortLabel(ProbeType type) => type switch
    {
        ProbeType.Dns => "DNS",
        ProbeType.Ntp => "NTP",
        ProbeType.IcmpPing => "Ping",
        ProbeType.TraceRoute => "路径",
        ProbeType.Http => "HTTP",
        ProbeType.Tls => "TLS",
        _ => type.ToString(),
    };

    private static string Compose(string raw)
    {
        var name = Sanitize(raw);
        if (name.Length > MaxBaseNameLength)
            name = name[..MaxBaseNameLength].TrimEnd('-', '.', ' ', '_');
        return name.Length == 0 ? "report" : name;
    }
}
