using System.Net;
using System.Windows;
using NetDeck.Application;
using NetDeck.Desktop.Services;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;

namespace NetDeck.Desktop;

/// <summary>多台 DNS 服务器对同一名称的查询对比。</summary>
public partial class DnsCompareWindow : Window
{
    private sealed record Row(string Server, string Status, string Addresses, string Elapsed, string Detail)
    {
        public override string ToString() => $"{Server}，{Status}，{Addresses}";
    }

    private bool _busy;

    public DnsCompareWindow(string queryName, string initialServers)
    {
        InitializeComponent();
        NameInput.Text = queryName;
        ServersInput.Text = BuildServerList(initialServers);
        SourceText.Text = SourceSelection.SelectedAdapterName is { } adapter
            ? $"源网卡：{adapter}"
            : "未选择源网卡";
        Loaded += (_, _) => NameInput.Focus();
    }

    /// <summary>以当前 DNS 服务器为主，附上所选网卡配置的 DNS 与最近使用过的服务器。</summary>
    private static string BuildServerList(string initial)
    {
        var servers = new List<string>();
        foreach (var ip in initial.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            servers.Add(ip.Trim());
        servers.AddRange(UiState.Recent("dns"));
        foreach (var dns in DnsServersOf(SourceSelection.SelectedAdapterName)) servers.Add(dns.ToString());
        return string.Join(Environment.NewLine,
            servers.Where(s => IPAddress.TryParse(s, out _)).Distinct().Take(8));
    }

    /// <summary>所选网卡配置的 DNS 服务器（IPv4 优先）。</summary>
    private static IEnumerable<IPAddress> DnsServersOf(string? adapterName)
    {
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (adapterName is not null && nic.Name != adapterName) continue;
            foreach (var dns in nic.GetIPProperties().DnsAddresses) yield return dns;
        }
    }

    public static void Open(Window? owner, string queryName, string initialServers) =>
        new DnsCompareWindow(queryName, initialServers) { Owner = owner }.ShowDialog();

    private async void Query_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var name = NameInput.Text.Trim();
        if (name.Length == 0)
        {
            SummaryText.Text = "请填写要查询的名称。";
            NameInput.Focus();
            return;
        }
        var (servers, invalid) = DnsCompareService.ParseServers(ServersInput.Text);
        if (servers.Count == 0)
        {
            SummaryText.Text = invalid.Count > 0
                ? $"没有有效的 DNS 服务器地址：{string.Join("、", invalid.Take(3))}。"
                : "请至少填写一台 DNS 服务器。";
            ServersInput.Focus();
            return;
        }
        if (servers.Count > 8)
        {
            SummaryText.Text = "最多同时对比 8 台服务器，请精简列表。";
            return;
        }
        if (SourceSelection.SelectedAdapterName is not { } adapter)
        {
            SummaryText.Text = "请先在窗口顶部选择源网卡，再开始对比。";
            return;
        }

        var type = TypeInput.SelectedIndex == 1 ? DnsRecordType.AAAA : DnsRecordType.A;
        var timeout = TimeSpan.FromSeconds((TimeoutInput.SelectedIndex) switch
        {
            0 => 1,
            2 => 3,
            3 => 5,
            _ => 2,
        });

        SetBusy(true);
        SummaryText.Text = "正在查询…";
        try
        {
            var comparison = await DnsCompareService.CompareAsync(servers, name, type, adapter, timeout)
                .ConfigureAwait(true);
            ResultGrid.ItemsSource = comparison.Results.Select(r => new Row(
                r.Server,
                StatusText(r.Status),
                r.Addresses.Count > 0 ? string.Join("、", r.Addresses) : "—",
                r.ElapsedMs?.ToString() ?? "—",
                r.Detail)).ToList();

            var invalidNote = invalid.Count > 0 ? $"（忽略 {invalid.Count} 个无效地址）" : "";
            SummaryText.Text = comparison.Summary + invalidNote;
            SummaryText.Foreground = (System.Windows.Media.Brush)FindResource(
                comparison.Inconsistent ? "WarnInk" : "TextPrimary");
        }
        catch (Exception ex)
        {
            AppLog.Error("DNS 多服务器对比失败", ex);
            SummaryText.Text = $"无法完成对比：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static string StatusText(DnsQueryStatus status) => status switch
    {
        DnsQueryStatus.Success => "成功",
        DnsQueryStatus.NameError => "名称不存在",
        DnsQueryStatus.ServerError => "服务器返回错误",
        DnsQueryStatus.Timeout => "超时",
        DnsQueryStatus.TransportError => "无法连接",
        DnsQueryStatus.ProtocolError => "响应无效",
        _ => status.ToString(),
    };

    private void SetBusy(bool busy)
    {
        _busy = busy;
        QueryButton.IsEnabled = !busy;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
