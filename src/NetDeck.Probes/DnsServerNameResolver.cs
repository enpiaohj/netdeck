using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Probes;

/// <summary>只用指定服务器解析目标；DNS 查询与目标连接各按地址族选择源地址。</summary>
public sealed class DnsServerNameResolver : INameResolver
{
    private readonly IPEndPoint _endpoint;
    private readonly Func<AddressFamily, (IPAddress? Source, string? Error)> _resolveSource;
    private readonly TimeSpan _timeout;

    public DnsServerNameResolver(IPAddress server, Func<AddressFamily, (IPAddress? Source, string? Error)> resolveSource,
        TimeSpan timeout) : this(new IPEndPoint(server, 53), resolveSource, timeout) { }

    internal DnsServerNameResolver(IPEndPoint endpoint, Func<AddressFamily, (IPAddress? Source, string? Error)> resolveSource,
        TimeSpan timeout)
    {
        _endpoint = endpoint;
        _resolveSource = resolveSource;
        _timeout = timeout;
    }

    public static bool TryParseServer(string input, out IPAddress? server)
    {
        input = input.Trim();
        server = null;
        if (input.Length == 0) return true;
        if (!IPAddress.TryParse(input, out var address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != input) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.IsIPv6Multicast
            || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] is >= 224 and <= 239))
            return false;
        server = address;
        return true;
    }

    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out var literal)) return [literal];

        string query;
        try { query = new IdnMapping().GetAscii(host); }
        catch (ArgumentException ex) { throw Failure(host, "请填写有效的主机名或完整域名。", ex); }

        var (source, error) = _resolveSource(_endpoint.AddressFamily);
        if (error is not null) throw Failure(host, error);

        var queries = new List<Task<DnsQueryResult>>(2);
        if (CanConnect(AddressFamily.InterNetwork))
            queries.Add(DnsQueryClient.QueryAsync(_endpoint, query, DnsRecordType.A, source, _timeout, ct));
        if (CanConnect(AddressFamily.InterNetworkV6))
            queries.Add(DnsQueryClient.QueryAsync(_endpoint, query, DnsRecordType.AAAA, source, _timeout, ct));
        var results = await Task.WhenAll(queries).ConfigureAwait(false);
        var addresses = results.Where(result => result.Status == DnsQueryStatus.Success)
            .SelectMany(result => result.Addresses).Select(IPAddress.Parse).Distinct().ToArray();
        if (addresses.Length > 0) return addresses;

        var details = string.Join(" ", results.Select(r => r.Detail).Distinct());
        throw Failure(host, $"{details} 请检查 DNS 服务器、源网卡和完整域名。");
    }

    private bool CanConnect(AddressFamily family) => _endpoint.AddressFamily == family || _resolveSource(family).Error is null;

    private ProbeNameResolutionException Failure(string host, string detail, Exception? inner = null) =>
        new(host, inner ?? new InvalidOperationException(detail), $"DNS {_endpoint.Address} 无法解析“{host}”。{detail}");
}
