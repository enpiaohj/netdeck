using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Application;

/// <summary>
/// 把场景步骤翻译为探针调用。参数字典支持占位符 {target}/{domain}。
/// 每个探针的"未实现阶段"必须输出未支持/未检查，不用 TCP 结果冒充协议验证。
/// </summary>
public sealed class ProbeStepExecutor
{
    private readonly DiagnosisRequest _request;
    private readonly INameResolver _resolver;

    public ProbeStepExecutor(DiagnosisRequest request, INameResolver resolver)
    {
        _request = request;
        _resolver = resolver;
    }

    public async Task<ProbeRun> ExecuteStepAsync(
        ScenarioStep step, IPAddress target, RunId runId, CancellationToken ct)
    {
        var parameters = new ProbeParameters
        {
            ProbeType = step.ProbeType,
            RequestedTarget = _request.RequestedTarget,
            Port = ParsePort(step),
            Timeout = _request.Timeout,
            TargetDnsServer = _request.TargetDnsServer?.ToString(),
            Extra = ExpandParameters(step),
        };
        var probeRequest = new ProbeRequest
        {
            Parameters = parameters,
            RunId = runId,
            SourceAddress = _request.SourceAddress,
            DnsServer = _request.TargetDnsServer,
            CancellationToken = ct,
        };

        return step.ProbeType switch
        {
            ProbeType.TcpConnect => await new TcpConnectProbe()
                .ExecuteAsync(target, parameters.Port ?? 80, probeRequest).ConfigureAwait(false),

            ProbeType.IcmpPing => await new IcmpProbe()
                .ExecuteAsync(target, _request.PingSamples, probeRequest).ConfigureAwait(false),

            ProbeType.TraceRoute => await new IcmpProbe()
                .TraceRouteAsync(target, maxHops: 15, samplesPerHop: 3, probeRequest).ConfigureAwait(false),

            ProbeType.Ntp => await new NtpProbe()
                .ExecuteAsync(target, probeRequest).ConfigureAwait(false),

            ProbeType.Dns => await ExecuteDnsAsync(target, step, probeRequest).ConfigureAwait(false),

            ProbeType.Http => await ExecuteHttpAsync(step, probeRequest).ConfigureAwait(false),

            ProbeType.Tls => await new TlsProbe()
                .ExecuteAsync(target, ParsePort(step) ?? 443, _request.RequestedTarget, probeRequest)
                .ConfigureAwait(false),

            ProbeType.Smtp => await new SmtpProbe { StartTlsEnabled = true }
                .ExecuteAsync(target, ParsePort(step) ?? 25, probeRequest).ConfigureAwait(false),

            ProbeType.Ldap => await ExecuteLdapAsync(target, step, probeRequest).ConfigureAwait(false),

            ProbeType.SqlServer => await new SqlServerProbe()
                .ExecuteAsync(
                    target,
                    _request.SqlInstanceName,
                    // 未指定实例名时按默认实例直测 TCP 1433，不依赖 SQL Browser（UDP 1434 常被关闭/拦截）
                    _request.SqlFixedPort ?? (string.IsNullOrWhiteSpace(_request.SqlInstanceName) ? 1433 : null),
                    _request.SqlCredential,
                    _request.TrySqlLogin,
                    probeRequest).ConfigureAwait(false),

            ProbeType.Smb => await new SmbProbe()
                .ExecuteAsync(target, ParsePort(step) ?? 445, probeRequest).ConfigureAwait(false),

            ProbeType.Rdp => await new RdpProbe()
                .ExecuteAsync(target, ParsePort(step) ?? 3389, probeRequest).ConfigureAwait(false),

            ProbeType.WinRm => await new WinRmProbe()
                .ExecuteAsync(target, ParsePort(step) ?? 5985,
                    useHttps: step.Parameters.TryGetValue("https", out var h) && h == "true",
                    probeRequest).ConfigureAwait(false),

            ProbeType.Ssh => await new SshProbe()
                .ExecuteAsync(target, ParsePort(step) ?? 22, probeRequest).ConfigureAwait(false),

            _ => UnsupportedStep(step, probeRequest),
        };
    }

    private static ProbeRun UnsupportedStep(ScenarioStep step, ProbeRequest request)
    {
        var run = new ProbeRun
        {
            RunId = request.RunId,
            Parameters = request.Parameters,
            State = ProbeState.Completed,
            Transport = TransportOutcome.NotExecuted,
            Protocol = ProtocolOutcome.NotSupported,
            ProtocolDetail = $"此版本不支持检查类型 {step.ProbeType}，状态为“未支持”，不使用其他检查结果代替。",
        };
        run.AddObservation(Observation.Now(run.ProtocolDetail, step.Name));
        return run;
    }

    private async Task<ProbeRun> ExecuteDnsAsync(
        IPAddress targetServer, ScenarioStep step, ProbeRequest request)
    {
        ProbeRun Skip(string detail)
        {
            var skipped = new ProbeRun
            {
                RunId = request.RunId, Parameters = request.Parameters,
                State = ProbeState.Completed, Transport = TransportOutcome.NotExecuted,
            };
            skipped.AddObservation(Observation.Now(detail, step.Name));
            return skipped;
        }

        var template = step.Parameters.GetValueOrDefault("query", "{target}");
        if (template.Contains("{domain}", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(_request.DomainName))
            return Skip("未提供域名。请填写“域”后重新运行，此项未查询。");
        var query = Expand(template).Replace("{target}", _request.RequestedTarget);
        var typeText = step.Parameters.GetValueOrDefault("recordType", "A");
        if (!Enum.TryParse<DnsRecordType>(typeText, ignoreCase: true, out var type) || !Enum.IsDefined(type))
            return Skip("场景指定的 DNS 记录类型不受支持，此项未查询。");

        // 目标为 IP 字面量时，A/AAAA 查询不适用——如实标记为跳过，不制造 NXDOMAIN 噪音
        if (IPAddress.TryParse(query, out _) && type is DnsRecordType.A or DnsRecordType.AAAA)
            return Skip($"目标 {query} 为 IP 地址，不适用 {type} 记录查询。");

        IPAddress dnsServer;
        if (step.Parameters.GetValueOrDefault("dnsServer") == "target" ||
            step.Parameters.ContainsKey("useTargetAsDns"))
        {
            // AD 模板验证目标自身的 DNS 服务。
            dnsServer = targetServer;
        }
        else if (request.DnsServer is { } specifiedDns)
        {
            dnsServer = specifiedDns;
            if (request.SourceAddress is not null && _request.TargetDnsSourceAddress is null)
                return Skip($"所选源网卡没有可向 DNS {dnsServer} 发起查询的同类型地址。");
            request = request with { SourceAddress = _request.TargetDnsSourceAddress };
        }
        else
        {
            if (SystemDnsServer() is not { } systemDns)
                return Skip("未找到系统 DNS 服务器。请指定 DNS 服务器后重新运行。");
            dnsServer = systemDns;
        }

        if (request.SourceAddress is { } source && source.AddressFamily != dnsServer.AddressFamily)
        {
            if (_request.AlternateSourceAddress is not { } alternate || alternate.AddressFamily != dnsServer.AddressFamily)
                return Skip($"所选源网卡没有可向 DNS {dnsServer} 发起查询的同类型地址。");
            request = request with { SourceAddress = alternate };
        }

        return await new DnsProbe().ExecuteAsync(dnsServer, query, type, request, ct: request.CancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ProbeRun> ExecuteHttpAsync(ScenarioStep step, ProbeRequest request)
    {
        var urlText = step.Parameters.GetValueOrDefault("url");
        Uri uri;
        if (string.IsNullOrEmpty(urlText))
        {
            uri = new Uri($"http://{_request.RequestedTarget}/");
        }
        else
        {
            var expanded = Expand(urlText).Replace("{target}", _request.RequestedTarget);
            uri = Uri.TryCreate(expanded, UriKind.Absolute, out var u) ? u
                : new Uri($"https://{expanded}");
        }

        return await new HttpProbe(_resolver).ExecuteAsync(uri, request, new HttpProbeOptions
        {
            UseGet = step.Parameters.GetValueOrDefault("method", "GET") != "HEAD",
            DangerAcceptInvalidTls = _request.HttpAllowInvalidTls,
        }).ConfigureAwait(false);
    }

    private async Task<ProbeRun> ExecuteLdapAsync(IPAddress target, ScenarioStep step, ProbeRequest request)
    {
        var useSsl = step.Parameters.GetValueOrDefault("ssl") == "true";
        var bindMode = ResolveBindMode(step);
        var useResolvedAddress = _request.TargetDnsServer is not null && !useSsl && bindMode == LdapBindMode.Anonymous;
        var host = useResolvedAddress ? target.ToString() : _request.RequestedTarget;
        var resolutionNote = !useResolvedAddress && _request.TargetDnsServer is not null && !IPAddress.TryParse(host, out _)
            ? Observation.Now("此项保留原始主机名以进行身份或证书校验。Windows 可能另行解析该主机名。", "LDAP/LDAPS")
            : null;
        var run = await new LdapProbe().ExecuteAsync(
            host,
            ParsePort(step) ?? (useSsl ? 636 : 389),
            useSsl,
            bindMode,
            bindMode == LdapBindMode.Explicit ? _request.ExplicitCredential : null,
            request).ConfigureAwait(false);

        if (resolutionNote is not null) run.Observations.Insert(0, resolutionNote);
        return run;
    }

    private static IPAddress? SystemDnsServer()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var dns = nic.GetIPProperties().DnsAddresses
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (dns is not null) return dns;
            }
        }
        catch
        {
            // 网卡枚举失败回退到目标
        }
        return null;
    }

    private LdapBindMode ResolveBindMode(ScenarioStep step)
    {
        // 步骤参数优先（如 AD 模板的匿名目录可达性检查），其次请求级默认
        var text = step.Parameters.GetValueOrDefault("bindMode");
        return text?.ToLowerInvariant() switch
        {
            "anonymous" => LdapBindMode.Anonymous,
            "explicit" => LdapBindMode.Explicit,
            "current" or "currentidentity" => LdapBindMode.CurrentIdentity,
            _ => _request.LdapBindMode,
        };
    }

    private int? ParsePort(ScenarioStep step) =>
        step.Parameters.TryGetValue("port", out var p) && int.TryParse(p, out var port) ? port : null;

    private IReadOnlyDictionary<string, string> ExpandParameters(
        ScenarioStep step) =>
        step.Parameters.ToDictionary(
                kv => kv.Key,
                kv => Expand(kv.Value))
            .Concat(
            [
                // 步骤名随结果留存，供 UI 与报告展示
                new KeyValuePair<string, string>("__stepName", step.Name),
            ])
            .ToDictionary(kv => kv.Key, kv => kv.Value);

    private string Expand(string text) => text
        .Replace("{domain}", _request.DomainName ?? "")
        .Replace("{target}", _request.RequestedTarget);
}
