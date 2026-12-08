using System.Net;
using System.Net.Sockets;
using NetDeck.Domain;
using NetDeck.Probes;

namespace NetDeck.Probes.Tests;

public sealed class UdpTransportTests
{
    [Theory]
    [InlineData(true, TransportOutcome.Success, ResultGrade.Connectable)]
    [InlineData(false, TransportOutcome.Timeout, ResultGrade.Unconfirmed)]
    public async Task 传输层按是否收到目标端点应答判定(bool reply, TransportOutcome transport, ResultGrade grade)
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)peer.Client.LocalEndPoint!).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var probe = new UdpProbe().ExecuteAsync(IPAddress.Loopback, port,
            new UdpPayload { Bytes = [0] }, new ProbeRequest
            {
                RunId = RunId.New(),
                SourceAddress = IPAddress.Loopback,
                CancellationToken = deadline.Token,
                Parameters = new ProbeParameters
                {
                    ProbeType = ProbeType.UdpDatagram,
                    RequestedTarget = $"127.0.0.1:{port}",
                    Timeout = TimeSpan.FromSeconds(reply ? 3 : 0.25),
                    Port = port,
                },
            }, transportOnly: true);

        var packet = await peer.ReceiveAsync(deadline.Token);
        if (reply)
        {
            await peer.SendAsync(packet.Buffer.AsMemory(), packet.RemoteEndPoint, deadline.Token);
        }
        var run = await probe;
        Assert.Equal(transport, run.Transport);
        Assert.Equal(ProtocolOutcome.NotExecuted, run.Protocol);
        Assert.Equal(grade, ResultGrading.Of(run));
        Assert.Equal(IPAddress.Loopback.ToString(), run.SourceAddress);
    }

    [Theory]
    [InlineData("300C02010165070A013504000400", 1, ProtocolOutcome.ServiceError)]
    [InlineData("300C02010165070A013504000400", 2, ProtocolOutcome.ProtocolError)]
    [InlineData("300C02010165070A010004000400", 1, ProtocolOutcome.ProtocolError)]
    [InlineData("3009020101640404003000300C02010165070A010004000400", 1, ProtocolOutcome.Success)]
    [InlineData("300C02010165070A" , 1, ProtocolOutcome.ProtocolError)]
    public void Cldap按消息编号和查询结果区分成功与异常(string hex, int messageId, ProtocolOutcome expected) =>
        Assert.Equal(expected, CldapRootDse.ClassifyReply(Convert.FromHexString(hex), messageId).Outcome);
}
