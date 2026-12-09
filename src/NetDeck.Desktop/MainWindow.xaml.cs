using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetDeck.Application;
using NetDeck.Desktop.Pages;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop;

public partial class MainWindow : Window
{
    /// <summary>分区内的一个子页面。Key 沿用旧页面键（quicktest、history 等），跨页面导航与任务指示不变。</summary>
    private sealed record SubPage(string Key, string Title, UserControl Page);

    private sealed record Section(string Key, string Title, string Glyph, SubPage[] Pages)
    {
        public SubPage Current { get; set; } = Pages[0];
    }

    /// <summary>命令面板条目。</summary>
    private sealed record PaletteCommand(string Glyph, string Title, string Hint, Action Run)
    {
        public override string ToString() => Title;
    }

    private const string NavCompactKey = "ui.nav-compact";

    private readonly Section[] _sections;
    private readonly TrayIconService _tray = new();
    private MonitorPage? _monitorPage;
    private Section? _currentSection;
    private Section? _subNavSection;
    private bool? _compactNavPreference;
    private IInputElement? _focusBeforePalette;
    private bool _syncingNav;
    private bool _exitRequested;
    private bool _trayHintShown;

    public MainWindow()
    {
        InitializeComponent();
        // 默认尺寸偏大以容纳三栏页面；小屏时收缩到工作区内
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, work.Width);
        Height = Math.Min(Height, work.Height);
        VersionText.Text = $"v{NetDeckInfo.Version}";
        Title = $"NetDeck · 网络与服务诊断 · v{NetDeckInfo.Version}";
        var elevated = NetworkInterfaceHelper.IsElevated();
        ElevatedText.Text = elevated ? "管理员权限" : "标准权限";
        ElevatedChip.ToolTip = elevated ? "程序正以管理员权限运行。" : "抓包时会请求管理员权限，主程序保持标准权限。";

        // 不支持 Mica 的系统（Windows 10、Windows Server 2022 等）改用纯色窗口背景
        ThemeService.Initialize(this);
        ThemeService.Changed += (_, _) => UpdateThemeButton();
        UpdateThemeButton();

        RefreshSourceChoices();
        // 网卡可能在使用期间上线/下线/换 IP：窗口重新获得焦点时刷新候选
        Activated += (_, _) => RefreshSourceChoices();
        SourceSelection.ResetRequested += () => Dispatcher.BeginInvoke(() =>
        {
            SourceSelection.SelectedAdapterName = null;
            UiState.SourceAdapterName = null;
            RefreshSourceChoices();
        });

        AppServices.Instance.StatusMessage += (_, msg) => Dispatcher.BeginInvoke(() =>
            StatusText.Text = msg);

        // 默认关闭：仅在用户于“设置 → 关于与环境”中开启后，启动约 8 秒后查询一次，只提示；失败时不打扰
        Loaded += async (_, _) =>
        {
            if (!AppServices.Instance.Settings.Current.AutoCheckUpdates) return;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                var result = await UpdateChecker.CheckAsync(NetDeckInfo.Version);
                if (result.IsNewer)
                    StatusText.Text = $"发现新版本 v{result.LatestVersion}，可在“设置 → 关于与环境”查看。";
            }
            catch (Exception)
            {
            }
        };

        // 页面实例缓存：切换页面不重建、不丢失运行中任务与已加载结果
        var listener = new ListenerPage();
        var monitor = new MonitorPage();
        var snapshot = new LocalSnapshotPage();
        Closed += (_, _) =>
        {
            listener.Shutdown();
            monitor.Shutdown();
            snapshot.Shutdown();
            _tray.Dispose();
        };
        var workspace = new TestWorkspace();
        _sections =
        [
            new("home", "首页", "", [new("overview", "首页", new OverviewPage())]),
            // 四种检查方式作为同一工作区的子页注册，页头“标题 + 分段”一行呈现（与原型一致）
            new("test", "测试", "",
            [
                new("porttest", "端口", workspace),
                new("scenario", "场景", workspace),
                new("quicktest", "协议专项", workspace),
                new("sourcecompare", "源地址对比", workspace),
            ]),
            new("monitor", "监测", "",
            [
                new("monitor-tcp", "持续监测", monitor),
                new("listener", "端口监听", listener),
            ]),
            new("capture", "抓包", "", [new("capture", "抓包", new CapturePage())]),
            new("local", "本机", "",
            [
                new("localnet", "本机网络", new LocalNetworkPage()),
                new("services", "服务与日志", new ServicesPage()),
                new("local-snapshot", "本机快照", snapshot),
            ]),
            new("records", "记录", "", [new("history", "记录", new HistoryPage())]),
            new("settings", "设置", "", [new("settings", "设置", new SettingsPage())]),
        ];
        _monitorPage = monitor;

        // 关闭或最小化时留在通知区域继续监测；从通知区域恢复或退出
        _tray.OpenRequested += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
        _tray.ExitRequested += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _exitRequested = true;
            Close();
        });
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;
        MonitorStatusHub.Changed += (_, _) => Dispatcher.BeginInvoke(RefreshTray);

        // 全局活动指示：任何页面有任务在跑时顶栏可见
        ActivityState.Changed += (_, _) => Dispatcher.BeginInvoke(RefreshActivity);
        NavigationState.RequestNavigation += key => Dispatcher.BeginInvoke(() => Navigate(key, reload: true));

        _compactNavPreference = UiState.GetPreference(NavCompactKey) switch
        {
            "1" => true,
            "0" => false,
            _ => null,
        };
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) UpdateNavigationLayout(e.NewSize.Width);
        };
        UpdateNavigationLayout(Width);
        PreviewKeyDown += Window_PreviewKeyDown;
        Navigate("home");
    }

    // ---------------- 导航 ----------------

    /// <summary>
    /// 转到分区或子页面。key 可以是分区键（test、local）或旧页面键（quicktest、services）。
    /// reload 为 true 时重新挂载页面，使页面在 Loaded 中读取跨页面带入的参数。
    /// </summary>
    private void Navigate(string key, bool reload = false)
    {
        if (key == "batch") key = "porttest";   // 批量任务已并入端口测试
        var testMode = key is "porttest" or "quicktest" or "scenario" or "sourcecompare" ? key : null;
        if (testMode is not null) key = "test";
        var section = _sections.FirstOrDefault(s => s.Key == key)
            ?? _sections.FirstOrDefault(s => s.Pages.Any(p => p.Key == key));
        if (section is null)
        {
            AppLog.Warn($"未知的页面：{key}");
            return;
        }
        var sub = section.Pages.FirstOrDefault(p => p.Key == (testMode ?? key)) ?? section.Current;
        if (testMode is not null && sub.Page is TestWorkspace workspace) workspace.SelectMode(testMode);
        PageActions.Content = sub.Key == "porttest" && sub.Page is TestWorkspace portWorkspace
            ? portWorkspace.PortActions : null;
        var changed = !ReferenceEquals(PageHost.Content, sub.Page);
        section.Current = sub;
        _currentSection = section;

        _syncingNav = true;
        try
        {
            foreach (var rb in FindLogicalChildren<RadioButton>(this).Where(r => r.GroupName == "nav"))
                rb.IsChecked = Equals(rb.Tag, section.Key);
            BuildSubNav(section);
        }
        finally
        {
            _syncingNav = false;
        }

        if (changed || reload)
        {
            PageHost.Content = null;
            PageHost.Content = sub.Page;
        }
    }

    private static string SubtitleFor(string key) => key switch
    {
        "home" => "快速检查目标连通性，查看常用任务与本机网络状态。",
        "test" => "对端口、场景和协议逐项检查，结果可导出为报告。",
        "monitor" => "持续采样目标可用性，及时发现中断与延迟升高。",
        "capture" => "记录或实时查看网络数据包，定位连接问题。",
        "local" => "查看本机网络适配器、路由、监听端口与防火墙规则。",
        "records" => "查看历史检查结果与报告，按目标或时间检索。",
        "settings" => "外观、测试默认值、抓包与数据设置。",
        _ => "",
    };

    private void BuildSubNav(Section section)
    {
        PageTitle.Text = section.Title;
        PageSubtitle.Text = SubtitleFor(section.Key);
        PageSubtitle.Visibility = PageSubtitle.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SubNavTrack.Visibility = section.Pages.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(_subNavSection, section))
        {
            _subNavSection = section;
            SubNav.Children.Clear();
            if (section.Pages.Length > 1)
            {
                foreach (var sub in section.Pages)
                {
                    var button = new RadioButton
                    {
                        Content = sub.Title,
                        Tag = sub.Key,
                        GroupName = "subnav",
                        Style = (Style)FindResource("PillTabStyle"),
                    };
                    button.Checked += (_, _) =>
                    {
                        if (!_syncingNav) Navigate(sub.Key);
                    };
                    SubNav.Children.Add(button);
                }
            }
        }
        foreach (var button in SubNav.Children.OfType<RadioButton>())
            button.IsChecked = Equals(button.Tag, section.Current.Key);
    }

    private void PageHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PageActions is null || PageHeading is null || PageHeader is null) return;
        var wrap = PageActions.Content is not null &&
            PageHeading.DesiredSize.Width + PageActions.DesiredSize.Width + 12 > PageHeader.ActualWidth;
        Grid.SetRow(PageActions, wrap ? 2 : 0);
        PageActions.Margin = new Thickness(0, wrap ? 8 : 0, 0, 0);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingNav || _sections is null) return;
        if (sender is RadioButton { Tag: string key }) Navigate(key);
    }

    private void NavToggle_Click(object sender, RoutedEventArgs e)
    {
        var compact = NavColumn.Width.Value > 100;
        _compactNavPreference = compact;
        UpdateNavigationLayout(ActualWidth);
        UiState.SetPreference(NavCompactKey, compact ? "1" : "0");
    }

    private void UpdateNavigationLayout(double width)
    {
        var compact = _compactNavPreference ?? width < 1180;
        NavColumn.Width = new GridLength(compact ? 60 : 200);
        BrandText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BrandBlock.Margin = compact ? new Thickness(10, 14, 6, 6) : new Thickness(14, 14, 10, 6);
        var action = compact ? "展开导航" : "收起导航";
        NavToggleButton.ToolTip = action;
        AutomationPropertiesHelper.SetName(NavToggleButton, action);
        var labelStyle = (Style)FindResource("NavLabelStyle");
        foreach (var label in FindLogicalChildren<TextBlock>(this).Where(t => ReferenceEquals(t.Style, labelStyle)))
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>真正退出（不隐藏到通知区域），供更新后重启使用。</summary>
    public void RequestExit()
    {
        _exitRequested = true;
        Close();
    }

    // ---------------- 通知区域 ----------------

    /// <summary>有运行中的监测且设置为“关闭后继续监测”时，关闭窗口只隐藏，不结束监测。</summary>
    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exitRequested || _monitorPage is not { HasRunningTargets: true }) return;
        if (!AppServices.Instance.Settings.Current.KeepMonitoringInTray) return;
        e.Cancel = true;
        HideToTray();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized || _monitorPage is not { HasRunningTargets: true }) return;
        if (!AppServices.Instance.Settings.Current.KeepMonitoringInTray) return;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        _tray.Show(MonitorStatusHub.TrayText);
        if (_trayHintShown) return;
        _trayHintShown = true;
        _tray.NotifyHidden();
        AppServices.Instance.PublishStatus("监测继续在后台进行。可从通知区域图标恢复窗口。");
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _tray.Hide();
    }

    private void RefreshTray()
    {
        if (IsVisible)
        {
            _tray.Hide();
            return;
        }
        if (MonitorStatusHub.RunningCount > 0) _tray.Show(MonitorStatusHub.TrayText);
        else _tray.Hide();
    }

    // ---------------- 源网卡 ----------------

    /// <summary>源网卡下拉项。</summary>
    private sealed record SourceChoice(string Display, string? AdapterName)
    {
        // 自动化名称/读屏取 ToString：避免显示 record 默认的 “SourceChoice { … }”
        public override string ToString() => Display;
    }

    private bool _refreshingSources;

    private void RefreshSourceChoices()
    {
        _refreshingSources = true;
        try
        {
            var options = SourceAdapterCatalog.List();
            var choices = options.Select(o => new SourceChoice(o.Display, o.Name)).ToList();
            SourceAdapterCombo.ItemsSource = choices;

            // 测试必须明确源网络：没有“自动”。优先沿用当前/上次的选择，
            // 不可用则取默认（带默认网关的以太网卡）
            var wanted = SourceSelection.SelectedAdapterName ?? UiState.SourceAdapterName;
            var current = wanted is null ? null : choices.FirstOrDefault(c => c.AdapterName == wanted);
            if (current is null)
            {
                var fallback = SourceAdapterCatalog.PickDefault(options);
                current = fallback is null ? null : choices.First(c => c.AdapterName == fallback.Name);
                if (wanted is not null && current is not null)
                    AppServices.Instance.PublishStatus(
                        $"源网卡“{wanted}”已断开，已切换为 {current.Display}。");
            }
            SourceSelection.SelectedAdapterName = current?.AdapterName;
            SourceAdapterCombo.SelectedItem = current;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"源网卡列表读取失败：{ex.Message}");
        }
        finally
        {
            _refreshingSources = false;
        }
    }

    private void SourceAdapterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingSources || SourceAdapterCombo.SelectedItem is not SourceChoice choice) return;
        SourceSelection.SelectedAdapterName = choice.AdapterName;
        UiState.SourceAdapterName = choice.AdapterName;
        AppServices.Instance.PublishStatus($"源网卡已切换为：{choice.Display}");
    }

    // ---------------- 任务中心 ----------------

    private sealed record TaskRow(string PageKey, string Label);

    private void RefreshActivity()
    {
        var activities = ActivityState.Current;
        if (activities.Count == 0)
        {
            ActivityButton.Visibility = Visibility.Collapsed;
            TaskPopup.IsOpen = false;
            return;
        }
        ActivityButton.Visibility = Visibility.Visible;
        ActivityText.Text = activities.Count == 1
            ? $"运行中：{activities[0].Label}"
            : activities.Any(a => a.PageKey == "listener")
                ? $"端口监听中 · {activities.Count} 个运行中任务"
                : $"{activities.Count} 个任务运行中";
        AutomationPropertiesHelper.SetName(ActivityButton, ActivityText.Text);
        TaskList.ItemsSource = activities.Select(a => new TaskRow(a.PageKey, a.Label)).ToList();
    }

    private void ActivityButton_Click(object sender, RoutedEventArgs e) => TaskPopup.IsOpen = !TaskPopup.IsOpen;

    private void TaskView_Click(object sender, RoutedEventArgs e)
    {
        TaskPopup.IsOpen = false;
        if (sender is Button { Tag: string key }) Navigate(key);
    }

    // ---------------- 主题 ----------------

    private void ThemeButton_Click(object sender, RoutedEventArgs e) => ThemeService.Toggle();

    private void UpdateThemeButton()
    {
        var text = ThemeService.IsDark ? "切换为浅色" : "切换为深色";
        ThemeButton.ToolTip = text;
        AutomationPropertiesHelper.SetName(ThemeButton, text);
    }

    // ---------------- 命令面板 ----------------

    /// <summary>命令面板的协议前缀，例如 ping dc01 或 tcp dc01:445。</summary>
    private static readonly Regex ProtocolPattern = new(
        @"^(?<cmd>ping|dns|tls|http|ntp|tcp|udp)\s+(?<arg>\S.*)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>命令面板的场景检索：场景 基础连通性。</summary>
    private static readonly Regex ScenarioPattern = new(
        @"^场景\s+(?<name>\S.*)$", RegexOptions.CultureInvariant);

    private IEnumerable<PaletteCommand> AllCommands()
    {
        foreach (var section in _sections)
        foreach (var sub in section.Pages)
        {
            var label = sub.Key switch
            {
                "porttest" => "端口测试",
                "scenario" => "场景诊断",
                "quicktest" => "协议专项（快速测试）",
                _ => sub.Title,
            };
            var title = section.Pages.Length > 1 ? $"转到{section.Title} → {label}" : $"转到{section.Title}";
            yield return new PaletteCommand(section.Glyph, title, "", () => Navigate(sub.Key));
        }
        yield return new PaletteCommand("", "使用浅色主题", "", () => ThemeService.Set(ThemePreference.Light));
        yield return new PaletteCommand("", "使用深色主题", "", () => ThemeService.Set(ThemePreference.Dark));
        yield return new PaletteCommand("", "主题跟随系统", "", () => ThemeService.Set(ThemePreference.System));
        yield return new PaletteCommand("", "展开或收起导航", "", () => NavToggle_Click(this, new RoutedEventArgs()));
    }

    private void SearchButton_Click(object sender, RoutedEventArgs e) => OpenPalette();

    private void OpenPalette()
    {
        if (PaletteOverlay.IsVisible) return;
        _focusBeforePalette = Keyboard.FocusedElement;
        TaskPopup.IsOpen = false;
        PaletteOverlay.Visibility = Visibility.Visible;
        PaletteInput.Text = "";
        RefreshPalette();
        PaletteInput.Focus();
    }

    private void ClosePalette()
    {
        PaletteOverlay.Visibility = Visibility.Collapsed;
        if (_focusBeforePalette is not UIElement { IsVisible: true, IsEnabled: true } previous ||
            !previous.Focus())
            SearchButton.Focus();
        _focusBeforePalette = null;
    }

    private void RefreshPalette()
    {
        var q = PaletteInput.Text.Trim();
        var list = AllCommands()
            .Where(c => q.Length == 0 || c.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var target = TargetTokens.Parse(q);
        if (target.IsValid)
        {
            list.Insert(0, new PaletteCommand("", $"在协议专项中打开 {q}", "", () =>
            {
                NavigationState.PendingQuickTestTarget = target.Host;
                NavigationState.PendingQuickTestTab = target.Port is null ? null : "tcp";
                NavigationState.PendingQuickTestPort = target.Port;
                Navigate("quicktest", reload: true);
            }));
            // 端口测试为首选：host 按当前端口包测试，host:port 只测该端口（阶段视图）
            list.Insert(0, new PaletteCommand("", $"端口测试 {q}", "回车", () =>
            {
                NavigationState.PendingPortTestTarget = q;
                Navigate("porttest", reload: true);
            }));
        }

        // 协议前缀直接进入协议专项并开始。
        var protocol = ProtocolPattern.Match(q);
        if (protocol.Success)
        {
            var command = protocol.Groups["cmd"].Value.ToLowerInvariant();
            var argument = protocol.Groups["arg"].Value.Trim();
            var endpoint = command is "tcp" or "udp" ? TargetTokens.Parse(argument) : null;
            if (endpoint is null || endpoint.IsValid)
            {
                list.Insert(0, new PaletteCommand("", $"协议专项 · {command} {argument}", "回车", () =>
                {
                    NavigationState.PendingQuickTestTarget = endpoint?.Host ?? argument;
                    NavigationState.PendingQuickTestTab = command == "tls" ? "http" : command;
                    NavigationState.PendingQuickTestPort = endpoint?.Port;
                    NavigationState.PendingQuickTestAutoRun = true;
                    Navigate("quicktest", reload: true);
                }));
            }
        }

        // 场景 名称：在场景诊断中检索并选中
        var scenario = ScenarioPattern.Match(q);
        if (scenario.Success)
        {
            var name = scenario.Groups["name"].Value.Trim();
            list.Insert(0, new PaletteCommand("", $"场景诊断 · {name}", "回车", () =>
            {
                NavigationState.PendingScenarioSearch = name;
                Navigate("scenario", reload: true);
            }));
        }

        PaletteList.ItemsSource = list;
        PaletteList.SelectedIndex = list.Count > 0 ? 0 : -1;
        PaletteEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RunSelectedCommand()
    {
        if (PaletteList.SelectedItem is not PaletteCommand cmd) return;
        ClosePalette();
        cmd.Run();
    }

    private void PaletteInput_TextChanged(object sender, TextChangedEventArgs e) => RefreshPalette();

    private void PaletteInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var count = PaletteList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                PaletteList.SelectedIndex = (PaletteList.SelectedIndex + 1) % count;
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when count > 0:
                PaletteList.SelectedIndex = (PaletteList.SelectedIndex - 1 + count) % count;
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                RunSelectedCommand();
                e.Handled = true;
                break;
        }
    }

    private void PaletteList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(PaletteList, source) is ListBoxItem item)
        {
            PaletteList.SelectedItem = item.Content;
            RunSelectedCommand();
        }
    }

    private void PaletteOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => ClosePalette();

    private void PaletteCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>Esc：先关闭命令面板与任务中心，不向页面传递。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (PaletteOverlay.IsVisible) ClosePalette();
            else OpenPalette();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (PaletteOverlay.Visibility == Visibility.Visible)
        {
            ClosePalette();
            e.Handled = true;
        }
        else if (TaskPopup.IsOpen)
        {
            TaskPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    // ---------------- 工具 ----------------

    private static IEnumerable<T> FindLogicalChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T typed) yield return typed;
            foreach (var sub in FindLogicalChildren<T>(child))
                yield return sub;
        }
    }

    private static class AutomationPropertiesHelper
    {
        public static void SetName(DependencyObject element, string name) =>
            System.Windows.Automation.AutomationProperties.SetName(element, name);
    }
}
