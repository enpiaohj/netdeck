using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Probes;

/// <summary>DNS 查询结果（多服务器对比用；保留 RCODE、地址集合与耗时）。</summary>
public enum DnsQueryStatus
{
    /// <summary>收到 NOERROR 响应，且答案中有地址记录。</summary>
    Success,

    /// <summary>收到 NXDOMAIN：服务器可响应，名称不存在。</summary>
    NameError,

    /// <summary>收到 SERVFAIL / REFUSED 等其他错误码。</summary>
    ServerError,

    /// <summary>超时未收到响应。</summary>
    Timeout,

    /// <summary>传输层失败（ICMP 不可达、拒绝等）。</summary>
    TransportError,

    /// <summary>响应无法解析或报文异常。</summary>
    ProtocolError,
}

public sealed record DnsQueryResult(
    string Server,
    DnsQueryStatus Status,
    IReadOnlyList<string> Addresses,
    int? ElapsedMs,
    string Rcode,
    string Detail)
{
    /// <summary>地址集合的稳定文本（排序后拼接），用于比较不同服务器是否返回相同结果。</summary>
    public string AddressKey => string.Join(",", Addresses.Order(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// 直接向指定 DNS 服务器发送查询。用于“多 DNS 服务器对比”，
/// 与 DNS 探针共用 DnsWire 报文构造与解析。
/// </summary>
public static class DnsQueryClient
{
    public static Task<DnsQueryResult> QueryAsync(
        IPAddress server, string queryName, DnsRecordType type, IPAddress? source, TimeSpan timeout, CancellationToken ct = default) =>
        QueryAsync(new IPEndPoint(server, 53), queryName, type, source, timeout, ct);

    internal static async Task<DnsQueryResult> QueryAsync(
        IPEndPoint endpoint, string queryName, DnsRecordType type, IPAddress? source, TimeSpan timeout, CancellationToken ct)
    {
        var server = endpoint.Address.ToString();
        var sw = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var retryTcp = false;
        try
        {
            var (message, txId) = DnsWire.BuildQuery(queryName, type);
            var response = await DnsTransport.QueryUdpAsync(endpoint, message, txId, timeout, source, deadline.Token, skipTruncatedRecords: true)
                .ConfigureAwait(false);
            // UDP 截断时按标准改用 TCP 重试
            if (response.Truncated)
            {
                retryTcp = true;
                response = await DnsTransport.QueryTcpAsync(endpoint, message, txId, timeout, source, deadline.Token)
                    .ConfigureAwait(false);
            }
            sw.Stop();

            var records = MatchingAnswers(response, queryName, type);
            var addresses = records.Where(r => r.Type is DnsRecordType.A or DnsRecordType.AAAA)
                .SelectMany(r => r.Values).Distinct().ToArray();
            var status = response.Rcode switch
            {
                DnsRcode.NoError when records.Count > 0 => DnsQueryStatus.Success,
                DnsRcode.NoError => DnsQueryStatus.ServerError,
                DnsRcode.NameError => DnsQueryStatus.NameError,
                _ => DnsQueryStatus.ServerError,
            };
            var detail = status switch
            {
                DnsQueryStatus.NameError => "服务器返回 NXDOMAIN（在该服务器的解析视图中名称不存在）。",
                DnsQueryStatus.ServerError when response.Rcode == DnsRcode.NoError => type is DnsRecordType.A or DnsRecordType.AAAA
                    ? $"服务器返回 NOERROR，但没有地址记录（{type}）。" : $"服务器返回 NOERROR，但没有 {type} 记录。",
                DnsQueryStatus.ServerError => $"服务器返回 {DnsResponse.RcodeText(response.Rcode)}。",
                _ => $"收到 {records.Count} 条 {type} 记录。",
            };
            return new DnsQueryResult(server.ToString(), status, addresses,
                (int)sw.Elapsed.TotalMilliseconds, DnsResponse.RcodeText(response.Rcode), detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new DnsQueryResult(server.ToString(), DnsQueryStatus.Timeout, [], (int)sw.Elapsed.TotalMilliseconds,
                "—", retryTcp ? "收到 UDP 截断应答，但 TCP 未在时限内返回完整应答。"
                    : $"{timeout.TotalSeconds:0.#} 秒内未收到 DNS 应答。");
        }
        catch (SocketException ex)
        {
            sw.Stop();
            return new DnsQueryResult(server.ToString(), DnsQueryStatus.TransportError, [],
                (int)sw.Elapsed.TotalMilliseconds, "—", retryTcp
                    ? $"收到 UDP 截断应答，但 TCP 查询未完成（{ex.SocketErrorCode}）。"
                    : $"向 {endpoint} 查询时发生传输错误（{ex.SocketErrorCode}）。");
        }
        catch (DnsWireFormatException ex)
        {
            sw.Stop();
            return new DnsQueryResult(server.ToString(), DnsQueryStatus.ProtocolError, [],
                (int)sw.Elapsed.TotalMilliseconds, "—", $"响应无法解析：{ex.Message}");
        }
    }

    internal static IReadOnlyList<DnsRecord> MatchingAnswers(DnsResponse response, string name, DnsRecordType type)
    {
        name = name.TrimEnd('.');
        var comparison = StringComparison.OrdinalIgnoreCase;
        if (response.Opcode != 0 || response.Truncated || response.Questions is not [var question]
            || question.Type != type || !question.Name.Equals(name, comparison))
            throw new DnsWireFormatException("应答与查询的名称或类型不一致");
        if (response.Rcode != DnsRcode.NoError) return [];

        // 只接受所查询名称及其 CNAME 链上的答案，附加段的地址不能作为连接目标。
        var records = response.Answers.Take(response.AnswerRecordCount).ToLookup(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (seen.Add(name))
        {
            var matches = records[name].Where(r => r.Type == type).ToArray();
            if (matches.Length > 0) return matches;
            if (records[name].FirstOrDefault(r => r.Type == DnsRecordType.CNAME)?.Values.FirstOrDefault() is not { } alias)
                return [];
            name = alias;
        }
        throw new DnsWireFormatException("CNAME 记录存在循环");
    }
}

/// <summary>DNS 报文收发（UDP 优先，截断时走 TCP）。DNS 探针与多服务器对比共用。</summary>
internal static class DnsTransport
{
    /// <summary>UDP 查询：发送后等待；校验事务 ID；ICMP 不可达以 SocketException 呈现。</summary>
    internal static async Task<DnsResponse> QueryUdpAsync(
        IPEndPoint endpoint, byte[] query, ushort txId, TimeSpan timeout,
        IPAddress? source, CancellationToken ct, bool skipTruncatedRecords = false)
    {
        using var udp = new UdpClient(endpoint.AddressFamily);
        if (source is not null)
        {
            udp.Client.Bind(new IPEndPoint(source, 0));
        }

        // 若取消源在等待期间触发，ReceiveAsync 需要能被唤醒
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        await udp.SendAsync(query, endpoint, timeoutCts.Token).ConfigureAwait(false);

        // Windows 行为：收到 ICMP 端口不可达时，挂起的 ReceiveAsync 抛 ConnectionReset。
        // 允许一次重收，避免真实响应在 ICMP 错误之后到达时被误判为拒绝。
        bool resetRetried = false;
        while (true)
        {
            byte[] data;
            try
            {
                var result = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                if (!result.RemoteEndPoint.Equals(endpoint)) continue;
                data = result.Buffer;
            }
            catch (SocketException ex) when (
                ex.SocketErrorCode is SocketError.ConnectionReset && !resetRetried)
            {
                resetRetried = true;
                continue;
            }

            // 事务 ID 不匹配的报文（迟到响应等）按 RFC 建议丢弃，继续等
            if (data.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(data) != txId)
                continue;

            return DnsWire.Parse(data, txId, skipTruncatedRecords);
        }
    }

    /// <summary>TCP 查询：2 字节长度前缀 + 报文（RFC 1035 4.2.2）。</summary>
    internal static async Task<DnsResponse> QueryTcpAsync(
        IPEndPoint endpoint, byte[] query, ushort txId, TimeSpan timeout,
        IPAddress? source, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        using var client = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        if (source is not null)
            client.Bind(new IPEndPoint(source, 0));

        await client.ConnectAsync(endpoint, timeoutCts.Token).ConfigureAwait(false);

        var payload = new byte[query.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)query.Length);
        query.CopyTo(payload.AsSpan(2));
        await client.SendAsync(payload, timeoutCts.Token).ConfigureAwait(false);

        var lengthBuf = new byte[2];
        await ReadFullAsync(client, lengthBuf, timeoutCts.Token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16BigEndian(lengthBuf);

        var buf = new byte[length];
        await ReadFullAsync(client, buf, timeoutCts.Token).ConfigureAwait(false);
        return DnsWire.Parse(buf, txId);
    }

    private static async Task ReadFullAsync(Socket s, byte[] buf, CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await s.ReceiveAsync(buf.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) throw new DnsWireFormatException("对端在响应完整前关闭连接");
            read += n;
        }
    }
}
