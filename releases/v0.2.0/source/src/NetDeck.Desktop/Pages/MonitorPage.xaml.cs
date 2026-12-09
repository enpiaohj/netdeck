using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using NetDeck.Application;
using NetDeck.Desktop.Controls;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop.Pages;

/// <summary>持续监测、监测组与状态变化通知。切换页面时监测任务继续运行。</summary>
public partial class MonitorPage : UserControl
{
    private const double CardMinWidth = 380;
    private const string HistoryKey = "hostport";
    private const string NotificationPreference = "monitor.windows-notifications";
    private const int AlertLimit = 50;

    private sealed record IntervalChoice(int Seconds, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly List<MonitorCard> _cards = [];
    private readonly HashSet<MonitorCard> _changing = [];
    private readonly ObservableCollection<MonitorAlert> _alerts = [];
    private readonly MonitorGroupStore _groups = AppServices.Instance.MonitorGroups;
    private readonly MonitorNotifications _notifications;
    private int _unread;
    private bool _initialized;
    private bool _groupBusy;
    private bool _closing;

    public MonitorPage()
    {
        InitializeComponent();
        _notifications = new MonitorNotifications(() => Dispatcher.BeginInvoke(OpenFromNotification));
        WindowsNotifications.IsChecked = UiState.GetPreference(NotificationPreference) != "0";
        AlertsList.ItemsSource = _alerts;
        UiState.Bind(TargetInput, HistoryKey);
        IntervalInput.ItemsSource = new[]
        {
            new IntervalChoice(30, "30 秒"), new IntervalChoice(60, "1 分钟"), new IntervalChoice(120, "2 分钟"),
            new IntervalChoice(300, "5 分钟"), new IntervalChoice(600, "10 分钟"),
        };
        IntervalInput.SelectedIndex = 1;
        CardScroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportWidthChange != 0) UpdateColumns();
        };
        TargetInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Add_Click(this, new RoutedEventArgs());
            e.Handled = true;
        };
        GroupNameInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            SaveGroup_Click(this, new RoutedEventArgs());
            e.Handled = true;
        };
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Close, (_, _) => CloseOverlay(),
            (_, e) => e.CanExecute = AlertsPopup.IsOpen || (SaveGroupPanel.IsVisible && !_groupBusy)));
        Loaded += (_, _) =>
        {
            if (!ReferenceEquals(GroupInput.ItemsSource, _groups.All))
                RefreshGroups((GroupInput.SelectedItem as MonitorGroup)?.Name);
        };
        Unloaded += (_, _) => AlertsPopup.IsOpen = false;
        // 设置页修改判定规则后，已在运行的卡片立即按新规则判定
        AppServices.Instance.Settings.Changed += (_, settings) =>
            Dispatcher.BeginInvoke(() =>
            {
                foreach (var card in _cards)
                {
                    card.Monitor.UpdateRules(settings.Monitor);
                    card.Refresh();
                    Publish(card);
                }
                ShowHint(AddHint, RuleHint(settings.Monitor));
            });
        ShowHint(AddHint, RuleHint(AppServices.Instance.Settings.Current.Monitor));
        RefreshGroups();
        UpdateList();
        _initialized = true;
    }

    private void UpdateColumns() => CardGrid.Columns = Math.Max(1, (int)(CardScroll.ViewportWidth / (CardMinWidth + 12)));

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var token = TargetTokens.Parse(TargetInput.Text.Trim());
        if (!token.IsValid || token.Port is not { } port)
        {
            ShowHint(AddHint, "请输入有效的监测目标和端口，如 dc01:445 或 [::1]:443。", error: true);
            TargetInput.Focus();
            return;
        }
        if (SourceSelection.SelectedAdapterName is not { } adapterName
            || !SourceAdapterCatalog.List().Any(a => a.Name == adapterName))
        {
            ShowHint(AddHint, "源网卡不可用。请在窗口顶部选择在线的源网卡。", error: true);
            return;
        }
        var definition = new MonitorTask
        {
            Id = Guid.NewGuid().ToString("N"), Target = token.Host, Port = port,
            IntervalSeconds = (IntervalInput.SelectedItem as IntervalChoice)?.Seconds ?? 60,
            SourceAdapterName = adapterName,
            Rules = AppServices.Instance.Settings.Current.Monitor,
        };
        if (FindCard(definition) is not null)
        {
            ShowHint(AddHint, $"“{definition.Endpoint}”已在监测列表中。", error: true);
            return;
        }
        AddMonitor(definition);
        UiState.Remember(TargetInput, HistoryKey);
        TargetInput.Text = "";
        ShowHint(AddHint, RuleHint(definition.Rules));
        UpdateList();
    }

    private MonitorCard? FindCard(MonitorTask definition) => _cards.FirstOrDefault(c =>
        c.Monitor.Definition.Endpoint.Equals(definition.Endpoint, StringComparison.OrdinalIgnoreCase));

    private static string RuleHint(MonitorRules rules) =>
        $"连续 {MonitorRules.Normalize(rules).ConsecutiveFailures} 次连接未成功记为中断。采样缺口不计入。";

    private void AddMonitor(MonitorTask definition)
    {
        var monitor = new ContinuousMonitor();
        // 在启动前订阅，确保首次采样也进入状态判定。
        var tracker = new MonitorAlertTracker();
        MonitorCard card = null!;
        void Publish() => MonitorStatusHub.Update(definition.Id, definition.Endpoint, monitor.CurrentStatus,
            monitor.IsRunning);
        monitor.SampleTaken += (_, sample) =>
        {
            var status = monitor.CurrentStatus;
            Dispatcher.BeginInvoke(() =>
            {
                Publish();
                if (_closing || !_cards.Contains(card) || _changing.Contains(card) || !monitor.IsRunning) return;
                card.Refresh();
                if (!MonitorStats.IsGap(sample) && tracker.Observe(status.State) is { } kind)
                    RecordAlert(new MonitorAlert(sample.TimeUtc, definition.Endpoint, kind));
            });
        };
        monitor.Start(definition);
        card = new MonitorCard(monitor, definition.SourceAdapterName!);
        card.ToggleRequested += async (_, _) => await ToggleAsync(card);
        card.RemoveRequested += async (_, _) =>
        {
            var choice = MessageBox.Show(Window.GetWindow(this),
                $"移除“{card.Monitor.Definition.Endpoint}”后，该目标的采样将无法从当前会话导出。已导出的报告会保留。",
                "移除监测目标", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (choice == MessageBoxResult.OK) await StopAsync(card, remove: true);
        };
        _cards.Add(card);
        CardGrid.Children.Add(card);
        Publish();
    }

    private async Task ToggleAsync(MonitorCard card)
    {
        if (_changing.Contains(card)) return;
        if (card.Monitor.IsRunning) await StopAsync(card, remove: false);
        else
        {
            Resume(card);
            UpdateList();
        }
    }

    private void Resume(MonitorCard card)
    {
        card.Monitor.Start(card.Monitor.Definition);
        card.Refresh();
        Publish(card);
    }

    private static void Publish(MonitorCard card) => MonitorStatusHub.Update(
        card.Monitor.Definition.Id, card.Monitor.Definition.Endpoint, card.Monitor.CurrentStatus,
        card.Monitor.IsRunning);

    private async Task StopAsync(MonitorCard card, bool remove)
    {
        if (!_changing.Add(card)) return;
        card.IsEnabled = false;
        UpdateList();
        try
        {
            if (remove)
            {
                await card.Monitor.DisposeAsync();
                MonitorStatusHub.Remove(card.Monitor.Definition.Id);
                _cards.Remove(card);
                CardGrid.Children.Remove(card);
            }
            else
            {
                await card.Monitor.StopAsync();
                card.Refresh();
                Publish(card);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("停止监测失败", ex);
            ShowHint(AddHint, "无法停止监测。请稍后重试。", error: true);
        }
        finally
        {
            _changing.Remove(card);
            card.IsEnabled = true;
            UpdateList();
        }
    }

    private async void StopAll_Click(object sender, RoutedEventArgs e) => await Task.WhenAll(
        _cards.Where(c => c.Monitor.IsRunning && !_changing.Contains(c)).ToArray().Select(c => StopAsync(c, remove: false)));

    private void StartAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var card in _cards.Where(c => !c.Monitor.IsRunning && !_changing.Contains(c))) Resume(card);
        UpdateList();
    }

    private void StartGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_groupBusy || GroupInput.SelectedItem is not MonitorGroup group) return;
        var available = SourceAdapterCatalog.List().Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var started = 0;
        var unchanged = 0;
        var unavailable = 0;
        foreach (var target in group.Targets)
        {
            var card = FindCard(target);
            if (card is not null && (_changing.Contains(card) || card.Monitor.IsRunning
                || (card.Monitor.Definition with { Id = target.Id }) != target))
            {
                unchanged++;
                continue;
            }
            if (!available.Contains(target.SourceAdapterName!))
            {
                unavailable++;
                continue;
            }
            if (card is not null) Resume(card);
            else AddMonitor(target with { Id = Guid.NewGuid().ToString("N") });
            started++;
        }

        var details = new List<string> { $"已启动 {started} 个目标" };
        if (unchanged > 0) details.Add($"{unchanged} 个目标已在运行、正在停止或已存在其他配置");
        if (unavailable > 0) details.Add($"{unavailable} 个目标的源网卡不可用");
        ShowGroupStatus(string.Join("，", details) + "。", unavailable > 0);
        UpdateList();
    }

    private void ShowSaveGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_groupBusy || _cards.Count == 0) return;
        GroupNameInput.Text = (GroupInput.SelectedItem as MonitorGroup)?.Name ?? "";
        GroupStatus.Visibility = Visibility.Collapsed;
        SaveGroupPanel.Visibility = Visibility.Visible;
        SaveGroupLabel.Text = $"组名（{_cards.Count} 个当前目标）";
        GroupNameInput.Focus();
        GroupNameInput.SelectAll();
    }

    private void CancelSaveGroup_Click(object sender, RoutedEventArgs e) => HideSaveGroup();

    private void HideSaveGroup()
    {
        SaveGroupPanel.Visibility = Visibility.Collapsed;
        SaveGroupButton.Focus();
    }

    private async void SaveGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_groupBusy || _cards.Count == 0 || !SaveGroupPanel.IsVisible) return;
        var name = GroupNameInput.Text.Trim();
        if (name.Length == 0)
        {
            ShowGroupStatus("请填写监测组名称。", error: true);
            GroupNameInput.Focus();
            return;
        }
        var existing = _groups.All.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var targets = _cards.Select(c => c.Monitor.Definition).ToArray();
        SetGroupBusy(true);
        try
        {
            if (existing && !Confirm($"用当前 {targets.Length} 个目标更新监测组“{name}”？", "更新监测组")) return;
            var group = await Task.Run(() => _groups.SaveAsync(name, targets, replace: existing));
            RefreshGroups(group.Name);
            HideSaveGroup();
            ShowGroupStatus(_groups.IsPersistent ? $"已保存“{group.Name}”。" : $"“{group.Name}”已保存，仅在本次运行中可用。");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowGroupStatus(ex.Message, error: true);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            AppLog.Warn($"无法保存监测组：{ex.Message}");
            ShowGroupStatus("无法保存监测组。请检查本地数据库后重试。", error: true);
        }
        finally { SetGroupBusy(false); }
    }

    private async void DeleteGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_groupBusy || GroupInput.SelectedItem is not MonitorGroup group) return;
        SetGroupBusy(true);
        try
        {
            if (!Confirm($"删除已保存的监测组“{group.Name}”？当前监测任务会继续运行。", "删除监测组")) return;
            await Task.Run(() => _groups.DeleteAsync(group.Name));
            RefreshGroups();
            ShowGroupStatus($"已删除“{group.Name}”。");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or InvalidOperationException)
        {
            AppLog.Warn($"无法删除监测组：{ex.Message}");
            ShowGroupStatus("无法删除监测组。请检查本地数据库后重试。", error: true);
        }
        finally { SetGroupBusy(false); }
    }

    private bool Confirm(string message, string title) => MessageBox.Show(Window.GetWindow(this), message, title,
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void SetGroupBusy(bool busy)
    {
        _groupBusy = busy;
        GroupNameInput.IsEnabled = CancelSaveGroup.IsEnabled = !busy;
        RefreshGroupButtons();
    }

    private void RefreshGroups(string? name = null)
    {
        GroupInput.ItemsSource = _groups.All;
        GroupInput.SelectedItem = _groups.All.FirstOrDefault(g => g.Name == name) ?? _groups.All.FirstOrDefault();
        RefreshGroupButtons();
    }

    private void Group_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) RefreshGroupButtons();
    }

    private void RefreshGroupButtons()
    {
        var group = GroupInput.SelectedItem as MonitorGroup;
        var selected = group is not null;
        GroupInput.ToolTip = group is null ? null : string.Join(Environment.NewLine,
            group.Targets.Take(6).Select(t => $"{t.Endpoint} · {t.IntervalSeconds} 秒 · {t.SourceAdapterName}"))
            + (group.Targets.Count > 6 ? $"{Environment.NewLine}另有 {group.Targets.Count - 6} 个目标" : "");
        GroupInput.IsEnabled = !_groupBusy && _groups.All.Count > 0;
        GroupPlaceholder.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        StartGroupButton.IsEnabled = DeleteGroupButton.IsEnabled = selected && !_groupBusy;
        SaveGroupButton.IsEnabled = ConfirmSaveGroup.IsEnabled = _cards.Count > 0 && !_groupBusy;
        if (SaveGroupPanel.IsVisible) SaveGroupLabel.Text = $"组名（{_cards.Count} 个当前目标）";
    }

    private void RecordAlert(MonitorAlert alert)
    {
        if (_alerts.Count == AlertLimit) _alerts.RemoveAt(AlertLimit - 1);
        _alerts.Insert(0, alert);
        if (!AlertsPopup.IsOpen) _unread++;
        UpdateAlertList();
        AppServices.Instance.PublishStatus($"{alert.Title} · {alert.Endpoint}");
        if (WindowsNotifications.IsChecked == true) _notifications.Enqueue(alert);
    }

    private void UpdateAlertList()
    {
        AlertsButtonLabel.Text = _unread > 0 ? $"监测通知 · {(_unread > 99 ? "99+" : _unread.ToString())}" : "监测通知";
        AutomationProperties.SetName(AlertsButton, _unread > 0 ? $"监测通知，{_unread} 条未读" : "监测通知");
        AlertsEmpty.Visibility = _alerts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertsList.Visibility = _alerts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Alerts_Click(object sender, RoutedEventArgs e) => OpenAlerts();

    private void OpenAlerts()
    {
        _unread = 0;
        UpdateAlertList();
        AlertsPopup.IsOpen = true;
        WindowsNotifications.Focus();
    }

    private void AlertsPopup_Closed(object sender, EventArgs e)
    {
        if (IsVisible && (AlertsList.IsKeyboardFocusWithin || WindowsNotifications.IsKeyboardFocused)) AlertsButton.Focus();
    }

    private void OpenFromNotification()
    {
        if (_closing || System.Windows.Application.Current.MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        NavigationState.Raise("monitor-tcp");
        Dispatcher.BeginInvoke(OpenAlerts, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void WindowsNotifications_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        var enabled = WindowsNotifications.IsChecked == true;
        UiState.SetPreference(NotificationPreference, enabled ? "1" : "0");
        if (!enabled) _notifications.Reset();
    }

    private void CloseOverlay()
    {
        if (AlertsPopup.IsOpen)
        {
            AlertsPopup.IsOpen = false;
            AlertsButton.Focus();
        }
        else HideSaveGroup();
    }

    private void ShowGroupStatus(string text, bool error = false)
    {
        ShowHint(GroupStatus, text, error);
        GroupStatus.Visibility = Visibility.Visible;
    }

    private static void ShowHint(TextBlock element, string text, bool error = false)
    {
        element.Text = text;
        element.SetResourceReference(TextBlock.ForegroundProperty, error ? "FailInk" : "TextSecondary");
    }

    private void UpdateList()
    {
        var running = _cards.Count(c => c.Monitor.IsRunning);
        EmptyState.Visibility = _cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListTitle.Text = running == _cards.Count ? $"{_cards.Count} 个监测目标" : $"{_cards.Count} 个监测目标（{running} 个运行中）";
        StopAllButton.IsEnabled = _cards.Any(c => c.Monitor.IsRunning && !_changing.Contains(c));
        StartAllButton.IsEnabled = _cards.Any(c => !c.Monitor.IsRunning && !_changing.Contains(c));
        if (!_closing && running > 0) ActivityState.Begin(this, "monitor-tcp", $"监测（{running} 个目标）");
        else ActivityState.End(this);
        RefreshGroupButtons();
        UpdateColumns();
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_cards.Count == 0)
        {
            ShowHint(AddHint, "先添加监测目标，再导出可用性报告。", error: true);
            return;
        }
        ExportButton.IsEnabled = false;
        try
        {
            // 在界面线程取快照：样本列表是监测线程写入的，导出期间不再读取运行中的对象
            var targets = _cards.Select(c => new MonitorReportTarget(
                c.Monitor.Definition, c.Monitor.Samples, c.Monitor.CurrentStatus, c.Monitor.IsRunning)).ToArray();
            var location = ReportActions.ResolveLocation();
            var result = await Task.Run(() => MonitorReportBuilder.Write(targets, location.Root, DateTimeOffset.Now))
                .ConfigureAwait(true);
            AppServices.Instance.PublishStatus($"可用性报告已导出：{result.HtmlPath}");
            var open = MessageBox.Show(Window.GetWindow(this),
                $"已导出 {targets.Length} 个目标的可用性报告：\n{result.Directory}\n\n是否现在打开报告？",
                "导出可用性报告", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No);
            if (open == MessageBoxResult.Yes) ReportActions.OpenFile(result.HtmlPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("监测可用性报告导出失败", ex);
            ShowHint(AddHint, $"无法导出可用性报告：{ex.Message}。请检查报告输出位置是否可写。", error: true);
        }
        finally
        {
            ExportButton.IsEnabled = true;
        }
    }

    internal void Shutdown()
    {
        _closing = true;
        _notifications.Dispose();
        foreach (var card in _cards.Where(c => !_changing.Contains(c)))
        {
            MonitorStatusHub.Remove(card.Monitor.Definition.Id);
            _ = card.Monitor.DisposeAsync();
        }
        ActivityState.End(this);
    }

    /// <summary>是否有运行中的监测目标（关闭窗口时据此决定是否留在通知区域）。</summary>
    internal bool HasRunningTargets => _cards.Any(c => c.Monitor.IsRunning);
}
