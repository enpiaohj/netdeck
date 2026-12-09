using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using NetDeck.Application;
using NetDeck.Application.Ai;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Reporting;

namespace NetDeck.Desktop.Pages;

public partial class ScenarioPage : UserControl
{
    public ObservableCollection<ScenarioStepRow> Rows { get; } = [];

    private DiagnosisRun? _lastRun;
    private CancellationTokenSource? _cts;

    private readonly ComboBox TargetInput;

    internal ScenarioPage(ComboBox target)
    {
        TargetInput = target;
        InitializeComponent();
        ResultGrid.ItemsSource = Rows;
        UiState.Bind(DomainInput, "domain");
        UiState.Bind(TargetDnsInput, "dns");
        ReloadTemplates();
        TemplateList.SelectionChanged += (_, _) => UpdateTemplateInfo();
        UpdateTemplateInfo();
        Loaded += (_, _) =>
        {
            if (NavigationState.PendingSavedTask is { Kind: "scenario" } saved && _cts is null)
            {
                NavigationState.PendingSavedTask = null;
                ApplySavedTask(saved);
                Run_Click(this, new RoutedEventArgs());
                return;
            }
            if (NavigationState.PendingScenarioTemplate is { } template)
            {
                NavigationState.PendingScenarioTemplate = null;
                SelectTemplate(template.TemplateId, template.Target);
            }
            if (NavigationState.PendingScenarioSearch is { } search)
            {
                NavigationState.PendingScenarioSearch = null;
                var items = (List<TemplateItem>)TemplateList.ItemsSource;
                var match = items.FirstOrDefault(i =>
                    i.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase));
                if (match is not null) SelectTemplate(match.Id, null, status: $"已选中与“{search}”匹配的模板。");
            }
            if (NavigationState.PendingScenarioRun is { } rerun)
            {
                NavigationState.PendingScenarioRun = null;
                TargetInput.Text = rerun.Target;
                TargetDnsInput.Text = rerun.DnsServer ?? "";
                var items = (List<TemplateItem>)TemplateList.ItemsSource;
                var idx = items.FindIndex(i => i.Id == rerun.ScenarioId);
                if (idx >= 0) TemplateList.SelectedIndex = idx;
            }
        };
    }

    private void ReloadTemplates()
    {
        var items = new List<TemplateItem>();
        // 列表项只显示名称（版本号会让名称过长），版本/来源/方向显示在列表下方的信息行
        foreach (var t in BuiltinTemplates.All)
            items.Add(new TemplateItem(t.Id, t.Name, t.Direction, null, $"{t.Version}",
                t.Steps));
        foreach (var u in AppServices.Instance.UserTemplates.All)
            items.Add(new TemplateItem(u.Id, $"{u.Name}（自定义）", u.Direction, u.Id, $"{u.Version}",
                u.Steps));
        TemplateList.ItemsSource = items;
        if (TemplateList.SelectedIndex < 0) TemplateList.SelectedIndex = 0;
    }

    /// <summary>选中指定模板；目标非空时填入目标输入框。</summary>
    private void SelectTemplate(string id, string? target, string? status = null)
    {
        var items = (List<TemplateItem>)TemplateList.ItemsSource;
        var index = items.FindIndex(i => i.Id == id);
        if (index >= 0) TemplateList.SelectedIndex = index;
        if (target is { Length: > 0 }) TargetInput.Text = target;
        if (status is not null) ProgressText.Text = status;
    }

    /// <summary>应用常用任务的场景参数。</summary>
    private void ApplySavedTask(SavedTask saved)
    {
        SelectTemplate(saved.Config.ScenarioId, saved.Targets.FirstOrDefault());
        DomainInput.Text = saved.Config.Domain;
        TargetDnsInput.Text = saved.Config.TargetDnsServer ?? "";
        ProgressText.Text = $"已带入常用任务“{saved.Name}”。";
    }

    private bool TryReadTargetDns(out IPAddress? server)
    {
        if (DnsServerNameResolver.TryParseServer(TargetDnsInput.Text, out server)) return true;
        ProgressText.Text = "请输入有效的 DNS 服务器 IP 地址。";
        TargetDnsInput.Focus();
        return false;
    }

    /// <summary>把当前场景参数保存为常用任务。</summary>
    private async void SaveTask_Click(object sender, RoutedEventArgs e)
    {
        if (TemplateList.SelectedItem is not TemplateItem item)
        {
            ProgressText.Text = "请先选择场景模板。";
            return;
        }
        var target = TargetInput.Text.Trim();
        if (target.Length == 0)
        {
            ProgressText.Text = "请先填写目标主机。";
            TargetInput.Focus();
            return;
        }
        if (!TryReadTargetDns(out var dnsServer)) return;
        var domain = DomainInput.Text.Trim();
        var content = domain.Length > 0 ? $"{item.Name}｜域 {domain}" : item.Name;
        if (dnsServer is not null) content += $"｜目标解析 DNS {dnsServer}";
        var dialog = new SaveTaskWindow("场景诊断", $"{target} {item.Name}", content)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;

        var config = new SavedTaskConfig
        {
            ScenarioId = item.Id,
            Domain = domain,
            TargetDnsServer = dnsServer?.ToString(),
            SourceAdapterName = SourceSelection.SelectedAdapterName ?? "",
        };
        try
        {
            var saved = await AppServices.Instance.SavedTasks.SaveAsync(dialog.TaskName, "scenario", [target], config)
                .ConfigureAwait(true);
            ProgressText.Text = $"已保存常用任务“{saved.Name}”，可在首页一键运行。";
        }
        catch (InvalidOperationException ex)
        {
            ProgressText.Text = ex.Message;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            AppLog.Warn($"保存常用任务失败：{ex.Message}");
            ProgressText.Text = "无法保存常用任务，请检查本地数据库后重试。";
        }
    }

    private void SaveTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (TemplateList.SelectedItem is not TemplateItem item) return;
        if (item.UserFileId is not null)
        {
            MessageBox.Show("这已是自定义模板。当前请直接编辑 user-templates.json，后续版本将提供编辑器。", "NetDeck");
            return;
        }
        var source = BuiltinTemplates.Find(item.Id);
        if (source is null) return;

        var name = source.Name + "（副本）";
        AppServices.Instance.UserTemplates.CreateFromBuiltin(source, name);
        ReloadTemplates();
        AppServices.Instance.PublishStatus($"已创建自定义模板“{name}”。内置模板为只读，修改副本不会影响历史报告。");
    }

    private sealed record TemplateItem(
        string Id, string Name, string Direction, string? UserFileId, string Version, IReadOnlyList<ScenarioStep> Steps)
    {
        public bool UsesSql => Steps.Any(st => st.ProbeType == ProbeType.SqlServer);
        // 自动化名称/读屏取 ToString，避免显示 record 默认文本
        public override string ToString() => Name;
    }

    /// <summary>选中模板的来源、版本与方向。</summary>
    private void UpdateTemplateInfo()
    {
        // SQL Server 场景显示“实例/端口”输入（此类场景用不到域），其余显示“域”
        var usesSql = TemplateList.SelectedItem is TemplateItem { UsesSql: true };
        SqlPanel.Visibility = usesSql ? Visibility.Visible : Visibility.Collapsed;
        DomainPanel.Visibility = usesSql ? Visibility.Collapsed : Visibility.Visible;

        StepPreview.ItemsSource = (TemplateList.SelectedItem as TemplateItem)?.Steps
            .Select((step, i) => new { Number = i + 1, step.Name }).ToArray();
        TemplateInfo.Text = TemplateList.SelectedItem is TemplateItem t
            ? $"{(t.UserFileId is null ? "内置模板" : "自定义模板")} v{t.Version}\n方向：{t.Direction}"
            : "";
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || TemplateList.SelectedItem is not TemplateItem item)
            return;

        var target = TargetInput.Text.Trim();
        var domain = DomainInput.Text.Trim();
        if (target.Length == 0)
        {
            ProgressText.Text = "请输入目标主机";
            TargetInput.Focus();
            return;
        }

        if (!TryReadTargetDns(out var dnsServer)) return;

        var isLiteral = IPAddress.TryParse(target, out var literal);
        IPAddress? dnsSource = null;
        if (dnsServer is not null)
        {
            var (address, error) = SourceSelection.Resolve(dnsServer.AddressFamily);
            if (!isLiteral && error is not null)
            {
                ProgressText.Text = $"无法向指定的 DNS 服务器发送查询。{error}";
                return;
            }
            dnsSource = address;
        }

        var (source, sourceError) = SourceSelection.Resolve(literal?.AddressFamily ?? AddressFamily.InterNetwork);
        IPAddress? alternateSource = null;
        if (!isLiteral && dnsServer is not null)
        {
            // 主机名优先使用 IPv4，同时允许只有 AAAA 记录的目标经所选网卡连接。
            var (ipv6Source, ipv6Error) = SourceSelection.Resolve(AddressFamily.InterNetworkV6);
            if (source is null && ipv6Source is not null)
                (source, sourceError) = (ipv6Source, ipv6Error);
            else
                alternateSource = ipv6Source;
        }
        if (sourceError is not null)
        {
            ProgressText.Text = sourceError;
            return;
        }

        var sqlTarget = item.UsesSql
            ? SqlTargetParser.Parse(SqlInput.Text)
            : new SqlTargetParser.Result(null, null, null);
        if (sqlTarget.Error is not null)
        {
            ProgressText.Text = sqlTarget.Error;
            SqlInput.Focus();
            return;
        }

        UiState.Remember(TargetInput, "target");
        if (domain.Length > 0) UiState.Remember(DomainInput, "domain");
        if (dnsServer is not null) UiState.Remember(TargetDnsInput, "dns");

        var request = new DiagnosisRequest
        {
            RequestedTarget = target,
            ScenarioId = item.Id,
            DomainName = domain.Length > 0 ? domain : null,
            SourceAddress = source,
            AlternateSourceAddress = alternateSource,
            TargetDnsServer = dnsServer,
            TargetDnsSourceAddress = dnsSource,
            SqlInstanceName = sqlTarget.InstanceName,
            SqlFixedPort = sqlTarget.Port,
            Timeout = TimeSpan.FromSeconds(3),
        };

        // 用户自定义模板：以固化快照参与执行（版本进入报告）
        if (item.UserFileId is { } fileId)
        {
            var file = AppServices.Instance.UserTemplates.All
                .FirstOrDefault(u => u.Id == fileId);
            if (file is not null)
                request = request with { CustomTemplate = AppServices.Instance.UserTemplates.ToTemplate(file) };
        }

        var services = AppServices.Instance;
        var capture = CaptureToggle.IsChecked == true
            ? (ITaskCaptureHook)services.CaptureController
            : null;
        ResetResults();
        RunButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        ProgressText.Text = "正在准备…";

        var cts = new CancellationTokenSource();
        _cts = cts;
        DiagnosisOutcome outcome;
        try
        {
            ActivityState.Begin(this, "scenario", $"场景诊断 {target}");
            outcome = await services.Orchestrator.ExecuteAsync(
                request,
                services.PersistenceReady ? services.Repository : null,
                capture, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消";
            return;
        }
        catch (Exception ex)
        {
            AppLog.Error("场景诊断执行异常", ex);
            ProgressText.Text = $"执行失败：{ex.Message}";
            return;
        }
        finally
        {
            _cts = null;
            cts.Dispose();
            ActivityState.End(this);
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
        }
        var run = outcome.Run;
        _lastRun = run;
        RenderRun(run);

        // 报告导出到报告位置（默认：程序所在文件夹下的日期目录），并登记到历史
        var exported = await ReportActions.AutoExportIfEnabledAsync(run).ConfigureAwait(true);
        if (!ReferenceEquals(_lastRun, run)) return;
        ExportButton.IsEnabled = ExportCopyButton.IsEnabled = true;
        var summary = run.Probes.FirstOrDefault()?.Parameters.Extra.GetValueOrDefault("__phase") == "targetResolution"
            ? "未获得可用的目标地址。未连接目标，后续检查未执行。"
            : run.TerminationReason is not null ? "诊断已停止。原因见诊断证据。" : "诊断已完成。";
        ProgressText.Text = $"{summary} {(exported.Success && exported.HtmlPath is not null ? "报告已生成。" : exported.Message)}";
        ProgressText.ToolTip = exported.Message;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not { } cts) return;
        ProgressText.Text = "正在取消…";
        cts.Cancel();
    }

    private void ClearResults_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || _lastRun is null) return;
        ResetResults();
        UpdateTemplateInfo();
        ProgressText.Text = "已清除诊断结果。";
    }

    private void ResetResults()
    {
        _lastRun = null;
        ClearResultsButton.Visibility = Visibility.Collapsed;
        AiButton.IsEnabled = false;
        ExportButton.IsEnabled = ExportCopyButton.IsEnabled = false;
        StatCards.Visibility = Visibility.Collapsed;
        TimelineToggle.Visibility = Visibility.Collapsed;
        ShowTimeline(false);
        EventTimeline.Items.Clear();
        ResultTitle.Text = "计划检查步骤";
        ResultCoverage.Visibility = Visibility.Collapsed;
        EvidenceSummaryButton.Visibility = Visibility.Collapsed;
        ProgressText.ToolTip = null;
        Rows.Clear();
        EvidenceBox.Clear();
    }

    private void RenderRun(DiagnosisRun run)
    {
        ResultTitle.Text = run.Scenario is null
            ? "诊断概览"
            : $"{run.Scenario.TemplateName}（{run.Scenario.Direction}）";

        int no = 1;
        int pass = 0, connectable = 0, warn = 0, unconfirmed = 0, fail = 0, notChecked = 0;
        EventTimeline.Items.Clear();
        foreach (var p in run.Probes)
        {
            var level = UiText.LevelOfRun(p);
            var grade = ResultGrading.Of(p);
            var resolutionFailed = p.Transport == TransportOutcome.NameResolutionFailed;
            switch (grade)
            {
                case ResultGrade.Usable: pass++; break;
                case ResultGrade.Connectable: pass++; connectable++; break;
                case ResultGrade.Warning: warn++; break;
                case ResultGrade.Unconfirmed: unconfirmed++; break;
                case ResultGrade.Fail: fail++; break;
                case ResultGrade.NotChecked: notChecked++; break;
            }
            var name = p.Parameters.Extra.GetValueOrDefault("__stepName") ?? UiText.ProbeName(p.Parameters.ProbeType);
            Rows.Add(new ScenarioStepRow
            {
                No = no,
                Name = name,
                Note = resolutionFailed ? "未连接目标。" : grade == ResultGrade.NotChecked ? "选择查看原因。" : null,
                Level = grade == ResultGrade.Usable ? "通过" : DisplayText.Grade(grade),
                LevelBrush = UiText.LevelBrush(level),
                Transport = resolutionFailed ? "未执行" : UiText.Transport(p.Transport),
                Protocol = UiText.Protocol(p.Protocol),
                Elapsed = UiText.Elapsed(p.Elapsed),
            });
            foreach (var obs in p.Observations.Take(2))
            {
                EventTimeline.Items.Add(new TimelineItem
                {
                    Time = obs.ObservedUtc.LocalDateTime.ToString("HH:mm:ss.fff"),
                    Text = $"[{name}] {obs.Text}",
                    DotBrush = UiText.LevelBrush(level),
                });
            }
            no++;
        }

        AiButton.IsEnabled = true;
        ClearResultsButton.Visibility = Visibility.Visible;

        // KPI 统计卡 + 汇总标题（概念图 01）
        StatCards.Visibility = Visibility.Visible;
        KpiPass.Text = pass.ToString();
        KpiWarn.Text = warn.ToString();
        KpiUnconfirmed.Text = unconfirmed.ToString();
        KpiFail.Text = fail.ToString();
        ResultCoverage.Text = $"已执行 {run.Probes.Count - notChecked} 项 · 未检查 {notChecked} 项"
            + (connectable > 0 ? $" · 仅传输层通过 {connectable} 项" : "");
        ResultCoverage.Visibility = Visibility.Visible;
        TimelineToggle.Visibility = EventTimeline.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderEvidenceSummary(run);
    }

    private void TimelineToggle_Click(object sender, RoutedEventArgs e) => ShowTimeline(!TimelinePanel.IsVisible);

    private void ShowTimeline(bool visible)
    {
        TimelineToggle.Content = visible ? "返回结果" : "查看时间线";
        TimelinePanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ResultTablePanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderEvidenceSummary(DiagnosisRun run)
    {
        EvidenceSummaryButton.Visibility = Visibility.Collapsed;
        EvidenceBox.Text = $"目标：{run.RequestedTarget}\n";
        if (IPAddress.TryParse(run.RequestedTarget, out _))
            EvidenceBox.AppendText("目标为 IP 地址，无需解析。\n");
        else
        {
            var server = run.Probes.FirstOrDefault()?.Parameters.TargetDnsServer;
            EvidenceBox.AppendText($"目标解析：{(server is null ? "系统解析" : $"DNS {server}")}\n");
            EvidenceBox.AppendText(run.ResolvedAddresses.Count > 0
                ? $"解析地址：{string.Join("、", run.ResolvedAddresses)}\n" : "未获得可用的目标地址。\n");
        }
        if (run.TerminationReason is { } termination && run.Findings.Count == 0)
            EvidenceBox.AppendText($"终止原因：{termination}\n");
        EvidenceBox.AppendText("\n");
        foreach (var f in run.Findings)
        {
            EvidenceBox.AppendText($"{LevelText(f.Level)}\n");
            foreach (var fact in f.ObservedFacts)
                EvidenceBox.AppendText($"  事实：{fact}\n");
            if (f.Inference is not null)
                EvidenceBox.AppendText($"  推断：{f.Inference}\n");
            foreach (var lim in f.Limitations)
                EvidenceBox.AppendText($"  限制：{lim}\n");
            foreach (var step in f.NextSteps)
                EvidenceBox.AppendText($"  下一步：{step}\n");
            EvidenceBox.AppendText("\n");
        }
        EvidenceBox.ScrollToHome();
    }

    private void ResultGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_lastRun is not { } run) return;
        if (ResultGrid.SelectedItem is not ScenarioStepRow row || row.No > run.Probes.Count)
        {
            RenderEvidenceSummary(run);
            return;
        }

        var probe = run.Probes[row.No - 1];
        EvidenceSummaryButton.Visibility = Visibility.Visible;
        EvidenceBox.Text = $"{row.Name}\n结论：{row.Level}。\n传输层：{row.Transport}，协议层：{row.Protocol}。\n\n";
        foreach (var obs in probe.Observations.Select(o => o.Text).Distinct())
            EvidenceBox.AppendText($"{obs}\n");
        if (probe.Observations.Count == 0)
        {
            if (probe.TransportDetail is { } transport) EvidenceBox.AppendText($"{transport}\n");
            if (probe.ProtocolDetail is { } protocol) EvidenceBox.AppendText($"{protocol}\n");
        }
        EvidenceBox.ScrollToHome();
    }

    private void EvidenceSummary_Click(object sender, RoutedEventArgs e)
    {
        ResultGrid.SelectedIndex = -1;
        ResultGrid.Focus();
    }

    private void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is null) return;
        AiAnalysisWindow.Open(
            $"场景诊断 {_lastRun.RequestedTarget}", AiPromptBuilder.BuildRunContext(_lastRun));
    }

    /// <summary>打开本次诊断的报告；文件已被移走或尚未生成时自动重新导出。</summary>
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is not { } run) return;
        var report = await ReportActions.ExportRunAsync(run).ConfigureAwait(true);
        if (!ReferenceEquals(_lastRun, run)) return;
        ProgressText.Text = report.Message;
        if (report.Success && report.HtmlPath is { } path && ReportActions.OpenFile(path) is { } error)
            ProgressText.Text += $"。{error}";
    }

    private async void ExportCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is not { } run || !ExportCopyButton.IsEnabled) return;
        if (ReportExportWindow.ChooseSnapshot(Window.GetWindow(this)) is not { } includeSnapshot) return;
        ExportButton.IsEnabled = ExportCopyButton.IsEnabled = false;
        try
        {
            if (includeSnapshot) ProgressText.Text = "正在采集本机快照并导出报告。";
            var outcome = await ReportActions.ExportRunAsync(run, includeSnapshot);
            if (ReferenceEquals(_lastRun, run)) ProgressText.Text = outcome.Message;
        }
        finally
        {
            if (ReferenceEquals(_lastRun, run)) ExportButton.IsEnabled = ExportCopyButton.IsEnabled = true;
        }
    }

    private static string LevelText(ConclusionLevel level) => level switch
    {
        ConclusionLevel.Pass => "通过",
        ConclusionLevel.Warning => "警告",
        ConclusionLevel.Fail => "失败",
        ConclusionLevel.Unconfirmed => "未确认",
        ConclusionLevel.NotChecked => "未检查",
        ConclusionLevel.Skipped => "跳过",
        ConclusionLevel.Canceled => "已取消",
        _ => level.ToString(),
    };
}

public record ScenarioStepRow
{
    public string? Note { get; init; }
    public required int No { get; init; }
    public required string Name { get; init; }
    public required string Level { get; init; }
    public required System.Windows.Media.Brush LevelBrush { get; init; }
    public required string Transport { get; init; }
    public required string Protocol { get; init; }
    public required string Elapsed { get; init; }

    /// <summary>无障碍与列表项的显示名称（不使用记录类型的默认文本）。</summary>
    public override string ToString() => $"{No}. {Name}，{Level}，{Transport}，{Protocol}，{Elapsed}";
}

public record TimelineItem
{
    public required string Time { get; init; }
    public required string Text { get; init; }
    public required System.Windows.Media.Brush DotBrush { get; init; }

    /// <summary>无障碍与列表项的显示名称（不使用记录类型的默认文本）。</summary>
    public override string ToString() => $"{Time} {Text}";
}
