namespace NetDeck.Application;

public enum MonitorAlertKind { Interrupted, LatencyElevated, Recovered }

/// <summary>每个目标只通知有意义的状态变化，等待、暂停、缺口和零星失败不改变上次告警状态。</summary>
public sealed class MonitorAlertTracker
{
    private MonitorAlertKind? _active;

    public MonitorAlertKind? Observe(MonitorState state)
    {
        if (state == MonitorState.Normal)
        {
            if (_active is null) return null;
            _active = null;
            return MonitorAlertKind.Recovered;
        }

        MonitorAlertKind? next = state switch
        {
            MonitorState.Interrupted => MonitorAlertKind.Interrupted,
            MonitorState.LatencyElevated => MonitorAlertKind.LatencyElevated,
            _ => null,
        };
        if (next is null || next == _active) return null;
        _active = next;
        return next;
    }
}
