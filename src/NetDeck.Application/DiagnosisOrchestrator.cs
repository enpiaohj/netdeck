using System.Net;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Reporting;

namespace NetDeck.Application;

/// <summary>诊断请求。</summary>
public sealed record DiagnosisRequest
{
    public required string RequestedTarget { get; init; }

    /// <summary>场景模板 ID；null = 自由测试（用 StepsOverride）。</summary>
    public string? ScenarioId { get; init; }

    /// <summary>用户自定义模板（优先于 ScenarioId 查找内置表）。</summary>
    public ScenarioTemplate? CustomTemplate { get; init; }

    /// <summary>自由测试时的探针清单。</summary>
    public IReadOnlyList<ScenarioStep>? StepsOverride { get; init; }

    /// <summary>目标连接首选源地址（null = 系统路由选择）。</summary>
    public IPAddress? SourceAddress { get; init; }

    /// <summary>同一源网卡用于另一地址族的目标连接源地址。</summary>
    public IPAddress? AlternateSourceAddress { get; init; }

    /// <summary>用于解析目标名称的 DNS 服务器（null = 系统解析）。</summary>
    public IPAddress? TargetDnsServer { get; init; }

    /// <summary>为向指定 DNS 服务器发送查询而选择的同地址族源地址。</summary>
    public IPAddress? TargetDnsSourceAddress { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>DNS 查询使用的域占位符 {domain} 替换值。</summary>
    public string? DomainName { get; init; }

    /// <summary>LDAP 绑定模式与凭据。</summary>
    public LdapBindMode LdapBindMode { get; init; } = LdapBindMode.CurrentIdentity;

    public System.Net.NetworkCredential? ExplicitCredential { get; init; }

    /// <summary>SQL 参数。</summary>
    public string? SqlInstanceName { get; init; }

    public int? SqlFixedPort { get; init; }

    public bool TrySqlLogin { get; init; }

    public System.Net.NetworkCredential? SqlCredential { get; init; }

    /// <summary>HTTP 选项。</summary>
    public bool HttpAllowInvalidTls { get; init; }

    /// <summary>ICMP 样本数。</summary>
    public int PingSamples { get; init; } = 4;
}

/// <summary>编排结果。</summary>
public sealed record DiagnosisOutcome
{
    public required DiagnosisRun Run { get; init; }
}

/// <summary>
/// 诊断任务编排器（设计文档 7.1 任务状态机）：
/// Draft → Preparing → Running → Finalizing → Completed / Failed /（Partial）。
/// 取消、崩溃、超时均保留部分结果并标记终止原因。
/// </summary>
public sealed class DiagnosisOrchestrator
{
    private readonly INameResolver _resolver;

    public DiagnosisOrchestrator(INameResolver? resolver = null)
    {
        _resolver = resolver ?? SystemNameResolver.Instance;
    }

    public event EventHandler<string>? StatusChanged;

    private void Report(string message) => StatusChanged?.Invoke(this, message);

    public async Task<DiagnosisOutcome> ExecuteAsync(
        DiagnosisRequest request,
        NetDeck.Persistence.DiagnosisRepository? repository = null,
        ITaskCaptureHook? capture = null,
        CancellationToken ct = default)
    {
        var run = new DiagnosisRun
        {
            SourceHost = Environment.MachineName,
            RequestedSourceAddress = request.SourceAddress?.ToString(),
            RequestedTarget = request.RequestedTarget,
            AppVersion = NetDeckInfo.Version,
        };

        try
        {
            // ---- Preparing ----
            run.StartUtc = DateTimeOffset.UtcNow;
            Report("准备中：解析目标与环境快照");

            var template = request.CustomTemplate ??
                (request.ScenarioId is null ? null : BuiltinTemplates.Find(request.ScenarioId));
            if (request.ScenarioId is not null && template is null)
                throw new InvalidOperationException($"未知场景模板：{request.ScenarioId}");

            if (template is not null)
                run.Scenario = template.ToSnapshot();
            var steps = template?.Steps ?? request.StepsOverride ?? [];
            run.Adapter = NetworkInterfaceHelper.GetPreferredAdapterName(request.SourceAddress);
            run.Elevated = NetworkInterfaceHelper.IsElevated();

            var resolver = CreateResolver(request);
            var resolutionStart = DateTimeOffset.UtcNow;
            var isLiteral = IPAddress.TryParse(request.RequestedTarget, out var direct);
            IPAddress target;
            try
            {
                IReadOnlyList<IPAddress> resolved = isLiteral
                    ? [direct!]
                    : await resolver.ResolveAsync(request.RequestedTarget, ct).ConfigureAwait(false);
                run.ResolvedAddresses = [.. resolved.Select(a => a.ToString())];
                target = resolved.FirstOrDefault(a => a.AddressFamily == request.SourceAddress?.AddressFamily)
                    ?? resolved.FirstOrDefault(a => a.AddressFamily == request.AlternateSourceAddress?.AddressFamily)
                    ?? (request.TargetDnsServer is null || request.SourceAddress is null ? resolved.FirstOrDefault() : null)
                    ?? throw new ProbeNameResolutionException(request.RequestedTarget,
                        new InvalidOperationException("没有可用的目标地址。"),
                        $"“{request.RequestedTarget}”没有可通过所选源网卡连接的目标地址。");
            }
            catch (ProbeNameResolutionException ex)
            {
                RecordTargetResolutionFailure(run, request, steps, resolutionStart, ex.Message);
                await CheckpointAsync(repository, run, CancellationToken.None).ConfigureAwait(false);
                Report(ex.Message);
                return new DiagnosisOutcome { Run = run };
            }

            if (request.AlternateSourceAddress is { } alternate && alternate.AddressFamily == target.AddressFamily
                && request.SourceAddress?.AddressFamily != target.AddressFamily)
            {
                request = request with { SourceAddress = alternate, AlternateSourceAddress = request.SourceAddress };
                run.RequestedSourceAddress = alternate.ToString();
            }

            var resolutionObservation = !isLiteral && request.TargetDnsServer is { } dnsServer
                ? Observation.Now($"通过 DNS {dnsServer} 解析“{request.RequestedTarget}”，选用目标地址 {target}。", "目标名称解析")
                : null;
            await CheckpointAsync(repository, run, ct).ConfigureAwait(false);

            // 采集启动（可选）
            string? captureNote = null;
            string? pcapngPath = null;
            if (capture is not null)
            {
                var (started, reason) = await capture.StartAsync(run.Id, target, ct).ConfigureAwait(false);
                captureNote = started ? "抓包已启动" : $"抓包未启动：{reason}";
                Report(captureNote);
            }

            // ---- Running ----
            Report($"执行中：{(template?.Name ?? "自由测试")}，{target}");
            var executor = new ProbeStepExecutor(request, resolver);

            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();

                // 依赖条件：前序步骤的结论级别
                if (step.DependsOn.Count > 0 && step.RunWhenLevels.Count > 0)
                {
                    var depResults = run.Probes
                        .Where(p => step.DependsOn.Contains(p.Parameters.ProbeType.ToString()))
                        .ToList();
                    var levels = depResults
                        .Select(p => ConclusionEvaluator.Evaluate(p).Level)
                        .ToList();
                    bool anyMatch = levels.Any(step.RunWhenLevels.Contains);
                    bool anyRan = depResults.Count > 0;
                    if (anyRan && !anyMatch)
                    {
                        run.AddSkippedStep(step, $"跳过条件满足：依赖步骤结论不在预期集合 " +
                            $"[{string.Join('/', step.RunWhenLevels)}]。{step.SkipReasonHint}");
                        continue;
                    }
                }

                var probeRun = await executor.ExecuteStepAsync(step, target, run.Id, ct)
                    .ConfigureAwait(false);
                if (run.Probes.Count == 0 && resolutionObservation is not null)
                    probeRun.Observations.Insert(0, resolutionObservation);
                run.Probes.Add(probeRun);
                run.Evidences.Add(EvidenceFactory.FromProbe(run.Id, probeRun));
                await CheckpointAsync(repository, run, ct).ConfigureAwait(false);
                Report($"{step.Name}：{DisplayText.Level(ConclusionEvaluator.Evaluate(probeRun).Level)}。");
            }

            // 远端服务查询（若模板含 RemoteServiceQuery 步骤则由 executor 处理；此处不默认）

            // 采集停止
            if (capture is not null)
            {
                var (path, note) = await capture.StopAsync(run.Id, ct).ConfigureAwait(false);
                pcapngPath = path;
                captureNote = note;
                if (path is not null)
                {
                    var fi = new FileInfo(path);
                    run.Artifacts.Add(new Artifact
                    {
                        RunId = run.Id,
                        Format = "pcapng",
                        AbsolutePath = path,
                        Size = fi.Exists ? fi.Length : 0,
                        Sha256 = fi.Exists ? FileHashSha256(path) : null,
                    });
                    run.Evidences.Add(new Evidence
                    {
                        RunId = run.Id,
                        Kind = EvidenceKind.PacketCaptureFile,
                        Side = SourceSide.Local,
                        CapturedUtc = DateTimeOffset.UtcNow,
                        ArtifactPath = path,
                        Summary = captureNote,
                        Redaction = RedactionLevel.Raw,
                    });
                }
                else if (captureNote is not null)
                {
                    run.AddObservationToAll(captureNote);
                }
            }

            // ---- Finalizing ----
            Report("生成结论与报告");
            run.Findings.AddRange(FindingFactory.CreateFindings(run, template));
            run.EndUtc = DateTimeOffset.UtcNow;

            if (repository is not null)
                await repository.SaveRunAsync(run, ct).ConfigureAwait(false);

            Report($"完成：{run.Probes.Count} 项检查");
            return new DiagnosisOutcome { Run = run };
        }
        catch (OperationCanceledException)
        {
            run.TerminationReason = "用户取消";
            run.EndUtc = DateTimeOffset.UtcNow;
            run.Findings.AddRange(FindingFactory.CreateFindings(run, null, canceled: true));
            if (repository is not null)
                await repository.SaveRunAsync(run, CancellationToken.None).ConfigureAwait(false);
            run.State = RunState.Canceled;
            return new DiagnosisOutcome { Run = run };
        }
        catch (Exception ex)
        {
            run.TerminationReason = $"执行失败：{ex.Message}";
            run.EndUtc = DateTimeOffset.UtcNow;
            run.Findings.AddRange(FindingFactory.CreateFindings(run, null, fatal: ex.Message));
            try
            {
                if (repository is not null)
                    await repository.SaveRunAsync(run, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 报告索引失败不删除已采集证据（设计文档 7.1）
            }
            run.State = RunState.Failed;
            return new DiagnosisOutcome { Run = run };
        }
    }

    private INameResolver CreateResolver(DiagnosisRequest request)
    {
        if (request.TargetDnsServer is not { } server) return _resolver;

        return new DnsServerNameResolver(server, family =>
        {
            if (family == server.AddressFamily)
            {
                var dnsSource = request.TargetDnsSourceAddress;
                if (dnsSource?.AddressFamily == family) return (dnsSource, null);
                if (dnsSource is null && request.SourceAddress is null) return (null, null);
                return (null, "所选源网卡没有可访问指定 DNS 服务器的同类型地址。");
            }

            if (request.SourceAddress is null || request.SourceAddress.AddressFamily == family)
                return (request.SourceAddress, null);
            if (request.AlternateSourceAddress?.AddressFamily == family)
                return (request.AlternateSourceAddress, null);
            return (null, "所选源网卡没有与目标地址类型匹配的地址。");
        }, request.Timeout);
    }

    private static void RecordTargetResolutionFailure(DiagnosisRun run, DiagnosisRequest request,
        IReadOnlyList<ScenarioStep> steps, DateTimeOffset start, string detail)
    {
        var end = DateTimeOffset.UtcNow;
        run.State = RunState.Failed;
        run.EndUtc = end;
        run.TerminationReason = detail;

        const string stepName = "目标名称解析";
        var failure = new ProbeRun
        {
            RunId = run.Id,
            Parameters = new ProbeParameters
            {
                ProbeType = ProbeType.Dns,
                RequestedTarget = request.RequestedTarget,
                TargetDnsServer = request.TargetDnsServer?.ToString(),
                Timeout = request.Timeout,
                Extra = new Dictionary<string, string> { ["__stepName"] = stepName, ["__phase"] = "targetResolution" },
            },
            State = ProbeState.Failed,
            StartUtc = start,
            EndUtc = end,
            Transport = TransportOutcome.NameResolutionFailed,
            TransportDetail = detail,
        };
        failure.AddObservation(Observation.Now(detail, stepName));
        run.Probes.Add(failure);
        var evidence = EvidenceFactory.FromProbe(run.Id, failure);
        run.Evidences.Add(evidence);

        foreach (var step in steps)
            run.AddSkippedStep(step, "无法取得可用的目标地址，此项未检查。");

        run.Findings.Add(new Finding
        {
            RunId = run.Id,
            Severity = Severity.Error,
            Level = ConclusionLevel.Fail,
            ObservedFacts = [failure.Observations[0].Text],
            Limitations = ["未连接目标，不能判断域控制器或目标端口的状态。"],
            NextSteps = ["核对目标的完整域名及后缀。可在“协议专项 → DNS 解析”向同一服务器单独查询。"],
            SupportingEvidenceIds = [evidence.Id],
            RuleVersion = ConclusionEvaluator.RuleVersion,
        });
    }

    private static async Task CheckpointAsync(
        NetDeck.Persistence.DiagnosisRepository? repository, DiagnosisRun run, CancellationToken ct)
    {
        if (repository is null) return;
        try
        {
            await repository.SaveRunAsync(run, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 检查点失败（磁盘满/库被锁）：不中断诊断，已采证据与报告文件不受影响；
            // 最终保存若同样失败会由上层降级路径呈现
            AppLog.Error($"检查点写库失败（run {run.Id}）", ex);
        }
    }

    private static string FileHashSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
    }
}

internal static class DiagnosisRunExtensions
{
    public static void AddSkippedStep(this DiagnosisRun run, ScenarioStep step, string reason)
    {
        var probeRun = new ProbeRun
        {
            RunId = run.Id,
            Parameters = new ProbeParameters
            {
                ProbeType = step.ProbeType,
                RequestedTarget = run.RequestedTarget,
                Extra = new Dictionary<string, string>(step.Parameters) { ["__stepName"] = step.Name },
            },
            State = ProbeState.Completed,
            Transport = TransportOutcome.NotExecuted,
            Protocol = ProtocolOutcome.NotExecuted,
        };
        probeRun.AddObservation(Observation.Now(reason, step.Name));
        run.Probes.Add(probeRun);
    }

    public static void AddObservationToAll(this DiagnosisRun run, string text)
    {
        foreach (var p in run.Probes)
            p.AddObservation(Observation.Now(text, "任务级"));
    }
}
