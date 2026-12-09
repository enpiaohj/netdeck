using System.Net;
using System.Net.Sockets;
using NetDeck.Application;
using NetDeck.Capture;
using NetDeck.Domain;
using NetDeck.Persistence;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;
using NetDeck.Reporting;

namespace NetDeck.Cli;

/// <summary>
/// NetDeck 命令行接口（M3 能力的基础）。
/// 用法示例：
///   NetDeck.Cli tcp 192.0.2.11:445
///   NetDeck.Cli dns corp.example.com --server 192.0.2.11 --type SRV
///   NetDeck.Cli ntp 192.0.2.11
///   NetDeck.Cli smb 192.0.2.11
///   NetDeck.Cli ldap 192.0.2.11
///   NetDeck.Cli sql 192.0.2.15
///   NetDeck.Cli scenario builtin.ad-client-dc 192.0.2.11 --domain corp.example.com
///   NetDeck.Cli capture-status &lt;evidenceRoot&gt;
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 0;
        }

        var command = args[0].ToLowerInvariant();
        var rest = args[1..];
        var options = ParseOptions(rest);
        var positional = Positional(rest);

        var timeout = TimeSpan.FromSeconds(
            double.TryParse(options.GetValueOrDefault("timeout", "3"), out var t) ? t : 3);
        var runId = RunId.New();

        try
        {
            if (command is "dns" or "ntp" or "smb" or "ldap" or "sql" or "http" or "tls" && positional.Length == 0)
            {
                Console.Error.WriteLine($"错误：{command} 命令需要指定目标。运行不带参数的 NetDeck.Cli 查看用法。");
                return 2;
            }

            ProbeRun run;
            switch (command)
            {
                case "tcp":
                {
                    if (positional.Length == 0)
                    {
                        Console.Error.WriteLine("用法：tcp <host[:port]> [更多目标…] [--ports 445,443] [--pack builtin.smb] [--source 网卡名或本机地址] [--no-verify] [--json]");
                        return 2;
                    }
                    // 多目标、多端口或端口包时按批量任务执行；否则保持单端口探针输出
                    if (positional.Length > 1 || options.ContainsKey("ports") || options.ContainsKey("pack"))
                        return await RunTcpBatchAsync(positional, options, timeout, runId).ConfigureAwait(false);

                    var (host, port) = ParseHostPort(positional[0], 80);
                    var ip = await ResolveAsync(host).ConfigureAwait(false);
                    run = await new TcpConnectProbe().ExecuteAsync(ip, port, NewRequest(runId, host, port, timeout)).ConfigureAwait(false);
                    break;
                }
                case "dns":
                {
                    var server = options.TryGetValue("server", out var s) ? IPAddress.Parse(s) : FirstSystemDns()
                        ?? throw new InvalidOperationException("未找到系统 DNS，请用 --server 指定");
                    var type = Enum.TryParse<DnsRecordType>(options.GetValueOrDefault("type", "A"), true, out var dt)
                        ? dt : DnsRecordType.A;
                    run = await new DnsProbe().ExecuteAsync(server, positional[0], type,
                        NewRequest(runId, positional[0], 53, timeout)).ConfigureAwait(false);
                    break;
                }
                case "ntp":
                {
                    var ip = await ResolveAsync(positional[0]).ConfigureAwait(false);
                    run = await new NtpProbe().ExecuteAsync(ip, NewRequest(runId, positional[0], 123, timeout)).ConfigureAwait(false);
                    break;
                }
                case "smb":
                {
                    var ip = await ResolveAsync(positional[0]).ConfigureAwait(false);
                    run = await new SmbProbe().ExecuteAsync(ip, 445, NewRequest(runId, positional[0], 445, timeout)).ConfigureAwait(false);
                    break;
                }
                case "ldap":
                {
                    run = await new LdapProbe().ExecuteAsync(positional[0], 389, false,
                        LdapBindMode.Anonymous, null, NewRequest(runId, positional[0], 389, timeout)).ConfigureAwait(false);
                    break;
                }
                case "sql":
                {
                    var ip = await ResolveAsync(positional[0]).ConfigureAwait(false);
                    run = await new SqlServerProbe().ExecuteAsync(ip, options.GetValueOrDefault("instance"),
                        null, null, options.ContainsKey("login"),
                        NewRequest(runId, positional[0], 1433, timeout)).ConfigureAwait(false);
                    break;
                }
                case "http":
                {
                    var uri = new Uri(positional[0]);
                    run = await new HttpProbe().ExecuteAsync(uri, NewRequest(runId, positional[0], uri.Port, timeout)).ConfigureAwait(false);
                    break;
                }
                case "tls":
                {
                    var (host, port) = ParseHostPort(positional[0], 443);
                    var ip = await ResolveAsync(host).ConfigureAwait(false);
                    run = await new TlsProbe().ExecuteAsync(ip, port, host, NewRequest(runId, host, port, timeout)).ConfigureAwait(false);
                    break;
                }
                case "scenario":
                {
                    if (positional.Length < 2)
                    {
                        Console.Error.WriteLine("用法：scenario <templateId> <target> [--domain x]");
                        return 2;
                    }
                    var evidenceRoot = options.GetValueOrDefault("evidence-root",
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetDeck", "evidence"));
                    await using var repository = new DiagnosisRepository(
                        Path.Combine(Path.GetDirectoryName(evidenceRoot)!, "netdeck.db"));
                    await repository.InitializeAsync().ConfigureAwait(false);

                    var orchestrator = new DiagnosisOrchestrator();
                    orchestrator.StatusChanged += (_, msg) => Console.WriteLine($"[进度] {msg}");
                    var outcome = await orchestrator.ExecuteAsync(new DiagnosisRequest
                    {
                        RequestedTarget = positional[1],
                        ScenarioId = positional[0],
                        DomainName = options.GetValueOrDefault("domain"),
                        Timeout = timeout,
                    }, repository).ConfigureAwait(false);

                    // 报告默认写到程序所在文件夹下的 reports；--report-dir 可指定其他位置
                    var reportRoot = options.GetValueOrDefault("report-dir") ?? ReportLocation.Resolve(
                        null, AppContext.BaseDirectory,
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).Root;
                    var export = new ReportExportService();
                    var artifacts = export.ExportAll(outcome.Run, reportRoot);
                    outcome.Run.Artifacts.AddRange(artifacts);
                    await repository.SaveRunAsync(outcome.Run).ConfigureAwait(false);

                    Console.WriteLine();
                    Console.WriteLine($"任务 ID：{outcome.Run.Id}");
                    foreach (var a in artifacts)
                        Console.WriteLine($"报告：{a.AbsolutePath}");
                    return 0;
                }
                default:
                    PrintUsage();
                    return 2;
            }

            if (options.ContainsKey("json")) PrintRunJson(command, run);
            else PrintRun(run);
            return run.Transport is TransportOutcome.Success && run.Protocol is ProtocolOutcome.Success
                ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"错误：{ex.Message}");
            return 2;
        }
    }

    /// <summary>
    /// 命令行批量端口检测：多目标 ×（--ports 端口列表 + --pack 端口包），按 --source 指定的网卡出包。
    /// 退出码：全部通过 0；存在失败/警告/未确认 1；用法或执行错误 2。
    /// </summary>
    private static async Task<int> RunTcpBatchAsync(
        string[] positional, Dictionary<string, string> options, TimeSpan timeout, RunId runId)
    {
        if (SourceResolver(options.GetValueOrDefault("source"), out var sourceError) is not { } resolveSource)
        {
            Console.Error.WriteLine($"错误：{sourceError}");
            return 2;
        }

        var entries = new List<PortEntry>();
        var packText = options.GetValueOrDefault("pack");
        if (packText is { Length: > 0 })
        {
            var pack = BuiltinPortPacks.All.FirstOrDefault(p =>
                    p.Id.Equals(packText, StringComparison.OrdinalIgnoreCase) ||
                    p.Id.Equals($"builtin.{packText}", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"未知的端口包：{packText}");
            entries.AddRange(pack.Entries);
        }
        foreach (var text in (options.GetValueOrDefault("ports") ?? "")
                     .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(text, out var port) || port is < 1 or > 65535)
                throw new InvalidOperationException($"端口无效：{text}");
            entries.Add(new PortEntry(PortProtocol.Tcp, port, WellKnownPorts.NameOf(PortProtocol.Tcp, port)));
        }
        entries = entries.DistinctBy(e => (e.Protocol, e.Port)).ToList();

        var plan = new List<BatchTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in positional)
        {
            var token = TargetTokens.Parse(raw);
            if (!token.IsValid)
                throw new InvalidOperationException($"目标无效：{raw}（{token.Error}）");
            var expanded = token.Port is { } port
                ? [new PortEntry(PortProtocol.Tcp, port, WellKnownPorts.NameOf(PortProtocol.Tcp, port))]
                : entries;
            if (expanded.Count == 0)
                throw new InvalidOperationException($"“{raw}”没有指定端口：请写 host:port，或用 --ports / --pack 指定端口。");
            foreach (var entry in expanded)
            {
                if (!seen.Add($"{token.Host}|{entry.Protocol}|{entry.Port}")) continue;
                plan.Add(new BatchTarget(token.Host, entry));
            }
        }
        if (plan.Count == 0)
        {
            Console.Error.WriteLine("错误：没有可执行的检查项。");
            return 2;
        }
        if (plan.Count > PortPackExpander.MaxTargets)
        {
            Console.Error.WriteLine($"错误：检查项过多（{plan.Count}），最多 {PortPackExpander.MaxTargets} 项。");
            return 2;
        }

        var verify = !options.ContainsKey("no-verify");
        var session = new PortCheckSession(runId, timeout, verify, resolveSource, "命令行");
        using var cts = new CancellationTokenSource();
        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cts.Cancel();
        }
        Console.CancelKeyPress += OnCancel;

        var results = new List<ProbeRun>();
        try
        {
            foreach (var target in plan)
            {
                results.Add(await session.RunAsync(target, cts.Token).ConfigureAwait(false));
                if (cts.IsCancellationRequested) break;
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }

        if (options.ContainsKey("json"))
        {
            var payload = results.Select(r => new
            {
                target = r.Parameters.RequestedTarget,
                port = r.Parameters.Port,
                protocol = r.Parameters.ProbeType is ProbeType.UdpDatagram or ProbeType.Ntp ? "udp" : "tcp",
                transport = r.Transport.ToString(),
                protocolLayer = r.Protocol.ToString(),
                level = ConclusionEvaluator.Evaluate(r).Level.ToString(),
                elapsedMs = r.Elapsed?.TotalMilliseconds,
                source = r.SourceAddress,
                detail = r.TransportDetail ?? r.ProtocolDetail,
            }).ToList();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            Console.WriteLine($"{"目标",-32}{"协议",-6}{"结论",-8}{"耗时",-10}源地址");
            foreach (var r in results)
            {
                var verdict = ConclusionEvaluator.Evaluate(r);
                var proto = r.Parameters.ProbeType is ProbeType.UdpDatagram or ProbeType.Ntp ? "UDP" : "TCP";
                var elapsed = r.Elapsed is { } e ? $"{e.TotalMilliseconds:0} ms" : "—";
                Console.WriteLine($"{r.Parameters.RequestedTarget,-32}{proto,-6}{DisplayText.Level(verdict.Level),-8}{elapsed,-10}{r.SourceAddress ?? "—"}");
            }
            Console.WriteLine();
            Console.WriteLine($"共 {results.Count} 项；" + string.Join("，", results
                .GroupBy(r => ConclusionEvaluator.Evaluate(r).Level)
                .OrderBy(g => g.Key)
                .Select(g => $"{DisplayText.Level(g.Key)} {g.Count()}")));
        }

        var failed = results.Any(r =>
            ConclusionEvaluator.Evaluate(r).Level != ConclusionLevel.Pass);
        return results.Count == 0 ? 2 : failed ? 1 : 0;
    }

    /// <summary>把 --source 解析为按协议族绑定源地址的函数；支持网卡名或本机地址。</summary>
    private static Func<AddressFamily, (IPAddress? Source, string? Error)>? SourceResolver(
        string? source, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(source))
        {
            error = "批量检测需要明确的源网卡。请用 --source 指定网卡名或本机地址。";
            return null;
        }
        if (IPAddress.TryParse(source, out var literal))
        {
            return family => literal.AddressFamily == family
                ? (literal, null)
                : (null, $"本机地址 {literal} 与目标协议族（{family}）不一致。");
        }
        var option = SourceAdapterCatalog.List()
            .FirstOrDefault(o => o.Name.Equals(source, StringComparison.OrdinalIgnoreCase));
        if (option is null)
        {
            error = $"未找到网卡“{source}”。可用网卡：{string.Join("、", SourceAdapterCatalog.List().Select(o => o.Name))}";
            return null;
        }
        return family =>
        {
            var address = option.PickFor(family);
            return address is not null
                ? (address, null)
                : (null, $"网卡“{option.Name}”没有与目标协议族（{family}）一致的地址。");
        };
    }

    private static ProbeRequest NewRequest(RunId runId, string target, int? port, TimeSpan timeout) => new()
    {
        RunId = runId,
        Parameters = new ProbeParameters
        {
            ProbeType = ProbeType.TcpConnect,
            RequestedTarget = target,
            Port = port,
            Timeout = timeout,
        },
    };

    /// <summary>单项检查的 JSON 输出，字段与批量 tcp 的 --json 一致。</summary>
    private static void PrintRunJson(string command, ProbeRun run)
    {
        var payload = new
        {
            target = run.Parameters.RequestedTarget,
            port = run.Parameters.Port,
            command,
            transport = run.Transport.ToString(),
            protocolLayer = run.Protocol.ToString(),
            level = ConclusionEvaluator.Evaluate(run).Level.ToString(),
            rationale = ConclusionEvaluator.Evaluate(run).Rationale,
            elapsedMs = run.Elapsed?.TotalMilliseconds,
            detail = run.ProtocolDetail ?? run.TransportDetail,
            ruleVersion = ConclusionEvaluator.RuleVersion,
        };
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    private static void PrintRun(ProbeRun run)
    {
        var verdict = ConclusionEvaluator.Evaluate(run);
        Console.WriteLine();
        Console.WriteLine($"检查：{run.Parameters.ProbeType}｜结论：{verdict.Level}");
        Console.WriteLine($"说明：{verdict.Rationale}");
        if (run.ProtocolDetail is not null) Console.WriteLine($"协议：{run.ProtocolDetail}");
        foreach (var obs in run.Observations)
            Console.WriteLine($"  {obs.ObservedUtc.LocalDateTime:HH:mm:ss.fff} {obs.Text}");
        Console.WriteLine($"规则版本：{ConclusionEvaluator.RuleVersion}");
    }

    /// <summary>只取位置参数，跳过 --选项 及其值（值可能不以 - 开头）。</summary>
    private static string[] Positional(string[] args)
    {
        var result = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                result.Add(args[i]);
                continue;
            }
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) i++;
        }
        return [.. result];
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var key = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                map[key] = args[++i];
            else
                map[key] = "true"; // 开关参数，如 --json
        }
        return map;
    }

    private static (string Host, int Port) ParseHostPort(string text, int defaultPort)
    {
        var parts = text.Split(':');
        return parts.Length > 1
            ? (parts[0], int.TryParse(parts[1], out var p) ? p : defaultPort)
            : (text, defaultPort);
    }

    private static async Task<IPAddress> ResolveAsync(string host)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        var addrs = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
        return addrs.First() ?? throw new ProbeNameResolutionException(host,
            new Exception("无地址"));
    }

    private static IPAddress? FirstSystemDns()
    {
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                continue;
            var dns = nic.GetIPProperties().DnsAddresses
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (dns is not null) return dns;
        }
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            NetDeck v0.2.0 —— Windows 网络与服务诊断

            用法：
              NetDeck.Cli tcp <host:port>                 TCP 连接检查
              NetDeck.Cli tcp <host…> --ports 445,443 --source <网卡名或本机地址> [--pack builtin.smb]
                            [--no-verify] [--json]       多目标 × 多端口批量检测（退出码 0 全部通过 / 1 有异常 / 2 用法错误）
              NetDeck.Cli dns <name> [--server ip] [--type A|SRV|MX|TXT]
              （dns / ntp / smb / ldap / sql / http / tls 均可加 --json 输出 JSON；退出码 0 通过 / 1 有异常 / 2 用法错误）
              NetDeck.Cli ntp <ip>                        NTP 时间同步检查
              NetDeck.Cli smb <ip>                        SMB2 协商检查
              NetDeck.Cli ldap <host>                     LDAP 匿名绑定 + RootDSE
              NetDeck.Cli sql <ip> [--instance x] [--login]
              NetDeck.Cli http <url>                      HTTP 分阶段检查
              NetDeck.Cli tls <host[:port]>               TLS 证书检查
              NetDeck.Cli scenario <templateId> <target> [--domain x] [--evidence-root path] [--report-dir path]
                            （报告默认输出到程序所在文件夹的 reports\日期_时间_目标_场景\）

            内置模板：
            """);
        foreach (var t in BuiltinTemplates.All)
            Console.WriteLine($"  {t.Id,-28} {t.Name}（{t.Direction}）");
        Console.WriteLine();
        Console.WriteLine("状态红线：UDP 无响应=未确认；端口可连接≠服务可用；本机无响应≠防火墙丢包。");
    }
}
