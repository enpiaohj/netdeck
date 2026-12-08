using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop.Pages;

public partial class HistoryPage : UserControl
{
    public ObservableCollection<HistoryRow> Rows { get; } = [];

    /// <summary>全量缓存，供搜索框实时过滤。</summary>
    private List<HistoryRow> _all = [];
    private string? _exactTarget;
    private bool _loading;
    private bool _loadFailed;
    private bool _applyingFilter;

    /// <summary>导出、生成报告期间为 true，避免重复点击。</summary>
    private bool _busy;

    public HistoryPage()
    {
        InitializeComponent();
        HistoryGrid.ItemsSource = Rows;
        Loaded += async (_, _) => await LoadAsync().ConfigureAwait(true);
        ApplyView();
    }

    private async Task LoadAsync()
    {
        var services = AppServices.Instance;
        if (_loading) return;
        if (!services.PersistenceReady || services.Repository is null)
        {
            _loadFailed = true;
            ApplyView();
            return;
        }
        _loading = true;
        _loadFailed = false;
        ApplyView();
        try
        {
            var runs = await services.Repository.ListRunsAsync(300).ConfigureAwait(true);
            var conclusions = await services.Repository.ReadConclusionCountsAsync(
                runs.Select(r => r.Id).ToArray()).ConfigureAwait(true);
            _all = runs.Select(r => new HistoryRow
            {
                StartLocal = r.Start?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "—",
                Target = r.Target,
                ScenarioName = string.IsNullOrEmpty(r.ScenarioName) ? RunLabels.QuickTest : r.ScenarioName,
                Id = r.Id,
                ScenarioId = r.ScenarioId,
                Conclusion = DescribeConclusion(conclusions.GetValueOrDefault(r.Id)),
                Tags = r.Tags,
                Note = r.Note,
            }).ToList();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            AppLog.Warn($"无法加载历史记录：{ex.Message}");
        }
        finally
        {
            _loading = false;
            ApplyView();
        }
    }

    private static string DescribeConclusion(IReadOnlyDictionary<ConclusionLevel, int>? counts)
    {
        if (counts is null || counts.Count == 0) return "无检查结果";
        var order = new[]
        {
            ConclusionLevel.Fail, ConclusionLevel.Unconfirmed, ConclusionLevel.Warning,
            ConclusionLevel.Pass, ConclusionLevel.Canceled, ConclusionLevel.NotChecked, ConclusionLevel.Skipped,
        };
        return string.Join(" · ", order.Where(counts.ContainsKey)
            .Select(level => $"{UiText.Level(level)} {counts[level]}"));
    }

    /// <summary>搜索框按目标/场景/任务 ID/标签/备注过滤（设计文档 06 页：搜索、复查、重跑、导出）。</summary>
    private void ApplyFilter()
    {
        var keyword = SearchInput.Text.Trim();
        var selectedIds = SelectedRows.Select(row => row.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = _exactTarget is { } target
            ? _all.Where(row => row.Target.Equals(target, StringComparison.OrdinalIgnoreCase))
            : keyword.Length == 0
                ? _all
                : _all.Where(row =>
                    row.Target.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    row.ScenarioName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    row.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    row.TagsText.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    row.NoteText.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        _applyingFilter = true;
        try
        {
            Rows.Clear();
            foreach (var row in matched)
            {
                Rows.Add(row);
                if (selectedIds.Contains(row.Id)) HistoryGrid.SelectedItems.Add(row);
            }
            BuildGroups(Rows);
        }
        finally
        {
            _applyingFilter = false;
        }
        ApplyView();
    }

    /// <summary>按目标聚合并按最近一次时间倒序；同一目标只显示一行。</summary>
    private void BuildGroups(IEnumerable<HistoryRow> rows)
    {
        var groups = rows
            .GroupBy(r => r.Target, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.StartLocal == "—" ? "" : r.StartLocal, StringComparer.Ordinal).First();
                return new GroupRow(g.Key, g.Count(), latest.StartLocal, latest.ScenarioName, latest.Conclusion);
            })
            .OrderByDescending(g => g.LastLocal, StringComparer.Ordinal)
            .ToList();
        GroupGrid.ItemsSource = groups;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HistoryGrid is null) return;
        if (!string.Equals(_exactTarget, SearchInput.Text, StringComparison.Ordinal))
            _exactTarget = null;
        ClearSearchButton.Visibility = SearchInput.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyFilter();
    }

    private void SearchFocus_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        SearchInput.Focus();
        SearchInput.SelectAll();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchInput.Clear();
        SearchInput.Focus();
    }

    private void OpenMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void View_Checked(object sender, RoutedEventArgs e) => ApplyView();

    /// <summary>时间线 / 按目标聚合切换；聚合视图不参与选择类操作。</summary>
    private void ApplyView()
    {
        if (GroupGrid is null) return;
        var grouped = ViewGrouped.IsChecked == true;
        HistoryGrid.Visibility = grouped ? Visibility.Collapsed : Visibility.Visible;
        GroupGrid.Visibility = grouped ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmpty.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmpty.Text = _loading ? "正在加载历史记录。"
            : _loadFailed ? "无法读取历史记录。请点击“刷新”重试。"
            : SearchInput.Text.Trim().Length > 0 ? "没有匹配的记录。请更换关键词或清除搜索。"
            : "暂无历史记录。完成测试后可在这里查看结果。";
        UpdateButtons();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync().ConfigureAwait(true);

    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_applyingFilter) UpdateButtons();
    }

    private List<HistoryRow> SelectedRows => HistoryGrid.SelectedItems.Cast<HistoryRow>().ToList();

    /// <summary>按选中数量启用操作，保留时间线右键菜单。</summary>
    private void UpdateButtons()
    {
        if (GroupGrid is null) return;
        var grouped = GroupGrid.Visibility == Visibility.Visible;
        var count = grouped ? 0 : HistoryGrid.SelectedItems.Count;
        SelectionActions.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenGroupButton.Visibility = grouped && GroupGrid.SelectedItem is GroupRow ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.IsEnabled = !_busy;
        OpenButton.IsEnabled = MenuOpen.IsEnabled = !_busy && count == 1;
        RerunButton.IsEnabled = MenuRerun.IsEnabled = !_busy && count == 1;
        CompareButton.IsEnabled = MenuCompare.IsEnabled = !_busy && count == 2;
        ActionMeta.IsEnabled = MenuMeta.IsEnabled = !_busy && count == 1;
        ExportButton.IsEnabled = MenuExport.IsEnabled = !_busy && count >= 1;
        ActionCopy.IsEnabled = MenuCopy.IsEnabled = !_busy && count >= 1;
        ActionDelete.IsEnabled = MenuDelete.IsEnabled = !_busy && count >= 1;
        SelectionText.Text = grouped
            ? $"共 {Rows.Count} 条记录，{GroupGrid.Items.Count} 个目标"
            : count > 0 ? $"已选 {count} 项，共 {Rows.Count} 条记录"
            : _exactTarget is not null ? $"此目标共 {Rows.Count} 条记录"
            : Rows.Count == 0 ? "共 0 条记录"
            : $"共 {Rows.Count} 条记录。按住 Ctrl 或 Shift 可多选。";
    }

    private void OpenGroup_Click(object sender, RoutedEventArgs e)
    {
        if (GroupGrid.SelectedItem is GroupRow row) OpenGroup(row);
    }

    private void GroupGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(GroupGrid, source) is DataGridRow { Item: GroupRow row })
            OpenGroup(row);
    }

    private void GroupGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || GroupGrid.SelectedItem is not GroupRow row) return;
        e.Handled = true;
        OpenGroup(row);
    }

    private void OpenGroup(GroupRow row)
    {
        _exactTarget = row.Target;
        if (!string.Equals(SearchInput.Text, row.Target, StringComparison.Ordinal))
            SearchInput.Text = row.Target;
        else
            ApplyFilter();
        ViewTimeline.IsChecked = true;
        HistoryGrid.Focus();
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            await action().ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    /// <summary>右键点击未选中的行时先选中它；点在已选中的行上则保持多选，菜单作用于全部所选。</summary>
    private void HistoryGrid_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src) return;
        if (ItemsControl.ContainerFromElement(HistoryGrid, src) is not DataGridRow row || row.IsSelected) return;
        HistoryGrid.SelectedItems.Clear();
        row.IsSelected = true;
    }

    private void HistoryGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        Delete_Click(sender, e);
    }

    /// <summary>删除所选诊断记录。确认时可选择是否同时删除对应的报告文件夹和抓包证据。</summary>
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows;
        if (rows.Count == 0 || _busy) return;

        if (DeleteRecordsWindow.ChooseFiles(Window.GetWindow(this), rows.Count) is not { } deleteFiles) return;

        await RunBusyAsync(async () =>
        {
            var ids = rows.Select(r => r.Id).ToList();
            var outcome = await DataActions.DeleteRunsAsync(ids, deleteFiles)
                .ConfigureAwait(true);
            HistoryStatus.Text = outcome.Message;
            if (!outcome.Success) return;

            var removed = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _all.RemoveAll(r => removed.Contains(r.Id));
            ApplyFilter();
        }).ConfigureAwait(true);
    }

    /// <summary>双击数据行 = 打开报告（最常用操作）；双击表头/空白区不触发。</summary>
    private void HistoryGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src &&
            ItemsControl.ContainerFromElement(HistoryGrid, src) is DataGridRow)
        {
            OpenReport_Click(sender, e);
        }
    }

    private async void OpenReport_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItems.Count != 1 || HistoryGrid.SelectedItem is not HistoryRow row) return;
        await RunBusyAsync(async () =>
        {
            var outcome = await ReportActions.EnsureReportAsync(row.Id).ConfigureAwait(true);
            HistoryStatus.Text = outcome.Message;
            if (outcome.Success && outcome.HtmlPath is { } path && ReportActions.OpenFile(path) is { } error)
                HistoryStatus.Text += $"。{error}";
        }).ConfigureAwait(true);
    }

    /// <summary>一项：导出该任务报告；多项：合并为一份汇总报告。</summary>
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows;
        if (rows.Count == 0) return;
        var owner = Window.GetWindow(this);
        await RunBusyAsync(async () =>
        {
            var runs = await ReportActions.LoadRunsAsync(rows.Select(r => r.Id)).ConfigureAwait(true);
            if (runs.Count == 0)
            {
                HistoryStatus.Text = "无法读取所选任务的记录，可能已被清理。";
                return;
            }

            if (ReportExportWindow.ChooseSnapshot(owner) is not { } includeSnapshot) return;
            if (includeSnapshot) HistoryStatus.Text = "正在采集本机快照并导出报告。";
            var outcome = runs.Count == 1
                ? await ReportActions.ExportRunAsync(runs[0], includeSnapshot).ConfigureAwait(true)
                : await ReportActions.ExportSummaryAsync(runs, includeSnapshot).ConfigureAwait(true);
            HistoryStatus.Text = outcome.Message + SkippedNote(rows.Count, runs.Count);
        }).ConfigureAwait(true);
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows;
        if (rows.Count == 0) return;
        await RunBusyAsync(async () =>
        {
            var runs = await ReportActions.LoadRunsAsync(rows.Select(r => r.Id)).ConfigureAwait(true);
            HistoryStatus.Text = ReportActions.CopyRuns(runs).Message + SkippedNote(rows.Count, runs.Count);
        }).ConfigureAwait(true);
    }

    private static string SkippedNote(int selected, int loaded) =>
        loaded < selected ? $"（另有 {selected - loaded} 项无法读取，已跳过）" : "";

    /// <summary>从记录中提取去重后的主机与端口，供测试页重新运行。</summary>
    private static (string Hosts, string Ports) CollectHostsAndPorts(DiagnosisRun run)
    {
        var hosts = run.Probes.Select(p => ReportNaming.HostOf(p.Parameters.RequestedTarget))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var ports = run.Probes.Where(p => p.Parameters.Port is not null)
            .Select(p => $"{(p.Parameters.ProbeType is ProbeType.UdpDatagram or ProbeType.Ntp ? "udp" : "tcp")}/{p.Parameters.Port}")
            .Distinct();
        return (string.Join(Environment.NewLine, hosts), string.Join(Environment.NewLine, ports));
    }

    private async void Rerun_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItems.Count != 1 || HistoryGrid.SelectedItem is not HistoryRow row) return;
        HistoryStatus.Text = "";

        if (!string.IsNullOrEmpty(row.ScenarioId))
        {
            await RunBusyAsync(async () =>
            {
                var run = (await ReportActions.LoadRunsAsync([row.Id]).ConfigureAwait(true)).FirstOrDefault();
                var dnsServer = run?.Probes.Select(p => p.Parameters.TargetDnsServer).FirstOrDefault(d => d is not null);
                NavigationState.PendingScenarioRun = (row.ScenarioId, row.Target, dnsServer);
                NavigationState.Raise("scenario");
            }).ConfigureAwait(true);
            return;
        }

        if (row.ScenarioName is RunLabels.SourceCompare)
        {
            await RunBusyAsync(async () =>
            {
                var run = (await ReportActions.LoadRunsAsync([row.Id]).ConfigureAwait(true)).FirstOrDefault();
                if (run is null || run.Probes.Count == 0)
                {
                    HistoryStatus.Text = "无法读取该记录的检查项，请在“源地址对比”页重新输入目标。";
                    return;
                }
                var (hosts, ports) = CollectHostsAndPorts(run);
                NavigationState.PendingSourceCompareRerun = (hosts, ports);
                NavigationState.Raise("sourcecompare");
            }).ConfigureAwait(true);
            return;
        }

        if (row.ScenarioName is RunLabels.Batch or RunLabels.PortTest)
        {
            // 端口测试 / 批量任务：按原来的主机与端口在端口测试页重新运行
            await RunBusyAsync(async () =>
            {
                var run = (await ReportActions.LoadRunsAsync([row.Id]).ConfigureAwait(true)).FirstOrDefault();
                if (run is null || run.Probes.Count == 0)
                {
                    HistoryStatus.Text = "无法读取该记录的检查项，请在“端口测试”页重新输入目标。";
                    return;
                }
                var (hosts, ports) = CollectHostsAndPorts(run);
                NavigationState.PendingPortTestRerun = (hosts, ports, run.Probes[0].Parameters.TargetDnsServer);
                NavigationState.Raise("porttest");
            }).ConfigureAwait(true);
            return;
        }

        // 快速测试：回到快速测试页，带回目标、测试类型和端口
        await RunBusyAsync(async () =>
        {
            var run = (await ReportActions.LoadRunsAsync([row.Id]).ConfigureAwait(true)).FirstOrDefault();
            var first = run?.Probes.FirstOrDefault();
            NavigationState.PendingQuickTestTarget = ReportNaming.HostOf(row.Target);
            NavigationState.PendingQuickTestTab = first is null ? null : QuickTestTabOf(first.Parameters);
            NavigationState.PendingQuickTestPort = first?.Parameters.Port;
            NavigationState.PendingQuickTestDnsServer = first?.Parameters.TargetDnsServer ?? "";
            NavigationState.Raise("quicktest");
        }).ConfigureAwait(true);
    }

    /// <summary>检查项类型 → 快速测试页的测试类型标签。</summary>
    private static string QuickTestTabOf(ProbeParameters p) => p.ProbeType switch
    {
        ProbeType.TcpConnect => "tcp",
        ProbeType.UdpDatagram => "udp",
        ProbeType.Ntp => p.Port is null ? "ntp" : "udp",
        ProbeType.Dns => "dns",
        ProbeType.Http or ProbeType.Tls => "http",
        ProbeType.IcmpPing or ProbeType.TraceRoute => "ping",
        _ => "tcp",
    };

    /// <summary>编辑所选记录的标签与备注（一次一条）。</summary>
    private async void EditMeta_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows;
        if (rows.Count == 0) return;
        if (rows.Count > 1)
        {
            HistoryStatus.Text = "一次只能编辑一条记录的标签与备注。";
            return;
        }
        var row = rows[0];
        var dialog = new RunMetaWindow(row.Tags, row.Note) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        if (AppServices.Instance.Repository is not { } repository)
        {
            HistoryStatus.Text = "本地数据库不可用，无法保存标签与备注。";
            return;
        }

        await RunBusyAsync(async () =>
        {
            var updated = await repository.UpdateRunMetaAsync(row.Id, dialog.Tags, dialog.Note).ConfigureAwait(true);
            if (!updated)
            {
                HistoryStatus.Text = "记录已不存在，可能已被清理。请刷新后重试。";
                return;
            }
            var index = _all.FindIndex(r => r.Id == row.Id);
            if (index >= 0) _all[index] = row with { Tags = dialog.Tags, Note = dialog.Note };
            ApplyFilter();
            var restored = _all.FirstOrDefault(r => r.Id == row.Id);
            if (restored is not null)
            {
                HistoryGrid.SelectedItem = restored;
                HistoryGrid.ScrollIntoView(restored);
            }
            HistoryStatus.Text = dialog.Tags.Count == 0 && dialog.Note.Length == 0
                ? "已清除该记录的标签与备注。"
                : "已更新标签与备注。";
        }).ConfigureAwait(true);
    }

    /// <summary>对比选中的两条记录：按检查项匹配，指出改善、变差与耗时变化。</summary>
    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows;
        if (rows.Count != 2) return;
        await RunBusyAsync(async () =>
        {
            var runs = await ReportActions.LoadRunsAsync(rows.Select(r => r.Id)).ConfigureAwait(true);
            if (runs.Count != 2)
            {
                HistoryStatus.Text = "无法读取所选记录，可能已被清理。";
                return;
            }
            var ordered = runs.OrderBy(r => r.StartUtc ?? DateTimeOffset.MinValue).ToList();
            var comparison = RunComparison.Compare(ordered[0], ordered[1]);
            new RunComparisonWindow(comparison) { Owner = Window.GetWindow(this) }.ShowDialog();
        }).ConfigureAwait(true);
    }

    private void OpenReportFolder_Click(object sender, RoutedEventArgs e) =>
        HistoryStatus.Text = ReportActions.OpenFolder(ReportActions.ResolveLocation().Root) ?? "";

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        HistoryStatus.Text = ReportActions.OpenFolder(AppServices.Instance.EvidenceRoot) ?? "";
}

public record HistoryRow
{
    public required string StartLocal { get; init; }
    public required string Target { get; init; }
    public required string ScenarioName { get; init; }
    public required string Id { get; init; }
    public string? ScenarioId { get; init; }
    public string Conclusion { get; init; } = "无检查结果";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? Note { get; init; }

    /// <summary>标签列显示文本。</summary>
    public string TagsText => Tags.Count == 0 ? "—" : string.Join("、", Tags);

    /// <summary>备注列显示文本。</summary>
    public string NoteText => string.IsNullOrEmpty(Note) ? "—" : Note;

    /// <summary>无障碍与列表项的显示名称（不使用记录类型的默认文本）。</summary>
    public override string ToString() => $"{StartLocal}，{Target}，{ScenarioName}，{Conclusion}";
}

/// <summary>“按目标聚合”视图的一行。</summary>
public record GroupRow(string Target, int Count, string LastLocal, string LastScenario, string LastConclusion)
{
    public override string ToString() => $"{Target}，{Count} 条记录，最近 {LastLocal}，{LastConclusion}";
}
