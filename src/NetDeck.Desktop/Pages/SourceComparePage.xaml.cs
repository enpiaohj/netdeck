using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop.Pages;

/// <summary>
/// 源地址对比：同一批目标与端口，分别从多张网卡发起检查，比较结论是否一致。
/// 用于判断“只有某个网段能通”“VPN 与本地网卡结果不同”这类问题。
/// </summary>
public partial class SourceComparePage : UserControl
{
    /// <summary>参与对比的网卡及其选择状态。</summary>
    public sealed class SourceChoice : INotifyPropertyChanged
    {
        private bool _isSelected;

        public SourceChoice(SourceAdapterOption option, bool isSelected)
        {
            Option = option;
            _isSelected = isSelected;
        }

        public SourceAdapterOption Option { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public string Label => Option.HasDefaultGateway ? $"{Option.Name} · 默认网关" : Option.Name;

        public string Addresses => string.Join("，", Option.Addresses.Select(a => a.ToString()));

        public event PropertyChangedEventHandler? PropertyChanged;

        public override string ToString() => Label;
    }

    private sealed record PackOption(PortPack? Pack, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record SourceEndpoint(string Host, PortEntry Entry)
    {
        public string Endpoint => FreeRunFactory.FormatEndpoint(Host, Entry.Port);
    }

    /// <summary>某个源网卡对某项的结论徽章。</summary>
    public sealed record SourceResultCell(
        string Source, string State, string Rtt, string Tooltip, Brush Ink, Brush Soft)
    {
        public override string ToString() => $"{Source}，{State}";
    }

    /// <summary>一项目标端口在各源网卡下的结论。</summary>
    public sealed record CompareRow(
        string Endpoint,
        IReadOnlyList<SourceResultCell> Cells,
        string Consistency,
        Brush ConsistencyInk,
        Brush ConsistencySoft)
    {
        public override string ToString() => $"{Endpoint}，{Consistency}";
    }

    private const string PackKey = "sourcecompare.pack";

    private readonly ObservableCollection<SourceChoice> _sources = [];
    private readonly List<CompareRow> _allRows = [];
    private CancellationTokenSource? _cts;
    private DiagnosisRun? _lastRun;
    private bool _loading = true;

    public SourceComparePage()
    {
        InitializeComponent();
        SourceList.ItemsSource = _sources;
        ResultGrid.ItemsSource = _allRows;
        RefreshSources();
        RefreshPacks();
        _loading = false;
        UpdatePortsSummary();
        Loaded += (_, _) =>
        {
            RefreshSources();
            UpdatePortsSummary();
            if (NavigationState.PendingSourceCompareRerun is { } rerun)
            {
                NavigationState.PendingSourceCompareRerun = null;
                ApplyRerun(rerun);
                Run_Click(this, new RoutedEventArgs());
            }
        };
    }

    /// <summary>按当前可用网卡重建清单：保留已有选择；首次默认选“带默认网关的网卡 + 顶部所选网卡”，不足两张时补到两张。</summary>
    private void RefreshSources()
    {
        var selected = _sources.Where(s => s.IsSelected).Select(s => s.Option.Name)
            .ToHashSet(StringComparer.Ordinal);
        var options = SourceAdapterCatalog.List();
        if (selected.Count == 0)
        {
            if (SourceSelection.SelectedAdapterName is { } current) selected.Add(current);
            foreach (var option in options.Where(o => o.HasDefaultGateway)) selected.Add(option.Name);
            foreach (var option in options)
            {
                if (selected.Count >= 2) break;
                selected.Add(option.Name);
            }
        }

        _sources.Clear();
        foreach (var option in options)
            _sources.Add(new SourceChoice(option, selected.Contains(option.Name)));
        SourceList.ItemsSource = _sources;
        if (SourceNote is not null)
        {
            SourceNote.Visibility = _sources.Count < 2 ? Visibility.Visible : Visibility.Collapsed;
            SourceNote.Text = _sources.Count < 2
                ? $"当前只有 {_sources.Count} 张可用网卡。接入第二个网络（如 VPN）后重新打开本页即可对比。"
                : "";
        }
    }

    private void ExtraPorts_Changed(object sender, TextChangedEventArgs e) => UpdatePortsSummary();

    private void RefreshPacks()
    {
        var saved = UiState.GetPreference(PackKey);
        var options = new List<PackOption> { new(null, "不使用端口包") };
        options.AddRange(AppServices.Instance.PortPacks.All.Select(p => new PackOption(p, p.Name)));
        PackCombo.ItemsSource = options;
        PackCombo.SelectedItem = options.FirstOrDefault(o => o.Pack?.Id == saved) ?? options[0];
    }

    private PortPack? SelectedPack => (PackCombo.SelectedItem as PackOption)?.Pack;

    private void Pack_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UiState.SetPreference(PackKey, SelectedPack?.Id ?? "");
        UpdatePortsSummary();
    }

    private void UpdatePortsSummary()
    {
        if (PortsSummary is null) return;
        var parsed = ParseExtraPorts();
        var entries = CurrentEntries();
        var text = entries.Count == 0 ? "尚未选择端口" : $"共 {entries.Count} 个端口项";
        if (parsed.Errors.Count > 0) text += $"；{parsed.Errors.Count} 行无法识别";
        PortsSummary.Text = text;
        PortsSummary.Foreground = parsed.Errors.Count > 0
            ? (Brush)FindResource("WarnInk")
            : (Brush)FindResource("TextTertiary");
    }

    /// <summary>附加端口文本：支持一行一个，也支持逗号分隔。</summary>
    private PortPackParseResult ParseExtraPorts() =>
        PortPackText.Parse(ExtraPortsInput.Text.Replace(",", Environment.NewLine).Replace("，", Environment.NewLine));

    /// <summary>端口包 + 附加端口，按“协议 + 端口”去重。</summary>
    private List<PortEntry> CurrentEntries()
    {
        var entries = new List<PortEntry>(SelectedPack?.Entries ?? []);
        entries.AddRange(ParseExtraPorts().Entries);
        return entries.DistinctBy(e => (e.Protocol, e.Port)).ToList();
    }

    /// <summary>把目标行展开为“主机 + 端口项”；带端口的行只测该 TCP 端口。</summary>
    private List<SourceEndpoint> BuildPlan(out string? error)
    {
        error = null;
        var tokens = TargetTokens.ParseAll(TargetInput.Text);
        var valid = tokens.Where(t => t.IsValid).ToList();
        if (valid.Count == 0)
        {
            error = "请填写至少一个有效目标。";
            return [];
        }
        var entries = CurrentEntries();
        if (entries.Count == 0 && valid.All(t => t.Port is null))
        {
            error = "请选择端口包或填写附加端口，或在目标后直接写端口（host:port）。";
            return [];
        }

        var result = new List<SourceEndpoint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in valid)
        {
            var expanded = token.Port is { } port
                ? [new PortEntry(PortProtocol.Tcp, port, WellKnownPorts.NameOf(PortProtocol.Tcp, port))]
                : entries;
            foreach (var entry in expanded)
            {
                if (!seen.Add($"{token.Host}|{entry.Protocol}|{entry.Port}")) continue;
                result.Add(new SourceEndpoint(token.Host, entry));
            }
        }
        if (result.Count > PortPackExpander.MaxTargets)
        {
            error = $"目标端口组合过多（{result.Count} 项），请减少主机或端口后重试。";
            return [];
        }
        return result;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var source in _sources) source.IsSelected = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var source in _sources) source.IsSelected = false;
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (ResultGrid is null) return;
        var onlyDiff = OnlyDiffCheck.IsChecked == true;
        var shown = _allRows.Where(r => !onlyDiff || r.Consistency == "不一致").ToList();
        ResultGrid.ItemsSource = shown;
        ClearResultsButton.Visibility = _allRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _allRows.Count > 0 ? "没有符合筛选条件的对比结果。"
            : "填写目标、选择至少两张网卡后开始对比。";
        CountText.Text = onlyDiff && shown.Count != _allRows.Count
            ? $"显示 {shown.Count} 项，共 {_allRows.Count} 项"
            : $"共 {_allRows.Count} 项";
    }

    private void ClearResults_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || _allRows.Count == 0) return;
        ResetResults();
        OnlyDiffCheck.IsChecked = false;
        ProgressText.Text = "已清除对比结果。";
    }

    private void ResetResults()
    {
        _lastRun = null;
        ExportButton.IsEnabled = CopyButton.IsEnabled = OpenReportButton.IsEnabled = false;
        ExportStatus.Text = "";
        _allRows.Clear();
        ApplyFilter();
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        var plan = BuildPlan(out var planError);
        if (planError is not null)
        {
            ProgressText.Text = planError;
            return;
        }
        var adapters = _sources.Where(s => s.IsSelected).Select(s => s.Option).ToList();
        if (adapters.Count < 2)
        {
            ProgressText.Text = "请至少选择两张源网卡，才能比较不同来源的结果。";
            return;
        }

        var settings = AppServices.Instance.Settings.Current;
        var verify = VerifyProtocolCheck.IsChecked == true;
        var timeout = TimeSpan.FromSeconds(settings.DefaultTimeoutSeconds);
        var runId = RunId.New();
        var startUtc = DateTimeOffset.UtcNow;
        var perAdapter = new ConcurrentDictionary<string, ProbeRun[]>(StringComparer.Ordinal);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        RunButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        ResetResults();
        ProgressText.Text = $"正在从 {adapters.Count} 张网卡检查 {plan.Count} 个目标端口…";

        string? termination = null;
        try
        {
            await Task.WhenAll(adapters.Select(adapter => RunAdapterAsync(adapter, plan, runId, timeout, verify, ct, perAdapter)))
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            termination = FreeRunFactory.CanceledReason;
        }
        catch (Exception ex)
        {
            AppLog.Error("源地址对比执行异常", ex);
            termination = $"执行失败：{ex.Message}";
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
        }

        BuildRows(plan, adapters, perAdapter);
        var probes = adapters
            .SelectMany(a => perAdapter.GetValueOrDefault(a.Name) ?? [])
            .Where(p => p is not null)
            .ToList();
        if (probes.Count == 0)
        {
            ProgressText.Text = termination is null ? "没有获得任何检查结果。" : $"已终止：{termination}";
            return;
        }

        var hosts = plan.Select(p => p.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var requestedTarget = $"{FreeRunFactory.SummarizeHosts(hosts)}（{adapters.Count} 张网卡）";
        var sourceAddress = adapters[0].Addresses.FirstOrDefault();
        var run = FreeRunFactory.Create(runId, RunLabels.SourceCompare, requestedTarget, probes,
            sourceAddress, startUtc, termination);
        _lastRun = run;
        var compared = _allRows.Count(r => r.Consistency is "一致" or "不一致");
        var differ = _allRows.Count(r => r.Consistency == "不一致");
        var summary = $"已比较 {compared}/{_allRows.Count} 项，{differ} 项不一致。";
        ProgressText.Text = termination switch
        {
            null => summary,
            FreeRunFactory.CanceledReason => $"已停止。{summary}",
            _ => $"{termination}。{summary}",
        };
        await AppServices.Instance.SaveRunSafeAsync(run).ConfigureAwait(true);
        if (ReferenceEquals(_lastRun, run))
            ExportButton.IsEnabled = CopyButton.IsEnabled = OpenReportButton.IsEnabled = true;
        await AutoExportReportIfEnabledAsync(run).ConfigureAwait(true);
    }

    /// <summary>在当前网卡上并发执行同一批检查（每张网卡内并发受设置限制）。</summary>
    private static async Task RunAdapterAsync(
        SourceAdapterOption adapter, IReadOnlyList<SourceEndpoint> plan, RunId runId,
        TimeSpan timeout, bool verify, CancellationToken ct,
        ConcurrentDictionary<string, ProbeRun[]> sink)
    {
        var session = new PortCheckSession(runId, timeout, verify, family =>
        {
            var address = adapter.PickFor(family);
            if (address is not null) return (address, null);
            var kind = family == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            return (null, $"网卡“{adapter.Name}”没有可用的 {kind} 地址，无法从该网卡发起检查。");
        }, $"源地址对比 · {adapter.Name}");

        var results = new ProbeRun[plan.Count];
        var gate = new SemaphoreSlim(AppServices.Instance.Settings.Current.BatchConcurrency);
        try
        {
            await Task.WhenAll(plan.Select(async (endpoint, index) =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    results[index] = await session
                        .RunAsync(new BatchTarget(endpoint.Host, endpoint.Entry), ct)
                        .ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            sink[adapter.Name] = results;
            gate.Dispose();
        }
    }

    private void BuildRows(
        IReadOnlyList<SourceEndpoint> plan, IReadOnlyList<SourceAdapterOption> adapters,
        IReadOnlyDictionary<string, ProbeRun[]> results)
    {
        _allRows.Clear();
        for (var i = 0; i < plan.Count; i++)
        {
            var cells = new List<SourceResultCell>();
            var outcomes = new List<(TransportOutcome, ProtocolOutcome)>();
            foreach (var adapter in adapters)
            {
                var probe = results.TryGetValue(adapter.Name, out var probes) && i < probes.Length
                    ? probes[i]
                    : null;
                cells.Add(CellOf(adapter, probe));
                if (probe is not null && probe.State != ProbeState.Canceled && probe.Transport != TransportOutcome.NotExecuted)
                    outcomes.Add((probe.Transport, probe.Protocol));
            }
            var consistency = outcomes.Count == 0 ? "未比较"
                : outcomes.Count < adapters.Count ? "部分完成"
                : outcomes.Distinct().Count() == 1 ? "一致" : "不一致";
            var different = consistency == "不一致";
            _allRows.Add(new CompareRow(
                plan[i].Endpoint,
                cells,
                consistency,
                BrushOf(different ? "WarnInk" : "TextSecondary"),
                BrushOf(different ? "WarnSoftBackground" : "NavActiveBackground")));
        }
        ApplyFilter();
    }

    private SourceResultCell CellOf(SourceAdapterOption adapter, ProbeRun? probe)
    {
        if (probe is null)
        {
            return new SourceResultCell(adapter.Name, "未执行", "", "该网卡未返回结果。",
                BrushOf("TextSecondary"), BrushOf("NavActiveBackground"));
        }
        var level = ConclusionEvaluator.Evaluate(probe).Level;
        var state = (probe.State, probe.Transport, probe.Protocol, level) switch
        {
            (ProbeState.Canceled, _, _, _) => "已取消",
            (_, TransportOutcome.NotExecuted, _, _) => "未执行",
            (_, _, ProtocolOutcome.Success, ConclusionLevel.Pass) => "协议通过",
            (_, TransportOutcome.Success, _, ConclusionLevel.Pass) => "可连接",
            (_, var transport, _, ConclusionLevel.Fail) when transport != TransportOutcome.Success
                => UiText.Transport(transport),
            _ => UiText.Level(level),
        };
        var rtt = probe.Elapsed is { } elapsed && level is not (ConclusionLevel.Unconfirmed or ConclusionLevel.Fail)
            ? $"{elapsed.TotalMilliseconds:0} ms"
            : "";
        var detail = probe.TransportDetail ?? probe.ProtocolDetail
            ?? probe.Observations.LastOrDefault()?.Text ?? "无补充说明";
        var source = probe.SourceAddress is { Length: > 0 } address ? address : "未记录";
        return new SourceResultCell(adapter.Name, state, rtt,
            $"{adapter.Name}\n实际源地址：{source}\n{detail}",
            UiText.LevelForeground(level), SoftOf(level));
    }

    private static Brush SoftOf(ConclusionLevel level)
    {
        var key = level switch
        {
            ConclusionLevel.Pass => "PassSoftBackground",
            ConclusionLevel.Warning => "WarnSoftBackground",
            ConclusionLevel.Fail => "FailSoftBackground",
            _ => "NavActiveBackground",
        };
        return BrushOf(key);
    }

    private static Brush BrushOf(string key) =>
        System.Windows.Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;

    private async Task AutoExportReportIfEnabledAsync(DiagnosisRun run)
    {
        var outcome = await ReportActions.AutoExportIfEnabledAsync(run).ConfigureAwait(true);
        if (!ReferenceEquals(_lastRun, run)) return;
        ExportStatus.Text = outcome.Success && outcome.HtmlPath is { } path
            ? $"报告已自动生成：{path}"
            : outcome.Message;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        ProgressText.Text = "正在停止…";
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is not { } run) return;
        var includeSnapshot = ReportExportWindow.ChooseSnapshot(Window.GetWindow(this));
        if (includeSnapshot is not { } snapshot) return;
        ExportButton.IsEnabled = CopyButton.IsEnabled = OpenReportButton.IsEnabled = false;
        try
        {
            if (snapshot) ExportStatus.Text = "正在采集本机快照并导出报告。";
            var outcome = await ReportActions.ExportRunAsync(run, snapshot).ConfigureAwait(true);
            if (ReferenceEquals(_lastRun, run)) ExportStatus.Text = outcome.Message;
        }
        finally
        {
            if (ReferenceEquals(_lastRun, run))
                ExportButton.IsEnabled = CopyButton.IsEnabled = OpenReportButton.IsEnabled = true;
        }
    }

    private async void OpenReport_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is not { } run) return;
        var outcome = await ReportActions.EnsureReportAsync(run.Id.ToString()).ConfigureAwait(true);
        if (!ReferenceEquals(_lastRun, run)) return;
        ExportStatus.Text = outcome.Message;
        if (outcome.Success && outcome.HtmlPath is { } path && ReportActions.OpenFile(path) is { } error)
            ExportStatus.Text += $"。{error}";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is not { } run) return;
        ExportStatus.Text = ReportActions.CopyRuns([run]).Message;
    }

    /// <summary>历史页“重新运行”：带回主机与端口，端口包置为“不使用端口包”。</summary>
    private void ApplyRerun((string Hosts, string Ports) rerun)
    {
        _loading = true;
        try
        {
            PackCombo.SelectedIndex = 0;
            ExtraPortsInput.Text = rerun.Ports.Replace("\n", ", ");
        }
        finally
        {
            _loading = false;
        }
        TargetInput.Text = rerun.Hosts;
        UpdatePortsSummary();
    }
}
