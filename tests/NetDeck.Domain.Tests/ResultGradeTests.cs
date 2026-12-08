using NetDeck.Application;
using NetDeck.Domain;

namespace NetDeck.Domain.Tests;

public class ResultGradeTests
{
    [Theory]
    [InlineData(TransportOutcome.Success, ProtocolOutcome.Success, ResultGrade.Usable)]
    [InlineData(TransportOutcome.Success, ProtocolOutcome.NotExecuted, ResultGrade.Connectable)]
    [InlineData(TransportOutcome.Success, ProtocolOutcome.NotSupported, ResultGrade.Connectable)]
    [InlineData(TransportOutcome.Timeout, ProtocolOutcome.NotSupported, ResultGrade.Unconfirmed)]
    [InlineData(TransportOutcome.Refused, ProtocolOutcome.NotExecuted, ResultGrade.Fail)]
    [InlineData(TransportOutcome.Timeout, ProtocolOutcome.NotExecuted, ResultGrade.Unconfirmed)]
    [InlineData(TransportOutcome.NameResolutionFailed, ProtocolOutcome.NotExecuted, ResultGrade.Fail)]
    [InlineData(TransportOutcome.NotExecuted, ProtocolOutcome.NotExecuted, ResultGrade.NotChecked)]
    public void 分级遵守端口可连不等于服务可用(TransportOutcome t, ProtocolOutcome p, ResultGrade expected) =>
        Assert.Equal(expected, ResultGrading.Of(t, p));

    [Fact]
    public void 传输层成功但协议未支持只能是可连接() =>
        Assert.Equal(ResultGrade.Connectable, ResultGrading.Of(ConclusionLevel.Pass, ProtocolOutcome.NotSupported));

    [Theory]
    [InlineData(ResultGrade.Usable, false)]
    [InlineData(ResultGrade.Connectable, false)]
    [InlineData(ResultGrade.Warning, true)]
    [InlineData(ResultGrade.Unconfirmed, true)]
    [InlineData(ResultGrade.NotChecked, true)]
    public void 需要关注的等级(ResultGrade grade, bool expected) =>
        Assert.Equal(expected, ResultGrading.NeedsAttention(grade));

    [Fact]
    public void 无应答的建议不推断为防火墙阻断()
    {
        var text = ResultGrading.NextStep(TransportOutcome.Timeout, ProtocolOutcome.NotExecuted);
        Assert.Contains("原因未确认", text);
        Assert.DoesNotContain("防火墙", text);
    }

    [Theory]
    [InlineData(PortProtocol.Tcp, 445, true, ProbeType.Smb)]
    [InlineData(PortProtocol.Tcp, 445, false, ProbeType.TcpConnect)]
    [InlineData(PortProtocol.Tcp, 389, true, ProbeType.TcpConnect)]   // LDAP 无法绑定源网卡，不做协议检查
    [InlineData(PortProtocol.Tcp, 443, true, ProbeType.Tls)]
    [InlineData(PortProtocol.Tcp, 88, false, ProbeType.TcpConnect)]
    [InlineData(PortProtocol.Tcp, 464, true, ProbeType.TcpConnect)]
    [InlineData(PortProtocol.Udp, 88, true, ProbeType.UdpDatagram)]
    [InlineData(PortProtocol.Udp, 389, true, ProbeType.UdpDatagram)]
    [InlineData(PortProtocol.Udp, 464, true, ProbeType.UdpDatagram)]
    [InlineData(PortProtocol.Udp, 123, false, ProbeType.UdpDatagram)]
    [InlineData(PortProtocol.Udp, 123, true, ProbeType.Ntp)]
    [InlineData(PortProtocol.Udp, 53, true, ProbeType.UdpDatagram)]
    public void 端口对应的检查类型(PortProtocol proto, int port, bool verify, ProbeType expected) =>
        Assert.Equal(expected, PortCheckSession.ProbeTypeFor(new PortEntry(proto, port, ""), verify));

    [Fact]
    public void 协议检查名称与检查类型一致()
    {
        foreach (var port in new[] { 22, 25, 80, 443, 445, 636, 1433, 3389, 5985, 5986, 8443, 389, 88, 135 })
        {
            var entry = new PortEntry(PortProtocol.Tcp, port, "");
            var hasCheck = PortCheckSession.ProtocolCheckName(entry) is not null;
            Assert.Equal(hasCheck, PortCheckSession.ProbeTypeFor(entry, true) != ProbeType.TcpConnect);
        }
    }
}
