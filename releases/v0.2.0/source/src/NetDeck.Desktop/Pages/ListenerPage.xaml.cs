using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Listener;
using NetDeck.Windows;

namespace NetDeck.Desktop.Pages;

public partial class ListenerPage : UserControl
{
    private sealed record AddressChoice(IPAddress Address, string Label)
    {
        public override string ToString() => $"{Address} · {Label}";
    }

    private sealed record PackChoice(PortPack? Pack)
    {
        public override string ToString() => Pack is null ? "不使用端口包" : $"{Pack.Name}（{Pack.Entries.Count} 项）";
    }

    public sealed record PortRow(string Port, string State, string Detail, Brush Dot)
    {
        public override string ToString() => $"{Port}，{State}，{Detail}";
    }

    public sealed record ArrivalRow(string Time, string Peer, string Port, string Outcome)
    {
        public override string ToString() => $"{Time}，{Peer}，{Port}，{Outcome}";
    }

    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private PortListenerSession? _session;
    private CancellationTokenSource? _firewallCheck;
    private IReadOnlyList<SocketEndpointInfo> _owners = [];
    private IReadOnlyList<ListenerStatus> _shownStatuses = [];
    private long _shownArrivals = -1;
    private string? _firewallCommands;
    private bool _closing;

    public ListenerPage()
    {
        InitializeComponent();
        DurationInput.ItemsSource = new[] { "5", "10", "15", "30", "60" };
        DurationInput.Text = "10";
        _refresh.Tick += (_, _) => RefreshResults();
        Loaded += (_, _) => { if (_session is null) RefreshChoices(); };
        ThemeService.Changed += (_, _) => Dispatcher.BeginInvoke(() => RefreshResults(force: true));
        UpdateSetupHint();
    }

    private void RefreshChoices()
    {
        var previous = (AddressInput.SelectedItem as AddressChoice)?.Address;
        var addresses = new List<AddressChoice> { new(IPAddress.Loopback, "仅本机") };
        if (Socket.OSSupportsIPv6) addresses.Add(new(IPAddress.IPv6Loopback, "仅本机"));
        addresses.AddRange(SourceAdapterCatalog.List().SelectMany(nic => nic.Addresses
            .Select(address => new AddressChoice(address, nic.Name))));
        AddressInput.ItemsSource = addresses;
        // 默认使用当前源网卡（通常是带默认网关的以太网）的地址；没有可用网卡时回到回环
        var (preferred4, _) = SourceSelection.Resolve(AddressFamily.InterNetwork);
        var (preferred6, _) = SourceSelection.Resolve(AddressFamily.InterNetworkV6);
        var preferred = preferred4 ?? preferred6;
        AddressInput.SelectedItem = addresses.FirstOrDefault(a => a.Address.Equals(previous))
            ?? addresses.FirstOrDefault(a => a.Address.Equals(preferred))
            ?? addresses[0];

        var packId = (PackInput.SelectedItem as PackChoice)?.Pack?.Id;
        var packs = new[] { new PackChoice(null) }.Concat(AppServices.Instance.PortPacks.All.Select(p => new PackChoice(p))).ToList();
        PackInput.ItemsSource = packs;
        PackInput.SelectedItem = packs.FirstOrDefault(p => p.Pack?.Id == packId) ?? packs[0];
    }

    private void Address_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SetupHint is not null) UpdateSetupHint();
    }

    private void UpdateSetupHint() => ShowHint(AddressInput.SelectedItem is AddressChoice choice && !IPAddress.IsLoopback(choice.Address)
        ? "首次监听时，Windows 可能询问是否允许入站访问。仅在受信任的网络中允许访问。"
        : "回环地址仅供本机验证。要从其他设备测试，请选择网卡地址。");

    private void ShowHint(string text, bool error = false)
    {
        SetupHint.Text = text;
        SetupHint.SetResourceReference(TextBlock.ForegroundProperty, error ? "FailInk" : "TextSecondary");
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null || _closing || AddressInput.SelectedItem is not AddressChoice address) return;
        var parsed = PortPackText.Parse(PortsInput.Text.Replace(',', '\n').Replace('，', '\n').Replace(';', '\n').Replace('；', '\n'));
        if (parsed.Errors.Count > 0)
        {
            ShowHint($"无法使用附加端口。{parsed.Errors[0]}。", error: true);
            PortsInput.Focus();
            return;
        }
        var ports = ((PackInput.SelectedItem as PackChoice)?.Pack?.Entries ?? []).Concat(parsed.Entries)
            .Select(p => new ListenerPort(p.Protocol == PortProtocol.Tcp ? ProtocolType.Tcp : ProtocolType.Udp, p.Port))
            .Distinct().ToArray();
        if (ports.Length is 0 or > PortListenerSession.PortLimit)
        {
            ShowHint($"请选择端口包或输入端口。每次可监听 1–{PortListenerSession.PortLimit} 个端口。", error: true);
            PortsInput.Focus();
            return;
        }
        if (!int.TryParse(DurationInput.Text, out var minutes) || minutes is < 1 or > 1440)
        {
            ShowHint("自动停止时间应为 1–1440 分钟。", error: true);
            DurationInput.Focus();
            return;
        }

        var peers = new HashSet<IPAddress>();
        foreach (var text in TargetTokens.Split(PeersInput.Text))
        {
            if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != address.Address.AddressFamily
                || TargetTokens.Parse(text) is not { IsValid: true, Port: null })
            {
                ShowHint("请输入与监听地址同为 IPv4 或同为 IPv6 的对端 IP。", error: true);
                PeersInput.Focus();
                return;
            }
            peers.Add(ip);
        }

        PortListenerSession session;
        try
        {
            session = new PortListenerSession(address.Address, ports, peers, TimeSpan.FromMinutes(minutes));
        }
        catch (ArgumentException ex)
        {
            AppLog.Warn($"监听参数无效：{ex.Message}");
            ShowHint("无法开始监听。请重新选择监听地址和端口。", error: true);
            return;
        }
        _session = session;
        _owners = [];
        _shownArrivals = -1;
        _firewallCommands = null;
        FirewallPanel.Visibility = CopyFirewallButton.Visibility = Visibility.Collapsed;
        SetRunning(true);
        ShowHint("支持的 UDP 格式为 NTP、DNS、CLDAP 和 Kerberos。诊断应答用于确认数据报到达。"
            + (peers.Count > 0 && ports.Any(p => p.Protocol == ProtocolType.Tcp)
                ? " 未获允许的 TCP 对端在连接建立后会立即断开。" : ""));
        RefreshResults(force: true);
        _refresh.Start();

        var statuses = session.GetStatuses();
        var active = statuses.Where(s => s.State == ListenerState.Listening).Select(s => s.Port).ToArray();
        var ownerLookup = LookUpOwnersAsync(session, statuses);
        if (active.Length > 0)
        {
            ActivityState.Begin(this, "listener", $"端口监听 · {active.Length} 项");
            if (!IPAddress.IsLoopback(address.Address))
                _ = CheckFirewallAsync(session, active, [.. peers]);
        }

        try
        {
            await session.Completion;
        }
        catch (Exception ex)
        {
            AppLog.Error("端口监听异常停止", ex);
            if (!_closing) ShowHint("监听异常停止。请检查本机网络后重新开始。", error: true);
        }
        await ownerLookup;
        if (_closing) return;

        _firewallCheck?.Cancel();
        FirewallPanel.Visibility = Visibility.Collapsed;
        _refresh.Stop();
        RefreshResults(force: true);
        _session = null;
        SetRunning(false);
        ActivityState.End(this);
        SessionStatus.Text = session.Expired ? "已到时停止" : active.Length == 0 ? "无端口启动" : "已停止";
        ArrivalsHint.Text = "可重新开始监听，查看下一次连入。";
        if (active.Length == 0) ShowHint("无法开始监听。请查看端口状态，释放占用端口或换一个端口。", error: true);
    }

    private void SetRunning(bool running)
    {
        AddressInput.IsEnabled = PackInput.IsEnabled = PortsInput.IsEnabled = PeersInput.IsEnabled =
            DurationInput.IsEnabled = StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        _session?.Stop();
    }

    private void ClearArrivals_Click(object sender, RoutedEventArgs e)
    {
        if (!ClearArrivalsButton.IsEnabled) return;
        _session?.ClearArrivals();
        _shownArrivals = -1;
        if (_session is not null)
            RefreshResults();
        else
            RenderArrivals(0, []);
        ArrivalsHint.Text = _session is null ? "已清空连入记录。可重新开始监听。"
            : "已清空连入记录。新的连接和数据报会继续显示。";
    }

    internal void Shutdown()
    {
        _closing = true;
        _refresh.Stop();
        _firewallCheck?.Cancel();
        _session?.Stop();
        ActivityState.End(this);
    }

    private async Task LookUpOwnersAsync(PortListenerSession session, IReadOnlyList<ListenerStatus> statuses)
    {
        try
        {
            var conflicts = statuses.Where(s => s.Error is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                .Select(s => s.Port.Protocol).Distinct().ToArray();
            if (conflicts.Length == 0) return;
            _owners = await Task.Run(() => conflicts.SelectMany(protocol => session.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? TcpTableReader.GetIpv6Listeners(protocol == ProtocolType.Tcp)
                : protocol == ProtocolType.Tcp ? TcpTableReader.GetTcpEndpoints().Where(e => e.State == "LISTENING")
                : TcpTableReader.GetUdpEndpoints()).ToArray());
            if (!_closing) RefreshResults(force: true);
        }
        catch (InvalidOperationException ex)
        {
            AppLog.Warn($"无法查找占用端口的进程：{ex.Message}");
        }
    }

    private async Task CheckFirewallAsync(PortListenerSession session, ListenerPort[] ports, IPAddress[] peers)
    {
        using var check = new CancellationTokenSource();
        _firewallCheck = check;
        var program = Environment.ProcessPath ?? "";
        FirewallPanel.Visibility = Visibility.Visible;
        FirewallText.Text = "正在读取 Windows 防火墙入站规则。";
        string result;
        try
        {
            result = await ListenerFirewall.DescribeAsync(session.Address, ports, program, check.Token);
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            AppLog.Warn($"无法读取监听相关的防火墙规则：{ex.Message}");
            result = "无法读取入站规则。对端可能无法连入，请在 Windows 防火墙中核对；运行放行命令需要管理员权限。";
        }
        finally
        {
            if (ReferenceEquals(_firewallCheck, check)) _firewallCheck = null;
        }
        if (_closing || check.IsCancellationRequested || session.Completion.IsCompleted || _session != session) return;
        FirewallText.Text = result;
        if (program.Length == 0) return;
        _firewallCommands = ListenerFirewall.BuildCommands(session.Address, ports, peers, program);
        CopyFirewallButton.Visibility = Visibility.Visible;
    }

    private void CopyFirewall_Click(object sender, RoutedEventArgs e)
    {
        if (_firewallCommands is null) return;
        try
        {
            Clipboard.SetText(_firewallCommands);
            AppServices.Instance.PublishStatus("已复制放行命令。请按需在管理员 PowerShell 中执行。");
        }
        catch (ExternalException ex)
        {
            AppLog.Warn($"无法复制放行命令：{ex.Message}");
            AppServices.Instance.PublishStatus("无法复制放行命令。请稍后重试。");
        }
    }

    private void RefreshResults(bool force = false)
    {
        if (_session is not { } session) return;
        var statuses = session.GetStatuses();
        if (force || !_shownStatuses.SequenceEqual(statuses))
        {
            PortsGrid.ItemsSource = statuses.Select(s => PortOf(session.Address, s)).ToList();
            _shownStatuses = statuses;
        }
        PortsEmpty.Visibility = Visibility.Collapsed;
        PortsGrid.Visibility = Visibility.Visible;
        var listening = statuses.Count(s => s.State == ListenerState.Listening);
        if (!session.Completion.IsCompleted)
        {
            var remaining = (int)Math.Ceiling(session.Remaining.TotalSeconds);
            SessionStatus.Text = $"{listening} 项监听中 · {remaining / 3600:00}:{remaining / 60 % 60:00}:{remaining % 60:00}";
        }
        var (count, arrivals) = session.GetArrivals();
        if (_shownArrivals == count) return;
        ArrivalsHint.Text = "请从对端发起连接或发送数据报。";
        RenderArrivals(count, arrivals);
    }

    private void RenderArrivals(long count, IReadOnlyList<ListenerArrival> arrivals)
    {
        _shownArrivals = count;
        ArrivalCount.Text = count == 0 ? "" :
            count > arrivals.Count ? $"共 {count:N0} 条 · 最近 {arrivals.Count}" : $"{count:N0} 条";
        ArrivalsGrid.ItemsSource = arrivals.Select(ToArrivalRow).ToList();
        ArrivalsGrid.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ArrivalsEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearArrivalsButton.IsEnabled = count > 0;
    }

    private PortRow PortOf(IPAddress address, ListenerStatus status)
    {
        var port = DisplayPort(status.Port);
        var owner = status.Error is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
            ? _owners.FirstOrDefault(e => e.Protocol == ProtocolName(status.Port) && e.LocalPort == status.Port.Number
                && IPAddress.TryParse(e.LocalAddress, out var ip) && (ip.Equals(address) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)))
            : null;
        var (state, detail, token) = status.State switch
        {
            ListenerState.Listening => ("监听中", address.ToString(), "StatusPass"),
            _ when owner is not null => ("已被占用", $"{owner.ProcessName}（PID {owner.Pid}）", "StatusWarning"),
            ListenerState.Occupied => ("已被占用", "未能确定占用进程。", "StatusWarning"),
            ListenerState.Failed => ("失败", status.Error switch
            {
                SocketError.AccessDenied => "系统不允许绑定。请检查端口是否保留或换用其他端口。",
                SocketError.AddressNotAvailable => "监听地址已不可用。请重新选择地址。",
                _ => $"无法继续监听。请检查网络后重试（错误 {(int?)status.Error}）。",
            }, "StatusFail"),
            _ => ("已停止", "端口已释放。", "BorderStrong"),
        };
        return new(port, state, detail, (Brush)FindResource(token));
    }

    private static ArrivalRow ToArrivalRow(ListenerArrival arrival) => new(arrival.Time.ToString("HH:mm:ss.fff"),
        arrival.Peer.ToString(), DisplayPort(arrival.Port), arrival.Outcome switch
        {
            ArrivalOutcome.Accepted => "已接收连接",
            ArrivalOutcome.PeerDenied => "对端未获允许",
            ArrivalOutcome.Replied => "已发送应答",
            ArrivalOutcome.ReplyFailed => "无法发送应答",
            _ => "已记录 · 未应答",
        });

    private static string ProtocolName(ListenerPort port) => port.Protocol == ProtocolType.Tcp ? "TCP" : "UDP";
    private static string DisplayPort(ListenerPort port) => $"{ProtocolName(port)} {port.Number}";
}
