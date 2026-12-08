using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NetDeck.Application;
using NetDeck.Desktop.Controls;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Reporting;

namespace NetDeck.Desktop.Pages;

/// <summary>
/// 端口测试（整合方案 v1.2 第 4.1 节）：标签式目标输入，“主机 × 端口”矩阵 / 列表显示结果，
/// 单个目标单个端口时显示阶段视图；右侧详情分“观察事实 / 结论 / 下一步”。
/// </summary>
public partial class PortTestPage : UserControl
{
    private const int CollapsedTokenCount = 8;
    private const double CompactPortPreviewHeight = 64;
    private const double ExpandedPortPreviewHeight = 128;
    private const string TargetsKey = "porttest.targets";
    private const string PackKey = "porttest.pack";
    private const string VerifyKey = "porttest.verify";
    private const string DnsKey = "porttest.target-dns";
    private const string InvalidDnsMessage = "请输入有效的 DNS 服务器 IPv4 或 IPv6 地址。留空时使用系统 DNS。";

    private static readonly ResultGrade[] GradeOrder =
    [
        ResultGrade.Usable, ResultGrade.Connectable, ResultGrade.Warning,
        ResultGrade.Fail, ResultGrade.Unconfirmed, ResultGrade.NotChecked,
    ];

    public static readonly RoutedCommand ExportCommand = new();

    /// <summary>一格的状态：Probe 为 null 时为等待中 / 检测中，Stopped 表示任务停止后未执行。</summary>
    private sealed class CellState
    {
        public ProbeRun? Probe;
        public bool Running;
        public bool Stopped;

        public ResultGrade? Grade => Probe is { } p ? ResultGrading.Of(p) : Stopped ? ResultGrade.NotChecked : null;
    }

    private sealed record PackChoice(PortPack? Pack)
    {
        public override string ToString() => Pack is null
            ? "（不使用端口包）"
            : $"{Pack.Name}（{Pack.Entries.Count} 项）{(Pack.IsBuiltin ? "" : " · 自定义")}";
    }

    public sealed record PortRow(BatchTarget Target, string Host, string Port, string Grade, Brush Dot,
        string Transport, string Protocol, string Elapsed, string Detail, string Change, Brush? ChangeBrush,
        ResultGrade? GradeValue)
    {
        /// <summary>分级的一句话说明（“能不能用、是不是失败”），用于列表提示与无障碍名称。</summary>
        public string GradeHint => GradeValue is { } g ? DisplayText.GradeHint(g) : "";

        public override string ToString() => $"{Host} {Port}，{Grade}，{Detail}";
    }

    private readonly List<TargetToken> _tokens = [];
    internal string? SingleHost => _tokens is [{ IsValid: true } token] ? token.Host : null;
    private bool _tokensExpanded;
    private bool _syncingText;
    private bool _loading = true;

    private PortTestPlan? _plan;
    private bool _planVerifyProtocol;
    private IPAddress? _planDnsServer;
    private readonly Dictionary<BatchTarget, CellState> _cells = [];
    private List<string> _visibleHosts = [];
    private bool _transposed;
    private bool? _detailPreference;
    private BatchTarget? _selected;
    private bool _selectionByUser;
    private IReadOnlyList<PortEntry> _previewEntries = [];
    private CancellationTokenSource? _cts;
    private DateTimeOffset _startUtc;
    private DiagnosisRun? _currentRun;
    private string? _lastReportHtml;
    private readonly ObservableCollection<PortRow> _rows = [];

    /// <summary>与上次对比：同范围上一次完成的测试结果（本次运行期间保留）。</summary>
    private Dictionary<BatchTarget, ResultGrade>? _baseline;
    private (string Signature, Dictionary<BatchTarget, ResultGrade> Results)? _lastResults;
    private bool _syncingCompare;

    /// <summary>结果工具栏是否已切换到两行布局。</summary>
    private bool _toolbarNarrow;

    /// <summary>结果矩阵（在代码中创建，放入 MatrixHost）。</summary>
    private readonly ResultMatrix Matrix = new() { Visibility = Visibility.Collapsed };

    internal FrameworkElement DetachHeaderActions()
    {
        PageLayout.Children.Remove(HeaderActions);
        HeaderActions.Margin = new Thickness(0);
        return HeaderActions;
    }

    public PortTestPage()
    {
        InitializeComponent();
        PortPreview.MaxHeight = CompactPortPreviewHeight;
        MatrixHost.Content = Matrix;
        Matrix.SelectionChanged += Matrix_SelectionChanged;
        Matrix.RowErrorAction += Matrix_RowErrorAction;
        UpdateCompareAvailability();
        ListGrid.ItemsSource = _rows;
        DataObject.AddPastingHandler(TokenInput, TokenInput_Pasting);
        CommandBindings.Add(new CommandBinding(ExportCommand, (_, _) => Export_Click(this, new RoutedEventArgs()),
            (_, e) => e.CanExecute = _currentRun is not null && ExportButton.IsEnabled));
        InputBindings.Add(new KeyBinding(ExportCommand, Key.E, ModifierKeys.Control));

        var settings = AppServices.Instance.Settings.Current;
        foreach (var v in new[] { "1", "2", "3", "5", "10" }) TimeoutInput.Items.Add(v);
        TimeoutInput.Text = settings.DefaultTimeoutSeconds.ToString("0.###");
        foreach (var v in new[] { "4", "8", "16", "32" }) ConcurrencyInput.Items.Add(v);
        ConcurrencyInput.Text = settings.BatchConcurrency.ToString();

        if (UiState.GetPreference(VerifyKey) == "1") VerifyProtocolCheck.IsChecked = true;
        TargetDnsInput.Text = UiState.GetPreference(DnsKey) ?? "";
        RefreshPackChoices();
        foreach (var text in TargetTokens.Split(UiState.GetPreference(TargetsKey)))
            _tokens.Add(TargetTokens.Parse(text));
        RebuildChips();
        _loading = false;
        UpdatePlan();
        RebuildResults();

        Loaded += (_, _) =>
        {
            RefreshPackChoices(updatePlan: _plan is null);
            // 首页 / 命令面板选择常用任务：带入目标与配置后立即开始
            if (NavigationState.PendingSavedTask is { Kind: "porttest" } saved && _cts is null)
            {
                NavigationState.PendingSavedTask = null;
                ApplySavedTask(saved);
                Run_Click(this, new RoutedEventArgs());
                return;
            }
            // 记录页“重新运行”：按原来的主机与端口运行（不使用端口包，不改变保存的端口包选择）
            if (NavigationState.PendingPortTestRerun is { } rerun && _cts is null)
            {
                NavigationState.PendingPortTestRerun = null;
                _loading = true;
                PackCombo.SelectedIndex = 0;
                ExtraPortsInput.Text = rerun.Ports.Replace("\n", ", ");
                TargetDnsInput.Text = rerun.DnsServer ?? "";
                _loading = false;
                _tokens.Clear();
                _tokensExpanded = false;
                AddTokens(rerun.Hosts);
                Run_Click(this, new RoutedEventArgs());
                return;
            }
            // 命令面板带入的目标：替换当前目标并立即开始测试
            if (NavigationState.PendingPortTestTarget is { } pending && _cts is null)
            {
                NavigationState.PendingPortTestTarget = null;
                _tokens.Clear();
                _tokensExpanded = false;
                AddTokens(pending);
                Run_Click(this, new RoutedEventArgs());
            }
        };
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) UpdateDetailVisibility();
        };
        ThemeService.Changed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            RefreshCounts();
            RefreshList();
            RefreshStage();
            ShowDetail();
        });
    }

    // ================= 目标输入 =================

    private void RebuildChips()
    {
        foreach (var chip in TokenPanel.Children.OfType<FrameworkElement>().Where(e => e != TokenInput).ToList())
            TokenPanel.Children.Remove(chip);

        var shown = _tokensExpanded || _tokens.Count <= CollapsedTokenCount + 1
            ? _tokens
            : _tokens.Take(CollapsedTokenCount).ToList();
        var at = 0;
        foreach (var token in shown) TokenPanel.Children.Insert(at++, BuildChip(token));
        if (shown.Count < _tokens.Count)
        {
            var more = new Button
            {
                Content = $"+{_tokens.Count - shown.Count} 个",
                Style = (Style)FindResource("CompactButtonStyle"),
                MinHeight = 26, Height = 26, Margin = new Thickness(0, 2, 6, 2), Padding = new Thickness(8, 0, 8, 0),
                ToolTip = "显示全部目标",
            };
            more.Click += (_, _) => { _tokensExpanded = true; RebuildChips(); };
            TokenPanel.Children.Insert(at, more);
        }
        TokenInput.Tag = _tokens.Count == 0 ? "输入主机名、IP 或 host:port，按回车添加；可直接粘贴多行" : "";
        ClearTargetsButton.Visibility = _tokens.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateTokenHint();
    }

    private Border BuildChip(TargetToken token)
    {
        var chip = new Border { Style = (Style)FindResource("TokenChipStyle") };
        var text = new TextBlock { Text = token.Text, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (!token.IsValid)
        {
            chip.SetResourceReference(Border.BackgroundProperty, "FailSoftBackground");
            chip.SetResourceReference(Border.BorderBrushProperty, "StatusFail");
            text.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
            chip.ToolTip = $"{token.Error}，不参与测试";
            panel.Children.Add(new TextBlock
            {
                Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
                Foreground = (Brush)FindResource("StatusFail"),
            });
        }
        else
        {
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        }
        panel.Children.Add(text);
        var remove = new Button { Style = (Style)FindResource("TokenRemoveButtonStyle"), ToolTip = "移除" };
        AutomationProperties.SetName(remove, $"移除 {token.Text}");
        remove.Click += (_, _) =>
        {
            _tokens.Remove(token);
            TokensChanged();
            TokenInput.Focus();
        };
        panel.Children.Add(remove);
        chip.Child = panel;
        AutomationProperties.SetName(chip, token.ToString());
        return chip;
    }

    private void UpdateTokenHint()
    {
        var invalid = _tokens.Where(t => !t.IsValid).ToList();
        if (invalid.Count > 0)
        {
            TokenHint.Text = $"{invalid.Count} 个目标无法识别，不参与测试："
                + string.Join("；", invalid.Take(3).Select(t => $"{t.Text}（{t.Error}）"))
                + (invalid.Count > 3 ? " 等。" : "。");
            TokenHint.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
        }
        else
        {
            TokenHint.Text = _tokens.Count == 0
                ? "支持主机名、IPv4 / IPv6 地址、host:port 和 [IPv6]:port；不带端口的目标按端口包测试。"
                : $"共 {_tokens.Count} 个目标。不带端口的目标按端口包测试，host:port 只测该 TCP 端口。";
            TokenHint.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        }
    }

    private void AddTokens(string text)
    {
        var existing = _tokens.Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in TargetTokens.Split(text))
            if (existing.Add(item)) _tokens.Add(TargetTokens.Parse(item));
        TokensChanged();
    }

    private void TokensChanged()
    {
        RebuildChips();
        if (ModeText.IsChecked == true)
        {
            // 文本模式下由清单 / 文件导入的目标也要显示在文本框里
            _syncingText = true;
            TokenText.Text = string.Join(Environment.NewLine, _tokens.Select(t => t.Text));
            _syncingText = false;
        }
        if (!_loading) UiState.SetPreference(TargetsKey, string.Join("\n", _tokens.Select(t => t.Text)));
        UpdatePlan();
    }

    private void CommitInput()
    {
        var text = TokenInput.Text;
        TokenInput.Text = "";
        if (text.Trim().Length > 0) AddTokens(text);
    }

    private void TokenInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter or Key.Tab when TokenInput.Text.Trim().Length > 0:
                CommitInput();
                e.Handled = true;
                break;
            case Key.Enter when ModeTags.IsChecked == true:
                // 输入框为空时回车开始测试
                Run_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Back when TokenInput.Text.Length == 0 && _tokens.Count > 0:
                _tokens.RemoveAt(_tokens.Count - 1);
                TokensChanged();
                e.Handled = true;
                break;
        }
    }

    private void TokenInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = TokenInput.Text;
        if (text.IndexOfAny([' ', ',', ';', '，', '；', '、']) >= 0) CommitInput();
    }

    private void TokenInput_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        // 单行输入框会截断多行粘贴：改为整体拆分为目标
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        e.CancelCommand();
        AddTokens(TokenInput.Text + "\n" + text);
        TokenInput.Text = "";
    }

    private void TokenInput_FocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (TokenInput.IsKeyboardFocused)
        {
            TokenBox.SetResourceReference(Border.BorderBrushProperty, "PrimaryBrush");
        }
        else
        {
            TokenBox.SetResourceReference(Border.BorderBrushProperty, "BorderInput");
            CommitInput();
        }
    }

    private void TokenBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        TokenInput.Focus();
        TokenInput.CaretIndex = TokenInput.Text.Length;
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (TokenText is null) return;
        var text = ModeText.IsChecked == true;
        if (text)
        {
            CommitInput();
            _syncingText = true;
            TokenText.Text = string.Join(Environment.NewLine, _tokens.Select(t => t.Text));
            _syncingText = false;
        }
        TokenBox.Visibility = text ? Visibility.Collapsed : Visibility.Visible;
        TokenText.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
        if (!text) RebuildChips();
    }

    private void TokenText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingText) return;
        _tokens.Clear();
        foreach (var item in TargetTokens.Split(TokenText.Text).Distinct(StringComparer.OrdinalIgnoreCase))
            _tokens.Add(TargetTokens.Parse(item));
        UpdateTokenHint();
        if (!_loading) UiState.SetPreference(TargetsKey, string.Join("\n", _tokens.Select(t => t.Text)));
        UpdatePlan();
    }

    private void ClearTargets_Click(object sender, RoutedEventArgs e)
    {
        _tokens.Clear();
        _tokensExpanded = false;
        _syncingText = true;
        TokenText.Text = "";
        _syncingText = false;
        TokensChanged();
        TokenInput.Focus();
    }

    // ================= 目标清单 =================

    private void TargetList_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var list in AppServices.Instance.TargetLists.All)
        {
            var item = new MenuItem { Header = $"{list.Name}（{list.Hosts.Count} 个目标）", Tag = list.Id };
            item.Click += (_, _) => AddTargetsFromList(list);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(NewMenuItem("保存当前目标为清单…", SaveTargetsAsList_Click, _tokens.Count > 0));
        menu.Items.Add(NewMenuItem("管理目标清单…", ManageTargetLists_Click));
        menu.Items.Add(NewMenuItem("从文件导入…", ImportTargets_Click));
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private static MenuItem NewMenuItem(string text, RoutedEventHandler click, bool enabled = true)
    {
        var item = new MenuItem { Header = text, IsEnabled = enabled };
        item.Click += click;
        return item;
    }

    private void AddTargetsFromList(TargetList list)
    {
        var before = _tokens.Count;
        AddTokens(string.Join("\n", list.Hosts));
        SetFolded(false);
        var added = _tokens.Count - before;
        AppServices.Instance.PublishStatus(added > 0
            ? $"已从清单“{list.Name}”加入 {added} 个目标。"
            : $"清单“{list.Name}”的目标已在当前列表中。");
    }

    private void SaveTargetsAsList_Click(object sender, RoutedEventArgs e)
    {
        var hosts = _tokens.Where(t => t.IsValid).Select(t => t.Text).ToList();
        if (hosts.Count == 0)
        {
            AppServices.Instance.PublishStatus("请先添加至少一个有效目标，再保存为清单。");
            return;
        }
        var saved = TargetListWindow.Show(Window.GetWindow(this), null, hosts);
        if (saved is not null)
            AppServices.Instance.PublishStatus($"目标清单已更新（{hosts.Count} 个目标）。");
    }

    private void ManageTargetLists_Click(object sender, RoutedEventArgs e) =>
        TargetListWindow.Show(Window.GetWindow(this), null);

    private void ImportTargets_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入目标清单",
            Filter = "文本文件|*.txt|全部文件|*.*",
            FileName = "目标清单.txt",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        var imported = TargetListText.ImportFile(dialog.FileName);
        if (imported.ReadError is not null)
        {
            AppServices.Instance.PublishStatus(imported.ReadError + "。");
            return;
        }
        if (imported.Hosts.Count == 0)
        {
            AppServices.Instance.PublishStatus($"文件中没有可识别的目标（{imported.Errors.Count} 行无法识别）。");
            return;
        }

        var before = _tokens.Count;
        AddTokens(string.Join("\n", imported.Hosts));
        SetFolded(false);
        var added = _tokens.Count - before;
        var skipped = imported.Hosts.Count - added + imported.Errors.Count;
        AppServices.Instance.PublishStatus($"已导入 {added} 个目标"
            + (skipped > 0 ? $"，跳过 {skipped} 个重复或无法识别的条目。" : "。"));
    }

    // ================= 检查内容 =================

    private PortPack? SelectedPack => (PackCombo.SelectedItem as PackChoice)?.Pack;

    /// <param name="updatePlan">为 false 时不刷新计划说明（返回页面时保留上次测试的摘要）。</param>
    private void RefreshPackChoices(bool updatePlan = true)
    {
        var keepLoading = _loading;
        _loading = true;
        try
        {
            var keep = SelectedPack?.Id ?? UiState.GetPreference(PackKey);
            var choices = new List<PackChoice> { new(null) };
            choices.AddRange(AppServices.Instance.PortPacks.All.Select(p => new PackChoice(p)));
            PackCombo.ItemsSource = choices;
            PackCombo.SelectedItem = (keep is null ? null : choices.FirstOrDefault(c => c.Pack?.Id == keep))
                ?? choices.FirstOrDefault(c => c.Pack?.Id == BuiltinPortPacks.All[0].Id)
                ?? choices[0];
        }
        finally
        {
            _loading = keepLoading;
        }
        if (updatePlan) UpdatePlan();
        else RefreshPortChips(CurrentEntries().Entries);
    }

    private void PackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UiState.SetPreference(PackKey, SelectedPack?.Id);
        UpdatePlan();
    }

    private void ManagePacks_Click(object sender, RoutedEventArgs e)
    {
        var id = PortPackWindow.Show(Window.GetWindow(this), SelectedPack?.Id);
        if (id is not null) UiState.SetPreference(PackKey, id);
        // 选中关闭窗口时的端口包；原选中的包被删除时回到默认端口包
        _loading = true;
        PackCombo.SelectedItem = null;
        _loading = false;
        RefreshPackChoices();
    }

    private void Plan_Changed(object sender, TextChangedEventArgs e) => UpdatePlan();

    private void Verify_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UiState.SetPreference(VerifyKey, ReferenceEquals(sender, VerifyProtocolCheck) ? "1" : "0");
        UpdatePlan();
    }

    /// <summary>端口包与附加端口合并后的端口项；附加端口有误时给出说明。</summary>
    private (List<PortEntry> Entries, string? Error) CurrentEntries()
    {
        var entries = new List<PortEntry>(SelectedPack?.Entries ?? []);
        string? error = null;
        var extra = ExtraPortsInput.Text;
        if (extra.Trim().Length > 0)
        {
            var parsed = PortPackText.Parse(extra.Replace(',', '\n').Replace('，', '\n').Replace(';', '\n'));
            foreach (var entry in parsed.Entries)
                if (!entries.Any(x => x.Protocol == entry.Protocol && x.Port == entry.Port)) entries.Add(entry);
            if (parsed.Errors.Count > 0) error = "附加端口有误：" + string.Join("；", parsed.Errors);
        }
        return (entries, error);
    }

    private void RefreshPortChips(IReadOnlyList<PortEntry> entries)
    {
        if (_previewEntries.SequenceEqual(entries)) return;
        _previewEntries = entries;
        PortChips.Children.Clear();
        foreach (var entry in entries)
        {
            var label = $"{(entry.Protocol == PortProtocol.Udp ? "UDP" : "TCP")} {entry.Port} {entry.Name}".TrimEnd();
            var chip = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 6, 6),
                Height = 26,
                BorderThickness = new Thickness(1),
            };
            chip.SetResourceReference(Border.BackgroundProperty, "SubtleBackground");
            chip.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
            var text = new TextBlock { FontSize = 12, Text = label, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            chip.Child = text;
            AutomationProperties.SetName(chip, label);
            PortChips.Children.Add(chip);
        }
        UpdatePortPreviewButton();
    }

    private void PortPreview_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdatePortPreviewButton();

    private void UpdatePortPreviewButton()
    {
        if (PortPreviewButton is null) return;
        var hasMore = PortPreview.ExtentHeight > CompactPortPreviewHeight;
        if (!hasMore) PortPreview.MaxHeight = CompactPortPreviewHeight;
        PortPreviewButton.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        PortPreviewButton.Content = PortPreview.MaxHeight > CompactPortPreviewHeight
            ? "收起端口预览" : $"查看全部端口（{_previewEntries.Count} 项）";
    }

    private void PortPreview_Click(object sender, RoutedEventArgs e)
    {
        var expanded = PortPreview.MaxHeight > CompactPortPreviewHeight;
        PortPreview.MaxHeight = expanded ? CompactPortPreviewHeight : ExpandedPortPreviewHeight;
        if (expanded) PortPreview.ScrollToTop();
        UpdatePortPreviewButton();
    }

    private void UpdatePlan()
    {
        if (_loading) return;
        var (entries, entryError) = CurrentEntries();
        RefreshPortChips(entries);
        if (_cts is not null) return;

        var plan = PortTestPlans.Build(_tokens, entries);
        var hasTargets = _tokens.Any(t => t.IsValid);
        var validDns = DnsServerNameResolver.TryParseServer(TargetDnsInput.Text, out var dnsServer);
        var parameterError = ReadRunParameters().Error;
        var error = !validDns ? InvalidDnsMessage : entryError ?? parameterError ?? (_tokens.Count > 0 ? plan.Error : null);
        PlanText.SetResourceReference(TextBlock.ForegroundProperty, error is null ? "TextSecondary" : "FailInk");
        PlanText.Text = error ?? (plan.Targets.Count == 0
            ? ""
            : $"{plan.Hosts.Count} 台主机，涉及 {plan.Columns.Count} 个不同端口，共 {plan.Targets.Count} 项"
              + (VerifyProtocolCheck.IsChecked == true
                  ? $"；其中 {plan.Targets.Count(t => PortCheckSession.ProtocolCheckName(t.Entry) is not null)} 项支持协议层检查。"
                  : "；仅检查传输层。")
              + (dnsServer is null ? "" : $" DNS {dnsServer}。"));
        EmptyText.Text = !hasTargets ? "添加目标后即可开始测试。"
            : error is not null ? "修正上方的测试参数后即可开始测试。"
            : "目标和端口已就绪。点击“开始测试”。";
        EmptyAddTargetButton.Visibility = EmptyTargetListButton.Visibility =
            hasTargets ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EmptyAddTarget_Click(object sender, RoutedEventArgs e)
    {
        SetFolded(false);
        (ModeText.IsChecked == true ? TokenText : TokenInput).Focus();
    }

    // ================= 运行 =================

    private void RunCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (RunButton.IsEnabled) Run_Click(this, new RoutedEventArgs());
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        CommitInput();
        if (!TryGetTargetDns(out var dnsServer)) return;
        var (entries, entryError) = CurrentEntries();
        if (entryError is not null)
        {
            SetFolded(false);
            PlanText.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
            PlanText.Text = entryError;
            ExtraPortsInput.Focus();
            return;
        }
        var plan = PortTestPlans.Build(_tokens, entries);
        if (plan.Error is not null)
        {
            SetFolded(false);
            PlanText.Text = plan.Error;
            PlanText.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
            if (!_tokens.Any(t => t.IsValid))
                (ModeText.IsChecked == true ? TokenText : TokenInput).Focus();
            return;
        }

        if (!ValidateRunParameters(out var timeout, out var concurrency)) return;
        _plan = plan;
        _planVerifyProtocol = VerifyProtocolCheck.IsChecked == true;
        _planDnsServer = dnsServer;
        UiState.SetPreference(DnsKey, dnsServer?.ToString());
        var signature = SignatureOf(plan, _planVerifyProtocol, _planDnsServer);
        _baseline = _lastResults is { } last && last.Signature == signature ? last.Results : null;
        UpdateCompareAvailability();
        _cells.Clear();
        foreach (var t in plan.Targets) _cells[t] = new CellState();
        if (!_selectionByUser || _selected is null || !_cells.ContainsKey(_selected))
        {
            _selected = null;
            _selectionByUser = false;
        }
        _currentRun = null;
        ResetReport();
        SetFolded(true);
        RebuildResults();
        await RunTargetsAsync(plan.Targets, RunId.New(), timeout, concurrency).ConfigureAwait(true);
    }

    private bool TryGetTargetDns(out IPAddress? server)
    {
        if (DnsServerNameResolver.TryParseServer(TargetDnsInput.Text, out server)) return true;
        SetFolded(false);
        PlanText.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
        PlanText.Text = InvalidDnsMessage;
        TargetDnsInput.Focus();
        return false;
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || _plan is null) return;
        var targets = _plan.Targets.Where(t => _cells[t].Grade is { } g && ResultGrading.NeedsAttention(g)).ToList();
        if (targets.Count == 0) return;
        await RetryAsync(targets).ConfigureAwait(true);
    }

    private async void RetryOne_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || _selected is not { } target) return;
        await RetryAsync([target]).ConfigureAwait(true);
    }

    private async Task RetryAsync(IReadOnlyList<BatchTarget> targets)
    {
        if (!ValidateRunParameters(out var timeout, out var concurrency)) return;
        foreach (var t in targets) _cells[t] = new CellState();
        _currentRun = null;
        ResetReport();
        RefreshResultsInPlace();
        await RunTargetsAsync(targets, RunId.New(), timeout, concurrency).ConfigureAwait(true);
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    /// <summary>清除当前结果，保留目标与参数，便于按新设置重新测试。</summary>
    private void ClearResults_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || _plan is null) return;
        _cells.Clear();
        _plan = null;
        _selected = null;
        _selectionByUser = false;
        _baseline = null;
        _currentRun = null;
        ResetReport();
        Matrix.ClearSelection();
        _rows.Clear();
        DetailScroll.Visibility = Visibility.Collapsed;
        DetailEmpty.Visibility = Visibility.Visible;
        RebuildResults();
        ClearResultsButton.IsEnabled = false;
        RetryButton.IsEnabled = false;
        RetryOneButton.IsEnabled = false;
        ExportButton.IsEnabled = false;
        RunText.Text = "开始测试";
        AutomationProperties.SetName(RunButton, RunText.Text);
        RunButton.Focus();
        UpdatePlan();
        PlanText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        PlanText.Text = "已清除结果，目标与设置已保留。";
    }

    private (TimeSpan Timeout, int Concurrency, Control? Input, string? Error) ReadRunParameters()
    {
        if (!TestInput.TryParseTimeout(TimeoutInput.Text, out var timeout))
            return (default, 0, TimeoutInput, TestInput.TimeoutError);
        if (!int.TryParse(ConcurrencyInput.Text, out var concurrency) || concurrency is < 1 or > 32)
            return (default, 0, ConcurrencyInput, "并发数应为 1–32 的整数。");
        return (timeout, concurrency, null, null);
    }

    private bool ValidateRunParameters(out TimeSpan timeout, out int concurrency)
    {
        (timeout, concurrency, var input, var error) = ReadRunParameters();
        if (error is null) return true;
        SetFolded(false);
        PlanText.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
        PlanText.Text = error;
        input?.Focus();
        return false;
    }

    private async Task RunTargetsAsync(IReadOnlyList<BatchTarget> targets, RunId runId, TimeSpan timeout, int concurrency)
    {
        var adapter = SourceSelection.SelectedAdapterName;
        var session = new PortCheckSession(runId, timeout,
            _planVerifyProtocol, family => SourceSelection.Resolve(adapter, family), RunLabels.PortTest, _planDnsServer);

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _startUtc = DateTimeOffset.UtcNow;
        var done = 0;
        RunButton.IsEnabled = false;
        RetryButton.IsEnabled = false;
        RetryOneButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        ExportButton.IsEnabled = false;
        ClearResultsButton.IsEnabled = false;
        ProgressTrack.Visibility = Visibility.Visible;
        UpdateSummaryEmptyState();
        UpdateProgress(0, targets.Count);
        ActivityState.Begin(this, "porttest", $"端口测试（{targets.Count} 项）");

        using var throttler = new SemaphoreSlim(concurrency);
        try
        {
            var tasks = targets.Select(async t =>
            {
                try
                {
                    await throttler.WaitAsync(token).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    MarkStopped(t);
                    return;
                }
                try
                {
                    _cells[t].Running = true;
                    UpdateCell(t);
                    _cells[t].Probe = await session.RunAsync(t, token).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    _cells[t].Stopped = true;
                }
                finally
                {
                    _cells[t].Running = false;
                    throttler.Release();
                    UpdateCell(t);
                    UpdateProgress(Interlocked.Increment(ref done), targets.Count);
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(true);
        }
        finally
        {
            ActivityState.End(this);
            var canceled = token.IsCancellationRequested;
            _cts.Dispose();
            _cts = null;
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            ProgressTrack.Visibility = Visibility.Collapsed;
            FinishSummary(canceled);
            StoreComparisonResults();
            await RecordRunAsync(runId, canceled).ConfigureAwait(true);
        }
    }

    private void MarkStopped(BatchTarget t)
    {
        _cells[t].Stopped = true;
        UpdateCell(t);
    }

    private void UpdateProgress(int done, int total)
    {
        var elapsed = DateTimeOffset.UtcNow - _startUtc;
        var text = $"{(_planVerifyProtocol ? "传输层 + 协议层" : "仅传输层")} · 已完成 {done} / {total} 项";
        if (done > 0 && done < total)
        {
            var remain = TimeSpan.FromTicks(elapsed.Ticks * (total - done) / done);
            text += remain.TotalSeconds < 1 ? " · 即将完成" : $" · 预计剩余 {Math.Ceiling(remain.TotalSeconds):0} 秒";
        }
        PlanText.Text = text;
        PlanText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        ProgressTrack.Value = total == 0 ? 0 : (double)done / total;
    }

    private void FinishSummary(bool canceled)
    {
        if (_plan is null) return;
        var elapsed = DateTimeOffset.UtcNow - _startUtc;
        var attention = _plan.Targets.Count(t => _cells[t].Grade is { } g && ResultGrading.NeedsAttention(g));
        var text = canceled ? "已停止。未执行的项标为“未检查”。"
            : $"测试完成，用时 {Math.Max(1, Math.Round(elapsed.TotalSeconds)):0} 秒。";
        if (attention > 0) text += IsSingle ? "此项需要关注。" : $"{attention} 项需关注，可在“摘要”查看。";
        else if (!canceled) text += "没有需关注的检查项。";
        if (CompareToggle.IsChecked == true && _baseline is not null)
        {
            var changes = _plan.Targets.Select(ChangeOf).ToList();
            var improved = changes.Count(c => c == ResultChange.Improved);
            var degraded = changes.Count(c => c == ResultChange.Degraded);
            text += improved + degraded == 0
                ? "与上次相比没有变化。"
                : $"与上次相比：{improved} 项改善、{degraded} 项变差。";
        }
        var dns = _planDnsServer is { } server ? $" · DNS {server}" : "";
        PlanText.Text = $"{(_planVerifyProtocol ? "传输层 + 协议层" : "仅传输层")}{dns} · {text}";
        RetryButton.IsEnabled = attention > 0;
        ClearResultsButton.IsEnabled = true;
        RunText.Text = "重新测试";
        AutomationProperties.SetName(RunButton, RunText.Text);

        var chooseDefault = _selected is null;
        _selected ??= _plan.Targets.FirstOrDefault(t => _cells[t].Grade is { } grade && ResultGrading.NeedsAttention(grade))
            ?? _plan.Targets[0];
        if (OnlyIssuesCheck.IsChecked == true) BuildMatrix();
        else if (chooseDefault && ViewMatrix.IsChecked == true) SelectInMatrix(_selected);
        if (chooseDefault) SelectInList();
        UpdateSummaryEmptyState();
        ShowDetail();
    }

    /// <summary>按计划顺序整理结果写入历史（停止时未执行的项不写入）。重测后为新任务记录，包含全部当前结果。</summary>
    private async Task RecordRunAsync(RunId runId, bool canceled)
    {
        if (_plan is null) return;
        var probes = _plan.Targets
            .Select(t => _cells[t].Probe)
            .OfType<ProbeRun>()
            .Select(p => p.RunId == runId ? p : p with { RunId = runId, Id = ProbeId.New() })
            .ToList();
        if (probes.Count == 0) return;
        var (source, _) = SourceSelection.Resolve(AddressFamily.InterNetwork);
        var run = FreeRunFactory.Create(runId, RunLabels.PortTest, FreeRunFactory.SummarizeHosts(_plan.Hosts),
            probes, source, _startUtc, canceled ? FreeRunFactory.CanceledReason : null);
        _currentRun = run;
        ExportButton.IsEnabled = true;
        await AppServices.Instance.SaveRunSafeAsync(run).ConfigureAwait(true);
        await AutoExportReportIfEnabledAsync(run).ConfigureAwait(true);
    }

    /// <summary>设置中开启“测试完成后自动生成报告”时，导出完整报告并显示位置。</summary>
    private async Task AutoExportReportIfEnabledAsync(DiagnosisRun run)
    {
        var outcome = await ReportActions.AutoExportIfEnabledAsync(run).ConfigureAwait(true);
        if (!ReferenceEquals(_currentRun, run)) return;
        ShowExportStatus(outcome.Success && outcome.HtmlPath is { } path
            ? $"报告已自动生成：{path}"
            : outcome.Message);
    }

    /// <summary>应用常用任务：目标、端口包、附加端口与协议验证开关。源网卡以顶部当前选择为准。</summary>
    private void ApplySavedTask(SavedTask saved)
    {
        _loading = true;
        try
        {
            var config = saved.Config;
            PackCombo.SelectedItem = PackCombo.Items.OfType<PackChoice>()
                .FirstOrDefault(c => c.Pack?.Id == config.PortPackId && config.PortPackId.Length > 0)
                ?? PackCombo.Items.OfType<PackChoice>().FirstOrDefault();
            ExtraPortsInput.Text = config.ExtraPorts;
            TargetDnsInput.Text = config.TargetDnsServer ?? "";
            (config.VerifyProtocol ? VerifyProtocolCheck : TransportOnlyMode).IsChecked = true;
        }
        finally
        {
            _loading = false;
        }
        _tokens.Clear();
        _tokensExpanded = false;
        AddTokens(string.Join(Environment.NewLine, saved.Targets));
        ShowExportStatus($"已带入常用任务“{saved.Name}”。");
    }

    /// <summary>保存当前目标、端口包与附加端口为常用任务。</summary>
    private async void SaveTask_Click(object sender, RoutedEventArgs e)
    {
        var targets = _tokens.Where(t => t.IsValid).Select(t => t.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
        {
            ShowExportStatus("请先填写至少一个有效目标。");
            return;
        }
        if (!TryGetTargetDns(out var dnsServer)) return;
        var packName = SelectedPack?.Name ?? "不使用端口包";
        var dialog = new SaveTaskWindow("端口测试", $"{_plan?.Hosts.Count ?? targets.Count} 个目标 端口测试",
            $"{targets.Count} 个目标｜{packName}｜附加端口 {(ExtraPortsInput.Text.Trim().Length == 0 ? "无" : ExtraPortsInput.Text.Trim())}")
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;

        var config = new SavedTaskConfig
        {
            PortPackId = SelectedPack?.Id ?? "",
            ExtraPorts = ExtraPortsInput.Text.Trim(),
            VerifyProtocol = VerifyProtocolCheck.IsChecked == true,
            TargetDnsServer = dnsServer?.ToString(),
            SourceAdapterName = SourceSelection.SelectedAdapterName ?? "",
        };
        try
        {
            var saved = await AppServices.Instance.SavedTasks.SaveAsync(dialog.TaskName, "porttest", targets, config)
                .ConfigureAwait(true);
            ShowExportStatus($"已保存常用任务“{saved.Name}”，可在首页一键运行。");
        }
        catch (InvalidOperationException ex)
        {
            ShowExportStatus(ex.Message);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            AppLog.Warn($"保存常用任务失败：{ex.Message}");
            ShowExportStatus("无法保存常用任务，请检查本地数据库后重试。");
        }
    }

    // ================= 结果显示 =================

    /// <summary>
    /// 结果工具栏宽度不足时，把操作按钮整组移到第二行并保持右对齐，避免筛选控件换行后与按钮挤在一起。
    /// </summary>
    private void ResultsToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ResultsFilters is null || ResultsActions is null) return;
        // 用各子项的自然宽度求和（DesiredSize 已包含外边距），避免筛选控件换行后实际宽度变小、被误判为放得下
        static double NaturalWidth(Panel panel) => panel.Children.OfType<FrameworkElement>()
            .Where(c => c.Visibility == Visibility.Visible)
            .Sum(c => c.DesiredSize.Width);
        var need = NaturalWidth(ResultsFilters) + NaturalWidth(ResultsActions);
        if (need < 100) return;
        var narrow = ResultsToolbar.ActualWidth > 0 && ResultsToolbar.ActualWidth < need + 4;
        if (narrow == _toolbarNarrow) return;
        _toolbarNarrow = narrow;
        if (narrow)
        {
            Grid.SetRow(ResultsActions, 1);
            Grid.SetColumn(ResultsActions, 0);
            Grid.SetColumnSpan(ResultsActions, 2);
            ResultsActions.Margin = new Thickness(0, 8, 0, 0);
        }
        else
        {
            Grid.SetRow(ResultsActions, 0);
            Grid.SetColumn(ResultsActions, 1);
            Grid.SetColumnSpan(ResultsActions, 1);
            ResultsActions.Margin = new Thickness(0);
        }
    }

    private bool IsSingle => _plan is { Targets.Count: 1 };

    private void RebuildResults()
    {
        UpdateCompareAvailability();
        UpdateDetailVisibility();
        ResultsToolbar.Visibility = _plan is null ? Visibility.Collapsed : Visibility.Visible;
        IdleResultsTitle.Visibility = _plan is null ? Visibility.Visible : Visibility.Collapsed;
        var matrixView = ViewMatrix.IsChecked == true;
        var summary = ViewSummary.IsChecked == true;
        var single = IsSingle;
        ViewSwitch.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        OnlyIssuesCheck.Visibility = TransposeButton.Visibility = !single && matrixView
            ? Visibility.Visible : Visibility.Collapsed;
        if (_plan is null)
        {
            EmptyState.Visibility = Visibility.Visible;
            Matrix.Visibility = ListGrid.Visibility = StageView.Visibility = SummaryEmptyText.Visibility = MatrixEmptyText.Visibility = Visibility.Collapsed;
            CountsPanel.Visibility = Visibility.Collapsed;
            OnlyIssuesCheck.IsEnabled = TransposeButton.IsEnabled = false;
            return;
        }
        EmptyState.Visibility = Visibility.Collapsed;
        CountsPanel.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        OnlyIssuesCheck.IsEnabled = TransposeButton.IsEnabled = matrixView;
        if (single)
        {
            Matrix.Visibility = ListGrid.Visibility = Visibility.Collapsed;
            StageView.Visibility = Visibility.Visible;
            MatrixEmptyText.Visibility = Visibility.Collapsed;
            _selected = _plan.Targets[0];
        }
        else
        {
            StageView.Visibility = Visibility.Collapsed;
            Matrix.Visibility = matrixView ? Visibility.Visible : Visibility.Collapsed;
            ListGrid.Visibility = matrixView ? Visibility.Collapsed : Visibility.Visible;
        }
        TransportColumn.Visibility = ProtocolColumn.Visibility = summary ? Visibility.Collapsed : Visibility.Visible;
        CollectionViewSource.GetDefaultView(_rows).Filter = summary
            ? item => item is PortRow { GradeValue: { } grade } && ResultGrading.NeedsAttention(grade)
            : null;
        BuildMatrix();
        RefreshList();
        RefreshStage();
        RefreshCounts();
        ShowDetail();
    }

    /// <summary>重测时保持当前布局，只刷新格子。</summary>
    private void RefreshResultsInPlace()
    {
        if (_plan is null) return;
        if (OnlyIssuesCheck.IsChecked == true) BuildMatrix();
        else foreach (var t in _plan.Targets) RefreshMatrixCell(t);
        RefreshList();
        RefreshStage();
        RefreshCounts();
        ShowDetail();
    }

    private void UpdateCell(BatchTarget t)
    {
        RefreshMatrixCell(t);
        var index = _plan?.Targets.ToList().IndexOf(t) ?? -1;
        if (index >= 0 && index < _rows.Count)
        {
            var row = RowOf(t);
            var wasSelected = Equals(ListGrid.SelectedItem, _rows[index]);
            _rows[index] = row;
            if (wasSelected && ListGrid.Items.Contains(row)) ListGrid.SelectedItem = row;
        }
        UpdateSummaryEmptyState();
        if (IsSingle) RefreshStage();
        RefreshCounts();
        if (Equals(_selected, t)) ShowDetail();
    }

    private bool HostHasIssues(string host) =>
        _plan!.Targets.Where(t => t.Host == host).Any(t => _cells[t].Grade is not { } g || ResultGrading.NeedsAttention(g));

    private void BuildMatrix()
    {
        if (_plan is null || IsSingle) return;
        _visibleHosts = OnlyIssuesCheck.IsChecked == true
            ? _plan.Hosts.Where(HostHasIssues).ToList()
            : _plan.Hosts.ToList();
        var columns = _plan.Columns;

        static string Short(PortEntry e) => e.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

        if (!_transposed)
        {
            var groups = new List<(string, int, int)>();
            if (columns.Any(c => c.Protocol == PortProtocol.Udp))
            {
                for (var i = 0; i < columns.Count;)
                {
                    var j = i;
                    while (j < columns.Count && columns[j].Protocol == columns[i].Protocol) j++;
                    groups.Add((columns[i].Protocol == PortProtocol.Tcp ? "TCP" : "UDP", i, j - i));
                    i = j;
                }
            }
            Matrix.Build("主机 \\ 端口",
                _visibleHosts.Select(h => (h, "")).ToList(),
                columns.Select(c => ($"{(c.Protocol == PortProtocol.Tcp ? "TCP" : "UDP")} {c.Port}", Short(c))).ToList(),
                groups,
                (r, c) => CellOf(new BatchTarget(_visibleHosts[r], columns[c])),
                r => RowErrorOf(_visibleHosts[r]),
                82);
        }
        else
        {
            Matrix.Build("端口 \\ 主机",
                columns.Select(c => ($"{(c.Protocol == PortProtocol.Tcp ? "TCP" : "UDP")} {c.Port}", c.Name)).ToList(),
                _visibleHosts.Select(h => (h, "")).ToList(),
                [],
                (r, c) => CellOf(new BatchTarget(_visibleHosts[c], columns[r])),
                _ => null,
                124);
        }
        if (_selected is { } sel) SelectInMatrix(sel);
        MatrixEmptyText.Visibility = ViewMatrix.IsChecked == true && _visibleHosts.Count == 0 && OnlyIssuesCheck.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectInMatrix(BatchTarget t)
    {
        if (_plan is null) return;
        var hostIndex = _visibleHosts.IndexOf(t.Host);
        var colIndex = _plan.Columns.ToList().IndexOf(t.Entry);
        if (hostIndex < 0 || colIndex < 0) { Matrix.ClearSelection(); return; }
        if (_transposed) Matrix.Select(colIndex, hostIndex);
        else Matrix.Select(hostIndex, colIndex);
    }

    private void RefreshMatrixCell(BatchTarget t)
    {
        if (_plan is null || IsSingle) return;
        var hostIndex = _visibleHosts.IndexOf(t.Host);
        var colIndex = _plan.Columns.ToList().IndexOf(t.Entry);
        if (hostIndex < 0 || colIndex < 0) return;
        if (_transposed) Matrix.RefreshCell(colIndex, hostIndex);
        else Matrix.RefreshCell(hostIndex, colIndex);
    }

    private MatrixCell CellOf(BatchTarget t)
    {
        if (!_cells.TryGetValue(t, out var state))
            return new MatrixCell(null, false, "—", "", $"{t.Host} {t.Entry.Display}：不在测试范围内") { Absent = true };
        var grade = state.Grade;
        var label = grade is { } g ? DisplayText.Grade(g) : state.Running ? "检测中" : "等待中";
        // 副标题直接说明结论含义：可连接=只到传输层，未确认=没有明确反馈（不是失败）
        var sub = grade switch
        {
            ResultGrade.Connectable when t.Entry.Protocol == PortProtocol.Udp => "收到应答",
            ResultGrade.Connectable => "仅传输层",
            ResultGrade.Unconfirmed when state.Probe?.Protocol == ProtocolOutcome.NoResponse => "协议无应答",
            ResultGrade.Unconfirmed when t.Entry.Protocol == PortProtocol.Udp => "UDP 无应答",
            ResultGrade.Unconfirmed => "连接超时",
            ResultGrade.Fail when state.Probe?.Transport == TransportOutcome.Refused => "收到拒绝",
            _ => state.Probe is { } pr && pr.Elapsed is not null ? UiText.Elapsed(pr.Elapsed) : "",
        };
        var name = grade is { } hintGrade
            ? $"{t.Host} {t.Entry.Display}：{label}。{DisplayText.GradeHint(hintGrade)}"
            : $"{t.Host} {t.Entry.Display}：{label}";
        return new MatrixCell(grade, state.Running, label, sub, name)
        {
            Change = ChangeOf(t),
        };
    }

    /// <summary>
    /// 整行错误：该主机全部检查项都因同一原因未能发出（名称无法解析、源网卡不可用），整行显示原因。
    /// </summary>
    private MatrixRowError? RowErrorOf(string host)
    {
        if (_plan is null) return null;
        var states = _plan.Targets.Where(t => t.Host == host).Select(t => _cells[t]).ToList();
        if (states.Count < 2 || states.Any(s => s.Probe is null)) return null;
        var first = states[0].Probe!;
        if (first.Transport is not (TransportOutcome.NameResolutionFailed or TransportOutcome.NotExecuted)) return null;
        if (states.Any(s => s.Probe!.Transport != first.Transport)) return null;
        var message = first.Observations.LastOrDefault()?.Text ?? DisplayText.Transport(first.Transport);
        // 名称解析失败时提供行内快捷动作：转到协议专项的 DNS 检查
        return new MatrixRowError($"{message}（{states.Count} 项均未执行）",
            first.Transport == TransportOutcome.NameResolutionFailed ? "检查 DNS" : null);
    }

    /// <summary>矩阵整行错误的“检查 DNS”：把主机带入协议专项的 DNS 检查。</summary>
    private void Matrix_RowErrorAction(object? sender, int row)
    {
        if (_transposed || row < 0 || row >= _visibleHosts.Count) return;
        NavigationState.PendingQuickTestTab = "dns";
        NavigationState.PendingQuickTestTarget = _visibleHosts[row];
        NavigationState.PendingQuickTestDnsServer = _planDnsServer?.ToString() ?? "";
        NavigationState.Raise("quicktest");
    }

    private void Matrix_SelectionChanged(object? sender, EventArgs e)
    {
        if (_plan is null || Matrix.SelectedRow < 0) return;
        var (hostIndex, colIndex) = _transposed
            ? (Matrix.SelectedColumn, Matrix.SelectedRow)
            : (Matrix.SelectedRow, Matrix.SelectedColumn);
        if (hostIndex >= _visibleHosts.Count || colIndex >= _plan.Columns.Count) return;
        var target = new BatchTarget(_visibleHosts[hostIndex], _plan.Columns[colIndex]);
        // 不在测试范围内的格子没有详情
        if (!_cells.ContainsKey(target) || Equals(_selected, target)) return;
        _selected = target;
        _selectionByUser = true;
        ShowDetail();
    }

    private void ListGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ListGrid.SelectedItem is PortRow row && !Equals(_selected, row.Target))
        {
            _selected = row.Target;
            _selectionByUser = true;
            ShowDetail();
        }
    }

    private void View_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        RebuildResults();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) BuildMatrix();
    }

    private void Compare_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingCompare || _loading) return;
        ChangeColumn.Visibility = CompareToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RebuildResults();
    }

    private void Transpose_Click(object sender, RoutedEventArgs e)
    {
        _transposed = !_transposed;
        BuildMatrix();
    }

    // ---- 与上次对比 ----

    /// <summary>只有存在同范围的上次结果时才允许对比，否则禁用并说明原因。</summary>
    private void UpdateCompareAvailability()
    {
        var available = _baseline is not null;
        CompareToggle.IsEnabled = available;
        CompareToggle.ToolTip = available
            ? "标出比上次同范围测试改善或变差的项"
            : "对比需要两次测试的目标、端口、检查方式和 DNS 服务器相同";
        if (!available)
        {
            _syncingCompare = true;
            CompareToggle.IsChecked = false;
            _syncingCompare = false;
        }
        ChangeColumn.Visibility = CompareToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>比较结果时要求目标、端口、检查方式及名称解析设置一致。</summary>
    private static string SignatureOf(PortTestPlan plan, bool verifyProtocol, IPAddress? dnsServer) =>
        $"{verifyProtocol}|{dnsServer}\n" + string.Join("\n", plan.Targets
            .Select(t => $"{t.Host.ToLowerInvariant()}|{(int)t.Entry.Protocol}|{t.Entry.Port}")
            .Distinct()
            .OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>保存本次运行的确定结果，作为下一次同范围测试的对比基线。</summary>
    private void StoreComparisonResults()
    {
        if (_plan is null) return;
        var results = new Dictionary<BatchTarget, ResultGrade>();
        foreach (var t in _plan.Targets)
            if (_cells.TryGetValue(t, out var state) && state.Grade is { } grade)
                results[t] = grade;
        if (results.Count > 0) _lastResults = (SignatureOf(_plan, _planVerifyProtocol, _planDnsServer), results);
    }

    private ResultChange ChangeOf(BatchTarget t)
    {
        if (CompareToggle.IsChecked != true || _baseline is null) return ResultChange.None;
        if (!_cells.TryGetValue(t, out var state)) return ResultChange.None;
        return ResultComparison.TryCompare(_baseline.GetValueOrDefault(t), state.Grade, out var change)
            ? change
            : ResultChange.None;
    }

    // ---- 列表 ----

    private PortRow RowOf(BatchTarget t)
    {
        var state = _cells[t];
        var grade = state.Grade;
        var (changeText, changeBrush) = ChangeOf(t) switch
        {
            ResultChange.Improved => ("改善", (Brush?)FindResource("PassInk")),
            ResultChange.Degraded => ("变差", (Brush?)FindResource("FailInk")),
            _ => ("", null),
        };
        if (state.Probe is not { } p)
            return new PortRow(t, t.Host, t.Entry.Display,
                grade is { } g0 ? DisplayText.Grade(g0) : state.Running ? "检测中" : "等待中",
                DotBrush(grade), "", "", "", state.Stopped ? "任务已停止，此项未执行。" : "",
                changeText, changeBrush, grade);
        var verdict = ConclusionEvaluator.Evaluate(p);
        var detail = (p.Transport == TransportOutcome.Success ? p.ProtocolDetail ?? p.TransportDetail : p.TransportDetail)
            ?? (p.Transport is TransportOutcome.NameResolutionFailed or TransportOutcome.NotExecuted or TransportOutcome.LocalError
            ? p.Observations.LastOrDefault()?.Text ?? verdict.Rationale
            : verdict.Rationale);
        return new PortRow(t, t.Host, t.Entry.Display, DisplayText.Grade(grade!.Value), DotBrush(grade),
            UiText.Transport(p.Transport), UiText.Protocol(p.Protocol), UiText.Elapsed(p.Elapsed), detail,
            changeText, changeBrush, grade);
    }

    private void RefreshList()
    {
        _rows.Clear();
        if (_plan is null) return;
        foreach (var t in _plan.Targets) _rows.Add(RowOf(t));
        SelectInList();
        UpdateSummaryEmptyState();
    }

    private void SelectInList()
    {
        if (ListGrid.Visibility != Visibility.Visible || _selected is null) return;
        var row = ListGrid.Items.OfType<PortRow>().FirstOrDefault(row => row.Target == _selected);
        ListGrid.SelectedItem = row;
        if (row is not null) ListGrid.ScrollIntoView(row);
    }

    private void UpdateSummaryEmptyState()
    {
        var empty = _plan is not null && !IsSingle && ViewSummary.IsChecked == true && ListGrid.Items.Count == 0;
        SummaryEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty) SummaryEmptyText.Text = _cts is null ? "没有需要关注的检查项。" : "正在测试，暂未发现需要关注的检查项。";
    }

    private Brush DotBrush(ResultGrade? grade) => (Brush)FindResource(grade switch
    {
        ResultGrade.Usable => "StatusPass",
        ResultGrade.Connectable => "PrimaryBrush",
        ResultGrade.Warning => "StatusWarning",
        ResultGrade.Fail => "StatusFail",
        ResultGrade.Unconfirmed => "StatusUnconfirmed",
        ResultGrade.NotChecked => "BorderLight",
        _ => "BorderInput",
    });

    // ---- 计数与图例 ----

    private void RefreshCounts()
    {
        CountsPanel.Children.Clear();
        if (_plan is null) return;
        var grades = _plan.Targets.Select(t => _cells[t].Grade).ToList();
        // 与矩阵同一套语义色的圆角徽章；只显示有数量的分级（失败除外，便于确认“失败 0”）
        foreach (var grade in GradeOrder)
        {
            var count = grades.Count(g => g == grade);
            if (count == 0 && grade != ResultGrade.Fail) continue;
            var (background, ink) = grade switch
            {
                ResultGrade.Usable => ("PassSoftBackground", "PassInk"),
                ResultGrade.Connectable => ("NavActiveBackground", "PrimaryBrush"),
                ResultGrade.Warning => ("WarnSoftBackground", "WarnInk"),
                ResultGrade.Fail => ("FailSoftBackground", "FailInk"),
                ResultGrade.Unconfirmed => ("SubtleBackground", "TextSecondary"),
                _ => ("SubtleBackground", "TextTertiary"),
            };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(0, 0, 8, 0),
            };
            pill.SetResourceReference(Border.BackgroundProperty, background);
            var text = new TextBlock
            {
                Text = $"{DisplayText.Grade(grade)} {count}",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, ink);
            pill.Child = text;
            var hint = DisplayText.GradeHint(grade);
            pill.ToolTip = hint;
            AutomationProperties.SetName(pill, $"{DisplayText.Grade(grade)} {count} 项。{hint}");
            CountsPanel.Children.Add(pill);
        }
        var pending = grades.Count(g => g is null);
        if (pending > 0)
        {
            var t = new TextBlock { Text = $"进行中 {pending}", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
            CountsPanel.Children.Add(t);
        }
        if (CompareToggle.IsChecked == true && _baseline is not null)
        {
            var changes = _plan.Targets.Select(ChangeOf).ToList();
            var improved = changes.Count(c => c == ResultChange.Improved);
            var degraded = changes.Count(c => c == ResultChange.Degraded);
            var comparePill = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(0, 0, 8, 0),
            };
            comparePill.SetResourceReference(Border.BackgroundProperty, "SubtleBackground");
            var compareText = new TextBlock
            {
                Text = $"↑ 改善 {improved}　↓ 变差 {degraded}",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            compareText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            comparePill.Child = compareText;
            comparePill.ToolTip = "与上次相同范围的测试相比；矩阵与列表中标出具体变化项。";
            AutomationProperties.SetName(comparePill, $"与上次相比改善 {improved} 项，变差 {degraded} 项");
            CountsPanel.Children.Add(comparePill);
        }
        // 常驻图例：说明三个易混淆分级的含义
        var legend = new TextBlock
        {
            Text = "可用＝应用协议已验证　可连接＝仅验证到传输层　未确认＝时限内无反馈",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        legend.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        CountsPanel.Children.Add(legend);
    }

    // ---- 阶段视图（单个目标 + 单个端口） ----

    private void RefreshStage()
    {
        StagePanel.Children.Clear();
        if (!IsSingle || _plan is null) return;
        var t = _plan.Targets[0];
        var state = _cells[t];
        var p = state.Probe;
        StageTitle.Text = $"{t.Host} · {t.Entry.Display}";
        StageSub.Text = p is null
            ? state.Running ? "正在检测…" : state.Stopped ? "任务已停止，此项未执行。" : "等待开始。"
            : $"结论：{DisplayText.Grade(ResultGrading.Of(p))}　·　耗时 {UiText.Elapsed(p.Elapsed)}　·　源地址 {p.SourceAddress ?? "未记录"}";

        var isIp = System.Net.IPAddress.TryParse(t.Host, out _);
        // 名称解析
        (ResultGrade? Grade, string Status, string Detail) name = isIp
            ? (null, "无需解析", "目标为 IP 地址。")
            : p is null ? (null, state.Running ? "检测中" : "未开始", "")
            : p.Transport == TransportOutcome.NameResolutionFailed
                ? (ResultGrade.Fail, "失败", p.Observations.LastOrDefault()?.Text ?? "")
                : p.Transport == TransportOutcome.NotExecuted
                    ? (ResultGrade.NotChecked, "未检查", "")
                    : (ResultGrade.Usable, "成功", p.ResolvedAddresses.Count > 0 ? string.Join("、", p.ResolvedAddresses) : "已解析。");

        // 传输层
        (ResultGrade? Grade, string Status, string Detail) transport = p is null
            ? (null, state.Running ? "检测中" : "未开始", "")
            : p.Transport switch
            {
                TransportOutcome.Success => (ResultGrade.Usable, UiText.Transport(p.Transport), p.TransportDetail ?? ""),
                TransportOutcome.Timeout or TransportOutcome.Inconclusive =>
                    (ResultGrade.Unconfirmed, UiText.Transport(p.Transport), p.TransportDetail ?? "本次未取得足够证据，原因未确认。"),
                TransportOutcome.NameResolutionFailed or TransportOutcome.NotExecuted => (ResultGrade.NotChecked, "未检查", "前置步骤未完成。"),
                _ => (ResultGrade.Fail, UiText.Transport(p.Transport), p.TransportDetail ?? p.Observations.LastOrDefault()?.Text ?? ""),
            };

        // 应用协议
        var protocolName = PortCheckSession.ProtocolCheckName(t.Entry);
        (ResultGrade? Grade, string Status, string Detail) protocol =
            p is null ? (null, state.Running ? "检测中" : "未开始", "")
            : p.Protocol switch
            {
                ProtocolOutcome.NotSupported => (ResultGrade.NotChecked, "未支持", p.ProtocolDetail ?? "此端口未提供应用协议检查。"),
                ProtocolOutcome.NotExecuted => (ResultGrade.NotChecked, "未检查", p.ProtocolDetail ?? "本次未执行应用协议检查。"),
                _ => (ResultGrading.Of(p), UiText.Protocol(p.Protocol), p.ProtocolDetail ?? protocolName ?? ""),
            };

        StagePanel.Children.Add(BuildStage("1  名称解析", name));
        StagePanel.Children.Add(BuildStage("2  传输层", transport));
        StagePanel.Children.Add(BuildStage($"3  应用协议{(protocolName is null ? "" : $"（{protocolName}）")}", protocol));
    }

    private Border BuildStage(string title, (ResultGrade? Grade, string Status, string Detail) stage)
    {
        var bar = new Border { BorderThickness = new Thickness(0, 4, 0, 0), Margin = new Thickness(0, 0, 12, 0), Padding = new Thickness(0, 10, 0, 0) };
        bar.SetResourceReference(Border.BorderBrushProperty, stage.Grade switch
        {
            ResultGrade.Usable or ResultGrade.Connectable => "StatusPass",
            ResultGrade.Warning => "StatusWarning",
            ResultGrade.Fail => "StatusFail",
            ResultGrade.Unconfirmed => "StatusUnconfirmed",
            _ => "BorderLight",
        });
        var panel = new StackPanel();
        var t = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        var s = new TextBlock { Text = stage.Status, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) };
        s.SetResourceReference(TextBlock.ForegroundProperty, stage.Grade switch
        {
            ResultGrade.Usable => "PassInk",
            ResultGrade.Warning => "WarnInk",
            ResultGrade.Fail => "FailInk",
            ResultGrade.NotChecked or null => "TextTertiary",
            _ => "TextPrimary",
        });
        var d = new TextBlock { Text = stage.Detail, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        d.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(t);
        panel.Children.Add(s);
        panel.Children.Add(d);
        bar.Child = panel;
        AutomationProperties.SetName(bar, $"{title}：{stage.Status}");
        return bar;
    }

    // ---- 详情 ----

    private void ShowDetail()
    {
        if (_selected is not { } t || !_cells.TryGetValue(t, out var state) ||
            (!IsSingle && ViewSummary.IsChecked == true &&
             (state.Grade is not { } summaryGrade || !ResultGrading.NeedsAttention(summaryGrade))))
        {
            DetailScroll.Visibility = Visibility.Collapsed;
            DetailEmpty.Visibility = Visibility.Visible;
            return;
        }
        DetailScroll.Visibility = Visibility.Visible;
        DetailEmpty.Visibility = Visibility.Collapsed;
        RetryOneButton.IsEnabled = _cts is null;

        var grade = state.Grade;
        DetailBadgeText.Text = grade is { } g ? DisplayText.Grade(g) : state.Running ? "检测中" : "等待中";
        var (bg, ink) = grade switch
        {
            ResultGrade.Usable => ("PassSoftBackground", "PassInk"),
            // 可连接用淡蓝，和“可用”（淡绿）、“失败”（淡红）区分
            ResultGrade.Connectable => ("NavActiveBackground", "PrimaryBrush"),
            ResultGrade.Warning => ("WarnSoftBackground", "WarnInk"),
            ResultGrade.Fail => ("FailSoftBackground", "FailInk"),
            ResultGrade.NotChecked => ("SubtleBackground", "TextTertiary"),
            null => ("NavActiveBackground", "PrimaryBrush"),
            _ => ("SubtleBackground", "TextSecondary"),
        };
        DetailBadge.SetResourceReference(Border.BackgroundProperty, bg);
        DetailBadgeText.SetResourceReference(TextBlock.ForegroundProperty, ink);
        DetailBadge.ToolTip = grade is { } hintGrade ? DisplayText.GradeHint(hintGrade) : null;
        DetailTitle.Text = $"{t.Host} · {t.Entry.Display}";

        // 与上次对比：结果与上次不同时在详情里直接说明（不打开对比开关时不显示）
        if (grade is { } currentGrade
            && CompareToggle.IsChecked == true
            && _baseline is { } baseline
            && baseline.TryGetValue(t, out var previous)
            && ResultComparison.TryCompare(previous, currentGrade, out var change)
            && change is not ResultChange.None)
        {
            DetailChangeNote.Text = $"上次检查为“{DisplayText.Grade(previous)}”，本次为“{DisplayText.Grade(currentGrade)}”。";
            DetailChangeNote.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
            DetailChangeNote.Visibility = Visibility.Visible;
        }
        else
        {
            DetailChangeNote.Visibility = Visibility.Collapsed;
        }

        if (state.Probe is not { } p)
        {
            DetailLayers.Visibility = Visibility.Collapsed;
            DetailSub.Text = state.Stopped ? "任务已停止，此项未执行。" : "尚未完成。";
            DetailFacts.ItemsSource = null;
            DetailRationale.Text = state.Stopped ? "未检查：任务已停止。" : "—";
            DetailLimits.Text = "";
            DetailNext.Text = state.Stopped ? "需要时选择“重新运行此项”或“重测异常项”。" : "—";
            return;
        }

        DetailSub.Text = $"{UiText.ProbeName(p.Parameters.ProbeType)}　·　源地址 {p.SourceAddress ?? "未记录"}"
            + (p.Elapsed is null ? "" : $"　·　耗时 {UiText.Elapsed(p.Elapsed)}");
        DetailLayers.Visibility = Visibility.Visible;
        DetailTransportStatus.Text = t.Entry.Protocol == PortProtocol.Udp && p.Transport == TransportOutcome.Success
            ? "收到 UDP 应答" : UiText.Transport(p.Transport);
        DetailProtocolStatus.Text = p.Protocol == ProtocolOutcome.NotExecuted ? "未检查" : UiText.Protocol(p.Protocol);
        var facts = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.TransportDetail)) facts.Add(p.TransportDetail);
        if (!string.IsNullOrWhiteSpace(p.ProtocolDetail)) facts.Add(p.ProtocolDetail);
        if (p.ResolvedAddresses.Count > 0) facts.Add($"解析地址：{string.Join("、", p.ResolvedAddresses)}");
        facts.AddRange(p.Observations.Select(o => o.Text));
        DetailFacts.ItemsSource = facts.Distinct().ToList();

        var verdict = ConclusionEvaluator.Evaluate(p);
        DetailRationale.Text = verdict.Rationale;
        DetailLimits.Text = verdict.Limitations.Count > 0 ? "限制：" + string.Join("；", verdict.Limitations) + "。" : "";
        DetailLimits.Visibility = DetailLimits.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailNext.Text = ResultGrading.NextStep(p);
    }

    private void DetailToggle_Click(object sender, RoutedEventArgs e)
    {
        _detailPreference = DetailCard.Visibility != Visibility.Visible;
        UpdateDetailVisibility();
        if (DetailCard.IsVisible && Grid.GetColumn(DetailCard) == 0) CloseDetailButton.Focus();
    }

    private void DetailCard_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseDetail();
    }

    private void CloseDetail_Click(object sender, RoutedEventArgs e) => CloseDetail();

    private void CloseDetail()
    {
        _detailPreference = false;
        UpdateDetailVisibility();
        DetailToggle.Focus();
    }

    private void UpdateDetailVisibility()
    {
        var canShow = _plan is not null;
        var wide = ActualWidth >= 1020;
        var visible = canShow && (_detailPreference ?? wide);
        var docked = visible && wide;
        DetailToggle.IsEnabled = canShow;
        var action = visible ? "关闭结果详情" : "打开结果详情";
        DetailToggle.ToolTip = action;
        AutomationProperties.SetName(DetailToggle, action);
        DetailCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(DetailCard, docked ? 2 : 0);
        Grid.SetRow(DetailCard, docked ? 0 : 1);
        Grid.SetRowSpan(DetailCard, docked ? 2 : 1);
        DetailCard.HorizontalAlignment = docked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        DetailCard.Width = docked ? double.NaN : 340;
        DetailColumn.Width = docked ? new GridLength(320) : new GridLength(0);
        DetailGap.Width = docked ? new GridLength(12) : new GridLength(0);
    }

    // ---- 参数区收起 ----

    private void Fold_Click(object sender, RoutedEventArgs e) => SetFolded(SetupPanel.Visibility == Visibility.Visible);

    private void SetFolded(bool folded)
    {
        SetupPanel.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        FoldText.Text = folded ? "展开参数" : "收起参数";
        FoldGlyph.Text = folded ? "" : "";
        FoldButton.ToolTip = folded ? "展开参数，修改目标与端口设置" : "收起参数，扩大结果区域";
        AutomationProperties.SetName(FoldButton, FoldText.Text);
    }

    // ================= 导出 =================

    private void ExportMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ExportButton.ContextMenu is not { } menu) return;
        OpenReportItem.IsEnabled = _lastReportHtml is not null;
        menu.PlacementTarget = ExportButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ShowExportStatus(string message)
    {
        ExportStatus.Text = message;
        ExportStatus.Visibility = Visibility.Visible;
    }

    private void ResetReport()
    {
        _lastReportHtml = null;
        OpenReportItem.IsEnabled = false;
        ExportStatus.Text = "";
        ExportStatus.Visibility = Visibility.Collapsed;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_currentRun is not { } run || !ExportButton.IsEnabled) return;
        ExportButton.IsEnabled = false;
        try
        {
            if (ReportExportWindow.ChooseSnapshot(Window.GetWindow(this)) is not { } includeSnapshot) return;
            if (includeSnapshot) ShowExportStatus("正在采集本机快照并导出报告。");
            var outcome = await ReportActions.ExportRunAsync(run, includeSnapshot).ConfigureAwait(true);
            if (!ReferenceEquals(_currentRun, run)) return;
            ShowExportStatus(outcome.Message);
            _lastReportHtml = outcome.Success ? outcome.HtmlPath : null;
        }
        finally
        {
            ExportButton.IsEnabled = _currentRun is not null;
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_currentRun is null) return;
        ShowExportStatus(ReportActions.CopyRuns([_currentRun]).Message);
    }

    /// <summary>把当前结果导出为 Excel 工作簿（单表，可直接筛选与排序）。</summary>
    private void ExportExcel_Click(object sender, RoutedEventArgs e)
    {
        if (_currentRun is not { } run) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 Excel",
            Filter = "Excel 工作簿|*.xlsx",
            FileName = ReportNaming.BuildBaseName(run) + ".xlsx",
            AddExtension = true,
            DefaultExt = ".xlsx",
        };
        var location = ReportActions.ResolveLocation(create: false).Root;
        if (Directory.Exists(location)) dialog.InitialDirectory = location;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            File.WriteAllBytes(dialog.FileName, ReportBuilder.BuildXlsx(run));
            ShowExportStatus($"已导出 Excel：{dialog.FileName}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowExportStatus($"无法写入文件：{ex.Message}");
        }
    }

    private void OpenReport_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReportHtml is not { } path) return;
        if (!File.Exists(path))
        {
            ShowExportStatus("报告文件已不存在，请重新导出。");
            _lastReportHtml = null;
            return;
        }
        if (ReportActions.OpenFile(path) is { } error) ShowExportStatus(error);
    }
}
