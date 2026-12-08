using NetDeck.Application;

namespace NetDeck.Desktop.Pages;

/// <summary>跨页面导航请求（由 MainWindow 订阅）。页面 Setup 时读取 Pending* 参数。</summary>
public static class NavigationState
{
    public static event Action<string>? RequestNavigation;

    public static string? PendingQuickTestTarget { get; set; }

    /// <summary>快速测试页待选中的测试类型（tcpudp / dns / http / ping / ntp）。</summary>
    public static string? PendingQuickTestTab { get; set; }

    /// <summary>快速测试页待带入的端口（仅 TCP / UDP 测试使用）。</summary>
    public static int? PendingQuickTestPort { get; set; }

    /// <summary>导航时带入 DNS 配置；空字符串表示主动恢复默认解析。</summary>
    public static string? PendingQuickTestDnsServer { get; set; }

    /// <summary>快速测试页带入参数后立即开始（首页万能输入框、命令面板）。</summary>
    public static bool PendingQuickTestAutoRun { get; set; }

    /// <summary>历史页"重跑"请求（场景模板 ID + 目标）。</summary>
    public static (string ScenarioId, string Target, string? DnsServer)? PendingScenarioRun { get; set; }

    /// <summary>场景页待选中并运行的模板（命令面板“场景 名称”）。</summary>
    public static (string TemplateId, string Target)? PendingScenarioTemplate { get; set; }

    /// <summary>场景页按名称检索并选中模板（首页“场景 关键词”）。</summary>
    public static string? PendingScenarioSearch { get; set; }

    /// <summary>端口测试页待带入并立即运行的目标（命令面板输入 host 或 host:port）。</summary>
    public static string? PendingPortTestTarget { get; set; }

    /// <summary>记录页“重新运行”端口测试：主机列表与端口列表（端口包文本格式）。</summary>
    public static (string Hosts, string Ports, string? DnsServer)? PendingPortTestRerun { get; set; }

    /// <summary>记录页“重新运行”源地址对比：主机列表与端口列表。</summary>
    public static (string Hosts, string Ports)? PendingSourceCompareRerun { get; set; }

    /// <summary>首页或命令面板选择常用任务后，由对应测试页带入并运行。</summary>
    public static SavedTask? PendingSavedTask { get; set; }

    public static void Raise(string key) => RequestNavigation?.Invoke(key);
}
