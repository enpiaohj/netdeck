using System.Net;
using System.Net.Sockets;
using NetDeck.Listener;
using NetDeck.Windows;

namespace NetDeck.Desktop.Services;

/// <summary>防火墙规则快照只作为配置证据，连入记录用于确认实际到达。</summary>
internal static class ListenerFirewall
{
    private const int RuleLimit = 500;

    public static async Task<string> DescribeAsync(IPAddress address, ListenerPort[] ports, string program,
        CancellationToken token)
    {
        var rules = await FirewallReader.CollectInboundRulesAsync(RuleLimit + 1, token).ConfigureAwait(false);
        if (rules.Count > RuleLimit)
            return "入站规则过多，无法完整核对。请在 Windows 防火墙中检查当前网络配置；对端可能无法连入。";

        var relevant = rules.Where(r => r.Enabled && MatchesProgram(r.Program, program)
            && ContainsAddress(r.LocalAddresses, address)).ToArray();
        var allow = relevant.Where(r => r.Action.Equals("Allow", StringComparison.OrdinalIgnoreCase)
            && IsAny(r.Service) && IsAny(r.RemotePorts)).ToArray();
        var missing = ports.Count(p => !allow.Any(r => MatchesPort(r, p)));
        if (missing > 0)
            return $"未找到覆盖 {missing} 个监听端口的入站放行规则。对端可能无法连入，请核对 Windows 防火墙设置。";

        return "已找到对应的入站放行规则。实际可达性受网络配置文件、对端范围及阻止规则影响，以连入记录为准。";
    }

    public static string BuildCommands(IPAddress address, IEnumerable<ListenerPort> ports,
        IReadOnlyList<IPAddress> peers, string program) => string.Join(Environment.NewLine,
        ports.GroupBy(p => p.Protocol).Select(group =>
            $"New-NetFirewallRule -DisplayName {Quote($"NetDeck 端口监听 {group.Key}")} -Direction Inbound -Action Allow"
            + $" -Program {Quote(program)} -Protocol {group.Key} -LocalAddress {Quote(address.ToString())}"
            + $" -LocalPort {string.Join(',', group.Select(p => p.Number))}"
            + (peers.Count == 0 ? "" : $" -RemoteAddress {string.Join(',', peers.Select(p => Quote(p.ToString())))}")));

    private static bool MatchesProgram(string configured, string program) => IsAny(configured)
        || (program.Length > 0 && Environment.ExpandEnvironmentVariables(configured.Trim('"'))
            .Equals(program, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAddress(string addresses, IPAddress address) => IsAny(addresses)
        || addresses.Split(',', StringSplitOptions.TrimEntries).Any(text => IPAddress.TryParse(text, out var ip) && ip.Equals(address));

    private static bool MatchesPort(FirewallRuleInfo rule, ListenerPort port)
    {
        if (!IsAny(rule.Protocol) && !rule.Protocol.Equals(port.Protocol.ToString(), StringComparison.OrdinalIgnoreCase)
            && rule.Protocol != ((int)port.Protocol).ToString(System.Globalization.CultureInfo.InvariantCulture)) return false;
        return IsAny(rule.LocalPorts) || rule.LocalPorts.Split(',', StringSplitOptions.TrimEntries).Any(text =>
        {
            var bounds = text.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(bounds[0], out var start)) return false;
            return bounds.Length == 1 ? port.Number == start
                : int.TryParse(bounds[1], out var end) && port.Number >= start && port.Number <= end;
        });
    }

    private static bool IsAny(string value) => value.Length == 0 || value.Equals("Any", StringComparison.OrdinalIgnoreCase);
    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}
