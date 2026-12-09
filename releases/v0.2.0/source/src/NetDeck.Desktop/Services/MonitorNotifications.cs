using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NetDeck.Application;
using NetDeck.Domain;
using Forms = System.Windows.Forms;

namespace NetDeck.Desktop.Services;

internal sealed record MonitorAlert(DateTimeOffset Time, string Endpoint, MonitorAlertKind Kind)
{
    public string Title => Kind switch
    {
        MonitorAlertKind.Interrupted => "监测中断",
        MonitorAlertKind.LatencyElevated => "时延升高",
        _ => "监测已恢复",
    };

    public string TimeText => Time.ToLocalTime().ToString("HH:mm:ss");
    public override string ToString() => $"{TimeText}  {Title} · {Endpoint}";
}

/// <summary>通过 Windows 通知区域显示监测通知，合并短时间内的多次变化。</summary>
internal sealed class MonitorNotifications(Action openMonitor) : IDisposable
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(8);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private Forms.NotifyIcon? _tray;
    private MonitorAlert? _latest;
    private int _pending;
    private long? _lastShown;

    public void Enqueue(MonitorAlert alert)
    {
        _latest = alert;
        if (++_pending != 1) return;
        _timer.Tick += Flush;
        _timer.Start();
    }

    public void Reset()
    {
        _timer.Stop();
        _timer.Tick -= Flush;
        _latest = null;
        _pending = 0;
        _tray?.Dispose();
        _tray = null;
        _lastShown = null;
    }

    private void Flush(object? sender, EventArgs e)
    {
        if (_lastShown is { } last && Stopwatch.GetElapsedTime(last) < MinimumInterval) return;
        _timer.Stop();
        _timer.Tick -= Flush;
        var count = _pending;
        var latest = _latest!;
        _pending = 0;
        _latest = null;
        _lastShown = Stopwatch.GetTimestamp();

        try
        {
            if (_tray is null)
            {
                _tray = new Forms.NotifyIcon { Text = "NetDeck 监测通知", Icon = System.Drawing.SystemIcons.Information };
                _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) openMonitor(); };
                _tray.BalloonTipClicked += (_, _) => openMonitor();
                _tray.Visible = true;
            }
            var title = count == 1 ? latest.Title : $"{count} 条监测状态变化";
            var text = count == 1 ? latest.Endpoint : $"最近一条：{latest.Title} · {latest.Endpoint}";
            var icon = latest.Kind == MonitorAlertKind.Recovered ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning;
            _tray.ShowBalloonTip(6000, title, text, icon);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
        {
            AppLog.Warn($"无法显示 Windows 监测通知：{ex.Message}");
            Reset();
        }
    }

    public void Dispose() => Reset();
}
