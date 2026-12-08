using System.Net;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Reporting;
using NetDeck.Windows;

namespace NetDeck.Desktop.Pages;

public partial class OverviewPage : UserControl
{
    private const int RecentLimit = 8;

    /// <summary>最近结果行；Change 为与同一目标上一次结果的比较。</summary>
    public sealed record RecentRunRow(
        string RunId, string StartLocal, string Target, string Kind, string Verdict, string Change)
    {
        public override string ToString() => $"{StartLocal}，{Target}，{Kind}，{Verdict}";
    }

    private sealed record MonitorRow(string Endpoint, string Detail, Brush DotBrush)
    {
        public override string ToString() => $"{Endpoint}，{Detail}";
    }

    private bool _loadingRecent;
    private bool _openingRecentReport;

    public OverviewPage()
    {
        InitializeComponent();
        UiState.Bind(TargetInput, "target");
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        MonitorStatusHub.Changed += (_, _) => Dispatcher.BeginInvoke(RefreshMonitor);
        AppServices.Instance.SavedTasks.Changed += (_, _) => Dispatcher.BeginInvoke(RefreshSavedTasks);
    }

    private async Task RefreshAsync()
    {
        RefreshSavedTasks();
        RefreshMonitor();
        try
        {
            await LoadAdaptersAsync().ConfigureAwait(true);
            await LoadRecentAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"首页数据加载失败：{ex.Message}");
        }
    }

    // ---------------- 常用任务 ----------------

    private void RefreshSavedTasks()
    {
        var tasks = AppServices.Instance.SavedTasks.All;
        SavedTaskList.ItemsSource = tasks;
        SavedTaskList.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoSavedTasks.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SavedTask_Click(object sender, RoutedEventArgs e) =>
        RunSavedTask((sender as Button)?.Tag as SavedTask);

    private void RunSavedTaskMenu_Click(object sender, RoutedEventArgs e) =>
        RunSavedTask((sender as MenuItem)?.Tag as SavedTask);

    private static void RunSavedTask(SavedTask? task)
    {
        if (task is null) return;
        if (!AppServices.Instance.SavedTasks.All.Any(t => t.Id == task.Id))
        {
            AppServices.Instance.PublishStatus($"常用任务“{task.Name}”已不存在。");
            return;
        }
        NavigationState.PendingSavedTask = task;
        NavigationState.Raise(task.PageKey);
    }

    private void DeleteSavedTask_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.Tag is not SavedTask task) return;
        var confirm = MessageBox.Show(Window.GetWindow(this),
            $"删除常用任务“{task.Name}”？目标与保存的配置会一并删除，不影响已有记录。",
            "删除常用任务", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        async Task DeleteAsync()
        {
            try
            {
                await AppServices.Instance.SavedTasks.DeleteAsync(task.Id).ConfigureAwait(true);
                AppServices.Instance.PublishStatus($"已删除常用任务“{task.Name}”。");
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                AppLog.Warn($"无法删除常用任务：{ex.Message}");
                AppServices.Instance.PublishStatus("无法删除常用任务，请检查本地数据库后重试。");
            }
        }
        _ = DeleteAsync();
    }

    private void OpenQuickEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string page }) return;
        if (page == "dns")
        {
            NavigationState.PendingQuickTestTab = "dns";
            page = "quicktest";
        }
        NavigationState.Raise(page);
    }

    private void TargetInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (QuickInputError is null) return;
        QuickInputError.Visibility = Visibility.Collapsed;
        var input = e.OriginalSource is TextBox editor ? editor.Text : TargetInput.Text;
        var (mode, _, _, _) = ParseQuickCheck(input.Trim());
        QuickTestButton.Content = mode switch
        {
            "porttest" => "测试端口",
            "tcp" => "测试 TCP",
            "udp" => "测试 UDP",
            "dns" => "查询 DNS",
            "http" => "检查 HTTP/TLS",
            "ntp" => "检查 NTP",
            "scenario" => "查找场景",
            "ping" => "Ping 与路径追踪",
            _ => "开始检查",
        };
    }

    private void ShowInputError(string message)
    {
        QuickInputError.Text = message;
        QuickInputError.Visibility = Visibility.Visible;
        TargetInput.Focus();
        UIElementAutomationPeer.CreatePeerForElement(QuickInputError)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    // ---------------- 万能输入框 ----------------

    private void TargetInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || TargetInput.IsDropDownOpen) return;
        e.Handled = true;
        Start_Click(sender, e);
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        var (mode, argument, port, error) = ParseQuickCheck(TargetInput.Text.Trim());
        if (error is not null)
        {
            ShowInputError(error);
            return;
        }

        UiState.Remember(TargetInput, "target");
        switch (mode)
        {
            case "scenario":
                NavigationState.PendingScenarioSearch = argument;
                NavigationState.Raise("scenario");
                break;
            case "porttest":
                NavigationState.PendingPortTestTarget = argument;
                NavigationState.Raise("porttest");
                break;
            default:
                NavigationState.PendingQuickTestTarget = argument;
                NavigationState.PendingQuickTestTab = mode;
                NavigationState.PendingQuickTestPort = port;
                NavigationState.PendingQuickTestAutoRun = true;
                NavigationState.Raise("quicktest");
                break;
        }
    }

    /// <summary>按钮预览与执行共用相同的输入判定。</summary>
    private static (string Mode, string Argument, int? Port, string? Error) ParseQuickCheck(string text)
    {
        if (text.Length == 0)
            return ("", "", null, "请输入主机名、IP 地址、网址或命令。");

        var (command, argument) = SplitCommand(text);
        switch (command)
        {
            case "场景" or "场景诊断": return ("scenario", argument, null, null);
            case "tls" or "http": return ("http", argument, null, null);
            case "ping" or "dns" or "ntp": return (command, argument, null, null);
            case "tcp" or "udp":
                var endpoint = TargetTokens.Parse(argument);
                return endpoint.IsValid
                    ? (command, endpoint.Host, endpoint.Port, null)
                    : ("", "", null, "请输入有效的主机名或 IP 地址。指定端口时，端口应为 1–65535。");
        }

        if (text.Contains("://", StringComparison.Ordinal))
            return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https")
                ? ("http", text, null, null)
                : ("", "", null, "请输入有效的 HTTP 或 HTTPS 网址。");

        var token = TargetTokens.Parse(text);
        if (!token.IsValid)
            return ("", "", null, $"无法识别目标。{token.Error}。请检查主机名、IP 地址或端口。");
        return token.Port is null ? ("ping", token.Host, null, null) : ("porttest", token.Text, null, null);
    }

    private static (string Command, string Argument) SplitCommand(string text)
    {
        var space = text.IndexOf(' ');
        if (space <= 0) return ("", text);
        var head = text[..space].Trim().ToLowerInvariant();
        var rest = text[(space + 1)..].Trim();
        return rest.Length == 0 ? ("", text) : (head, rest);
    }

    private void Scenario_Click(object sender, RoutedEventArgs e) => NavigationState.Raise("scenario");

    // ---------------- 监测 ----------------

    private void RefreshMonitor()
    {
        var states = MonitorStatusHub.Snapshot();
        MonitorList.ItemsSource = states.Select(s => new MonitorRow(
            s.Endpoint,
            s.Running ? s.RttMs is { } rtt ? $"{s.StateLabel} · {rtt} ms" : s.StateLabel : "已暂停",
            DotBrush(s.State, s.Running))).ToList();
        MonitorList.Visibility = states.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoMonitorText.Visibility = states.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Brush DotBrush(MonitorState state, bool running)
    {
        if (!running) return (Brush)FindResource("TextTertiary");
        return state switch
        {
            MonitorState.Normal => (Brush)FindResource("PassInk"),
            MonitorState.Interrupted => (Brush)FindResource("FailInk"),
            MonitorState.LatencyElevated or MonitorState.RecentFailure => (Brush)FindResource("WarnInk"),
            _ => (Brush)FindResource("TextTertiary"),
        };
    }

    private void OpenMonitor_Click(object sender, RoutedEventArgs e) => NavigationState.Raise("monitor-tcp");

    // ---------------- 本机网络 ----------------

    private async Task LoadAdaptersAsync()
    {
        AdapterPanel.Children.Clear();
        var adapters = await Task.Run(() => NetworkProfileCollector.CollectAdapters()).ConfigureAwait(true);
        var active = adapters
            .Where(a => !a.IsLoopback && a.Status == System.Net.NetworkInformation.OperationalStatus.Up
                && (a.Ipv4Addresses.Count > 0 || a.Ipv6Addresses.Count > 0))
            .OrderByDescending(a => a.Gateways.Count > 0)
            .Take(3)
            .ToList();
        foreach (var a in active)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
            panel.Children.Add(new TextBlock
            {
                Text = a.Name, FontSize = 13, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            void AddLine(string label, IEnumerable<string> values)
            {
                var list = values.ToList();
                if (list.Count == 0) return;
                var row = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) };
                var key = new System.Windows.Documents.Run(label + "  ");
                key.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextTertiary");
                row.Inlines.Add(key);
                row.Inlines.Add(new System.Windows.Documents.Run(string.Join("、", list)));
                panel.Children.Add(row);
            }
            AddLine(a.Ipv4Addresses.Count > 0 ? "IPv4" : "IPv6", a.Ipv4Addresses.Count > 0 ? a.Ipv4Addresses : a.Ipv6Addresses);
            AddLine("网关", a.Gateways);
            AddLine("DNS", a.DnsServers);
            AdapterPanel.Children.Add(panel);
        }
        if (active.Count == 0)
        {
            AdapterPanel.Children.Add(new TextBlock
            {
                Text = "没有处于连接状态的网络适配器。",
                Style = (Style)FindResource("HintTextStyle"),
            });
        }
    }

    private void OpenLocalNetwork_Click(object sender, RoutedEventArgs e) => NavigationState.Raise("localnet");

    // ---------------- 最近结果 ----------------

    private async Task LoadRecentAsync()
    {
        if (_loadingRecent) return;
        _loadingRecent = true;
        try
        {
            var services = AppServices.Instance;
            var rows = new List<RecentRunRow>();
            if (services.PersistenceReady && services.Repository is { } repository)
            {
                var summaries = await repository.ListRunsAsync(RecentLimit + 4).ConfigureAwait(true);
                var loaded = new Dictionary<string, DiagnosisRun>(StringComparer.Ordinal);
                foreach (var summary in summaries)
                {
                    if (await repository.LoadRunAsync(summary.Id).ConfigureAwait(true) is { } run)
                        loaded[summary.Id] = run;
                }

                foreach (var summary in summaries.Take(RecentLimit))
                {
                    if (!loaded.TryGetValue(summary.Id, out var run)) continue;
                    // 上一次结果：同一目标、开始时间更早的最近一条
                    var earlier = summaries
                        .Where(s => s.Id != summary.Id &&
                                    s.Target.Equals(summary.Target, StringComparison.OrdinalIgnoreCase) &&
                                    (s.Start ?? DateTimeOffset.MinValue) < (summary.Start ?? DateTimeOffset.MinValue))
                        .OrderByDescending(s => s.Start)
                        .ToList();
                    var change = "首次";
                    if (earlier.Count > 0 && loaded.TryGetValue(earlier[0].Id, out var before))
                        change = DescribeChange(before, run);

                    rows.Add(new RecentRunRow(
                        summary.Id,
                        summary.Start?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "—",
                        summary.Target,
                        ReportBuilder.TaskName(run),
                        DescribeVerdict(run),
                        change));
                }
            }
            RecentGrid.ItemsSource = rows;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"最近结果读取失败：{ex.Message}");
        }
        finally
        {
            _loadingRecent = false;
        }
    }

    private static (int Pass, int Warning, int Fail, int Unconfirmed) Counts(DiagnosisRun run)
    {
        var levels = run.Probes
            .Select(p => ConclusionEvaluator.Evaluate(p).Level)
            .ToList();
        return (levels.Count(l => l == ConclusionLevel.Pass),
            levels.Count(l => l == ConclusionLevel.Warning),
            levels.Count(l => l == ConclusionLevel.Fail),
            levels.Count(l => l == ConclusionLevel.Unconfirmed));
    }

    private static string DescribeVerdict(DiagnosisRun run)
    {
        var (pass, warning, fail, unconfirmed) = Counts(run);
        if (run.Probes.Count == 0) return "无检查项";
        var parts = new List<string>();
        if (fail > 0) parts.Add($"失败 {fail}");
        if (unconfirmed > 0) parts.Add($"未确认 {unconfirmed}");
        if (warning > 0) parts.Add($"警告 {warning}");
        if (pass > 0) parts.Add($"通过 {pass}");
        return string.Join(" · ", parts);
    }

    /// <summary>与上一次结果比较：失败或警告数量变化时给出方向，否则“无变化”。</summary>
    private static string DescribeChange(DiagnosisRun before, DiagnosisRun after)
    {
        var (bPass, bWarn, bFail, bUnconfirmed) = Counts(before);
        var (aPass, aWarn, aFail, aUnconfirmed) = Counts(after);
        var badDelta = (aFail + aWarn + aUnconfirmed) - (bFail + bWarn + bUnconfirmed);
        if (badDelta == 0) return bPass == aPass ? "无变化" : $"通过 {aPass - bPass:+#;-#;0} 项";

        var parts = new List<string>();
        if (aFail != bFail) parts.Add($"失败 {aFail - bFail:+#;-#;0}");
        if (aUnconfirmed != bUnconfirmed) parts.Add($"未确认 {aUnconfirmed - bUnconfirmed:+#;-#;0}");
        if (aWarn != bWarn) parts.Add($"警告 {aWarn - bWarn:+#;-#;0}");
        return $"{(badDelta > 0 ? "变差" : "变好")}（{string.Join("，", parts)}）";
    }

    private async void RecentGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(RecentGrid, source) is not DataGridRow { IsSelected: true }) return;
        e.Handled = true;
        await OpenRecentReportAsync();
    }

    private async void RecentGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || RecentGrid.SelectedItem is null) return;
        e.Handled = true;
        if (!e.IsRepeat) await OpenRecentReportAsync();
    }

    private async void OpenRecentReport_Click(object sender, RoutedEventArgs e) => await OpenRecentReportAsync();

    private async Task OpenRecentReportAsync()
    {
        if (_openingRecentReport || RecentGrid.SelectedItem is not RecentRunRow row) return;
        _openingRecentReport = true;
        try
        {
            var outcome = await ReportActions.EnsureReportAsync(row.RunId).ConfigureAwait(true);
            AppServices.Instance.PublishStatus(outcome.Message);
            if (outcome.Success && outcome.HtmlPath is { } path)
            {
                var error = ReportActions.OpenFile(path);
                if (error is not null) AppServices.Instance.PublishStatus(error);
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            AppLog.Warn($"无法读取报告记录：{ex.Message}");
            AppServices.Instance.PublishStatus("无法读取报告记录。请检查本地数据库后重试。");
        }
        finally
        {
            _openingRecentReport = false;
        }
    }

    private void OpenHistory_Click(object sender, RoutedEventArgs e) => NavigationState.Raise("history");
}
