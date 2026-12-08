using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using NetDeck.Application;
using NetDeck.Application.Ai;
using NetDeck.Capture;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Windows;

namespace NetDeck.Desktop.Pages;

public partial class CapturePage : UserControl
{
    public ObservableCollection<PacketRow> Packets { get; } = [];

    private RunId? _activeRunId;
    private string? _lastPcapng;
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _elapsedTimer;
    private DateTimeOffset _startedUtc;

    /// <summary>已触发“到达最长时长自动结束”，避免计时器重复触发停止流程。</summary>
    private bool _autoStopping;

    /// <summary>自动解析的包数上限：超大抓包只解析前 20 万包（内存与列表可控）。</summary>
    private const int MaxAnalyzedPackets = 200_000;

    // ---- 实时显示模式 ----
    private DispatcherTimer? _liveTimer;
    private string? _livePath;
    private long _liveOffset;
    private string _liveRemainder = "";
    private PktmonLiveParser _liveParser = new();
    private bool _liveActive;
    private bool _liveCapped;
    private readonly LiveCounters _counters = new();

    /// <summary>实时列表行数上限；超出后不再追加行，但统计继续。</summary>
    private const int LiveMaxRows = 20_000;

    /// <summary>数据包列表的协议过滤（只影响显示，统计始终按全部数据包计算）。</summary>
    private ICollectionView? _packetView;

    /// <summary>列表标题的计数状态：实时 / 文件、总数、附加说明（以“，”开头）、是否已结束。</summary>
    private bool _titleIsLive = true;
    private int _titleTotal;
    private string _titleNote = "";
    private bool _titleEnded;
    private int _loadedRowCount;
    private bool _showNarrowDetail;

    private sealed class LiveCounters
    {
        public int Total, Tcp, Udp, Dns, Icmp, Arp, Syn, Rst;
    }

    private const int MaxConversationKeys = 5000;
    private readonly Dictionary<string, int> _conversations = new();
    private DateTime _liveStartedAt = DateTime.Now;

    private bool IsLiveMode => ModeInput.SelectedIndex == 1;

    public CapturePage()
    {
        InitializeComponent();
        PacketGrid.ItemsSource = Packets;
        _packetView = CollectionViewSource.GetDefaultView(Packets);
        _packetView.Filter = FilterPacket;
        UiState.Bind(TargetInput, "ip");

        // 默认值来自设置
        var settings = AppServices.Instance.Settings.Current;
        foreach (var v in new[] { "10", "30", "60", "120", "300", "600", "1800", "3600" }) DurationInput.Items.Add(v);
        DurationInput.Text = settings.CaptureDurationSeconds.ToString();
        foreach (var v in new[] { "0", "64", "128", "256", "512", "1514" }) SnapInput.Items.Add(v);
        SnapInput.Text = settings.CaptureSnapBytes.ToString();
        ModeInput.SelectedIndex = settings.CaptureMode == "live" ? 1 : 0;
        ModeInput.SelectionChanged += (_, _) => UpdateModeHint();
        Engine_Changed(this, null!);
        UpdatePacketTitle();

        // 设置页修改默认值后立即生效（不需要重启）
        _appliedDefaults = settings;
        AppServices.Instance.Settings.Changed += (_, s) => Dispatcher.BeginInvoke(() => ApplyDefaults(s));
    }

    private AppSettings _appliedDefaults;

    /// <summary>仅应用发生变化的默认值，避免覆盖用户在本页手动调整的其他参数；抓包进行中不改动。</summary>
    private void ApplyDefaults(AppSettings s)
    {
        if (!StartButton.IsEnabled) return;
        var old = _appliedDefaults;
        _appliedDefaults = s;
        if (s.CaptureMode != old.CaptureMode) ModeInput.SelectedIndex = s.CaptureMode == "live" ? 1 : 0;
        if (s.CaptureDurationSeconds != old.CaptureDurationSeconds) DurationInput.Text = s.CaptureDurationSeconds.ToString();
        if (s.CaptureSnapBytes != old.CaptureSnapBytes) SnapInput.Text = s.CaptureSnapBytes.ToString();
    }

    /// <summary>当前选择解析出的抓包引擎（“自动”按系统是否有 Pktmon 决定）。</summary>
    private string ResolvedEngine => PktmonCaptureController.ResolveEngine(EngineInput.SelectedIndex switch
    {
        1 => CaptureParams.PktmonEngine,
        2 => CaptureParams.NetshEngine,
        _ => "auto",
    });

    private bool IsNetshEngine => ResolvedEngine == CaptureParams.NetshEngine;

    private void Engine_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ModeInput is null || ModeHint is null) return;
        if (IsNetshEngine) ModeInput.SelectedIndex = 0;
        ModeInput.IsEnabled = !IsNetshEngine;
        UpdateModeHint();
    }

    private void UpdateModeHint()
    {
        if (ModeHint is null) return;
        if (IsNetshEngine)
        {
            ModeHint.Text = (EngineInput.SelectedIndex == 0 ? "自动选择：当前系统没有 Pktmon，使用 netsh trace。" : "") +
                "使用 netsh trace 记录为 ETL，适用于没有 Pktmon 的系统，如 Windows Server 2016；不支持实时显示。" +
                "已安装 Wireshark 时自动转换为 PCAPNG 并分析，否则保留 ETL 文件。";
            return;
        }
        var prefix = EngineInput.SelectedIndex == 0 ? "自动选择：当前使用 Pktmon。" : "";
        ModeHint.Text = prefix + (IsLiveMode
            ? "实时更新数据包列表，不保存文件。需要保存 PCAPNG 时，请选择“记录并分析”。"
            : "停止抓包或到达最长时长后，保存 PCAPNG 并显示异常分析。");
    }

    /// <summary>校验/环境类错误以红色显示，与进行中的状态提示（蓝色）区分。</summary>
    private void ShowCaptureError(string message)
    {
        CaptureHint.Foreground = (System.Windows.Media.Brush)FindResource("StatusFail");
        CaptureHint.Text = message;
    }

    // ---- 协议过滤（只影响列表显示，统计仍按全部数据包） ----

    private string? SelectedProtocol =>
        ProtocolFilter?.SelectedIndex > 0 && ProtocolFilter.SelectedItem is ComboBoxItem { Content: string text }
            ? text
            : null;

    /// <summary>把数据包协议归入过滤选项；ICMPv6 与 ICMP 合并，其余归“其他”。</summary>
    private static string ProtocolGroup(string protocol) => protocol switch
    {
        "TCP" => "TCP",
        "UDP" => "UDP",
        "DNS" => "DNS",
        "ICMP" or "ICMPv6" => "ICMP",
        "ARP" => "ARP",
        _ => "其他",
    };

    // ---- 列表右键：按来源 / 目标 / 会话筛选，复制行 ----

    private PacketRow? ClickedRow => PacketGrid.SelectedItem as PacketRow;

    private void SetSearch(string text)
    {
        PacketSearch.Text = text;
        PacketSearch.CaretIndex = text.Length;
        PacketSearch.Focus();
    }

    private static string AddressOnly(string endpoint)
    {
        // 来源/目标可能是“地址.端口”或“地址:端口”，筛选只取主机地址部分
        var e = endpoint.Trim();
        if (e.StartsWith('[') && e.IndexOf(']') is var close and > 0) return e[1..close];
        var colon = e.LastIndexOf(':');
        if (colon > 0 && e.IndexOf(':') == colon && int.TryParse(e[(colon + 1)..], out _)) return e[..colon];
        var dot = e.LastIndexOf('.');
        if (dot > 0 && e.Count(c => c == '.') == 4 && int.TryParse(e[(dot + 1)..], out _)) return e[..dot];
        return e;
    }

    private void FilterSource_Click(object sender, RoutedEventArgs e)
    {
        if (ClickedRow is { } r) SetSearch(AddressOnly(r.Source));
    }

    private void FilterDestination_Click(object sender, RoutedEventArgs e)
    {
        if (ClickedRow is { } r) SetSearch(AddressOnly(r.Destination));
    }

    private void FilterConversation_Click(object sender, RoutedEventArgs e)
    {
        // 会话 = 来源与目标两端；搜索框一次只匹配一个词，这里取来源并把协议限定在该包的协议组
        if (ClickedRow is not { } r) return;
        SetSearch(AddressOnly(r.Source));
        var group = ProtocolGroup(r.Protocol);
        for (var i = 1; i < ProtocolFilter.Items.Count; i++)
            if (ProtocolFilter.Items[i] is ComboBoxItem { Content: string t } && t == group) ProtocolFilter.SelectedIndex = i;
    }

    private void CopyRow_Click(object sender, RoutedEventArgs e)
    {
        if (ClickedRow is not { } r) return;
        try
        {
            Clipboard.SetText($"{r.No}	{r.Time}	{r.Direction}	{r.Source}	{r.Destination}	{r.Protocol}	{r.Info}");
            AppServices.Instance.PublishStatus("已复制数据包。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowCaptureError("无法复制数据包。请稍后重试。");
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => PacketSearch.Clear();

    // ---- 打开抓包文件夹 ----

    private string? _lastRunDir;

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRunDir is null || !Directory.Exists(_lastRunDir))
        {
            ShowCaptureError("抓包文件夹已不存在。");
            OpenFolderButton.Visibility = Visibility.Collapsed;
            return;
        }
        if (ReportActions.OpenFolder(_lastRunDir) is { } error) ShowCaptureError(error);
    }

    private string SearchText => PacketSearch?.Text.Trim() ?? "";

    private bool FilterPacket(object item)
    {
        if (item is not PacketRow row) return true;
        if (SelectedProtocol is { } filter && ProtocolGroup(row.Protocol) != filter) return false;
        var q = SearchText;
        if (q.Length == 0) return true;
        return Contains(row.Source, q) || Contains(row.Destination, q) || Contains(row.Protocol, q) || Contains(row.Info, q);
    }

    private static bool Contains(string? value, string q) =>
        value is not null && value.Contains(q, StringComparison.OrdinalIgnoreCase);

    private void PacketSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (PacketGrid is null) return;
        _packetView?.Refresh();
        UpdatePacketTitle();
        if (_liveActive && AutoScrollCheck.IsChecked == true) ScrollToLatestPacket();
    }

    // ---- 暂停刷新：抓包与统计继续，新数据包暂存，取消暂停后补入列表 ----

    private readonly List<PacketRow> _pendingRows = new();

    private void PauseLive_Changed(object sender, RoutedEventArgs e)
    {
        if (PauseLiveCheck.IsChecked == true) { UpdatePacketTitle(); return; }
        FlushPending();
        UpdatePacketTitle();
        if (_liveActive && AutoScrollCheck.IsChecked == true) ScrollToLatestPacket();
    }

    private void FlushPending()
    {
        foreach (var row in _pendingRows)
            if (Packets.Count < LiveMaxRows) Packets.Add(row);
        _pendingRows.Clear();
    }

    // ---- 导出当前显示的数据包列表 ----

    private static string CsvCell(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && "=+-@".Contains(v[0])) v = "'" + v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }

    private void ExportPackets_Click(object sender, RoutedEventArgs e)
    {
        var rows = PacketGrid.Items.OfType<PacketRow>().ToList();
        if (rows.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出数据包列表",
            Filter = "CSV 文件|*.csv",
            FileName = $"数据包列表_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("序号,时间,方向,来源,目标,协议,信息");
            foreach (var r in rows)
                sb.AppendLine(string.Join(",", new[] { r.No.ToString(), r.Time, r.Direction, r.Source, r.Destination, r.Protocol, r.Info }.Select(CsvCell)));
            File.WriteAllText(dialog.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
            AppServices.Instance.PublishStatus($"已导出 {rows.Count} 条数据包。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowCaptureError("无法导出数据包列表。请选择其他位置后重试。");
        }
    }

    private void ProtocolFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PacketGrid is null) return; // InitializeComponent 期间 SelectedIndex 赋值会先触发一次
        _packetView?.Refresh();
        UpdatePacketTitle();
        if (_titleIsLive && (_liveActive || _titleTotal > 0)) RenderLiveStats();
        if (_liveActive && AutoScrollCheck.IsChecked == true) ScrollToLatestPacket();
    }

    private void ResetFilter_Click(object sender, RoutedEventArgs e)
    {
        PacketSearch.Clear();
        ProtocolFilter.SelectedIndex = 0;
        ProtocolFilter.Focus();
    }

    private void CaptureResults_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateDetailLayout();
    }

    private void UpdateDetailLayout()
    {
        if (CaptureDetailCard is null) return;
        var docked = CaptureResults.ActualWidth >= 1020;
        CaptureDetailGap.Width = new GridLength(docked ? 12 : 0);
        CaptureDetailColumn.Width = docked ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(CaptureDetailCard, docked ? 2 : 0);
        Grid.SetRow(CaptureDetailCard, docked ? 0 : 1);
        Grid.SetRowSpan(CaptureDetailCard, docked ? 2 : 1);
        CaptureDetailCard.HorizontalAlignment = docked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        CaptureDetailCard.Width = docked ? double.NaN : 340;
        CaptureDetailCard.Visibility = docked || _showNarrowDetail ? Visibility.Visible : Visibility.Collapsed;
        ShowCaptureDetail.Visibility = docked ? Visibility.Collapsed : Visibility.Visible;
        CloseCaptureDetail.Visibility = docked ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowCaptureDetail_Click(object sender, RoutedEventArgs e) => OpenCaptureDetail();

    private void OpenCaptureDetail()
    {
        _showNarrowDetail = true;
        UpdateDetailLayout();
        (CaptureDetails.SelectedItem as TabItem)?.Focus();
    }

    private void CaptureResults_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
        {
            e.Handled = true;
            PacketSearch.Focus();
            PacketSearch.SelectAll();
            return;
        }
        if (e.Key != System.Windows.Input.Key.Escape || !_showNarrowDetail || Grid.GetColumn(CaptureDetailCard) != 0) return;
        e.Handled = true;
        CloseNarrowDetail();
    }

    private void CloseCaptureDetail_Click(object sender, RoutedEventArgs e) => CloseNarrowDetail();

    private void CloseNarrowDetail()
    {
        var focusWasInDetail = CaptureDetailCard.IsKeyboardFocusWithin;
        _showNarrowDetail = false;
        UpdateDetailLayout();
        if (focusWasInDetail) ShowCaptureDetail.Focus();
    }

    private void AutoScroll_Checked(object sender, RoutedEventArgs e)
    {
        if (_liveActive && PacketGrid is not null) ScrollToLatestPacket();
    }

    private void ScrollToLatestPacket()
    {
        for (var i = Packets.Count - 1; i >= 0; i--)
        {
            var packet = Packets[i];
            if (!FilterPacket(packet)) continue;
            PacketGrid.ScrollIntoView(packet);
            break;
        }
    }

    private void PacketGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PacketDetailText is null) return;
        var packet = PacketGrid.SelectedItem as PacketRow;
        PacketDetailText.Text = packet?.Details ?? "";
        PacketDetailText.ScrollToHome();
        CopyPacketButton.IsEnabled = packet is not null;
        if (packet is not null)
        {
            if (_liveActive) AutoScrollCheck.IsChecked = false;
            CaptureDetails.SelectedItem = PacketDetailTab;
            _showNarrowDetail = true;
            UpdateDetailLayout();
        }
    }

    private void CopyPacket_Click(object sender, RoutedEventArgs e)
    {
        if (PacketGrid.SelectedItem is not PacketRow packet) return;
        try
        {
            Clipboard.SetText(packet.Details);
            AppServices.Instance.PublishStatus("已复制数据包详情。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowCaptureError("无法复制数据包详情。请稍后重试。");
        }
    }

    /// <summary>列表标题：实时/文件两种口径，并说明筛选后显示多少条。</summary>
    private void UpdatePacketTitle()
    {
        if (PacketTitle is null || PacketGrid is null || PacketEmptyMessage is null) return;
        var filter = SelectedProtocol;
        var searching = SearchText.Length > 0;
        var shown = PacketGrid.Items.Count;
        ExportPacketsButton.IsEnabled = shown > 0;
        PauseLiveCheck.Visibility = _liveActive ? Visibility.Visible : Visibility.Collapsed;
        PacketTitle.Text = _titleIsLive && (_liveActive || _titleEnded) ? "实时数据包" : "数据包列表";
        PacketCountText.Text = $"共 {_titleTotal} 包";
        if (filter is not null || searching || (!_titleIsLive && _loadedRowCount < _titleTotal))
            PacketCountText.Text += $" · 当前显示 {shown} 条";
        if (_pendingRows.Count > 0) PacketCountText.Text += $" · 已暂停，待显示 {_pendingRows.Count} 条";
        if (_titleEnded) PacketCountText.Text += " · 已结束";
        if (_titleNote.Length > 0) PacketCountText.Text += $" · {_titleNote.TrimStart('，')}";

        ResetPacketFilter.Visibility = (filter is not null || searching) && shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        PacketEmptyMessage.Text = (filter is not null || searching) && Packets.Count > 0
                ? (searching ? "没有符合搜索条件的数据包。" : $"当前没有 {filter} 数据包。")
            : _liveActive ? "正在等待匹配的数据包。"
            : StopButton.IsEnabled && !_titleIsLive ? "正在记录。停止后显示数据包和分析结果。"
            : _lastPcapng is not null ? "未解析到可显示的数据包。请查看异常分析。"
            : _titleEnded ? "本次抓包没有可显示的数据包。"
            : "开始抓包或导入 PCAPNG 以查看数据包。";
    }

    private void ResetLiveTitle()
    {
        _titleIsLive = true;
        _titleTotal = 0;
        _titleNote = "";
        _titleEnded = false;
        _loadedRowCount = 0;
        UpdatePacketTitle();
    }

    private void ClearDisplay_Click(object sender, RoutedEventArgs e)
    {
        if (!StartButton.IsEnabled) return;
        ResetDisplay();
        CaptureHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        CaptureHint.Text = "已清除当前显示。抓包文件已保留。";
    }

    private void ResetDisplay()
    {
        _lastPcapng = null;
        Packets.Clear();
        _pendingRows.Clear();
        PauseLiveCheck.IsChecked = false;
        PacketGrid.SelectedIndex = -1;
        PacketDetailText.Clear();
        CopyPacketButton.IsEnabled = false;
        ProtocolFilter.SelectedIndex = 0;
        CaptureAnalysisTab.Header = "异常分析";
        CaptureDetails.SelectedItem = CaptureAnalysisTab;
        AnalysisBox.Clear();
        CloseNarrowDetail();
        ResetLiveTitle();
        ClearDisplayButton.Visibility = Visibility.Collapsed;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!StartButton.IsEnabled) return;
        CaptureHint.Foreground = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        CaptureHint.Text = "";
        var target = TargetInput.Text.Trim();
        if (!System.Net.IPAddress.TryParse(target, out var ip))
        {
            ShowCaptureError("请输入有效的 IP 地址");
            TargetInput.Focus();
            return;
        }

        UiState.Remember(TargetInput, "ip");

        // 参数校验（内联，不打断）
        if (!int.TryParse(DurationInput.Text, out var duration) || duration is < 10 or > 3600)
        {
            ShowCaptureError("最长时长应为 10–3600 秒");
            DurationInput.Focus();
            return;
        }
        if (!int.TryParse(SnapInput.Text, out var snap) || snap is < 0 or > 1514)
        {
            ShowCaptureError("每包保留字节数应为 0–1514。输入 0 可保留完整数据包。");
            SnapInput.Focus();
            return;
        }

        StartButton.IsEnabled = false;
        CaptureHint.Text = "正在检查抓包环境…";
        var engine = ResolvedEngine;
        if (engine == CaptureParams.PktmonEngine)
        {
            var capability = await PktmonCaptureController.DetectCapabilityAsync(CancellationToken.None)
                .ConfigureAwait(true);
            if (!capability.Available)
            {
                ShowCaptureError($"无法使用 Pktmon。{capability.Error}。可在“抓包引擎”中选择“netsh trace”或“自动”。");
                StartButton.IsEnabled = true;
                return;
            }
        }

        _activeRunId = RunId.New();
        _cts = new CancellationTokenSource();
        CaptureHint.Text = "正在启动抓包…";

        var live = IsLiveMode && engine == CaptureParams.PktmonEngine;
        var options = new CaptureStartOptions
        {
            Engine = engine,
            MaxDurationSeconds = duration,
            SnapLengthBytes = snap,
            Mode = live ? CaptureParams.LiveMode : CaptureParams.RecordMode,
        };
        var (started, reason) = await AppServices.Instance.CaptureController
            .StartAsync(_activeRunId.Value, ip, options, _cts.Token).ConfigureAwait(true);
        if (started)
        {
            ResetDisplay();
            _lastRunDir = AppServices.Instance.CaptureController.RunDirFor(_activeRunId.Value);
            OpenFolderButton.Visibility = Visibility.Visible;
            StopButton.IsEnabled = true;
            _startedUtc = DateTimeOffset.UtcNow;
            _autoStopping = false;
            ActivityState.Begin(this, "capture", $"{(live ? "实时抓包" : "抓包")} {ip}");
            StartElapsedTimer();
            if (live)
                StartLiveTail(AppServices.Instance.CaptureController.RunDirFor(_activeRunId.Value));
            else
            {
                _titleIsLive = false;
                _titleTotal = 0;
                _titleNote = "";
                _titleEnded = false;
                _loadedRowCount = 0;
                Packets.Clear();
                UpdatePacketTitle();
                CaptureAnalysisTab.Header = "异常分析";
                CaptureDetails.SelectedItem = CaptureAnalysisTab;
                AnalysisBox.Text = "正在记录数据包。停止后显示数据包和分析结果。";
            }
            CaptureHint.Text = $"正在抓包。最长 {duration} 秒，{(snap == 0 ? "保留完整数据包" : $"每包保留前 {snap} 字节")}。" +
                "可切换到其他页面，任务将继续运行。";
        }
        else
        {
            ShowCaptureError(reason ?? "无法启动抓包。请检查本机权限后重试。");
            EndCaptureSession();
        }
    }

    private void StartElapsedTimer()
    {
        _elapsedTimer?.Stop();
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (_, _) =>
        {
            var elapsed = (int)(DateTimeOffset.UtcNow - _startedUtc).TotalSeconds;
            var duration = int.TryParse(DurationInput.Text, out var d) ? d : 600;

            // 宿主到达最长时长会自行结束采集：这里多留 2 秒余量后自动走“停止并解析”流程，
            // 不再需要用户手动点停止才能看到结果
            if (elapsed >= duration + 2 && !_autoStopping)
            {
                _autoStopping = true;
                CaptureHint.Text = $"已达到最长时长（{duration} 秒），正在停止抓包并分析…";
                Stop_Click(this, new RoutedEventArgs());
                return;
            }
            if (_autoStopping) return;

            CaptureHint.Text = $"正在抓包：已运行 {elapsed} 秒，最长 {duration} 秒。" +
                "可切换到其他页面，任务将继续运行。";
        };
        _elapsedTimer.Start();
    }

    private void StopElapsedTimer()
    {
        _elapsedTimer?.Stop();
        _elapsedTimer = null;
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRunId is null || !StopButton.IsEnabled) return;
        StopButton.IsEnabled = false;
        StopElapsedTimer();
        CaptureHint.Text = "正在停止抓包并生成结果（最长 60 秒）…";

        CaptureStopResult result;
        try
        {
            result = await AppServices.Instance.CaptureController
                .StopAsync(_activeRunId.Value, _cts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 页面级取消（应用退出等）：保留重试能力
            StopButton.IsEnabled = true;
            return;
        }

        if (result.TimedOut)
        {
            // 宿主可能仍在运行：保留停止按钮供重试，不清空 runId。
            // 停掉已用时计时器，避免它持续覆盖提示文本
            StopElapsedTimer();
            CaptureHint.Text = result.Note;
            StopButton.IsEnabled = true;
            return;
        }

        try
        {
            _lastPcapng = result.PcapngPath;
            CaptureHint.Text = result.Note;
            if (_liveActive)
                await FinishLiveTailAsync().ConfigureAwait(true);
            else
            {
                _titleEnded = true;
                AnalysisBox.Text = result.Note;
                if (result.PcapngPath is not null)
                    await LoadPcapngAsync(result.PcapngPath).ConfigureAwait(true);
                UpdatePacketTitle();
            }
            ClearDisplayButton.Visibility = Visibility.Visible;
        }
        finally
        {
            EndCaptureSession();
        }
    }

    private void EndCaptureSession()
    {
        ActivityState.End(this);
        _activeRunId = null;
        _cts?.Dispose();
        _cts = null;
        StartButton.IsEnabled = true;
    }

    // ---- 实时显示：轮询宿主写出的 live.log ----

    private void StartLiveTail(string runDir)
    {
        StopLiveTimer();
        Packets.Clear();
        _counters.Total = _counters.Tcp = _counters.Udp = _counters.Dns = _counters.Icmp = _counters.Arp = 0;
        _counters.Syn = _counters.Rst = 0;
        _conversations.Clear();
        _pendingRows.Clear();
        PauseLiveCheck.IsChecked = false;
        _liveStartedAt = DateTime.Now;
        _liveParser = new PktmonLiveParser();
        _livePath = PktmonCaptureController.LiveLogPathFor(runDir);
        _liveOffset = 0;
        _liveRemainder = "";
        _liveCapped = false;
        _liveActive = true;
        CaptureAnalysisTab.Header = "实时统计";
        CaptureDetails.SelectedItem = CaptureAnalysisTab;
        AnalysisBox.Text = "等待数据包…可在“快速测试”中向过滤 IP 发起测试。";
        ResetLiveTitle();

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _liveTimer.Tick += (_, _) => PumpLive();
        _liveTimer.Start();
    }

    private void StopLiveTimer()
    {
        _liveTimer?.Stop();
        _liveTimer = null;
    }

    /// <summary>读取 live.log 新增内容 → 解析 → 追加到列表并刷新统计。</summary>
    private bool PumpLive()
    {
        if (_livePath is null || !File.Exists(_livePath)) return false;

        string text;
        try
        {
            using var fs = new FileStream(_livePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= _liveOffset) return false;
            fs.Seek(_liveOffset, SeekOrigin.Begin);
            var toRead = (int)Math.Min(fs.Length - _liveOffset, 2_000_000);
            var buffer = new byte[toRead];
            var read = fs.Read(buffer, 0, toRead);
            _liveOffset += read;
            // 宿主按 Latin-1 逐字节写入：这里同样按 Latin-1 读，ASCII 部分（时间/方向/地址）不受本地化影响
            text = _liveRemainder + System.Text.Encoding.Latin1.GetString(buffer, 0, read);
        }
        catch (IOException)
        {
            return false; // 文件暂时被占用，下个周期再读
        }

        var lines = text.Split('\n');
        _liveRemainder = lines[^1]; // 末尾可能是半行
        var added = 0;
        PacketRow? latestVisible = null;
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (!_liveParser.TryFeed(lines[i].TrimEnd('\r'), out var packet) || packet is null) continue;
            added++;
            Count(packet);
            if (Packets.Count + _pendingRows.Count < LiveMaxRows)
            {
                var row = ToRow(_counters.Total, packet);
                if (PauseLiveCheck.IsChecked == true) _pendingRows.Add(row);
                else
                {
                    Packets.Add(row);
                    if (FilterPacket(row)) latestVisible = row;
                }
            }
            else
                _liveCapped = true;
        }

        if (added > 0)
        {
            _titleTotal = _counters.Total;
            _titleNote = _liveCapped ? $"，列表仅显示前 {LiveMaxRows} 行，统计仍在继续" : "";
            UpdatePacketTitle();
            RenderLiveStats();
            if (AutoScrollCheck.IsChecked == true && latestVisible is not null)
                PacketGrid.ScrollIntoView(latestVisible);
        }
        return added > 0;
    }

    private void Count(LivePacket p)
    {
        _counters.Total++;
        var key = $"{p.Source} → {p.Destination}";
        if (_conversations.TryGetValue(key, out var n)) _conversations[key] = n + 1;
        else if (_conversations.Count < MaxConversationKeys) _conversations[key] = 1;
        switch (p.Protocol)
        {
            case "TCP":
                _counters.Tcp++;
                if (p.Info.StartsWith("[SYN]", StringComparison.Ordinal)) _counters.Syn++;
                if (p.Info.StartsWith("[RST", StringComparison.Ordinal)) _counters.Rst++;
                break;
            case "UDP": _counters.Udp++; break;
            case "DNS": _counters.Dns++; break;
            case "ICMP" or "ICMPv6": _counters.Icmp++; break;
            case "ARP": _counters.Arp++; break;
        }
    }

    private static PacketRow ToRow(int no, LivePacket p) => new()
    {
        No = no,
        Time = p.Time,
        Direction = p.Direction,
        Source = p.Source,
        Destination = p.Destination,
        Protocol = p.Protocol,
        Info = p.Info,
        FullTime = p.FullTime,
        OriginalDetail = p.OriginalDetail,
    };

    private string TopConversationsText()
    {
        if (_conversations.Count == 0) return "";
        var seconds = Math.Max(1, (DateTime.Now - _liveStartedAt).TotalSeconds);
        var top = _conversations.OrderByDescending(kv => kv.Value).Take(5)
            .Select(kv => $"  {kv.Key}  {kv.Value}");
        return $"平均速率  {_counters.Total / seconds:0.#} 包/秒\n\n流量最多的会话\n{string.Join("\n", top)}\n\n";
    }

    private void RenderLiveStats()
    {
        var c = _counters;
        AnalysisBox.Text =
            $"截至 {DateTime.Now:HH:mm:ss}：共 {c.Total} 个数据包（已去重）\n\n" +
            $"TCP  {c.Tcp}（其中 SYN {c.Syn}、RST {c.Rst}）\n" +
            $"UDP  {c.Udp}\n" +
            $"DNS  {c.Dns}\n" +
            $"ICMP {c.Icmp}\n" +
            $"ARP  {c.Arp}\n\n" +
            TopConversationsText() +
            "提示：RST 明显增多通常表示对端拒绝或会话被重置；仅有 SYN 而无 SYN,ACK，说明请求未获应答" +
            "（无法区分对端未监听与被过滤）。\n" +
            "实时模式不保存文件；需要保存与自动分析，请使用“记录并分析”。";
        if (SelectedProtocol is { } filter)
            AnalysisBox.Text += $"\n\n当前列表筛选：{filter}（以上统计仍为全部数据包）。";
    }

    /// <summary>停止后再读几轮，确保宿主最后写出的内容都进入列表，然后给出收尾说明。</summary>
    private async Task FinishLiveTailAsync()
    {
        for (var i = 0; i < 6; i++)
        {
            if (!PumpLive() && i >= 2) break;
            await Task.Delay(300).ConfigureAwait(true);
        }
        StopLiveTimer();
        _liveActive = false;
        PauseLiveCheck.IsChecked = false; // 触发 FlushPending
        FlushPending();
        _titleTotal = _counters.Total;
        _titleEnded = true;
        RenderLiveStats();
        UpdatePacketTitle();
    }

    /// <summary>PCAPNG 时间戳（微秒，通常为 Unix 时间）→ 本地时间；不像绝对时间的按相对秒显示。</summary>
    private static string FormatTimestamp(ulong micros) =>
        micros > 946_684_800_000_000UL
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(micros / 1000)).ToLocalTime().ToString("HH:mm:ss.fff")
            : $"{micros / 1_000_000.0:0.000}s";

    private void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (Packets.Count == 0 && string.IsNullOrWhiteSpace(AnalysisBox.Text))
        {
            ShowCaptureError("没有可分析的内容，请先抓包或导入 PCAPNG。");
            return;
        }
        var lines = Packets.Take(150).Select(p =>
            $"{p.Time} {p.Direction} {p.Source} → {p.Destination} {p.Protocol} {p.Info}".Replace("  ", " ").Trim());
        var title = IsLiveMode || _liveActive ? "实时抓包" : "抓包分析";
        AiAnalysisWindow.Open(title,
            AiPromptBuilder.BuildCaptureContext(title, AnalysisBox.Text, lines));
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "PCAPNG|*.pcapng|全部文件|*.*" };
        if (dialog.ShowDialog() != true) return;
        StartButton.IsEnabled = false;
        try
        {
            await LoadPcapngAsync(dialog.FileName).ConfigureAwait(true);
        }
        finally
        {
            StartButton.IsEnabled = true;
        }
    }

    private async void Tshark_Click(object sender, RoutedEventArgs e)
    {
        var path = _lastPcapng;
        if (path is null || !File.Exists(path))
        {
            var dialog = new OpenFileDialog { Filter = "PCAPNG|*.pcapng|全部文件|*.*" };
            if (dialog.ShowDialog() != true) return;
            path = dialog.FileName;
        }

        StartButton.IsEnabled = false;
        CaptureAnalysisTab.Header = "TShark 分析";
        CaptureDetails.SelectedItem = CaptureAnalysisTab;
        OpenCaptureDetail();
        AnalysisBox.Text = "正在使用 TShark 解析…";
        try
        {
            var (hierarchy, detail) = await Task.Run(() => TsharkAdapter.DeepAnalyzeAsync(path))
                .ConfigureAwait(true);
            AnalysisBox.Clear();
            AnalysisBox.AppendText($"文件：{path}\n\n== 协议层级统计 ==\n{hierarchy}\n\n== 详细字段（前 300 行）==\n{detail}\n");
        }
        catch (Exception ex)
        {
            AnalysisBox.AppendText($"TShark 解析失败：{ex.Message}\n内置 PCAPNG 分析不受影响。\n");
        }
        finally
        {
            ClearDisplayButton.Visibility = Visibility.Visible;
            StartButton.IsEnabled = true;
        }
    }

    private async Task LoadPcapngAsync(string path)
    {
        try
        {
            // 限最大解析包数：超大抓包内存与耗时可控；分析口径在结果中说明
            var analysis = await Task.Run(
                () => PcapngAnalyzer.Analyze(path, MaxAnalyzedPackets)).ConfigureAwait(true);

            _lastPcapng = path;
            Packets.Clear();
            CaptureAnalysisTab.Header = "异常分析";
            CaptureDetails.SelectedItem = CaptureAnalysisTab;
            int no = 1;
            foreach (var p in analysis.Packets.Take(2000))
            {
                Packets.Add(new PacketRow
                {
                    No = no++,
                    Time = FormatTimestamp(p.TimestampUs),
                    // 无端口的协议（如 ICMP）只显示 IP，避免多余的冒号
                    Source = p.SourcePort > 0 ? $"{p.SourceIp}:{p.SourcePort}" : $"{p.SourceIp}",
                    Destination = p.DestinationPort > 0 ? $"{p.DestinationIp}:{p.DestinationPort}" : $"{p.DestinationIp}",
                    Protocol = p.Protocol,
                    Info = p.Info,
                    CapturedLength = p.Data.Length,
                    OriginalLength = p.OriginalLength,
                });
            }

            var truncated = analysis.Packets.Count >= MaxAnalyzedPackets
                ? $"（已达到解析上限 {MaxAnalyzedPackets} 包，统计基于前 {MaxAnalyzedPackets} 包）"
                : "";
            _titleIsLive = false;
            _titleEnded = false;
            _titleTotal = analysis.Packets.Count;
            _loadedRowCount = Packets.Count;
            _titleNote = truncated;
            UpdatePacketTitle();
            AnalysisBox.Clear();
            AnalysisBox.AppendText($"文件：{path}\n\n");
            if (analysis.Incomplete)
                AnalysisBox.AppendText(analysis.Packets.Count == 0 ? "文件内容不完整或格式异常。\n"
                    : "文件内容不完整或格式异常。以下仅显示已解析的部分。\n");
            if (analysis.Packets.Count == 0)
                AnalysisBox.AppendText("未解析到可分析的数据包，无法判断是否有异常。\n");
            foreach (var f in analysis.Findings)
                AnalysisBox.AppendText($"• {f}\n");
            if (analysis.Packets.Count > 0 && analysis.Findings.Count == 0)
                AnalysisBox.AppendText("已解析的数据包中未识别到内置检查覆盖的异常模式。\n");
            ClearDisplayButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法解析：{ex.Message}", "NetDeck");
        }
    }
}

public record PacketRow
{
    public required int No { get; init; }
    public string Time { get; init; } = "";
    public string Direction { get; init; } = "";
    public required string Source { get; init; }
    public required string Destination { get; init; }
    public required string Protocol { get; init; }
    public required string Info { get; init; }

    public string? FullTime { get; init; }
    public string? OriginalDetail { get; init; }
    public int? CapturedLength { get; init; }
    public uint? OriginalLength { get; init; }

    private string LengthDescription => (CapturedLength, OriginalLength) switch
    {
        (int captured, uint original) when captured < original => $"\n采集长度 {captured} / {original} 字节（原始文件仅保留开头部分）",
        (int captured, _) => $"\n采集长度 {captured} 字节",
        _ => "",
    };

    public string Details => $"序号 {No}\n时间 {FullTime ?? Time}\n方向 {(string.IsNullOrEmpty(Direction) ? "未记录" : Direction)}\n"
        + $"来源 {Source}\n目标 {Destination}\n协议 {Protocol}{LengthDescription}\n\n{Info}"
        + (string.IsNullOrEmpty(OriginalDetail) ? "" : $"\n\n原始抓包文本\n{OriginalDetail}");

    /// <summary>无障碍与列表项的显示名称。</summary>
    public override string ToString() => $"{No}，{Time}，{Source} → {Destination}，{Protocol}，{Info}";
}
