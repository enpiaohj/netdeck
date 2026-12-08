using System.Net;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Application;

/// <summary>多台 DNS 服务器对同一查询的对比结果。</summary>
public sealed record DnsComparison(
    string QueryName,
    DnsRecordType QueryType,
    IReadOnlyList<DnsQueryResult> Results)
{
    /// <summary>成功应答的服务器返回的地址集合是否不一致（NXDOMAIN 等不计入比较）。</summary>
    public bool Inconsistent =>
        Results.Where(r => r.Status == DnsQueryStatus.Success)
            .Select(r => r.AddressKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() > 1;

    /// <summary>一致时的地址集合（没有两台以上成功应答时为 null）。</summary>
    public string? CommonAddresses
    {
        get
        {
            var keys = Results.Where(r => r.Status == DnsQueryStatus.Success)
                .Select(r => r.AddressKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return keys.Count == 1 ? keys[0] : null;
        }
    }

    public string Summary
    {
        get
        {
            var ok = Results.Count(r => r.Status == DnsQueryStatus.Success);
            if (ok == 0) return "没有服务器返回地址记录。";
            return Inconsistent
                ? $"{Results.Count} 台服务器中 {ok} 台返回结果，地址集合不一致。"
                : $"{Results.Count} 台服务器中 {ok} 台返回结果，地址集合一致。";
        }
    }
}

/// <summary>向多台 DNS 服务器并发查询同一名称，比较返回的地址集合（方案 v1.2 第 6 节）。</summary>
public static class DnsCompareService
{
    /// <summary>并发查询数上限，避免一次发出过多报文。</summary>
    public const int MaxConcurrency = 4;

    public static async Task<DnsComparison> CompareAsync(
        IReadOnlyList<IPAddress> servers, string queryName, DnsRecordType type,
        string? sourceAdapterName = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (servers.Count == 0) throw new ArgumentException("至少需要一台 DNS 服务器。", nameof(servers));
        if (string.IsNullOrWhiteSpace(queryName)) throw new ArgumentException("请填写要查询的名称。", nameof(queryName));

        var to = timeout ?? TimeSpan.FromSeconds(3);
        // 每台服务器按其协议族取所选网卡的地址绑定源（IPv4 / IPv6 可混用）
        var adapter = sourceAdapterName is null
            ? null
            : SourceAdapterCatalog.List().FirstOrDefault(a => a.Name == sourceAdapterName);
        using var gate = new SemaphoreSlim(MaxConcurrency);
        var tasks = servers.Select(async server =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var source = adapter?.PickFor(server.AddressFamily);
                return await DnsQueryClient.QueryAsync(server, queryName.Trim(), type, source, to, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new DnsComparison(queryName.Trim(), type, results);
    }

    /// <summary>解析用户输入的服务器列表（逗号、分号、空白换行分隔）。返回有效地址与无效项。</summary>
    public static (IReadOnlyList<IPAddress> Servers, IReadOnlyList<string> Invalid) ParseServers(string text)
    {
        var servers = new List<IPAddress>();
        var invalid = new List<string>();
        foreach (var token in text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IPAddress.TryParse(token.Trim(), out var ip)) servers.Add(ip);
            else invalid.Add(token.Trim());
        }
        return (servers.Distinct().ToList(), invalid);
    }
}
