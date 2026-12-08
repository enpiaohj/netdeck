using System.Text;
using NetDeck.Domain;

namespace NetDeck.Reporting;

public static partial class ReportBuilder
{
    private const int AttentionPreviewLimit = 8;

    private sealed record ReportCheck(string Id, DiagnosisRun Run, ProbeRun Probe, ConclusionVerdict Verdict)
    {
        public string Target => Probe.Parameters.RequestedTarget;
        public string Title => DisplayText.ProbeTitle(Probe);
        public ConclusionLevel Level => Verdict.Level;
        public string Label => ReportLabel(Probe, Level);
    }

    public static string BuildHtml(DiagnosisRun run, LocalSnapshot? snapshot = null)
    {
        var sb = new StringBuilder(64 * 1024);
        var checks = Checks(run, 1);
        AppendHead(sb, $"{NetDeckInfo.ProductName} 诊断报告", $"{TaskName(run)} · {run.RequestedTarget}",
            $"测试源：{GroupSource(run, checks)} · 开始时间：{FormatReportTime(run.StartUtc)}");
        AppendNavigation(sb, [("overview", "结果概览"), ("checks", "全部检查"), ("details-1", "逐项证据"),
            ("context-1", "任务信息")], snapshot);
        AppendOverview(sb, checks, [run]);
        AppendRunChecks(sb, run, checks);
        AppendRunDetails(sb, run, checks, 1, 2);
        if (snapshot is not null) AppendSnapshot(sb, snapshot);
        AppendFooter(sb);
        return sb.ToString();
    }

    /// <summary>先给出整份报告的概览和检查总表，再按任务保留逐项证据。</summary>
    public static string BuildSummaryHtml(IReadOnlyList<DiagnosisRun> runs, LocalSnapshot? snapshot = null)
    {
        var sb = new StringBuilder(128 * 1024);
        var sections = runs.Select((run, i) => (Run: run, Number: i + 1, Checks: Checks(run, i + 1))).ToArray();
        var checks = sections.SelectMany(section => section.Checks).ToArray();
        AppendHead(sb, $"{NetDeckInfo.ProductName} 诊断汇总报告", $"共 {runs.Count} 项任务");
        AppendNavigation(sb, [("overview", "结果概览"), ("checks", "全部检查"), ("runs", "各任务详情")], snapshot);
        AppendOverview(sb, checks, runs);

        sb.Append("<section id='checks'><h2>全部检查 <span class='muted'>").Append(checks.Length).Append(" 项</span></h2>");
        if (checks.Length > 0)
        {
            AppendTableStart(sb, includeTask: true);
            foreach (var section in sections)
            foreach (var group in GroupChecks(section.Checks))
            {
                sb.Append("<tbody><tr class='group'><th scope='rowgroup' colspan='8'>")
                  .Append("<a href='#run-").Append(section.Number).Append("'>").Append(E(TaskName(section.Run)))
                  .Append("</a> · ").Append(E(GroupSource(section.Run, group))).Append(" -> ").Append(E(group.Key))
                  .Append("（").Append(group.Count()).Append(" 项）</th></tr>");
                foreach (var check in group) AppendCheckRow(sb, check, includeTask: true);
                sb.Append("</tbody>");
            }
            sb.Append("</table></div>");
        }
        else sb.Append("<p class='muted'>暂无检查结果。</p>");
        sb.Append("</section>");

        sb.Append("<section id='runs'><h2>各任务详情</h2>");
        foreach (var section in sections)
        {
            sb.Append("<article class='report-run' id='run-").Append(section.Number).Append("'><h3>")
              .Append(E(TaskName(section.Run))).Append(" · ").Append(E(section.Run.RequestedTarget)).Append("</h3>");
            AppendRunDetails(sb, section.Run, section.Checks, section.Number, 4);
            sb.Append("</article>");
        }
        if (sections.Length == 0) sb.Append("<p class='muted'>没有任务可供查看。</p>");
        sb.Append("</section>");
        if (snapshot is not null) AppendSnapshot(sb, snapshot);
        AppendFooter(sb);
        return sb.ToString();
    }

    private static ReportCheck[] Checks(DiagnosisRun run, int number) =>
        run.Probes.Select((p, i) => new ReportCheck($"check-{number}-{i + 1}", run, p, ConclusionEvaluator.Evaluate(p))).ToArray();

    private static IEnumerable<IGrouping<string, ReportCheck>> GroupChecks(IEnumerable<ReportCheck> checks) =>
        checks.GroupBy(check => TargetHost.Of(check.Target), StringComparer.OrdinalIgnoreCase);

    private static void AppendNavigation(StringBuilder sb, IEnumerable<(string Id, string Text)> items, LocalSnapshot? snapshot)
    {
        sb.Append("<nav class='report-nav' aria-label='报告目录'>");
        foreach (var (id, text) in items)
            sb.Append("<a href='#").Append(id).Append("'>").Append(E(text)).Append("</a>");
        if (snapshot is not null) sb.Append("<a href='#local-snapshot'>本机快照</a>");
        sb.Append("</nav><main id='report-main'>");
    }

    private static void AppendOverview(StringBuilder sb, IReadOnlyList<ReportCheck> checks, IReadOnlyList<DiagnosisRun> runs)
    {
        var attention = checks.Where(check => check.Level is ConclusionLevel.Fail or ConclusionLevel.Unconfirmed or ConclusionLevel.Warning)
            .OrderBy(check => check.Level switch { ConclusionLevel.Fail => 0, ConclusionLevel.Unconfirmed => 1, _ => 2 }).ToArray();
        var connectable = checks.Count(check => IsTcpOnly(check.Probe, check.Level));
        var passed = checks.Count(check => check.Level == ConclusionLevel.Pass) - connectable;
        var incomplete = checks.Count - passed - connectable - attention.Length;
        var ended = runs.Where(run => !string.IsNullOrWhiteSpace(run.TerminationReason) ||
            run.State is RunState.Failed or RunState.Canceled).ToArray();
        sb.Append("<section class='overview' id='overview'><h2>结果概览</h2>");
        if (checks.Count > 0)
            sb.Append("<p class='summary-line'>").Append(E(SummarySentence(checks.Count, passed, connectable, attention.Length, incomplete))).Append("</p>");
        sb.Append("<dl class='metrics'>");
        Metric("检查项", checks.Count);
        Metric("通过", passed);
        Metric("可连接", connectable);
        Metric("需关注", attention.Length);
        Metric("未完成", incomplete);
        sb.Append("</dl>");
        if (checks.Count == 0)
            sb.Append("<p>本次没有检查结果。</p>");
        else if (attention.Length == 0 && incomplete == 0 && ended.Length == 0)
            sb.Append("<p>本次执行的检查符合所选预期。</p>");
        if (connectable > 0)
            sb.Append("<p class='muted'>「可连接」表示端口连接成功，应用服务的可用性仍需验证。</p>");
        if (incomplete > 0)
            sb.Append("<p class='muted'>「未完成」包括未检查、跳过和已取消的项目。</p>");
        if (ended.Length > 0)
        {
            var text = runs.Count == 1
                ? $"任务提前结束：{TerminationText(ended[0])}"
                : $"有 {ended.Length} 项任务提前结束。";
            sb.Append("<p class='warn'>").Append(E(text)).Append("</p>");
        }

        if (attention.Length > 0)
        {
            sb.Append("<h3>优先查看</h3><ol class='priority'>");
            foreach (var check in attention.Take(AttentionPreviewLimit))
            {
                sb.Append("<li>");
                AppendBadge(sb, check);
                sb.Append(" <a href='#").Append(check.Id).Append("'>").Append(E(check.Title)).Append(" · ")
                  .Append(E(check.Target)).Append("</a>");
                if (runs.Count > 1)
                    sb.Append("<span class='muted task-note'>").Append(E($"{TaskName(check.Run)} · {StartText(check.Run)}")).Append("</span>");
                sb.Append("<p>").Append(E(CheckNote(check.Probe, check.Verdict))).Append("</p>")
                  .Append("<p><strong class='next-label'>下一步</strong>").Append(E(ResultGrading.NextStep(check.Probe))).Append("</p></li>");
            }
            sb.Append("</ol>");
            if (attention.Length > AttentionPreviewLimit)
                sb.Append("<p><a href='#checks'>在全部检查中查看其余 ").Append(attention.Length - AttentionPreviewLimit)
                  .Append(" 项需关注结果</a></p>");
        }
        sb.Append("</section>");

        void Metric(string label, int number) =>
            sb.Append("<div><dt>").Append(label).Append("</dt><dd>").Append(number).Append("</dd></div>");
    }

    /// <summary>概览顶部的一句话结论：先说总数，再说需要处理的项目。</summary>
    private static string SummarySentence(int total, int passed, int connectable, int attention, int incomplete)
    {
        var parts = new List<string>();
        if (passed > 0) parts.Add($"{passed} 项通过");
        if (connectable > 0) parts.Add($"{connectable} 项可连接");
        if (attention > 0) parts.Add($"{attention} 项需要处理");
        if (incomplete > 0) parts.Add($"{incomplete} 项未完成");
        var tail = attention > 0 ? "请先查看下方“优先查看”。" : incomplete > 0 ? "未完成的项目没有得出结论。" : "没有需要处理的项目。";
        return $"本次共检查 {total} 项：{string.Join("、", parts)}。{tail}";
    }

    private static string TerminationText(DiagnosisRun run) => !string.IsNullOrWhiteSpace(run.TerminationReason)
        ? run.TerminationReason : run.State == RunState.Canceled ? "已取消。" : "未能完成。";

    private static void AppendRunChecks(StringBuilder sb, DiagnosisRun run, IReadOnlyList<ReportCheck> checks)
    {
        var groups = GroupChecks(checks).ToArray();
        sb.Append("<section id='checks'><h2>").Append(groups.Length > 1
            ? $"检查项（{checks.Count} 项，{groups.Length} 台目标）" : $"检查项（{checks.Count} 项）").Append("</h2>");
        foreach (var group in groups)
        {
            if (groups.Length > 1) AppendHostHeading(sb, 3, run, group);
            AppendTableStart(sb, includeTask: false);
            sb.Append("<tbody>");
            foreach (var check in group) AppendCheckRow(sb, check, includeTask: false);
            sb.Append("</tbody></table></div>");
        }
        if (groups.Length == 0) sb.Append("<p class='muted'>暂无检查结果。</p>");
        sb.Append("</section>");
    }

    private static void AppendTableStart(StringBuilder sb, bool includeTask)
    {
        sb.Append("<div class='table-scroll' tabindex='0' role='region' aria-label='检查结果表'><table class='checks'><thead><tr>");
        if (includeTask) sb.Append("<th scope='col'>开始时间</th><th scope='col'>任务</th>");
        sb.Append("<th scope='col'>目标</th><th scope='col'>检查项</th><th scope='col'>结论</th>")
          .Append("<th scope='col'>传输层</th><th scope='col'>协议层</th><th scope='col'>耗时</th></tr></thead>");
    }

    private static void AppendCheckRow(StringBuilder sb, ReportCheck check, bool includeTask)
    {
        var probe = check.Probe;
        sb.Append("<tr>");
        if (includeTask)
            sb.Append("<td>").Append(E(StartText(check.Run))).Append("</td><td>").Append(E(TaskName(check.Run))).Append("</td>");
        sb.Append("<td>").Append(E(check.Target)).Append("</td><td><a href='#").Append(check.Id).Append("'>")
          .Append(E(check.Title)).Append("</a></td><td>");
        AppendBadge(sb, check);
        sb.Append("</td><td>").Append(E(DisplayText.Transport(probe.Transport)))
          .Append("</td><td>").Append(E(DisplayText.Protocol(probe)))
          .Append("</td><td class='elapsed'>").Append(E(DisplayText.Elapsed(probe.Elapsed))).Append("</td></tr>");
    }

    private static void AppendRunDetails(StringBuilder sb, DiagnosisRun run, ReportCheck[] checks, int number, int level)
    {
        sb.Append("<section id='details-").Append(number).Append("'><h").Append(level).Append(">逐项证据</h").Append(level).Append(">");
        var groups = GroupChecks(checks).ToArray();
        foreach (var group in groups)
        {
            if (groups.Length > 1) AppendHostHeading(sb, level + 1, run, group);
            foreach (var check in group) AppendEvidence(sb, check);
        }
        if (checks.Length == 0) sb.Append("<p class='muted'>本次没有逐项证据。</p>");
        sb.Append("</section>");

        AppendContext(sb, run, number);
        if (run.Findings.Count > 0) AppendFindings(sb, run.Findings);
        if (run.Artifacts.Count > 0) AppendAttachments(sb, run.Artifacts, level);
    }

    private static void AppendEvidence(StringBuilder sb, ReportCheck check)
    {
        var p = check.Probe;
        sb.Append("<details class='evidence'><summary><strong>").Append(E(check.Title)).Append("</strong> · ")
          .Append(E(check.Target)).Append(" ");
        AppendBadge(sb, check);
        // 链接指向折叠区域内的结论。浏览器定位片段时会展开这项证据。
        var note = CheckNote(p, check.Verdict);
        sb.Append("</summary><div class='evidence-body' id='").Append(check.Id).Append("'><p><strong class='next-label'>结论</strong>")
          .Append(E(note)).Append("</p>");
        if (NeedsCheckAction(p, check.Level))
            sb.Append("<p><strong class='next-label'>下一步</strong>").Append(E(ResultGrading.NextStep(p))).Append("</p>");
        var extra = new[] { p.TransportDetail, p.ProtocolDetail, check.Verdict.Rationale }.OfType<string>()
            .Where(detail => !string.IsNullOrWhiteSpace(detail) && detail != note).Distinct();
        foreach (var detail in extra) sb.Append("<p>").Append(E(detail)).Append("</p>");
        sb.Append("<dl class='kv'>");
        Field(sb, "实际源地址", p.SourceAddress ?? "未记录");
        Field(sb, "目标地址", p.ResolvedAddresses.Count > 0 ? string.Join("、", p.ResolvedAddresses) : "未记录");
        Field(sb, "参数", DisplayText.Parameters(p.Parameters));
        if (p.Stages.Count > 0)
            Field(sb, "阶段耗时", string.Join("；", p.Stages.Select(stage => $"{stage.Stage} {DisplayText.Elapsed(stage.Duration)}")));
        if (check.Verdict.Limitations.Count > 0)
            Field(sb, "观察范围", string.Join("；", check.Verdict.Limitations));
        sb.Append("</dl>");
        // 与上方“结论”完全相同的观察不重复列出；其余观察按时间顺序保留
        var observations = p.Observations.Where(obs => obs.Text != note).ToArray();
        if (p.Observations.Count == 0) sb.Append("<p class='observation-title'><strong>观察事实</strong></p><p class='muted'>无观察记录。</p>");
        else if (observations.Length > 0)
        {
            sb.Append("<p class='observation-title'><strong>观察事实</strong></p><ol class='observations'>");
            foreach (var obs in observations)
                sb.Append("<li><span class='muted'>").Append(E(obs.ObservedUtc.LocalDateTime.ToString("HH:mm:ss.fff")))
                  .Append("</span> ").Append(E(obs.Text)).Append("</li>");
            sb.Append("</ol>");
        }
        sb.Append("<p class='evidence-links'><a href='#checks'>返回检查表</a> · <a href='#overview'>返回结果概览</a></p>")
          .Append("</div></details>");
    }

    private static void AppendContext(StringBuilder sb, DiagnosisRun run, int number)
    {
        sb.Append("<details class='context'><summary>任务信息</summary><dl class='kv' id='context-").Append(number).Append("'>");
        Field(sb, "任务 ID", run.Id.ToString());
        Field(sb, "源主机", run.SourceHost);
        Field(sb, "请求源地址", run.RequestedSourceAddress ?? "未指定");
        Field(sb, "源网卡", run.Adapter);
        Field(sb, "目标", run.RequestedTarget);
        Field(sb, "解析地址", string.Join("、", run.ResolvedAddresses));
        Field(sb, "开始时间", FormatReportTime(run.StartUtc));
        if (run.StartUtc is { } start) Field(sb, "开始时间（UTC）", start.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
        Field(sb, "结束时间", FormatReportTime(run.EndUtc));
        if (run.EndUtc is { } end) Field(sb, "结束时间（UTC）", end.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
        Field(sb, "运行权限", run.Elevated ? "管理员权限" : "标准用户权限");
        Field(sb, "应用版本", run.AppVersion);
        var recordedRules = run.Findings.Select(f => f.RuleVersion).Where(version => !string.IsNullOrWhiteSpace(version)).Distinct();
        Field(sb, "记录的规则版本", string.Join("、", recordedRules));
        Field(sb, "任务", run.Scenario is { } sc ? $"{sc.TemplateName}（{sc.TemplateId} v{sc.TemplateVersion}，{sc.Direction}）" : TaskName(run));
        if (!string.IsNullOrWhiteSpace(run.TerminationReason) || run.State is RunState.Failed or RunState.Canceled)
            Field(sb, "任务终止原因", TerminationText(run));
        sb.Append("</dl></details>");
    }

    private static void AppendFindings(StringBuilder sb, IEnumerable<Finding> findings)
    {
        sb.Append("<details class='context'><summary>任务级结论与建议</summary>");
        foreach (var finding in findings)
        {
            sb.Append("<div class='finding'><p><strong>").Append(E(DisplayText.Level(finding.Level))).Append("</strong></p>");
            foreach (var fact in finding.ObservedFacts) sb.Append("<p>").Append(E(fact)).Append("</p>");
            if (!string.IsNullOrWhiteSpace(finding.Inference)) sb.Append("<p>").Append(E(finding.Inference)).Append("</p>");
            if (finding.Limitations.Count > 0)
                sb.Append("<p class='muted'>观察范围：").Append(E(string.Join("；", finding.Limitations))).Append("</p>");
            if (finding.NextSteps.Count > 0)
            {
                sb.Append("<ul>");
                foreach (var step in finding.NextSteps) sb.Append("<li>").Append(E(step)).Append("</li>");
                sb.Append("</ul>");
            }
            sb.Append("</div>");
        }
        sb.Append("</details>");
    }

    private static void AppendAttachments(StringBuilder sb, IEnumerable<Artifact> artifacts, int level)
    {
        sb.Append("<h").Append(level).Append(">附件清单</h").Append(level).Append("><ul>");
        foreach (var artifact in artifacts)
        {
            var hash = artifact.Sha256;
            sb.Append("<li>").Append(E(Path.GetFileName(artifact.AbsolutePath))).Append("（").Append(artifact.Size)
              .Append(" 字节，SHA-256 ").Append(E(hash is { Length: > 16 } ? hash[..16] + "…" : hash ?? "—")).Append("）</li>");
        }
        sb.Append("</ul><p class='warn'>原始抓包与报告正文可能包含业务数据。对外分享前请先检查。</p>");
    }

    private static void AppendSnapshot(StringBuilder sb, LocalSnapshot snapshot)
    {
        sb.Append("<section id='local-snapshot'><h2>").Append(E(DisplayText.ProbeName(ProbeType.LocalSystemSnapshot)))
          .Append("</h2><p class='muted'>此快照在导出报告时从当前设备采集，设备可能与执行诊断的设备不同。内容包含计算机名、用户和网络地址。</p>")
          .Append("<p class='muted'>采集时间：").Append(E(LocalSnapshotText.FormatTime(snapshot.CapturedAt))).Append("</p>");
        foreach (var section in LocalSnapshotText.Describe(snapshot, hideIdentifiers: false))
        {
            sb.Append("<h3>").Append(E(section.Title)).Append("</h3><table>");
            foreach (var group in section.Groups)
            {
                if (group.Title is { } title) sb.Append("<tr><th colspan='2'>").Append(E(title)).Append("</th></tr>");
                foreach (var field in group.Fields)
                    sb.Append("<tr><th scope='row'>").Append(E(field.Label)).Append("</th><td class='preserve-lines'>")
                      .Append(E(field.Value)).Append("</td></tr>");
            }
            sb.Append("</table>");
        }
        sb.Append("</section>");
    }

    private static string FormatReportTime(DateTimeOffset? time) =>
        time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "未记录";

    private static void Field(StringBuilder sb, string label, string? value) =>
        sb.Append("<dt>").Append(E(label)).Append("</dt><dd>").Append(E(string.IsNullOrWhiteSpace(value) ? "未记录" : value)).Append("</dd>");

    private static string GroupSource(DiagnosisRun run, IEnumerable<ReportCheck> checks)
    {
        var sources = checks.Select(check => check.Probe.SourceAddress).Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (sources.Length == 1) return sources[0]!;
        if (sources.Length > 1 || run.Label == RunLabels.SourceCompare) return "多个源地址";
        return string.IsNullOrWhiteSpace(run.SourceHost) ? "本机" : run.SourceHost;
    }

    private static void AppendHostHeading(StringBuilder sb, int level, DiagnosisRun run, IGrouping<string, ReportCheck> group)
    {
        var summary = string.Join("、", group.GroupBy(check => check.Label).Select(checks => $"{checks.Key} {checks.Count()}"));
        sb.Append("<h").Append(level).Append(" class='host-group'>").Append(E(GroupSource(run, group)))
          .Append(" -> ").Append(E(group.Key)).Append(" <span class='muted'>").Append(E(summary))
          .Append("</span></h").Append(level).Append(">");
    }

    private static void AppendBadge(StringBuilder sb, ReportCheck check)
    {
        var style = IsTcpOnly(check.Probe, check.Level) || IsUdpReply(check.Probe, check.Level)
            ? "Reachable" : check.Level.ToString();
        sb.Append("<span class='badge lv-").Append(style).Append("'>").Append(E(check.Label)).Append("</span>");
    }

    private static bool IsTcpOnly(ProbeRun p, ConclusionLevel level) =>
        level == ConclusionLevel.Pass && p.Parameters.ProbeType == ProbeType.TcpConnect &&
        p.Protocol is ProtocolOutcome.NotExecuted or ProtocolOutcome.NotSupported;

    private static bool IsUdpReply(ProbeRun p, ConclusionLevel level) =>
        level == ConclusionLevel.Pass && p.Parameters.ProbeType == ProbeType.UdpDatagram &&
        p.Protocol is ProtocolOutcome.NotExecuted or ProtocolOutcome.NotSupported;

    private static string ReportLabel(ProbeRun p, ConclusionLevel level) => IsTcpOnly(p, level) ? "可连接"
        : IsUdpReply(p, level) ? "UDP 有应答" : DisplayText.Level(level);

    private static string CheckNote(ProbeRun p, ConclusionVerdict verdict)
    {
        if (verdict.Level == ConclusionLevel.Canceled) return verdict.Rationale;
        var details = p.Transport == TransportOutcome.Success
            ? new[] { p.ProtocolDetail, p.TransportDetail } : [p.TransportDetail, p.ProtocolDetail];
        return details.FirstOrDefault(detail => !string.IsNullOrWhiteSpace(detail))
            ?? (verdict.Level is ConclusionLevel.NotChecked or ConclusionLevel.Skipped
                ? p.Observations.FirstOrDefault()?.Text : null)
            ?? verdict.Rationale;
    }

    private static bool NeedsCheckAction(ProbeRun p, ConclusionLevel level) =>
        level != ConclusionLevel.Pass || IsTcpOnly(p, level) || IsUdpReply(p, level);

    private static string E(string text) => System.Net.WebUtility.HtmlEncode(text);

    private static void AppendHead(StringBuilder sb, string title, string subtitle, string? context = null)
    {
        sb.Append("""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">""")
          .Append("<title>").Append(E($"{title} · {subtitle}")).Append("</title><style>").Append(OfflineCss)
          .Append("</style></head><body><a class='skip-link' href='#report-main'>跳到正文</a><header><h1>").Append(E(title))
          .Append("</h1><p class='report-scope'>").Append(E(subtitle)).Append("</p>");
        if (context is not null) sb.Append("<p class='muted'>").Append(E(context)).Append("</p>");
        sb.Append("<p class='muted'>报告生成时间：").Append(E(FormatReportTime(DateTimeOffset.Now))).Append("</p></header>");
    }

    private static void AppendFooter(StringBuilder sb) =>
        sb.Append("</main><footer class='muted'>由 ").Append(E(NetDeckInfo.ProductName)).Append(" v")
          .Append(E(NetDeckInfo.Version)).Append(" 离线生成。</footer></body></html>");

    private const string OfflineCss = """
        :root{color-scheme:light;--ink:#172437;--muted:#536176;--rule:#dce4ee;--paper:#fff;--surface:#f4f7fb;--link:#154b9c}
        *{box-sizing:border-box}
        body{margin:0 auto;max-width:1160px;padding:clamp(16px,4vw,48px);font:15px/1.6 'Segoe UI','Microsoft YaHei UI',system-ui,sans-serif;color:var(--ink);background:var(--paper);overflow-wrap:anywhere}
        header{border-top:4px solid var(--link);padding:22px 0 4px}
        h1,h2,h3,h4,h5{line-height:1.35;margin:0 0 12px}
        h1{font-size:clamp(25px,5vw,36px);letter-spacing:-.025em}
        h2{font-size:21px}
        h3,h4,h5{font-size:16px}
        p{margin:5px 0 12px}
        .report-scope{font-size:17px;font-weight:600}
        a{color:var(--link);text-underline-offset:.19em}
        a:focus-visible,summary:focus-visible,.table-scroll:focus-visible{outline:3px solid #2563eb;outline-offset:3px;border-radius:3px}
        .skip-link{position:absolute;left:-10000px}
        .skip-link:focus{left:16px;top:12px;background:var(--paper);padding:8px;z-index:1}
        .report-nav{display:flex;flex-wrap:wrap;gap:8px 20px;margin:12px 0 20px;padding:10px 0;border-block:1px solid var(--rule)}
        main>section,.report-run,.report-run>section{margin-block:24px}
        .overview{background:var(--surface);padding:clamp(14px,3vw,24px);border:1px solid var(--rule);border-radius:12px}
        .metrics{display:grid;grid-template-columns:repeat(auto-fit,minmax(106px,1fr));gap:8px;margin:12px 0 14px}
        .metrics>div{padding:10px 12px;border-radius:8px;background:var(--paper);border:1px solid var(--rule)}
        .metrics dt{color:var(--muted);font-size:.9em}
        .metrics dd{margin:0;font-size:23px;font-weight:700;font-variant-numeric:tabular-nums}
        .priority{margin:0;padding-left:1.65em}
        .priority li{padding:9px 4px;border-bottom:1px solid var(--rule)}
        .priority li:last-child{border-bottom:0}
        .priority p{margin:4px 0 0}
        .next-label{margin-right:.55em}
        .task-note{display:block}
        .table-scroll{overflow-x:auto;border:1px solid var(--rule);border-radius:8px;margin-bottom:14px}
        table{border-collapse:collapse;width:100%;text-align:left}
        table.checks{min-width:600px}
        th,td{border-bottom:1px solid var(--rule);padding:8px 10px;vertical-align:top}
        th{background:var(--surface);font-weight:650}
        tbody tr:nth-child(even){background:#fafbfd}
        tbody tr:last-child td{border-bottom:0}
        tr.group th,.host-group{background:#eaf1fb}
        .summary-line{font-size:15px;font-weight:600;margin:4px 0 12px}
        .host-group{padding:7px 10px;border-radius:6px;margin-top:16px}
        .host-group .muted{margin-left:5px;font-weight:400}
        .elapsed{white-space:nowrap;font-variant-numeric:tabular-nums}
        .muted{color:var(--muted);font-size:.9em}
        .warn{color:#713807;background:#fff2d6;padding:9px 12px;border-radius:6px}
        .badge{display:inline-block;border-radius:6px;padding:1px 8px;font-size:.88em;font-weight:650;white-space:nowrap;background:#e8edf3;color:#344357}
        .lv-Pass{background:#dbf2e2;color:#165332}
        .lv-Reachable{background:#e4effd;color:#174887}
        .lv-Warning{background:#fff0d4;color:#713807}
        .lv-Fail{background:#fde6e6;color:#8b2525}
        details{margin:8px 0;border:1px solid var(--rule);border-radius:8px;padding:8px 12px}
        summary{cursor:pointer}
        .context summary{font-weight:650}
        .evidence-body{margin-top:10px;padding:4px 0}
        .evidence-body:target,.kv:target{border-left:3px solid #2563eb;padding-left:10px;scroll-margin-top:12px}
        .kv{display:grid;grid-template-columns:minmax(0,10em) minmax(0,1fr);gap:5px 12px;margin-block:12px}
        .kv dt{color:var(--muted)}
        .kv dd{margin:0}
        .observation-title{margin-top:16px}
        .observations{padding-left:1.6em}
        .observations li,.preserve-lines{white-space:pre-wrap}
        .finding{border-top:1px solid var(--rule);padding:10px 0}
        .report-run{border-top:1px solid var(--rule);padding-top:16px}
        footer{border-top:1px solid var(--rule);padding-top:12px}
        @media(max-width:540px){.kv{grid-template-columns:minmax(0,7em) minmax(0,1fr)}.metrics{grid-template-columns:repeat(auto-fit,minmax(82px,1fr))}.metrics>div{padding:7px 9px}.metrics dd{font-size:21px}}
        @media print{body{padding:0}.report-nav,.skip-link,.evidence-links{display:none}.table-scroll{overflow:visible}table.checks{min-width:0}thead{display:table-header-group}tr,.metrics>div{break-inside:avoid}}
        """;
}
