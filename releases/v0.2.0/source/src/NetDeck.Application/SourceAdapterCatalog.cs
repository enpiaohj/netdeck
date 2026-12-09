using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NetDeck.Application;

/// <summary>网卡大类：用于选择默认源网卡（有线优先于无线，其余如 VPN/隧道最后）。</summary>
public enum SourceAdapterKind
{
    Ethernet,
    Wireless,
    Other,
}

/// <summary>可选作为测试源的网卡及其可用于绑定的地址（多网卡/VPN 环境下由用户选择出包网卡）。</summary>
public sealed record SourceAdapterOption(
    string Name,
    IReadOnlyList<IPAddress> Addresses,
    bool HasDefaultGateway = false,
    SourceAdapterKind Kind = SourceAdapterKind.Other,
    bool IsAddressSpecific = false)
{
    /// <summary>下拉框显示：网卡名 + 首个 IPv4（无 IPv4 时用首个地址）；带默认网关的网卡加注。按地址拆分的选项，名称已含地址。</summary>
    public string Display
    {
        get
        {
            string text;
            if (IsAddressSpecific) text = Name;
            else
            {
                var shown = Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? Addresses.FirstOrDefault();
                text = shown is null ? Name : $"{Name}（{shown}）";
            }
            return HasDefaultGateway ? text + " · 默认网关" : text;
        }
    }

    /// <summary>取指定协议族的可绑定地址；该网卡没有此协议族的可用地址则返回 null。</summary>
    public IPAddress? PickFor(AddressFamily family) =>
        Addresses.FirstOrDefault(a => a.AddressFamily == family);
}

/// <summary>枚举可作为测试源的网卡。仅纳入在线、非回环、且有可用单播地址的网卡。</summary>
public static class SourceAdapterCatalog
{
    public static IReadOnlyList<SourceAdapterOption> List()
    {
        var result = new List<SourceAdapterOption>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (nic.OperationalStatus != OperationalStatus.Up) continue;

            var props = nic.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g =>
                !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
            var gateways = props.GatewayAddresses.Select(g => g.Address)
                .Where(g => !g.Equals(IPAddress.Any) && !g.Equals(IPAddress.IPv6Any)).ToList();
            var entries = props.UnicastAddresses.Select(a => (a.Address, (IPAddress?)a.IPv4Mask)).ToList();
            result.AddRange(CreateForAdapter(nic.Name, entries, gateways, KindOf(nic.NetworkInterfaceType)));
        }
        return Order(result);
    }

    /// <summary>由网卡名与其地址构造选项（纯函数，便于测试）；没有可用地址返回 null。</summary>
    public static SourceAdapterOption? Create(
        string name, IEnumerable<IPAddress> addresses,
        bool hasDefaultGateway = false, SourceAdapterKind kind = SourceAdapterKind.Other)
    {
        var usable = addresses.Where(IsUsableSource).ToList();
        return usable.Count == 0 ? null : new SourceAdapterOption(name, usable, hasDefaultGateway, kind);
    }

    /// <summary>
    /// 由一张网卡的全部地址构造选项。网卡只有一个可用 IPv4 时保持一项；
    /// 有多个 IPv4（例如一个带网关、一个不带）时按地址拆成多项，名称为“网卡名（IP）”，
    /// 各自按“网关与该地址是否同一子网”判断是否带默认网关。IPv6 地址归入第一项。
    /// </summary>
    public static IReadOnlyList<SourceAdapterOption> CreateForAdapter(
        string name, IReadOnlyList<(IPAddress Address, IPAddress? Mask)> entries,
        IReadOnlyList<IPAddress> gateways, SourceAdapterKind kind = SourceAdapterKind.Other)
    {
        var usable = entries.Where(e => IsUsableSource(e.Address)).ToList();
        var v4 = usable.Where(e => e.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
        if (v4.Count <= 1)
        {
            var single = Create(name, usable.Select(e => e.Address), gateways.Count > 0, kind);
            return single is null ? [] : [single];
        }

        var v6 = usable.Where(e => e.Address.AddressFamily != AddressFamily.InterNetwork).Select(e => e.Address).ToList();
        var result = new List<SourceAdapterOption>();
        for (var i = 0; i < v4.Count; i++)
        {
            var (address, mask) = v4[i];
            var onLink = gateways.Any(g => g.AddressFamily == AddressFamily.InterNetwork && SameSubnet(address, g, mask));
            List<IPAddress> addresses = [address];
            if (i == 0) addresses.AddRange(v6);
            result.Add(new SourceAdapterOption($"{name}（{address}）", addresses, onLink, kind, IsAddressSpecific: true));
        }
        return result;
    }

    private static bool SameSubnet(IPAddress a, IPAddress b, IPAddress? mask)
    {
        if (mask is null) return false;
        var x = a.GetAddressBytes(); var y = b.GetAddressBytes(); var m = mask.GetAddressBytes();
        for (var i = 0; i < 4; i++)
            if ((x[i] & m[i]) != (y[i] & m[i])) return false;
        return true;
    }

    /// <summary>排序：带默认网关优先，其次有线 → 无线 → 其他；同级保持系统枚举顺序（稳定排序）。</summary>
    public static IReadOnlyList<SourceAdapterOption> Order(IEnumerable<SourceAdapterOption> options) =>
        [.. options.OrderByDescending(o => o.HasDefaultGateway).ThenBy(o => (int)o.Kind)];

    /// <summary>
    /// 默认源网卡：带默认网关的以太网卡；没有则依次退到带网关的无线/其他网卡，
    /// 再没有则取第一个可用网卡；无任何可用网卡返回 null。
    /// </summary>
    public static SourceAdapterOption? PickDefault(IEnumerable<SourceAdapterOption> options) =>
        Order(options).FirstOrDefault();

    public static SourceAdapterKind KindOf(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit
            or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.GigabitEthernet => SourceAdapterKind.Ethernet,
        NetworkInterfaceType.Wireless80211 => SourceAdapterKind.Wireless,
        _ => SourceAdapterKind.Other,
    };

    /// <summary>排除回环、IPv4 自动私有地址（169.254/16，无 DHCP 时的自分配）与 IPv6 链路本地地址。</summary>
    public static bool IsUsableSource(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !address.IsIPv6LinkLocal;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 169 && b[1] == 254);
        }
        return false;
    }
}
