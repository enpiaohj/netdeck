using System.Net;
using System.Text.RegularExpressions;

namespace NetDeck.Application;

/// <summary>目标输入中的一项：<c>host</c>、<c>host:port</c>、IPv4 / IPv6 地址或 <c>[IPv6]:port</c>。</summary>
public sealed record TargetToken(string Text, string Host, int? Port, string? Error)
{
    public bool IsValid => Error is null;

    /// <summary>无障碍与列表项的显示名称。</summary>
    public override string ToString() => Error is null ? Text : $"{Text}（{Error}）";
}

public static partial class TargetTokens
{
    private static readonly char[] Separators = [' ', ',', ';', '\n', '\r', '\t', '，', '；', '、'];

    [GeneratedRegex(@"^(?=.{1,253}\.?$)[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?(?:\.[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?)*\.?$")]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[\d.]+$")]
    private static partial Regex Dotted();

    /// <summary>按空白、逗号、分号与换行拆分；# 之后为注释（按行）。</summary>
    public static IReadOnlyList<string> Split(string? text)
    {
        var items = new List<string>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw;
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            items.AddRange(line.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        return items;
    }

    public static IReadOnlyList<TargetToken> ParseAll(string? text) => Split(text).Select(Parse).ToList();

    public static TargetToken Parse(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0) return new TargetToken(raw, "", null, "目标为空");

        // [IPv6]:port 或 [IPv6]
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0 || !IPAddress.TryParse(text[1..close], out var v6))
                return new TargetToken(text, text, null, "IPv6 地址无效");
            var rest = text[(close + 1)..];
            if (rest.Length == 0) return new TargetToken(text, v6.ToString(), null, null);
            if (!rest.StartsWith(':')) return new TargetToken(text, text, null, "IPv6 地址无效");
            return WithPort(text, v6.ToString(), rest[1..]);
        }

        // 不带端口的 IPv6 字面量（含两个以上冒号）
        if (text.Count(c => c == ':') > 1)
            return IPAddress.TryParse(text, out var ip6)
                ? new TargetToken(text, ip6.ToString(), null, null)
                : new TargetToken(text, text, null, "IPv6 地址无效");

        var colon = text.IndexOf(':');
        if (colon >= 0)
        {
            var host = text[..colon];
            var hostError = HostError(host);
            return hostError is null ? WithPort(text, host, text[(colon + 1)..]) : new TargetToken(text, host, null, hostError);
        }

        var error = HostError(text);
        return new TargetToken(text, text, null, error);
    }

    private static TargetToken WithPort(string text, string host, string portText) =>
        int.TryParse(portText, out var port) && port is >= 1 and <= 65535
            ? new TargetToken(text, host, port, null)
            : new TargetToken(text, host, null, "端口应为 1–65535");

    private static string? HostError(string host)
    {
        if (host.Length == 0) return "主机为空";
        if (Dotted().IsMatch(host))
            return IPAddress.TryParse(host, out var ip) && host.Count(c => c == '.') == 3 && ip.ToString() == host
                ? null
                : "IP 地址无效";
        return HostName().IsMatch(host) ? null : "无法识别的主机名";
    }
}

public sealed record PortTestPlan(IReadOnlyList<BatchTarget> Targets, IReadOnlyList<string> Hosts,
    IReadOnlyList<PortEntry> Columns, string? Error);

public static class PortTestPlans
{
    /// <summary>
    /// 主机 × 端口展开：不带端口的目标测试全部端口项；<c>host:port</c> 只测该 TCP 端口。
    /// 列顺序为端口项顺序，之后是只出现在 <c>host:port</c> 中的端口。无效目标不参与测试。
    /// </summary>
    public static PortTestPlan Build(IEnumerable<TargetToken> tokens, IReadOnlyList<PortEntry> entries)
    {
        var targets = new List<BatchTarget>();
        var hosts = new List<string>();
        var columns = new List<PortEntry>(entries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostWithoutPort = false;

        foreach (var token in tokens.Where(t => t.IsValid))
        {
            IEnumerable<PortEntry> list;
            if (token.Port is { } port)
            {
                var entry = columns.FirstOrDefault(e => e.Protocol == PortProtocol.Tcp && e.Port == port)
                    ?? new PortEntry(PortProtocol.Tcp, port, WellKnownPorts.NameOf(PortProtocol.Tcp, port));
                if (!columns.Contains(entry)) columns.Add(entry);
                list = [entry];
            }
            else
            {
                hostWithoutPort = true;
                list = entries;
            }

            foreach (var entry in list)
            {
                if (!seen.Add($"{token.Host}|{entry.Protocol}|{entry.Port}")) continue;
                if (hostSeen.Add(token.Host)) hosts.Add(token.Host);
                targets.Add(new BatchTarget(token.Host, entry));
            }
        }

        string? error = null;
        if (targets.Count == 0)
            error = hostWithoutPort && entries.Count == 0
                ? "请选择端口包或填写附加端口，或把目标写成 host:port。"
                : "请输入至少一个有效目标。";
        else if (targets.Count > PortPackExpander.MaxTargets)
        {
            error = $"测试项过多（{targets.Count} 项），单次最多 {PortPackExpander.MaxTargets} 项。请减少主机或端口。";
            targets = [];
        }
        var used = targets.Select(t => t.Entry).ToHashSet();
        return new PortTestPlan(targets, hosts, columns.Where(used.Contains).ToList(), error);
    }
}
