using System.Formats.Asn1;
using System.Net;
using System.Net.Sockets;
using NetDeck.Listener;
using NetDeck.Probes;
using NetDeck.Windows;

namespace NetDeck.Domain.Tests;

public sealed class PortListenerTests
{
    [Fact]
    public async Task TCP接收与占用端口并存_停止后释放UDP端口()
    {
        using var occupied = Bind(ProtocolType.Tcp);
        occupied.Listen();
        var tcp = new ListenerPort(ProtocolType.Tcp, FreePort(ProtocolType.Tcp));
        var udp = new ListenerPort(ProtocolType.Udp, FreePort(ProtocolType.Udp));
        var conflict = new ListenerPort(ProtocolType.Tcp, Port(occupied));
        var session = new PortListenerSession(IPAddress.Loopback, [tcp, udp, conflict], [], TimeSpan.FromSeconds(10));
        try
        {
            var states = session.GetStatuses().ToDictionary(x => x.Port);
            Assert.Equal(ListenerState.Listening, states[tcp].State);
            Assert.True(states[conflict].Error is SocketError.AddressAlreadyInUse or SocketError.AccessDenied);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, tcp.Number).WaitAsync(TimeSpan.FromSeconds(3));
            using var sender = new UdpClient();
            await sender.SendAsync(new byte[] { 10, 20 }, new IPEndPoint(IPAddress.Loopback, udp.Number));
            await WaitForArrivals(session, 2);
            var events = session.GetArrivals().Recent;
            Assert.Contains(events, x => x.Port == tcp && x.Outcome == ArrivalOutcome.Accepted);
            Assert.Contains(events, x => x.Port == udp && x.Outcome == ArrivalOutcome.Recorded);

            session.ClearArrivals();
            Assert.Equal(0L, session.GetArrivals().Count);
            Assert.Empty(session.GetArrivals().Recent);
            Assert.Contains(session.GetStatuses(), x => x.Port == tcp && x.State == ListenerState.Listening);
            await sender.SendAsync(new byte[] { 30, 40 }, new IPEndPoint(IPAddress.Loopback, udp.Number));
            await WaitForArrivals(session, 1);
            Assert.Equal(udp, Assert.Single(session.GetArrivals().Recent).Port);
        }
        finally
        {
            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }

        using var reopened = Bind(ProtocolType.Udp, udp.Number);
        Assert.False(session.Expired);
    }

    [Fact]
    public async Task UDP按对端地址筛选_到时自动停止()
    {
        var udp = new ListenerPort(ProtocolType.Udp, FreePort(ProtocolType.Udp));
        var session = new PortListenerSession(IPAddress.Loopback, [udp], [IPAddress.Parse("127.0.0.2")], TimeSpan.FromSeconds(2));
        try
        {
            using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await sender.SendAsync(new byte[] { 10, 20 }, new IPEndPoint(IPAddress.Loopback, udp.Number));
            await WaitForArrivals(session, 1);
            var entry = Assert.Single(session.GetArrivals().Recent);
            Assert.Equal(ArrivalOutcome.PeerDenied, entry.Outcome);
            Assert.Equal(IPAddress.Loopback, entry.Peer);
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(session.Expired);
            Assert.Equal(ListenerState.Stopped, Assert.Single(session.GetStatuses()).State);
            using var reopened = Bind(ProtocolType.Udp, udp.Number);
        }
        finally
        {
            session.Stop();
        }
    }

    [Fact]
    public void IPv6监听端口表报告当前进程()
    {
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        socket.Listen();
        Assert.Contains(TcpTableReader.GetIpv6Listeners(tcp: true), e => e.LocalAddress == "::1"
            && e.LocalPort == Port(socket) && e.Pid == Environment.ProcessId);
    }

    [Fact]
    public void DNS与NTP只返回同等长度的诊断应答()
    {
        var query = Convert.FromHexString("121201000001000000000000076578616D706C6504746573740000010001");
        var dns = Assert.IsType<byte[]>(DiagnosticUdpReply.Create(53, query));
        Assert.Equal(query.Length, dns.Length);
        Assert.Equal(query[..2], dns[..2]);
        Assert.Equal(5, dns[3]); // REFUSED
        Assert.Null(DiagnosticUdpReply.Create(53, dns));
        Assert.Null(DiagnosticUdpReply.Create(53, query[..^1]));
        Assert.Null(DiagnosticUdpReply.Create(54, query));

        var ntp = NtpWire.BuildClientRequest();
        Assert.Equal(0x23, ntp[0]);
        Assert.Contains(ntp[40..48], octet => octet != 0);
        var reply = Assert.IsType<byte[]>(DiagnosticUdpReply.Create(123, ntp));
        Assert.Equal(ntp.Length, reply.Length);
        Assert.Equal("DENY"u8.ToArray(), reply[12..16]);
        Assert.Equal(ntp[40..48], reply[24..32]);
        Assert.Null(DiagnosticUdpReply.Create(123, reply));
    }

    [Fact]
    public void Cldap搜索只返回诊断结束消息_保留消息编号()
    {
        var request = Convert.FromHexString("301C020107631704000A01000A01000201000201000101008702636E3000");
        var reply = Assert.IsType<byte[]>(DiagnosticUdpReply.Create(389, request));
        Assert.True(reply.Length <= request.Length);
        Assert.Equal(Convert.FromHexString("300C02010765070A013504000400"), reply);
        Assert.Null(DiagnosticUdpReply.Create(389, request[..^1]));
    }

    [Fact]
    public void Kerberos请求只返回不超过请求长度的通用错误()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 10, true)))
        using (writer.PushSequence())
        {
            WriteInt(1, 5);
            WriteInt(2, 10);
            using (writer.PushSequence(Context(4)))
            using (writer.PushSequence())
            {
                using (writer.PushSequence(Context(0))) writer.WriteBitString(new byte[4]);
                using (writer.PushSequence(Context(2)))
                    writer.WriteEncodedValue(Convert.FromHexString("1B10434F52502E4558414D504C452E434F4D"));
                using (writer.PushSequence(Context(5))) writer.WriteGeneralizedTime(DateTimeOffset.UnixEpoch, true);
                WriteInt(7, 12345);
                using (writer.PushSequence(Context(8)))
                using (writer.PushSequence())
                    for (var i = 17; i <= 20; i++) writer.WriteInteger(i);
            }
        }
        var request = writer.Encode();
        var reply = Assert.IsType<byte[]>(DiagnosticUdpReply.Create(88, request));
        Assert.True(reply.Length <= request.Length);
        var contents = new AsnReader(reply, AsnEncodingRules.DER).ReadSequence(new Asn1Tag(TagClass.Application, 30, true))
            .ReadSequence();
        Assert.Equal(5, (int)contents.ReadSequence(Context(0)).ReadInteger());
        Assert.Equal(30, (int)contents.ReadSequence(Context(1)).ReadInteger());
        Assert.Null(DiagnosticUdpReply.Create(88, request[..^1]));
        return;

        void WriteInt(int number, int value)
        {
            using (writer.PushSequence(Context(number))) writer.WriteInteger(value);
        }
    }

    private static Asn1Tag Context(int number) => new(TagClass.ContextSpecific, number, true);

    private static async Task WaitForArrivals(PortListenerSession session, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (session.GetArrivals().Count < expected) await Task.Delay(10, timeout.Token);
    }

    private static int FreePort(ProtocolType protocol)
    {
        using var socket = Bind(protocol);
        return Port(socket);
    }

    private static int Port(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;

    private static Socket Bind(ProtocolType protocol, int port = 0)
    {
        var socket = new Socket(AddressFamily.InterNetwork, protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
