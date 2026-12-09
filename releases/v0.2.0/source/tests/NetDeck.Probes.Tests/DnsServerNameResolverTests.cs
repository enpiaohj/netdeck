using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Probes.Tests;

public class DnsServerNameResolverTests
{
    private const string Host = "dc01.corp.example.test";
    private const string Alias = "server01.corp.example.test";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly IPAddress Expected = IPAddress.Parse("192.0.2.10");

    [Theory]
    [InlineData(" ", true, null)]
    [InlineData("192.0.2.53", true, "192.0.2.53")]
    [InlineData("2001:db8::53", true, "2001:db8::53")]
    [InlineData("dns.example.test", false, null)]
    [InlineData("192.0.2.53:53", false, null)]
    [InlineData("0.0.0.0", false, null)]
    [InlineData("224.0.0.53", false, null)]
    public void 只接受单播DNS地址(string input, bool expectedValid, string? expected)
    {
        Assert.Equal(expectedValid, DnsServerNameResolver.TryParseServer(input, out var ip));
        Assert.Equal(expected, ip?.ToString());
    }

    [Fact]
    public async Task 使用指定服务器和源地址_按CNAME接受正确的地址()
    {
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var ct = new CancellationTokenSource(Timeout);
        var resolver = Resolver(dns);
        var resolving = resolver.ResolveAsync(Host, ct.Token);
        var query = await dns.ReceiveAsync(ct.Token);
        Assert.Equal(IPAddress.Loopback, query.RemoteEndPoint.Address);
        Assert.Equal(DnsRecordType.A, (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(query.Buffer.AsSpan(query.Buffer.Length - 4)));
        var response = Reply(query.Buffer, 0, [Cname(), Address(Alias, Expected)], [Address(Host, IPAddress.Parse("192.0.2.99"))]);
        await dns.SendAsync(response, query.RemoteEndPoint, ct.Token);
        Assert.Equal([Expected], await resolving);
    }

    [Theory]
    [InlineData(0, "没有地址记录")]
    [InlineData(3, "NXDOMAIN")]
    [InlineData(5, "REFUSED")]
    public async Task 无有效答案时不会退回系统解析(int rcode, string message)
    {
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var ct = new CancellationTokenSource(Timeout);
        var resolving = Resolver(dns).ResolveAsync("localhost", ct.Token);
        var query = await dns.ReceiveAsync(ct.Token);
        var response = Reply(query.Buffer, rcode, [], rcode == 0 ? [Address("localhost", Expected)] : []);
        await dns.SendAsync(response, query.RemoteEndPoint, ct.Token);
        var error = await Assert.ThrowsAsync<ProbeNameResolutionException>(() => resolving);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task UDP截断后用同一服务器的TCP重试()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        using var dns = new UdpClient((IPEndPoint)tcp.LocalEndpoint);
        using var ct = new CancellationTokenSource(Timeout);
        var resolving = Resolver(dns).ResolveAsync(Host, ct.Token);
        var query = await dns.ReceiveAsync(ct.Token);
        var truncated = Reply(query.Buffer, 0, [], []);
        truncated[2] |= 0x02;
        truncated[7] = 1;
        await dns.SendAsync(truncated, query.RemoteEndPoint, ct.Token);
        using var connection = await tcp.AcceptTcpClientAsync(ct.Token);
        var stream = connection.GetStream();
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, ct.Token);
        var message = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
        await stream.ReadExactlyAsync(message, ct.Token);
        Assert.Equal(query.Buffer, message);
        var reply = Reply(message, 0, [Address(Host, Expected)], []);
        BinaryPrimitives.WriteUInt16BigEndian(prefix, (ushort)reply.Length);
        await stream.WriteAsync(prefix, ct.Token);
        await stream.WriteAsync(reply, ct.Token);
        Assert.Equal([Expected], await resolving);
    }

    [Fact]
    public async Task 用户取消可结束等待_直接IP不需要查询()
    {
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var ct = new CancellationTokenSource(Timeout);
        var resolver = Resolver(dns);
        Assert.Equal([Expected], await resolver.ResolveAsync(Expected.ToString(), ct.Token));
        var resolving = resolver.ResolveAsync(Host, ct.Token);
        await dns.ReceiveAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolving);
    }

    [Theory]
    [InlineData(0, false, ProtocolOutcome.ServiceError)]
    [InlineData(0, true, ProtocolOutcome.Success)]
    [InlineData(3, false, ProtocolOutcome.ServiceError)]
    public async Task DNS检查只在查到匹配记录时通过(int rcode, bool hasAnswer, ProtocolOutcome expected)
    {
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var ct = new CancellationTokenSource(Timeout);
        var request = new ProbeRequest
        {
            RunId = RunId.New(), SourceAddress = IPAddress.Loopback, CancellationToken = ct.Token,
            Parameters = new ProbeParameters { ProbeType = ProbeType.Dns, RequestedTarget = Host, Timeout = Timeout },
        };
        var task = new DnsProbe().ExecuteAsync((IPEndPoint)dns.Client.LocalEndPoint!, Host, DnsRecordType.A, request);
        var query = await dns.ReceiveAsync(ct.Token);
        var reply = Reply(query.Buffer, rcode,
            hasAnswer ? [Address(Host, Expected)] : [], [Address(Host, IPAddress.Parse("192.0.2.99"))]);
        await dns.SendAsync(reply, query.RemoteEndPoint, ct.Token);
        var result = await task;
        Assert.Equal(TransportOutcome.Success, result.Transport);
        Assert.Equal(expected, result.Protocol);
        Assert.Equal(hasAnswer ? [Expected.ToString()] : [], result.ResolvedAddresses);
        Assert.Equal("A", result.Parameters.Extra["recordType"]);
        if (rcode == 3)
        {
            Assert.Equal("DNS_NXDOMAIN", result.ErrorCode);
            Assert.Contains("NXDOMAIN", result.ProtocolDetail);
        }
        else if (!hasAnswer)
        {
            Assert.Equal("DNS_NODATA", result.ErrorCode);
            Assert.Contains("另一种地址记录", ResultGrading.NextStep(result));
        }
    }

    private static DnsServerNameResolver Resolver(UdpClient dns) => new((IPEndPoint)dns.Client.LocalEndPoint!,
        family => family == AddressFamily.InterNetwork ? (IPAddress.Loopback, null) : (null, "测试仅使用 IPv4"), Timeout);

    private static (string Name, DnsRecordType Type, byte[] Data) Address(string name, IPAddress ip) =>
        (name, DnsRecordType.A, ip.GetAddressBytes());

    private static (string Name, DnsRecordType Type, byte[] Data) Cname()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        DnsWire.WriteName(writer, Alias);
        return (Host, DnsRecordType.CNAME, buffer.ToArray());
    }

    private static byte[] Reply(byte[] query, int rcode,
        (string Name, DnsRecordType Type, byte[] Data)[] answers,
        (string Name, DnsRecordType Type, byte[] Data)[] additional)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        var header = query.ToArray();
        header[2] = 0x81;
        header[3] = (byte)(0x80 | rcode);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), (ushort)answers.Length);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10), (ushort)additional.Length);
        writer.Write(header);
        foreach (var (name, type, data) in answers.Concat(additional))
        {
            DnsWire.WriteName(writer, name);
            writer.Write(new byte[] { 0, (byte)type, 0, 1, 0, 0, 0, 60, 0, (byte)data.Length });
            writer.Write(data);
        }
        return buffer.ToArray();
    }
}
