using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using NetDeck.Application;
using NetDeck.Application.Ai;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;
using NetDeck.Reporting;

namespace NetDeck.Desktop.Pages;

public partial class QuickTestPage : UserControl
{
    private const string DnsKey = "quicktest.target-dns";

    public ObservableCollection<ResultRow> Results { get; } = [];

    private CancellationTokenSource? _cts;

    /// <summary>每次运行产生的探针结果，用于结果行与证据联动。</summary>
    private readonly List<ProbeRun> _runs = [];

    private string _lastTarget = "";
    private IPAddress? _lastSource;
    private string _lastTitle = "快速测试";
    private string _portListKind = "";
    private double _appliedTimeout;

    /// <summary>
    /// 本页保留的各次测试记录。每次测试各自写入历史；勾选“累计结果”时多次测试的结果留在本页，
    /// 复制与导出针对全部（一次为单任务报告，多次合并为汇总报告）。
    /// </summary>
    private readonly List<DiagnosisRun> _session = [];

    /// <summary>本次测试新增的检查项结果，用于生成本次的任务记录（_runs 则是页面上累计的全部）。</summary>
    private readonly List<ProbeRun> _testRuns = [];

    /// <summary>最近一次导出的报告（HTML）。仅供手动“打开报告”，导出后不会自动打开。</summary>
    private string? _lastReportHtml;

    /// <summary>最近一次汇总导出：测试次数未变且文件仍在时直接复用，避免重复生成。</summary>
    private (string HtmlPath, int Count)? _lastSummary;

    private readonly ComboBox TargetInput;

    internal QuickTestPage(ComboBox target)
    {
        TargetInput = target;
        InitializeComponent();
        ResultGrid.ItemsSource = Results;
        DnsServerInput.Text = UiState.GetPreference(DnsKey) ?? "";
        _appliedTimeout = AppServices.Instance.Settings.Current.DefaultTimeoutSeconds;
        TimeoutInput.Text = _appliedTimeout.ToString("0.###");
        // 设置页修改默认超时后立即生效
        AppServices.Instance.Settings.Changed += (_, s) => Dispatcher.BeginInvoke(() =>
        {
            if (!StartButton.IsEnabled) return;
            if (s.DefaultTimeoutSeconds == _appliedTimeout) return;
            _appliedTimeout = s.DefaultTimeoutSeconds;
            TimeoutInput.Text = _appliedTimeout.ToString("0.###");
        });
        UpdateTypeUi();
        Loaded += (_, _) =>
        {
            if (NavigationState.PendingSavedTask is { Kind: "quicktest" } saved)
            {
                NavigationState.PendingSavedTask = null;
                ApplySavedTask(saved);
            }
            if (NavigationState.PendingQuickTestTab is { } tab)
            {
                NavigationState.PendingQuickTestTab = null;
                var radio = TypeRadios.FirstOrDefault(rb => rb.Tag?.ToString() == tab);
                if (radio is not null) radio.IsChecked = true;
            }
            if (NavigationState.PendingQuickTestPort is { } pendingPort)
            {
                NavigationState.PendingQuickTestPort = null;
                if (CurrentTab is "tcp" or "udp")
                {
                    var presets = CurrentTab == "udp" ? WellKnownPorts.Udp : WellKnownPorts.Tcp;
                    PortInput.Text = presets.FirstOrDefault(p => p.Port == pendingPort)?.Display
                        ?? pendingPort.ToString();
                }
            }
            if (NavigationState.PendingQuickTestDnsServer is { } dnsServer)
            {
                DnsServerInput.Text = dnsServer;
                NavigationState.PendingQuickTestDnsServer = null;
            }
            if (NavigationState.PendingQuickTestTarget is { } t)
            {
                TargetInput.Text = t;
                NavigationState.PendingQuickTestTarget = null;
                TargetInput.Focus();
            }

            // 首页万能输入框、命令面板与常用任务：带入参数后直接开始
            if (NavigationState.PendingQuickTestAutoRun)
            {
                NavigationState.PendingQuickTestAutoRun = false;
                Dispatcher.BeginInvoke(() => Start_Click(this, new RoutedEventArgs()),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            }
        };
    }

    /// <summary>应用常用任务：测试类型、目标与端口。源网卡以窗口顶部当前选择为准。</summary>
    private void ApplySavedTask(SavedTask saved)
    {
        var config = saved.Config;
        var tab = string.IsNullOrEmpty(config.QuickTab) ? "tcp" : config.QuickTab;
        var radio = TypeRadios.FirstOrDefault(rb => rb.Tag?.ToString() == tab);
        if (radio is not null) radio.IsChecked = true;
        if (saved.Targets.Count > 0) TargetInput.Text = saved.Targets[0];
        DnsServerInput.Text = config.TargetDnsServer ?? "";
        if (config.QuickPort is { } port && CurrentTab is "tcp" or "udp")
        {
            var presets = CurrentTab == "udp" ? WellKnownPorts.Udp : WellKnownPorts.Tcp;
            PortInput.Text = presets.FirstOrDefault(p => p.Port == port)?.Display ?? port.ToString();
        }
        NavigationState.PendingQuickTestAutoRun = true;
        ExportStatus.Text = $"已带入常用任务“{saved.Name}”。";
    }

    /// <summary>页面上累计的全部目标（去重，按出现顺序）。</summary>
    private string TargetsText => string.Join("、",
        _runs.Select(r => r.Parameters.RequestedTarget).Distinct(StringComparer.OrdinalIgnoreCase));

    private RadioButton[] TypeRadios => [TabTcp, TabUdp, TabDns, TabHttp, TabPing, TabNtp];

    private string CurrentTab =>
        TypeRadios.FirstOrDefault(rb => rb.IsChecked == true)?.Tag?.ToString() ?? "tcp";

    private void Type_Checked(object sender, RoutedEventArgs e) => UpdateTypeUi();

    /// <summary>按测试类型显隐参数并更新说明：端口仅 TCP/UDP 使用，其余类型不展示无关输入。</summary>
    private void UpdateTypeUi()
    {
        // Checked 事件在 InitializeComponent 期间即会触发，此时后续控件尚未创建
        if (PortPanel is null || TypeHint is null || UdpModePanel is null || DnsServerInput is null) return;

        var tab = CurrentTab;
        PortPanel.Visibility = tab is "tcp" or "udp" ? Visibility.Visible : Visibility.Collapsed;
        UdpModePanel.Visibility = tab == "udp" ? Visibility.Visible : Visibility.Collapsed;
        if (DnsCompareButton is not null) DnsCompareButton.Visibility = tab == "dns" ? Visibility.Visible : Visibility.Collapsed;
        DnsServerInput.Tag = tab == "dns" ? "留空使用网卡 DNS" : "留空使用系统 DNS";
        if (tab is "tcp" or "udp") LoadPortPresets(tab);
        LoadDnsServers();

        TypeHint.Text = tab switch
        {
            "udp" => "发送 UDP 探测包。无应答记为“未确认”，不代表端口关闭。123 端口可同时执行原始 UDP 与 NTP 协议测试。",
            "dns" => "分别查询 IPv4（A）和 IPv6（AAAA）。没有某一种记录时，可查看另一种查询的结果。",
            "http" => "默认使用 HTTPS 并检查 TLS 证书，也可输入完整 URL。",
            "ping" => "发送 4 次 Ping，再追踪路径（最多 10 跳，每跳 3 次）。IPv4 可绑定所选源网卡，IPv6 使用系统路由。",
            "ntp" => "向目标发送 NTP 请求（UDP 123）。",
            _ => "测试 TCP 连接。连通仅表示传输层成功，不代表服务可用。",
        };
    }

    /// <summary>端口下拉：TCP 与 UDP 各用一套常见端口（带中文服务名）；保留用户已输入的端口。</summary>
    private void LoadPortPresets(string tab)
    {
        if (_portListKind == tab) return;

        var list = tab == "udp" ? WellKnownPorts.Udp : WellKnownPorts.Tcp;
        var oldList = tab == "udp" ? WellKnownPorts.Tcp : WellKnownPorts.Udp;
        var text = PortInput.Text.Trim();
        var current = WellKnownPorts.ParsePort(text);
        // 当前文本若是上一个协议的预置项（如从 TCP 切到 UDP 时的“445 SMB 文件共享”），换成新协议的默认项；
        // 用户手输的自定义端口则保留
        var wasPreset = text.Length == 0 || oldList.Any(p => p.Display == text) || _portListKind == "";
        PortInput.Items.Clear();
        foreach (var p in list) PortInput.Items.Add(p.Display);

        var match = current is { } c ? list.FirstOrDefault(p => p.Port == c) : null;
        PortInput.Text = match?.Display
            ?? (wasPreset || current is null ? list[0].Display : current.ToString()!);
        _portListKind = tab;
    }

    /// <summary>DNS 服务器下拉：所选源网卡的 DNS 排前面，其次是其他网卡的 DNS，最后是最近输入。</summary>
    private void LoadDnsServers()
    {
        // 下拉列表由 ItemsSource 提供（含最近输入），不能再直接改 Items
        var servers = DnsServersFor(SourceSelection.SelectedAdapterName)
            .Concat(DnsServersFor(null)).Select(a => a.ToString())
            .Concat(UiState.Recent("dns"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var typed = DnsServerInput.Text;
        DnsServerInput.ItemsSource = servers;
        UiState.AttachRecentTemplate(DnsServerInput, "dns");
        DnsServerInput.Text = typed;
    }

    private bool TryReadDnsServer(out IPAddress? server)
    {
        if (DnsServerNameResolver.TryParseServer(DnsServerInput.Text, out server)) return true;
        SetError("请输入有效的 DNS 服务器 IPv4 或 IPv6 地址。");
        DnsServerInput.Focus();
        return false;
    }

    private void SetError(string? message)
    {
        InlineError.Text = message ?? "";
        InlineError.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        if (InlineError.IsVisible)
            UIElementAutomationPeer.CreatePeerForElement(InlineError)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ShowRunProgress(string message)
    {
        RunProgressText.Text = message;
        RunProgress.Visibility = Visibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(RunProgressText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!StartButton.IsEnabled) return;
        StartButton.IsEnabled = false;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        ClearButton.IsEnabled = false;
        try { await RunProtocolAsync(cts.Token).ConfigureAwait(true); }
        finally
        {
            _cts = null;
            ClearButton.IsEnabled = true;
            RunProgress.Visibility = Visibility.Collapsed;
            StopButton.IsEnabled = false;
            StartButton.IsEnabled = true;
        }
    }

    private async Task RunProtocolAsync(CancellationToken ct)
    {
        SetError(null);
        var tab = CurrentTab;
        var target = TargetInput.Text.Trim();
        if (target.Length == 0)
        {
            SetError(tab == "http" ? "请输入主机名、IP 地址或 HTTP/HTTPS 网址。" : "请输入主机名或 IP 地址。");
            TargetInput.Focus();
            return;
        }

        // 端口仅 TCP/UDP 使用；其他类型端口为“不适用”（null），不做校验
        int? port = null;
        if (tab is "tcp" or "udp")
        {
            if (WellKnownPorts.ParsePort(PortInput.Text) is not { } p)
            {
                SetError("端口应为 1–65535。");
                PortInput.Focus();
                return;
            }
            port = p;
        }

        // UDP 测试方式：0 自动 / 1 仅原始 UDP / 2 仅 NTP / 3 两者
        var udpMode = 1;
        if (tab == "udp")
        {
            var selected = UdpModeInput.SelectedIndex;
            udpMode = selected == 0 ? (port == 123 ? 3 : 1) : selected;
            if (udpMode is 2 or 3 && port != 123)
            {
                SetError("请将端口改为 123，或选择“原始 UDP”。");
                PortInput.Focus();
                return;
            }
        }

        if (!TryReadDnsServer(out var selectedDns)) return;
        var selectedAdapter = SourceSelection.SelectedAdapterName;
        (IPAddress? Source, string? Error) ResolveSource(AddressFamily family) => SourceSelection.Resolve(selectedAdapter, family);
        var dnsServer = selectedDns;
        if (tab == "dns" && dnsServer is null)
        {
            if (selectedAdapter is not null)
                dnsServer = ProbeEndpointSelection.Select(DnsServersFor(selectedAdapter), ResolveSource).Target;
            if (dnsServer is null)
            {
                SetError("所选源网卡没有可用的 DNS 服务器。请指定 DNS 服务器地址，或更换源网卡。");
                DnsServerInput.Focus();
                return;
            }
        }

        if (!TestInput.TryParseTimeout(TimeoutInput.Text, out var timeout))
        {
            SetError(TestInput.TimeoutError);
            TimeoutInput.Focus();
            return;
        }
        Uri? httpUri = null;
        var authority = IPAddress.TryParse(target, out var directIp) && directIp.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{directIp}]" : target;
        if (tab == "http" && (!Uri.TryCreate(target.Contains("://", StringComparison.Ordinal) ? target : $"https://{authority}/",
                UriKind.Absolute, out httpUri) || httpUri.Scheme is not ("http" or "https")))
        {
            SetError("请输入有效的主机名、IP 地址或 HTTP/HTTPS 网址。");
            TargetInput.Focus();
            return;
        }

        INameResolver resolver = selectedDns is { } server
            ? new DnsServerNameResolver(server, ResolveSource, timeout)
            : SystemNameResolver.Instance;
        var host = httpUri?.IdnHost.Trim('[', ']') ?? target;
        var targetIsIp = IPAddress.TryParse(host, out var address);
        IReadOnlyList<IPAddress> candidates = tab == "dns" ? [dnsServer!] : address is not null ? [address] : [];
        TimeSpan? resolutionElapsed = null;
        string? resolutionFailure = null;
        if (tab != "dns" && !targetIsIp)
        {
            StopButton.IsEnabled = true;
            ShowRunProgress("正在解析目标名称。");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            try
            {
                candidates = await resolver.ResolveAsync(host, deadline.Token).ConfigureAwait(true);
                resolutionElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SetError("已取消名称解析。");
                return;
            }
            catch (OperationCanceledException)
            {
                resolutionFailure = $"在 {timeout.TotalSeconds:g} 秒内未取得“{host}”的地址。请检查 DNS 或延长超时后重试。";
            }
            catch (ProbeNameResolutionException ex)
            {
                resolutionFailure = ex.Message;
            }
        }

        IPAddress? source = null;
        if (resolutionFailure is null)
        {
            var (candidate, bound, sourceError) = ProbeEndpointSelection.Select(candidates, ResolveSource);
            source = bound;
            if (candidate is null)
            {
                SetError(sourceError);
                return;
            }
            if (tab != "dns") address = candidate;
        }
        var ip = address ?? IPAddress.None;

        UiState.Remember(TargetInput, "target");
        if (selectedDns is not null) UiState.Remember(DnsServerInput, "dns");
        UiState.SetPreference(DnsKey, selectedDns?.ToString());
        _lastTarget = target;
        _lastSource = source;
        StopButton.IsEnabled = true;
        if (AccumulateToggle.IsChecked != true) ClearSession();
        StageList.Items.Clear();
        LatestStages.Visibility = Visibility.Collapsed;
        _testRuns.Clear();
        ExportStatus.Text = "";
        var startUtc = DateTimeOffset.UtcNow;
        string? termination = null;
        DetailBox.Clear();
        SummaryButton.Visibility = Visibility.Collapsed;
        AiButton.Visibility = Visibility.Collapsed;
        EvidenceTitle.Text = "测试摘要";
        ResultTitle.Text = "正在测试…";
        ShowRunProgress(tab == "ping" ? "正在发送 ICMP Ping。" : "正在测试。");
        ActivityState.Begin(this, "quicktest", $"快速测试 {target}");

        var runId = RunId.New();
        var request = new ProbeRequest
        {
            RunId = runId,
            Parameters = new ProbeParameters
            {
                ProbeType = ProbeType.TcpConnect,
                RequestedTarget = target,
                Port = port,
                Timeout = timeout,
                TargetDnsServer = selectedDns?.ToString(),
            },
            SourceAddress = source,
            ResolvedTarget = address,
            ResolutionElapsed = resolutionElapsed,
            CancellationToken = ct,
        };

        // 每个探针使用与自身类型一致的请求参数，结果表“探针”列才不会全部显示为 TcpConnect
        ProbeRequest For(ProbeType type, int? protocolPort = null) =>
            request with { Parameters = request.Parameters with { ProbeType = type, Port = protocolPort ?? port } };

        try
        {
            if (resolutionFailure is not null)
            {
                SetError(resolutionFailure);
                var kind = tab switch
                {
                    "http" => ProbeType.Http, "ping" => ProbeType.IcmpPing, "ntp" => ProbeType.Ntp,
                    "udp" => ProbeType.UdpDatagram, _ => ProbeType.TcpConnect,
                };
                var failed = new ProbeRun
                {
                    RunId = runId,
                    Parameters = For(kind).Parameters,
                    State = ProbeState.Failed,
                    Transport = TransportOutcome.NameResolutionFailed,
                    TransportDetail = resolutionFailure,
                };
                failed.AddObservation(Observation.Now(resolutionFailure, "DNS 解析"));
                AddRun(failed);
                return;
            }

            void AddResolvedRun(ProbeRun run)
            {
                if (selectedDns is not null && !targetIsIp && tab != "dns")
                    run.AddObservation(Observation.Now($"通过 DNS {selectedDns} 解析目标名称，选用地址 {ip}。", "DNS 解析"));
                AddRun(run);
            }

            switch (tab)
            {
                case "tcp":
                    ResultTitle.Text = $"测试结果：TCP {port}";
                    AddResolvedRun(await new TcpConnectProbe().ExecuteAsync(ip, port!.Value, For(ProbeType.TcpConnect))
                        .ConfigureAwait(true));
                    break;
                case "udp":
                {
                    ResultTitle.Text = udpMode == 3 ? "测试结果：UDP 123（原始 + NTP）" : $"测试结果：UDP {port}";
                    if (udpMode is 1 or 3)
                    {
                        AddResolvedRun(await new UdpProbe().ExecuteAsync(
                            ip, port!.Value, new UdpPayload { Text = "NetDeck probe\n", EncodingName = "utf-8" },
                            For(ProbeType.UdpDatagram)).ConfigureAwait(true));
                    }
                    if (udpMode is 2 or 3)
                        AddResolvedRun(await new NtpProbe().ExecuteAsync(ip, For(ProbeType.Ntp)).ConfigureAwait(true));
                    break;
                }
                case "dns":
                {
                    ResultTitle.Text = $"测试结果：DNS 解析 {target}（服务器 {dnsServer}）";
                    foreach (var type in new[] { DnsRecordType.A, DnsRecordType.AAAA })
                    {
                        AddRun(await new DnsProbe().ExecuteAsync(dnsServer!, target, type, For(ProbeType.Dns), ct: ct)
                            .ConfigureAwait(true));
                    }
                    break;
                }
                case "http":
                {
                    ResultTitle.Text = $"测试结果：HTTP/TLS {target}";
                    var uri = httpUri!;
                    AddRun(await new HttpProbe(resolver).ExecuteAsync(uri, For(ProbeType.Http, uri.Port)).ConfigureAwait(true));

                    if (uri.Scheme == "https")
                    {
                        AddResolvedRun(await new TlsProbe().ExecuteAsync(
                            ip, uri.Port, host, For(ProbeType.Tls, uri.Port)).ConfigureAwait(true));
                    }
                    break;
                }
                case "ping":
                    ResultTitle.Text = $"测试结果：ICMP + 路径 {ip}";
                    AddResolvedRun(await new IcmpProbe().ExecuteAsync(ip, 4, For(ProbeType.IcmpPing)).ConfigureAwait(true));
                    ShowRunProgress("正在追踪路径，每跳发送 3 次探测。");
                    // 每跳 3 个样本：与系统 tracert 一致，个别探测包被限速或丢弃时仍能显示该跳地址
                    AddResolvedRun(await new IcmpProbe().TraceRouteAsync(ip, 10, 3, For(ProbeType.TraceRoute)).ConfigureAwait(true));
                    break;
                case "ntp":
                    ResultTitle.Text = $"测试结果：NTP {ip}";
                    AddResolvedRun(await new NtpProbe().ExecuteAsync(ip, For(ProbeType.Ntp)).ConfigureAwait(true));
                    break;
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            ResultTitle.Text = "测试结果（已取消）";
            termination = FreeRunFactory.CanceledReason;
        }
        catch (Exception ex)
        {
            AppLog.Error("快速测试执行异常", ex);
            SetError("测试未能完成。请核对目标与源网卡后重试。");
            termination = "测试执行失败。";
        }
        finally
        {
            ActivityState.End(this);
            RunProgress.Visibility = Visibility.Collapsed;
            StopButton.IsEnabled = false;
            if (ResultTitle.Text == "正在测试…")
                ResultTitle.Text = "测试结果";
            _lastTitle = ResultTitle.Text;
            ShowSummary();
            await RecordRunAsync(runId, FreeRunFactory.FormatEndpoint(target, port), startUtc, termination)
                .ConfigureAwait(true);
        }
    }

    /// <summary>
    /// 把本次测试整理成任务记录并写入历史。已得到结果的测试（含被取消、中途失败的）都记录，
    /// 没有任何检查项结果的不记录。
    /// </summary>
    private async Task RecordRunAsync(RunId runId, string requestedTarget, DateTimeOffset startUtc, string? termination)
    {
        if (_testRuns.Count == 0)
        {
            RefreshSessionUi();
            return;
        }
        var run = FreeRunFactory.Create(
            runId, RunLabels.QuickTest, requestedTarget, _testRuns, _lastSource, startUtc, termination);
        _session.Add(run);
        _lastSummary = null;
        ResetReport();
        RefreshSessionUi();
        await AppServices.Instance.SaveRunSafeAsync(run).ConfigureAwait(true);
        await AutoExportReportIfEnabledAsync(run).ConfigureAwait(true);
    }

    /// <summary>设置中开启“测试完成后自动生成报告”时，导出完整报告并显示位置。</summary>
    private async Task AutoExportReportIfEnabledAsync(DiagnosisRun run)
    {
        if (!AppServices.Instance.Settings.Current.AutoExportReports) return;
        var outcome = await ReportActions.AutoExportIfEnabledAsync(run).ConfigureAwait(true);
        ExportStatus.Text = outcome.Success && outcome.HtmlPath is { } path
            ? $"报告已自动生成：{path}"
            : outcome.Message;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    /// <summary>多台 DNS 服务器对比：使用当前目标与已填写的服务器列表作为初始值。</summary>
    private void DnsCompare_Click(object sender, RoutedEventArgs e)
    {
        var name = TargetInput.Text.Trim();
        if (name.Length == 0)
        {
            SetError("请先填写要查询的域名。");
            TargetInput.Focus();
            return;
        }
        DnsCompareWindow.Open(Window.GetWindow(this), name, DnsServerInput.Text.Trim());
    }

    /// <summary>把当前目标与测试类型保存为常用任务（首页一键运行）。</summary>
    private async void SaveTask_Click(object sender, RoutedEventArgs e)
    {
        var target = TargetInput.Text.Trim();
        if (target.Length == 0)
        {
            SetError("请先填写目标地址。");
            TargetInput.Focus();
            return;
        }
        var tab = CurrentTab;
        if (!TryReadDnsServer(out var dnsServer)) return;
        var kindLabel = tab switch
        {
            "dns" => "DNS 解析",
            "http" => "HTTP/TLS",
            "ping" => "Ping/路径",
            "ntp" => "NTP",
            "udp" => $"UDP {PortInput.Text}",
            _ => $"TCP {PortInput.Text}",
        };
        var dialog = new SaveTaskWindow("协议专项", $"{ReportNaming.HostOf(target)} {kindLabel}",
            $"{kindLabel}｜目标 {target}")
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;

        var config = new SavedTaskConfig
        {
            QuickTab = tab,
            QuickPort = tab is "tcp" or "udp" ? WellKnownPorts.ParsePort(PortInput.Text) : null,
            TargetDnsServer = dnsServer?.ToString(),
            SourceAdapterName = SourceSelection.SelectedAdapterName ?? "",
        };
        try
        {
            var saved = await AppServices.Instance.SavedTasks.SaveAsync(dialog.TaskName, "quicktest", [target], config)
                .ConfigureAwait(true);
            ExportStatus.Text = $"已保存常用任务“{saved.Name}”，可在首页一键运行。";
        }
        catch (InvalidOperationException ex)
        {
            ExportStatus.Text = ex.Message;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            AppLog.Warn($"保存常用任务失败：{ex.Message}");
            ExportStatus.Text = "无法保存常用任务，请检查本地数据库后重试。";
        }
    }

    /// <summary>按累计的测试次数更新标题与操作按钮。</summary>
    private void RefreshSessionUi()
    {
        ResultActions.Visibility = _session.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_session.Count > 1)
        {
            ResultTitle.Text = $"测试结果：累计 {_session.Count} 次测试，共 {_runs.Count} 项检查";
            _lastTitle = ResultTitle.Text;
        }
    }

    /// <summary>清空本页的结果与累计状态（历史记录不受影响）。</summary>
    private void ClearSession()
    {
        StageList.Items.Clear();
        LatestStages.Visibility = Visibility.Collapsed;
        Results.Clear();
        _runs.Clear();
        _testRuns.Clear();
        _session.Clear();
        _lastSummary = null;
        ResetReport();
        ResultActions.Visibility = Visibility.Collapsed;
    }

    /// <summary>手动打开最近一次导出的报告。</summary>
    private void OpenReport_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReportHtml is not { } path) return;
        if (!File.Exists(path))
        {
            ExportStatus.Text = "报告文件已不存在，请重新导出。";
            ResetReport();
            return;
        }
        if (ReportActions.OpenFile(path) is { } error) ExportStatus.Text = error;
    }

    /// <summary>结果发生变化后，之前导出的报告不再对应当前结果：隐藏“打开报告”。</summary>
    private void ResetReport()
    {
        _lastReportHtml = null;
        OpenReportButton.Visibility = Visibility.Collapsed;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        ClearSession();
        DetailBox.Clear();
        SummaryButton.Visibility = Visibility.Collapsed;
        AiButton.Visibility = Visibility.Collapsed;
        EvidenceTitle.Text = "测试摘要";
        ResultTitle.Text = "测试结果";
        ExportStatus.Text = "已清除当前页结果。历史记录已保留。";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Count == 0) return;
        ExportStatus.Text = ReportActions.CopyRuns(_session).Message;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Count == 0 || !ExportButton.IsEnabled) return;
        var runs = _session.ToArray();
        ExportButton.IsEnabled = false;
        try
        {
            if (ReportExportWindow.ChooseSnapshot(Window.GetWindow(this)) is not { } includeSnapshot) return;
            if (includeSnapshot) ExportStatus.Text = "正在采集本机快照并导出报告。";
            ReportOutcome outcome;
            if (runs.Length == 1)
            {
                outcome = await ReportActions.ExportRunAsync(runs[0], includeSnapshot).ConfigureAwait(true);
            }
            else if (!includeSnapshot && _lastSummary is { } cached && cached.Count == runs.Length && File.Exists(cached.HtmlPath))
            {
                var folder = Path.GetDirectoryName(cached.HtmlPath)!;
                outcome = new ReportOutcome(true, $"汇总报告已存在：{folder}", cached.HtmlPath, folder);
            }
            else
            {
                outcome = await ReportActions.ExportSummaryAsync(runs, includeSnapshot).ConfigureAwait(true);
            }

            if (!runs.SequenceEqual(_session)) return;
            if (!includeSnapshot && runs.Length > 1 && outcome is { Success: true, HtmlPath: { } html })
                _lastSummary = (html, runs.Length);
            ExportStatus.Text = outcome.Message;
            _lastReportHtml = outcome.Success ? outcome.HtmlPath : null;
            OpenReportButton.Visibility = _lastReportHtml is null ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            ExportButton.IsEnabled = true;
        }
    }

    /// <summary>登记结果：表格一行 + 证据缓存（行选中时展示对应证据）。</summary>
    private void AddRun(ProbeRun run)
    {
        _runs.Add(run);
        _testRuns.Add(run);
        var level = UiText.LevelOfRun(run);
        var row = new ResultRow
        {
            Probe = UiText.ProbeTitle(run),
            Target = run.Parameters.RequestedTarget,
            Level = ResultLabel(run, level),
            Conclusion = level,
            Transport = UiText.Transport(run.Transport),
            Protocol = DisplayText.Protocol(run),
            Elapsed = UiText.Elapsed(run.Elapsed),
        };
        Results.Add(row);
        foreach (var stage in run.Stages)
            StageList.Items.Add(new StageItem(stage.Stage, stage.Display, row));
        LatestStages.Visibility = StageList.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultGrid.ScrollIntoView(row);   // 累计多次测试时，让最新一行可见
    }

    private static string ResultLabel(ProbeRun run, ConclusionLevel level) => (run.Parameters.ProbeType, level) switch
    {
        (ProbeType.TcpConnect, ConclusionLevel.Pass) => DisplayText.Grade(ResultGrade.Connectable),
        (ProbeType.UdpDatagram, ConclusionLevel.Pass) => "收到应答",
        _ => UiText.Level(level),
    };

    /// <summary>测试完成后默认显示摘要：各检查项的结论与判定说明，无需先选中某一行。</summary>
    private void ShowSummary()
    {
        ResultGrid.SelectedIndex = -1;
        EvidenceTitle.Text = "测试摘要";
        DetailBox.Clear();
        if (_runs.Count == 0)
        {
            SummaryButton.Visibility = Visibility.Collapsed;
            AiButton.Visibility = Visibility.Collapsed;
            return;
        }

        var sb = new System.Text.StringBuilder();
        var tests = _session.Count > 1 ? $"（{_session.Count} 次测试）" : "";
        sb.AppendLine($"共 {_runs.Count} 项检查{tests}：" + string.Join("｜",
            Results.GroupBy(row => row.Level).Select(group => $"{group.Count()} {group.Key}")));
        sb.AppendLine($"目标：{TargetsText}");
        var sources = _runs.Select(run => run.SourceAddress).OfType<string>().Distinct().ToArray();
        sb.AppendLine(sources.Length > 0 ? $"已记录的源地址：{string.Join("、", sources)}" : "未记录实际源地址。");
        if (_runs.Any(run => run.Parameters.ProbeType == ProbeType.TraceRoute))
            sb.AppendLine("选择“路径追踪”查看各跳地址与回复次数。");
        sb.AppendLine();
        for (var i = 0; i < _runs.Count; i++)
        {
            var run = _runs[i];
            var verdict = ConclusionEvaluator.Evaluate(run);
            sb.AppendLine($"[{ResultLabel(run, verdict.Level)}] {UiText.ProbeTitle(run)}｜{run.Parameters.RequestedTarget}｜耗时 {UiText.Elapsed(run.Elapsed)}");
            sb.AppendLine($"    {verdict.Rationale}");
            if (run.TransportDetail is { Length: > 0 } detail && detail != verdict.Rationale)
                sb.AppendLine($"    {detail}");
            if (run.ProtocolDetail is { Length: > 0 }) sb.AppendLine($"    {run.ProtocolDetail}");
        }
        sb.AppendLine();
        sb.AppendLine("选择左侧结果行查看详细证据。");
        DetailBox.Text = sb.ToString();

        SummaryButton.Visibility = Visibility.Collapsed;
        AiButton.Visibility = Visibility.Visible;
    }

    private void Summary_Click(object sender, RoutedEventArgs e) => ShowSummary();

    private void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (_runs.Count == 0) return;
        AiAnalysisWindow.Open(
            _lastTitle,
            AiPromptBuilder.BuildProbeContext(_lastTitle, TargetsText, _lastSource?.ToString(), _runs));
    }

    /// <summary>选中结果行 → 证据面板只显示该探针的观察事实（结果与证据不混用）。</summary>
    private sealed record StageItem(string Name, string Detail, ResultRow Result)
    {
        public override string ToString() => Detail == "—" ? Name : $"{Name} · {Detail}";
    }

    private void Stage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StageItem stage }) return;
        ResultGrid.SelectedItem = stage.Result;
        ResultGrid.ScrollIntoView(stage.Result);
    }

    private void ResultRow_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (ResultGrid.SelectedItem is not ResultRow selected) return;
        var index = Results.IndexOf(selected);
        if (index < 0 || index >= _runs.Count) return;
        var run = _runs[index];
        var isRoute = run.Parameters.ProbeType == ProbeType.TraceRoute;
        EvidenceTitle.Text = isRoute ? "路径详情" : $"观察事实：{UiText.ProbeTitle(run)}";
        SummaryButton.Visibility = Visibility.Visible;

        var verdict = ConclusionEvaluator.Evaluate(run);
        DetailBox.Clear();
        if (isRoute)
        {
            foreach (var hop in run.Observations.Where(obs => obs.Attributes.ContainsKey("ttl")))
                DetailBox.AppendText($"{hop.Text}\n");
            DetailBox.AppendText("\n");
        }
        DetailBox.AppendText($"结论：{ResultLabel(run, verdict.Level)}\n{verdict.Rationale}\n");
        if (run.TransportDetail is { Length: > 0 } detail && detail != verdict.Rationale)
            DetailBox.AppendText($"连接详情：{detail}\n");
        if (verdict.Limitations.Count > 0)
            DetailBox.AppendText($"限制：{string.Join("；", verdict.Limitations)}\n");
        if (run.ProtocolDetail is not null)
            DetailBox.AppendText($"协议：{run.ProtocolDetail}\n");
        if (verdict.Level != ConclusionLevel.Pass || run.Protocol == ProtocolOutcome.NotExecuted)
            DetailBox.AppendText($"下一步：{ResultGrading.NextStep(run)}\n");
        DetailBox.AppendText("\n");
        foreach (var obs in run.Observations.Where(obs => !isRoute || !obs.Attributes.ContainsKey("ttl")))
            DetailBox.AppendText($"  {obs.ObservedUtc.LocalDateTime:HH:mm:ss.fff} {obs.Text}\n");
        DetailBox.ScrollToHome();
    }

    /// <summary>指定网卡（null = 全部在线网卡）的 IPv4 DNS 服务器。</summary>
    private static IEnumerable<IPAddress> DnsServersFor(string? adapterName)
    {
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (adapterName is not null && nic.Name != adapterName) continue;
            foreach (var dns in nic.GetIPProperties().DnsAddresses)
                if (dns.AddressFamily == AddressFamily.InterNetwork) yield return dns;
        }
    }
}

public class ResultRow
{
    public required string Probe { get; init; }
    public required string Target { get; init; }
    public required string Level { get; init; }
    public required ConclusionLevel Conclusion { get; init; }
    public required string Transport { get; init; }
    public required string Protocol { get; init; }
    public required string Elapsed { get; init; }

    /// <summary>无障碍与列表项的显示名称（不使用记录类型的默认文本）。</summary>
    public override string ToString() => $"{Probe}，{Target}，{Level}，{Transport}，{Protocol}，{Elapsed}";
}
