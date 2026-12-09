using System.Net;
using System.Net.Sockets;

namespace NetDeck.Application;

/// <summary>从解析结果中选择所选源网卡能够使用的第一个目标地址。</summary>
public static class ProbeEndpointSelection
{
    public static (IPAddress? Target, IPAddress? Source, string? Error) Select(
        IEnumerable<IPAddress> addresses, Func<AddressFamily, (IPAddress? Source, string? Error)> resolveSource)
    {
        var families = new HashSet<AddressFamily>();
        string? firstError = null;
        foreach (var address in addresses)
        {
            if (!families.Add(address.AddressFamily)) continue;
            var (source, error) = resolveSource(address.AddressFamily);
            if (error is null) return (address, source, null);
            firstError ??= error;
        }
        return (null, null, firstError ?? "没有可用的目标地址。请核对主机名或输入目标 IP 地址。");
    }
}
