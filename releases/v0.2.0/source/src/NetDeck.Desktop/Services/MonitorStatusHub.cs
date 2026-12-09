using NetDeck.Application;

namespace NetDeck.Desktop.Services;

/// <summary>一个监测目标在状态汇总中的快照。</summary>
public sealed record MonitorHubState(
    string Id, string Endpoint, MonitorState State, string StateLabel, int? RttMs, bool Running);

/// <summary>
/// 监测状态汇总：监测页把每个目标的当前状态登记到这里，首页与通知区域读取，
/// 不必让它们各自持有监测卡片的引用。所有方法都可在界面线程安全调用。
/// </summary>
public static class MonitorStatusHub
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, MonitorHubState> Items = new(StringComparer.Ordinal);

    public static event EventHandler? Changed;

    public static void Update(string id, string endpoint, MonitorStatus status, bool running)
    {
        MonitorHubState state;
        lock (Gate)
        {
            state = new MonitorHubState(id, endpoint, status.State, MonitorStats.Label(status.State),
                status.CurrentRttMs, running);
            if (Items.TryGetValue(id, out var old) && old == state) return;
            Items[id] = state;
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Remove(string id)
    {
        lock (Gate)
        {
            if (!Items.Remove(id)) return;
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static IReadOnlyList<MonitorHubState> Snapshot()
    {
        lock (Gate) return Items.Values.OrderBy(i => i.Endpoint, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static int RunningCount
    {
        get { lock (Gate) return Items.Values.Count(i => i.Running); }
    }

    /// <summary>通知区域提示文字（最多 63 个字符，超出会被系统截断）。</summary>
    public static string TrayText
    {
        get
        {
            var all = Snapshot();
            var running = all.Count(i => i.Running);
            if (running == 0) return "NetDeck｜没有运行中的监测";
            var interrupted = all.Count(i => i.Running && i.State == MonitorState.Interrupted);
            return interrupted > 0
                ? $"NetDeck｜{running} 个监测中，{interrupted} 个中断"
                : $"NetDeck｜{running} 个监测中";
        }
    }
}
