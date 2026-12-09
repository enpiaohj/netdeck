using System.Net;
using System.Net.Sockets;
using NetDeck.Application;

namespace NetDeck.Domain.Tests;

public class ProbeEndpointSelectionTests
{
    [Fact]
    public void SkipsAddressesWithoutMatchingSourceAndPreservesResolverOrder()
    {
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var ipv4 = IPAddress.Parse("192.0.2.1");
        var source = IPAddress.Parse("192.0.2.10");
        var selected = ProbeEndpointSelection.Select([ipv6, ipv4, IPAddress.Parse("192.0.2.2")],
            family => family == AddressFamily.InterNetwork ? (source, null) : (null, "网卡没有 IPv6 地址。"));

        Assert.Equal(ipv4, selected.Target);
        Assert.Equal(source, selected.Source);
        Assert.Null(selected.Error);
    }

    [Fact]
    public void ReportsSourceMismatchWhenNoCompatibleAddressExists()
    {
        var selected = ProbeEndpointSelection.Select([IPAddress.IPv6Loopback],
            _ => (null, "网卡没有 IPv6 地址。"));

        Assert.Null(selected.Target);
        Assert.Null(selected.Source);
        Assert.Equal("网卡没有 IPv6 地址。", selected.Error);
    }
}
