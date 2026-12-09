using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetDeck.Domain;

namespace NetDeck.Reporting;

/// <summary>
/// 报告生成（设计文档第 9 节报告契约）：
/// - HTML 完全离线、内容全部转义
/// - JSON 固定 schema 版本
/// - CSV 仅表格摘要
/// 每份报告包含：任务 ID、源/目标/解析、本地与 UTC 时间、应用/模板/规则版本、
/// 执行项目与参数、逐项事实/结论/限制/建议、权限与未检查项、附件清单。
/// 结构化证据与哈希保留在 JSON，不在 HTML 正文重复列出。
/// </summary>
public static partial class ReportBuilder
{
    public const string ReportSchemaVersion = "netdeck-report/1.0";

    public const string SummarySchemaVersion = "netdeck-report-set/1.0";

    // ---- JSON ----

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BuildJson(DiagnosisRun run, LocalSnapshot? snapshot = null)
    {
        var doc = new
        {
            schema = ReportSchemaVersion,
            title = $"{NetDeckInfo.ProductName} 诊断报告 {run.Id}",
            runId = run.Id.ToString(),
            generatedLocal = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            generatedUtc = DateTimeOffset.UtcNow,
            appVersion = run.AppVersion,
            ruleVersion = ConclusionEvaluator.RuleVersion,
            source = new
            {
                host = run.SourceHost,
                requestedAddress = run.RequestedSourceAddress,
                adapter = run.Adapter,
                elevated = run.Elevated,
            },
            target = new
            {
                requested = run.RequestedTarget,
                resolved = run.ResolvedAddresses,
            },
            scenario = run.Scenario is null ? null : new
            {
                run.Scenario.TemplateId,
                run.Scenario.TemplateName,
                run.Scenario.TemplateVersion,
                run.Scenario.Direction,
            },
            time = new { startUtc = run.StartUtc, endUtc = run.EndUtc },
            terminationReason = run.TerminationReason,
            probes = run.Probes.Select(p => new
            {
                p.Id,
                type = p.Parameters.ProbeType.ToString(),
                parameters = p.Parameters,
                state = p.State.ToString(),
                transport = p.Transport.ToString(),
                transportDetail = p.TransportDetail,
                protocol = p.Protocol.ToString(),
                protocolDetail = p.ProtocolDetail,
                resolved = p.ResolvedAddresses,
                sourceAddress = p.SourceAddress,
                startUtc = p.StartUtc,
                endUtc = p.EndUtc,
                stages = p.Stages,
                observations = p.Observations,
                errorCode = p.ErrorCode,
            }),
            findings = run.Findings.Select(f => new
            {
                f.Id,
                severity = f.Severity.ToString(),
                level = f.Level.ToString(),
                facts = f.ObservedFacts,
                inference = f.Inference,
                limitations = f.Limitations,
                nextSteps = f.NextSteps,
                evidenceIds = f.SupportingEvidenceIds.Select(e => e.ToString()),
                f.RuleVersion,
            }),
            evidences = run.Evidences.Select(e => new
            {
                e.Id,
                kind = e.Kind.ToString(),
                side = e.Side.ToString(),
                e.CapturedUtc,
                e.ArtifactPath,
                e.ContentHash,
                redaction = e.Redaction.ToString(),
            }),
            artifacts = run.Artifacts.Select(a => new
            {
                a.Format,
                a.AbsolutePath,
                a.Size,
                a.Sha256,
                retention = a.Retention.ToString(),
            }),
            localSnapshot = DescribeSnapshot(snapshot),
        };
        return JsonSerializer.Serialize(doc, JsonOpts);
    }

    /// <summary>多个任务的机器可读汇总：schema 标识 + 各任务的完整 JSON 文档。</summary>
    public static string BuildSummaryJson(IReadOnlyList<DiagnosisRun> runs, LocalSnapshot? snapshot = null)
    {
        var docs = runs.Select(r =>
        {
            using var doc = JsonDocument.Parse(BuildJson(r));
            return doc.RootElement.Clone();
        }).ToList();
        return JsonSerializer.Serialize(new
        {
            schema = SummarySchemaVersion,
            generatedLocal = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            generatedUtc = DateTimeOffset.UtcNow,
            appVersion = NetDeckInfo.Version,
            count = runs.Count,
            runs = docs,
            localSnapshot = DescribeSnapshot(snapshot),
        }, JsonOpts);
    }

    private static object? DescribeSnapshot(LocalSnapshot? snapshot) => snapshot is null ? null : new
    {
        capturedUtc = snapshot.CapturedAt.ToUniversalTime(),
        source = "exportingDevice",
        redacted = false,
        sections = LocalSnapshotText.Describe(snapshot, hideIdentifiers: false),
    };

    // ---- CSV 摘要 ----

    private const string CsvHeader = "目标,检查项,结论,传输层,协议层,耗时（毫秒）,结论说明,状态,错误码";

    public static string BuildCsv(DiagnosisRun run)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CsvHeader);
        foreach (var p in run.Probes) sb.AppendLine(CsvRow(p));
        return sb.ToString();
    }

    /// <summary>多个任务合并的 CSV：在单任务列前加“开始时间、任务”。</summary>
    public static string BuildSummaryCsv(IReadOnlyList<DiagnosisRun> runs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("开始时间,任务," + CsvHeader);
        foreach (var run in runs)
        {
            foreach (var p in run.Probes)
                sb.AppendLine(string.Join(',', Csv(StartText(run)), Csv(TaskName(run)), CsvRow(p)));
        }
        return sb.ToString();
    }

    private static string CsvRow(ProbeRun p)
    {
        var verdict = ConclusionEvaluator.Evaluate(p);
        return string.Join(',',
            Csv(p.Parameters.RequestedTarget),
            Csv(DisplayText.ProbeTitle(p)),
            Csv(DisplayText.Level(verdict.Level)),
            Csv(DisplayText.Transport(p.Transport)),
            Csv(DisplayText.Protocol(p)),
            p.Elapsed is { } e ? ((int)e.TotalMilliseconds).ToString() : "",
            Csv(verdict.Rationale),
            Csv(DisplayText.ProbeState(p.State)),
            Csv(p.ErrorCode ?? ""));
    }

    /// <summary>
    /// CSV 单元格转义。以 = + - @ 开头的文本会被 Excel 当作公式，
    /// 目标等字段来自用户输入，前置单引号使其按文本显示。
    /// </summary>
    private static string Csv(string s) => $"\"{NeutralizeFormula(s).Replace("\"", "\"\"")}\"";

    private static string NeutralizeFormula(string s) =>
        s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + s : s;

    // ---- 剪贴板文本 ----

    /// <summary>
    /// 复制到剪贴板的制表符表格（每个检查项一行，含表头），可直接粘贴到 Excel、邮件或聊天工具。
    /// </summary>
    public static string BuildClipboardTable(IEnumerable<DiagnosisRun> runs)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join('\t', "开始时间", "任务", "目标", "检查项", "结论", "传输层", "协议层", "耗时", "说明"));
        foreach (var run in runs)
        {
            foreach (var p in run.Probes)
            {
                var verdict = ConclusionEvaluator.Evaluate(p);
                sb.AppendLine(string.Join('\t',
                    Cell(StartText(run)),
                    Cell(TaskName(run)),
                    Cell(p.Parameters.RequestedTarget),
                    Cell(DisplayText.ProbeTitle(p)),
                    Cell(DisplayText.Level(verdict.Level)),
                    Cell(DisplayText.Transport(p.Transport)),
                    Cell(DisplayText.Protocol(p)),
                    Cell(DisplayText.Elapsed(p.Elapsed)),
                    Cell(verdict.Rationale)));
            }
        }
        return sb.ToString();
    }

    /// <summary>制表符表格单元格：去掉制表符与换行，并防止被当作公式。</summary>
    private static string Cell(string s) =>
        NeutralizeFormula(s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));

    private static string StartText(DiagnosisRun run) =>
        run.StartUtc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";

    /// <summary>任务显示名：场景模板名称，否则任务类别（快速测试 / 批量任务）。</summary>
    public static string TaskName(DiagnosisRun run) =>
        run.Scenario?.TemplateName ?? run.Label ?? RunLabels.QuickTest;

}
