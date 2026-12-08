using System.Net;
using System.Net.Sockets;
using System.Text;
using NetDeck.Domain;
using NetDeck.Probes;

namespace NetDeck.Probes.Tests;

public class WebProbeAccuracyTests
{
    [Fact]
    public async Task CrossHostRedirectUsesItsOwnResolvedAddress()
    {
        var firstIp = IPAddress.Loopback;
        var secondIp = IPAddress.Parse("127.0.0.2");
        using var first = Listen(firstIp);
        using var second = Listen(secondIp);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var secondPort = ((IPEndPoint)second.LocalEndpoint).Port;
        var initialResponse = ReplyOnceAsync(first,
            $"HTTP/1.1 302 Found\r\nLocation: http://second.example.test:{secondPort}/\r\nContent-Length: 0\r\n\r\n", ct.Token);
        var redirectedResponse = ReplyOnceAsync(second, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", ct.Token);
        var initial = new Uri($"http://first.example.test:{((IPEndPoint)first.LocalEndpoint).Port}/");
        var resolver = new TestResolver(new Dictionary<string, IPAddress> { ["second.example.test"] = secondIp });

        var run = await new HttpProbe(resolver).ExecuteAsync(initial, Request(ProbeType.Http, ct.Token) with
        {
            ResolvedTarget = firstIp,
        });
        await Task.WhenAll(initialResponse, redirectedResponse);

        Assert.Equal(TransportOutcome.Success, run.Transport);
        Assert.Equal(ProtocolOutcome.Success, run.Protocol);
        Assert.Equal([firstIp.ToString(), secondIp.ToString()], run.ResolvedAddresses);
        Assert.Equal(firstIp.ToString(), run.SourceAddress);
        Assert.Contains(run.Observations, observation => observation.Text.Contains("HTTP 302 重定向"));
    }

    [Fact]
    public async Task RedirectLookupFailureStillRecordsOriginalHttpResponse()
    {
        using var server = Listen(IPAddress.Loopback);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var response = ReplyOnceAsync(server,
            "HTTP/1.1 302 Found\r\nLocation: http://missing.example.test/\r\nContent-Length: 0\r\n\r\n", ct.Token);
        var uri = new Uri($"http://{server.LocalEndpoint}/");
        var resolver = new TestResolver(new Dictionary<string, IPAddress>());

        var run = await new HttpProbe(resolver).ExecuteAsync(uri, Request(ProbeType.Http, ct.Token));
        await response;

        Assert.Equal(TransportOutcome.Success, run.Transport);
        Assert.Equal(ProtocolOutcome.ServiceError, run.Protocol);
        Assert.Contains("初始服务器已返回 HTTP 响应", run.ProtocolDetail);
        Assert.Contains("missing.example.test", run.ProtocolDetail);
        Assert.Single(run.Stages);
    }

    [Theory]
    [InlineData(ProbeType.Http)]
    [InlineData(ProbeType.Tls)]
    public async Task ResponseTimeoutPreservesConnectedTcp(ProbeType type)
    {
        using var server = Listen(IPAddress.Loopback);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var request = Request(type, ct.Token);
        var testing = type == ProbeType.Http
            ? new HttpProbe().ExecuteAsync(new Uri($"http://{endpoint}/"), request)
            : new TlsProbe().ExecuteAsync(endpoint.Address, endpoint.Port, "localhost", request);
        using var accepted = await server.AcceptTcpClientAsync(ct.Token);

        var run = await testing;

        Assert.Equal(TransportOutcome.Success, run.Transport);
        Assert.Equal(ProtocolOutcome.NoResponse, run.Protocol);
        Assert.Equal(ConclusionLevel.Unconfirmed, ConclusionEvaluator.Evaluate(run).Level);
        Assert.Contains("TCP 已连接", run.ProtocolDetail);
    }

    private static TcpListener Listen(IPAddress address)
    {
        var listener = new TcpListener(address, 0);
        listener.Start();
        return listener;
    }

    private static async Task ReplyOnceAsync(TcpListener listener, string message, CancellationToken ct)
    {
        using var connection = await listener.AcceptTcpClientAsync(ct);
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(message), ct);
    }

    private static ProbeRequest Request(ProbeType type, CancellationToken ct) => new()
    {
        RunId = RunId.New(),
        SourceAddress = IPAddress.Loopback,
        CancellationToken = ct,
        Parameters = new ProbeParameters
        {
            ProbeType = type,
            RequestedTarget = "本机验证",
            Timeout = TimeSpan.FromSeconds(2),
        },
    };

    private sealed class TestResolver(IReadOnlyDictionary<string, IPAddress> addresses) : INameResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
            addresses.TryGetValue(host, out var address)
                ? Task.FromResult<IReadOnlyList<IPAddress>>([address])
                : throw new ProbeNameResolutionException(host, new InvalidOperationException());
    }
}
