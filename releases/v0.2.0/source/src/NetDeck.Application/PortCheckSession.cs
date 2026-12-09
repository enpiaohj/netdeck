using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Application;

/// <summary>
/// 一次端口检测任务：对“主机 + 端口项”逐项执行检查，同一主机只解析一次。
/// 开启“验证应用协议”时，对有协议检查的端口执行只读的最小握手（如 SMB 协商、TLS 握手），
/// 结论可达到“可用”；其余端口只做传输层检查，结论最多为“可连接”。
/// </summary>
public sealed class PortCheckSession : INameResolver
{
    private readonly RunId _runId;
    private readonly TimeSpan _timeout;
    private readonly bool _verifyProtocol;
    private readonly Func<AddressFamily, (IPAddress? Source, string? Error)> _resolveSource;
    private readonly string _label;
    private readonly IPAddress? _dnsServer;
    private readonly INameResolver _nameResolver;
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<IPAddress>>>> _dns = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="resolveSource">按地址族取得所选源网卡的地址；取不到时返回错误说明。</param>
    public PortCheckSession(
        RunId runId, TimeSpan timeout, bool verifyProtocol,
        Func<AddressFamily, (IPAddress? Source, string? Error)> resolveSource, string label = "端口测试",
        IPAddress? dnsServer = null)
    {
        _label = label;
        _runId = runId;
        _timeout = timeout;
        _verifyProtocol = verifyProtocol;
        _resolveSource = resolveSource;
        _dnsServer = dnsServer;
        _nameResolver = dnsServer is null ? SystemNameResolver.Instance : new DnsServerNameResolver(dnsServer, resolveSource, timeout);
    }

    public RunId RunId => _runId;

    Task<IReadOnlyList<IPAddress>> INameResolver.ResolveAsync(string host, CancellationToken ct) => ResolveHostAsync(host, ct);

    private Task<IReadOnlyList<IPAddress>> ResolveHostAsync(string host, CancellationToken ct) =>
        _dns.GetOrAdd(_dnsServer is null ? host : host.TrimEnd('.'), _ => new Lazy<Task<IReadOnlyList<IPAddress>>>(() =>
            _nameResolver.ResolveAsync(host, ct))).Value.WaitAsync(ct);

    /// <summary>
    /// 有只读协议检查的端口。LDAP 未列入：其检查无法绑定所选源网卡，
    /// 不能保证从所选源网卡发出（项目约定：源地址必须如实）。
    /// </summary>
    public static string? ProtocolCheckName(PortEntry entry) => entry.Protocol == PortProtocol.Udp
        ? entry.Port switch
        {
            53 => "DNS 非递归查询",
            123 => "NTP 时间请求",
            389 => "CLDAP RootDSE 查询",
            _ => null,
        }
        : entry.Port switch
        {
            22 => "SSH 版本交换",
            25 or 587 => "SMTP 问候与 EHLO",
            80 or 8080 => "HTTP 请求",
            443 or 465 or 636 or 993 or 995 or 3269 or 8443 => "TLS 握手与证书",
            445 => "SMB 协商",
            1433 => "SQL Server 预登录",
            3389 => "RDP 协商",
            5985 => "WinRM Identify",
            5986 => "WinRM Identify（HTTPS）",
            _ => null,
        };

    public static ProbeType ProbeTypeFor(PortEntry entry, bool verifyProtocol)
    {
        if (entry.Protocol == PortProtocol.Udp)
            return verifyProtocol && entry.Port == 123 ? ProbeType.Ntp : ProbeType.UdpDatagram;
        if (!verifyProtocol) return ProbeType.TcpConnect;
        return entry.Port switch
        {
            22 => ProbeType.Ssh,
            25 or 587 => ProbeType.Smtp,
            80 or 8080 => ProbeType.Http,
            443 or 465 or 636 or 993 or 995 or 3269 or 8443 => ProbeType.Tls,
            445 => ProbeType.Smb,
            1433 => ProbeType.SqlServer,
            3389 => ProbeType.Rdp,
            5985 or 5986 => ProbeType.WinRm,
            _ => ProbeType.TcpConnect,
        };
    }

    /// <summary>
    /// 执行一项检查。未能发出请求（名称无法解析、源网卡不可用、本机异常）时也返回检查项记录，
    /// 使其进入历史与报告。取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<ProbeRun> RunAsync(BatchTarget target, CancellationToken ct)
    {
        var entry = target.Entry;
        var probeType = ProbeTypeFor(entry, _verifyProtocol);
        try
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<IPAddress> addresses;
            try
            {
                addresses = IPAddress.TryParse(target.Host, out var literal)
                    ? [literal] : await ResolveHostAsync(target.Host, ct).ConfigureAwait(false);
            }
            catch (ProbeNameResolutionException ex)
            {
                return NotSent(target, probeType, TransportOutcome.NameResolutionFailed, ex.Message);
            }

            var (ip, source, sourceError) = ProbeEndpointSelection.Select(addresses, _resolveSource);

            if (ip is null)
                return NotSent(target, probeType, TransportOutcome.NotExecuted, sourceError!);

            var request = new ProbeRequest
            {
                RunId = _runId,
                SourceAddress = source,
                ResolvedTarget = ip,
                Parameters = new ProbeParameters
                {
                    ProbeType = probeType,
                    RequestedTarget = FreeRunFactory.FormatEndpoint(target.Host, entry.Port),
                    Port = entry.Port,
                    Timeout = _timeout,
                    TargetDnsServer = _dnsServer?.ToString(),
                },
                CancellationToken = ct,
            };

            var run = probeType switch
            {
                ProbeType.Ntp => await new NtpProbe().ExecuteAsync(ip, request).ConfigureAwait(false),
                ProbeType.UdpDatagram => await CheckUdpAsync(ip, entry, request).ConfigureAwait(false),
                ProbeType.Ssh => await new SshProbe().ExecuteAsync(ip, entry.Port, request).ConfigureAwait(false),
                ProbeType.Smtp => await new SmtpProbe().ExecuteAsync(ip, entry.Port, request).ConfigureAwait(false),
                ProbeType.Http => await new HttpProbe(_dnsServer is null ? null : this).ExecuteAsync(
                    new Uri($"http://{FreeRunFactory.FormatEndpoint(target.Host, entry.Port)}/"), request)
                    .ConfigureAwait(false),
                ProbeType.Tls => await new TlsProbe().ExecuteAsync(ip, entry.Port, target.Host, request)
                    .ConfigureAwait(false),
                ProbeType.Smb => await new SmbProbe().ExecuteAsync(ip, entry.Port, request).ConfigureAwait(false),
                ProbeType.SqlServer => await new SqlServerProbe().ExecuteAsync(
                    ip, null, entry.Port, null, tryLogin: false, request).ConfigureAwait(false),
                ProbeType.Rdp => await new RdpProbe().ExecuteAsync(ip, entry.Port, request).ConfigureAwait(false),
                ProbeType.WinRm => await new WinRmProbe().ExecuteAsync(ip, entry.Port, entry.Port == 5986, request)
                    .ConfigureAwait(false),
                _ => await new TcpConnectProbe().ExecuteAsync(ip, entry.Port, request).ConfigureAwait(false),
            };
            ct.ThrowIfCancellationRequested();
            if (_dnsServer is not null && !IPAddress.TryParse(target.Host, out _))
                run.AddObservation(Observation.Now($"目标名称由 DNS {_dnsServer} 解析，首个连接目标地址为 {ip}。", "DNS 解析"));
            if (_verifyProtocol && ProtocolCheckName(entry) is null)
            {
                run.Protocol = ProtocolOutcome.NotSupported;
                run.ProtocolDetail = "此端口暂未提供绑定所选源网卡的应用协议检查。";
            }
            return run;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error("端口检测异常", ex);
            return NotSent(target, probeType, TransportOutcome.LocalError, $"无法完成检测：{ex.Message}");
        }
    }

    private Task<ProbeRun> CheckUdpAsync(IPAddress ip, PortEntry entry, ProbeRequest request)
    {
        var probe = new UdpProbe();
        switch (entry.Port)
        {
            case 53:
            {
                // 只向目标发非递归查询，避免要求目标代为访问外部 DNS。
                var (query, id) = DnsWire.BuildQuery(".", DnsRecordType.NS, recursionDesired: false);
                return probe.ExecuteAsync(ip, entry.Port, new UdpPayload { Bytes = query, KnownProtocol = KnownUdpProtocol.Dns },
                    request, transportOnly: !_verifyProtocol, classifyResponse: reply => ClassifyDnsReply(reply, id));
            }
            case 123:
                // 协议模式由 NtpProbe 验证时间响应；传输层模式也发送标准客户端请求。
                return probe.ExecuteAsync(ip, entry.Port, new UdpPayload { KnownProtocol = KnownUdpProtocol.Ntp }, request, transportOnly: true);
            case 389:
            {
                var id = Random.Shared.Next(1, int.MaxValue);
                return probe.ExecuteAsync(ip, entry.Port, new UdpPayload { Bytes = CldapRootDse.CreateQuery(id), KnownProtocol = KnownUdpProtocol.Cldap },
                    request, transportOnly: !_verifyProtocol, classifyResponse: reply => CldapRootDse.ClassifyReply(reply, id));
            }
            default:
                return probe.ExecuteAsync(ip, entry.Port, new UdpPayload { Bytes = [0] }, request, transportOnly: true);
        }
    }

    private static (ProtocolOutcome Outcome, string Detail) ClassifyDnsReply(byte[] reply, ushort id)
    {
        try
        {
            var response = DnsWire.Parse(reply, id);
            if (response.Opcode != 0)
                return (ProtocolOutcome.ProtocolError, "DNS 应答类型与标准查询不匹配。");
            var code = DnsResponse.RcodeText(response.Rcode);
            return response.Rcode == DnsRcode.NoError
                ? (ProtocolOutcome.Success, "DNS 已返回有效的非递归查询应答。")
                : (ProtocolOutcome.ServiceError, $"DNS 已应答，查询结果为 {code}。");
        }
        catch (DnsWireFormatException)
        {
            return (ProtocolOutcome.ProtocolError, "收到 UDP 应答，内容未通过 DNS 校验。");
        }
    }

    private ProbeRun NotSent(BatchTarget target, ProbeType probeType, TransportOutcome transport, string message)
    {
        var probe = new ProbeRun
        {
            RunId = _runId,
            Parameters = new ProbeParameters
            {
                ProbeType = probeType,
                RequestedTarget = FreeRunFactory.FormatEndpoint(target.Host, target.Entry.Port),
                Port = target.Entry.Port,
                Timeout = _timeout,
                TargetDnsServer = _dnsServer?.ToString(),
            },
            State = ProbeState.Failed,
            Transport = transport,
        };
        probe.AddObservation(Observation.Now(message, _label));
        return probe;
    }
}
