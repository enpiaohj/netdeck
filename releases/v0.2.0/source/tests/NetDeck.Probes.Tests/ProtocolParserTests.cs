using System.Buffers.Binary;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Sockets;
using NetDeck.Domain;
using NetDeck.Probes;
using Xunit;

namespace NetDeck.Probes.Tests;

public class ProtocolParserTests
{
    // ---- SSRP（SQL Browser）----

    [Fact]
    public void Ssrp_Parse_FindsNamedInstancePort()
    {
        // serverName;instance;isClustered;version;tcpPort;;
        var text = "FS01;MSSQLSERVER;No;16.0.1000.6;1433;;FS01;SQLEXPRESS;No;16.0.1000.6;54321;;";
        var (name, port, available) = SqlServerProbe.ParseSsrp(text, "SQLEXPRESS");

        Assert.Equal("SQLEXPRESS", name);
        Assert.Equal(54321, port);
        Assert.Equal(2, available.Count);
    }

    [Fact]
    public void Ssrp_Parse_DefaultInstance_ReturnsFirstWhenNoWanted()
    {
        var text = "FS01;MSSQLSERVER;No;16.0.1000.6;1433;;";
        var (name, port, _) = SqlServerProbe.ParseSsrp(text, null);

        Assert.Equal("MSSQLSERVER", name);
        Assert.Equal(1433, port);
    }

    [Fact]
    public void Ssrp_Parse_MissingInstance_ReturnsAvailableList()
    {
        var text = "FS01;MSSQLSERVER;No;16.0.1000.6;1433;;";
        var (name, port, available) = SqlServerProbe.ParseSsrp(text, "NOTTHERE");

        Assert.Null(name);
        Assert.Null(port);
        Assert.Single(available);
    }

    // ---- SMB2 NEGOTIATE ----

    [Fact]
    public void Smb_NegotiateRequest_HasValidNetBiosAndHeader()
    {
        var pkt = SmbProbe.BuildNegotiateRequest();

        // NetBIOS 长度与实际长度一致
        int len = (pkt[0] << 24) | (pkt[1] << 16) | (pkt[2] << 8) | pkt[3];
        Assert.Equal(pkt.Length - 4, len);
        // SMB2 协议标识
        Assert.Equal(0xFE, pkt[4]);
        Assert.Equal((byte)'S', pkt[5]);
        Assert.Equal((byte)'M', pkt[6]);
        Assert.Equal((byte)'B', pkt[7]);
    }

    [Fact]
    public void Smb_NegotiateResponse_ParsesStatusAndOfferedDialect()
    {
        var result = SmbProbe.ParseNegotiateResponse(SmbNegotiateResponse());

        Assert.Equal(0u, result.NtStatus);
        Assert.Equal((ushort)0x0302, result.DialectRevision);
        Assert.Equal("SMB 3.0.2", SmbProbe.DialectText(result.DialectRevision));
    }

    [Fact]
    public void Smb_NegotiateErrorResponse_ReportsFailureStatus()
    {
        var resp = SmbNegotiateResponse()[..73];
        BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(8), 0xC00000BB);
        resp.AsSpan(64).Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(64), 9);

        var result = SmbProbe.ParseNegotiateResponse(resp);

        Assert.Equal("STATUS_NOT_SUPPORTED", result.StatusText);
        Assert.Equal((ushort)0, result.DialectRevision);
    }

    [Fact]
    public void Smb_NegotiateResponse_RejectsMissingHeaderAndTruncatedBody()
    {
        Assert.Throws<InvalidOperationException>(() => SmbProbe.ParseNegotiateResponse(new byte[70]));
        Assert.Throws<InvalidOperationException>(() => SmbProbe.ParseNegotiateResponse(SmbNegotiateResponse()[..127]));
    }

    [Theory]
    [InlineData(12, 1)] // 非 NEGOTIATE
    [InlineData(16, 0)] // 缺少服务端应答标志
    [InlineData(24, 1)] // 消息编号不匹配
    [InlineData(64, 0)] // 协商响应结构大小无效
    [InlineData(68, 0x0311)] // 本次未通告的方言
    public void Smb_NegotiateResponse_RejectsUnexpectedFields(int offset, int value)
    {
        var resp = SmbNegotiateResponse();
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(offset), (ushort)value);

        Assert.Throws<InvalidOperationException>(() => SmbProbe.ParseNegotiateResponse(resp));
    }

    private static byte[] SmbNegotiateResponse()
    {
        var resp = new byte[128];
        resp[0] = 0xFE;
        "SMB"u8.CopyTo(resp.AsSpan(1));
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(16), 1); // 服务端应答
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(64), 65);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(66), 1); // 支持签名
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(68), 0x0302);
        return resp;
    }

    // ---- LDAP ----

    [Theory]
    [InlineData(0x55, false, TransportOutcome.Timeout, ProtocolOutcome.NotExecuted, ResultGrade.Unconfirmed)]
    [InlineData(0x55, true, TransportOutcome.Success, ProtocolOutcome.NoResponse, ResultGrade.Unconfirmed)]
    [InlineData(0x51, false, TransportOutcome.NotExecuted, ProtocolOutcome.NotExecuted, ResultGrade.NotChecked)]
    [InlineData(0x51, true, TransportOutcome.Success, ProtocolOutcome.NoResponse, ResultGrade.Unconfirmed)]
    [InlineData(-1, false, TransportOutcome.NotExecuted, ProtocolOutcome.NotExecuted, ResultGrade.NotChecked)]
    [InlineData(-1, true, TransportOutcome.Success, ProtocolOutcome.NoResponse, ResultGrade.Unconfirmed)]
    public void Ldap_ExceptionsRespectObservedBind(int error, bool bound, TransportOutcome transport,
        ProtocolOutcome protocol, ResultGrade grade)
    {
        var run = new ProbeRun
        {
            RunId = RunId.New(),
            Parameters = new ProbeParameters { ProbeType = ProbeType.Ldap, RequestedTarget = "127.0.0.1" },
            Transport = bound ? TransportOutcome.Success : TransportOutcome.NotExecuted,
        };
        var binding = Observation.Now("LDAP Bind 成功", "LDAP/LDAPS");
        if (bound) run.AddObservation(binding);

        new LdapProbe().RecordLdapException(run, new LdapException(error));

        Assert.Equal(transport, run.Transport);
        Assert.Equal(protocol, run.Protocol);
        Assert.Equal(grade, ResultGrading.Of(run));
        if (bound)
        {
            Assert.Contains(binding, run.Observations);
            Assert.Contains("RootDSE", run.ProtocolDetail);
        }
    }

    // ---- NTP ----

    [Fact]
    public void Ntp_ParseServerResponse_ExtractsStratumAndTime()
    {
        var pkt = new byte[48];
        pkt[0] = 0x24; // LI=0 VN=4 Mode=4(server)
        pkt[1] = 2;    // stratum 2
        // 传输时间戳：秒 = NTP epoch (2026-01-01 ≈ 3942758400 unix seconds)
        uint seconds = (uint)(1767225600 + 2208988800); // 2026-01-01 UTC 的 NTP 秒
        pkt[40] = (byte)(seconds >> 24);
        pkt[41] = (byte)(seconds >> 16);
        pkt[42] = (byte)(seconds >> 8);
        pkt[43] = (byte)seconds;

        var info = NtpWire.TryParseServerResponse(pkt);

        Assert.NotNull(info);
        Assert.Equal(4, info!.Version);
        Assert.Equal(4, info.Mode);
        Assert.Equal(2, info.Stratum);
        Assert.Equal(2026, info.ServerTimeUtc.Year);
    }

    [Fact]
    public void Ntp_ParseRejectsClientModePacket()
    {
        var pkt = new byte[48];
        pkt[0] = 0x1B; // mode 3 client
        Assert.Null(NtpWire.TryParseServerResponse(pkt));
    }

    [Theory]
    [InlineData(true, ProtocolOutcome.Success, ResultGrade.Usable)]
    [InlineData(false, ProtocolOutcome.NoResponse, ResultGrade.Unconfirmed)]
    public async Task Ntp_IgnoresLateResponseAndWaitsForCurrentRequest(bool sendCurrent, ProtocolOutcome protocol, ResultGrade grade)
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)server.Client.LocalEndPoint!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = new ProbeRequest
        {
            RunId = RunId.New(),
            SourceAddress = IPAddress.Loopback,
            CancellationToken = deadline.Token,
            Parameters = new ProbeParameters
            {
                ProbeType = ProbeType.Ntp,
                RequestedTarget = endpoint.ToString(),
                Timeout = TimeSpan.FromSeconds(sendCurrent ? 3 : 1),
                Port = endpoint.Port,
            },
        };

        var pending = new NtpProbe().ExecuteAsync(endpoint, request);
        var query = await server.ReceiveAsync(deadline.Token);
        var current = new byte[48];
        current[0] = 0x24; // NTP v4 服务端应答
        current[1] = 2;
        query.Buffer.AsSpan(40, 8).CopyTo(current.AsSpan(24, 8)); // 原始时间戳
        query.Buffer.AsSpan(40, 8).CopyTo(current.AsSpan(32, 8)); // 接收时间戳
        query.Buffer.AsSpan(40, 8).CopyTo(current.AsSpan(40, 8)); // 发送时间戳
        var late = (byte[])current.Clone();
        late[24] ^= 1; // 模拟上一轮请求的时间戳
        await server.SendAsync(late.AsMemory(), query.RemoteEndPoint, deadline.Token);
        if (sendCurrent)
            await server.SendAsync(current.AsMemory(), query.RemoteEndPoint, deadline.Token);

        var run = await pending;
        Assert.Equal(TransportOutcome.Success, run.Transport);
        Assert.Equal(protocol, run.Protocol);
        Assert.Equal(grade, ResultGrading.Of(run));
        Assert.Contains(run.Observations, o => o.Text.Contains("不匹配的 NTP 应答"));
        if (!sendCurrent)
            Assert.DoesNotContain(run.Observations, o => o.Text.Contains("估算偏差"));
    }

    // ---- RDP X.224 ----

    [Fact]
    public void Rdp_ConnectionRequest_HasValidTpkt()
    {
        var pkt = RdpProbe.BuildConnectionRequest();

        Assert.Equal(3, pkt[0]); // TPKT version
        Assert.Equal(0, pkt[1]);
        int len = (pkt[2] << 8) | pkt[3];
        Assert.Equal(pkt.Length, len);
        Assert.Equal(0xE0, pkt[5]); // X.224 CR
    }

    [Fact]
    public void Rdp_ConfirmWithNegResponse_ParsesSelectedProtocol()
    {
        // TPKT(4) + X224 CC(7) + RDP_NEG_RSP(type=2,flags=0,len=8,proto=2)
        var data = new byte[11 + 8];
        data[0] = 3;
        data[5] = 0xD0;
        data[11] = 2;  // NEG_RSP
        data[13] = 8;  // length
        data[15] = 2;  // selectedProtocol = CredSSP

        var result = RdpProbe.ParseConfirm(data);

        Assert.Equal((byte)2, result.NegType);
        Assert.Equal((byte)2, result.ProtocolSelected);
        Assert.Equal("CredSSP/NLA", result.SelectedText);
    }

    // ---- TCP/UDP 传输分类 ----

    [Fact]
    public void SocketError_Classification_MatchesAcceptanceMatrix()
    {
        Assert.Equal(TransportOutcome.Refused,
            ProbeBase.ClassifySocketError(System.Net.Sockets.SocketError.ConnectionRefused));
        Assert.Equal(TransportOutcome.Timeout,
            ProbeBase.ClassifySocketError(System.Net.Sockets.SocketError.TimedOut));
        Assert.Equal(TransportOutcome.Unreachable,
            ProbeBase.ClassifySocketError(System.Net.Sockets.SocketError.HostUnreachable));
        Assert.Equal(TransportOutcome.Refused,
            ProbeBase.ClassifySocketError(System.Net.Sockets.SocketError.ConnectionReset));
        Assert.Equal(TransportOutcome.LocalError,
            ProbeBase.ClassifySocketError(System.Net.Sockets.SocketError.AccessDenied));
    }
}
