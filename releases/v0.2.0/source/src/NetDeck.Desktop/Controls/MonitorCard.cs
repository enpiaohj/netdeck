using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NetDeck.Application;
using NetDeck.Domain;

namespace NetDeck.Desktop.Controls;

/// <summary>
/// 一个监测目标的卡片：状态、当前时延、基线、连通率（注明采样次数）与时延曲线。
/// 曲线纵轴按本卡片数据独立缩放，并在左上角标出范围，避免并排比较时误读。
/// </summary>
public sealed class MonitorCard : Border
{
    private const int MaxPoints = 90;
    private const double ChartHeight = 112;

    private readonly TextBlock _stateText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _stateDot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _current = Metric();
    private readonly TextBlock _baseline = Metric();
    private readonly TextBlock _rate = Metric();
    private readonly TextBlock _rateSub = Caption();
    private readonly TextBlock _footer = Caption();
    private readonly Canvas _chart = new() { Height = ChartHeight, ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Button _toggle;
    private readonly TextBlock _toggleGlyph = new() { FontSize = 13 };
    private int _hover = -1;

    public ContinuousMonitor Monitor { get; }

    public string Source { get; }

    public event EventHandler? RemoveRequested;
    public event EventHandler? ToggleRequested;

    public MonitorCard(ContinuousMonitor monitor, string sourceLabel)
    {
        Monitor = monitor;
        Source = sourceLabel;
        Style = (Style)System.Windows.Application.Current.FindResource("CardStyle");
        Margin = new Thickness(0, 0, 12, 12);
        BorderThickness = new Thickness(1);

        var root = new StackPanel();

        // 第一行：状态 + 操作
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        _toggleGlyph.SetResourceReference(TextBlock.StyleProperty, "IconTextStyle");
        _toggle = IconButton(_toggleGlyph, "");
        _toggle.Click += (_, _) => ToggleRequested?.Invoke(this, EventArgs.Empty);
        var removeGlyph = new TextBlock { Text = "", FontSize = 13 };
        removeGlyph.SetResourceReference(TextBlock.StyleProperty, "IconTextStyle");
        var remove = IconButton(removeGlyph, "移除此监测目标");
        remove.Click += (_, _) => RemoveRequested?.Invoke(this, EventArgs.Empty);
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(_toggle, Dock.Right);
        top.Children.Add(remove);
        top.Children.Add(_toggle);
        var state = new StackPanel { Orientation = Orientation.Horizontal };
        state.Children.Add(_stateDot);
        state.Children.Add(_stateText);
        top.Children.Add(state);
        root.Children.Add(top);

        var def = monitor.Definition;
        var title = new TextBlock { Text = def.Endpoint, FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        root.Children.Add(title);
        var sub = Caption();
        sub.Text = $"TCP 连接 · 每 {FormatInterval(def.IntervalSeconds)} · 源网卡 {sourceLabel}";
        sub.Margin = new Thickness(0, 2, 0, 12);
        root.Children.Add(sub);

        // 指标
        var metrics = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        for (var i = 0; i < 3; i++) metrics.ColumnDefinitions.Add(new ColumnDefinition());
        metrics.Children.Add(MetricBlock("当前时延", _current, null, 0));
        metrics.Children.Add(MetricBlock("基线（中位数）", _baseline, null, 1));
        metrics.Children.Add(MetricBlock("连通率", _rate, _rateSub, 2));
        root.Children.Add(metrics);

        _chart.SizeChanged += (_, _) => DrawChart();
        _chart.MouseMove += Chart_MouseMove;
        _chart.MouseLeave += (_, _) => { _hover = -1; DrawChart(); };
        ToolTipService.SetInitialShowDelay(_chart, 0);
        root.Children.Add(_chart);

        _footer.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(_footer);

        Child = root;
        AutomationProperties.SetName(this, $"监测 {def.Endpoint}");
        Refresh();
    }

    private static string FormatInterval(int seconds) => seconds % 60 == 0 ? $"{seconds / 60} 分钟" : $"{seconds} 秒";

    private static TextBlock Metric()
    {
        var t = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return t;
    }

    private static TextBlock Caption()
    {
        var t = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        return t;
    }

    private static StackPanel MetricBlock(string label, TextBlock value, TextBlock? sub, int column)
    {
        var p = new StackPanel();
        var l = Caption();
        l.Text = label;
        l.FontSize = 12;
        p.Children.Add(l);
        p.Children.Add(value);
        if (sub is not null) p.Children.Add(sub);
        Grid.SetColumn(p, column);
        return p;
    }

    private static Button IconButton(TextBlock glyph, string name)
    {
        var b = new Button { Content = glyph, ToolTip = name.Length > 0 ? name : null, Margin = new Thickness(4, 0, 0, 0) };
        b.SetResourceReference(StyleProperty, "NavIconButtonStyle");
        if (name.Length > 0) AutomationProperties.SetName(b, name);
        return b;
    }

    /// <summary>按最新样本刷新指标与曲线（须在界面线程调用）。</summary>
    public void Refresh()
    {
        var samples = Monitor.Samples;
        var status = Monitor.CurrentStatus;
        _stateText.Text = MonitorStats.Label(status.State);
        var (ink, dot, accent) = status.State switch
        {
            MonitorState.Normal => ("PassInk", "StatusPass", null),
            MonitorState.LatencyElevated => ("WarnInk", "StatusWarning", "StatusWarning"),
            MonitorState.Interrupted => ("FailInk", "StatusFail", "StatusFail"),
            MonitorState.RecentFailure => ("WarnInk", "StatusWarning", null),
            _ => ("TextTertiary", "BorderStrong", (string?)null),
        };
        _stateText.SetResourceReference(TextBlock.ForegroundProperty, ink);
        _stateDot.SetResourceReference(Shape.FillProperty, dot);
        // 只有异常状态才有强调边框；正常项不着色
        SetResourceReference(BorderBrushProperty, accent ?? "BorderLight");
        BorderThickness = accent is null ? new Thickness(1) : new Thickness(4, 1, 1, 1);

        _current.Text = status.CurrentRttMs is { } c ? $"{c} ms" : "—";
        _baseline.Text = status.BaselineMs is { } b ? $"{b} ms" : "采样不足";
        _baseline.FontSize = status.BaselineMs is null ? 14 : 20;
        _rate.Text = status.SuccessRate is { } r ? $"{r * 100:0.#}%" : "—";
        _rateSub.Text = $"{status.Samples} 次采样" + (status.Gaps > 0 ? $"，缺口 {status.Gaps} 次不计入" : "");

        var last = samples.LastOrDefault(s => !MonitorStats.IsGap(s));
        _footer.Text = samples.LastOrDefault() is { } latest && MonitorStats.IsGap(latest)
            ? latest.Note
            : (last is null ? "尚无采样" : $"最近采样 {last.TimeUtc.ToLocalTime():HH:mm:ss}")
                + $"　·　成功 {status.Successes} / 未成功 {status.Samples - status.Successes}";
        _footer.ToolTip = _footer.Text;

        _toggleGlyph.Text = Monitor.IsRunning ? "" : "";
        var toggleName = Monitor.IsRunning ? "暂停监测" : "继续监测";
        _toggle.ToolTip = toggleName;
        AutomationProperties.SetName(_toggle, toggleName);
        AutomationProperties.SetHelpText(this, $"{_stateText.Text}，当前时延 {_current.Text}，连通率 {_rate.Text}");
        DrawChart();
    }

    private IReadOnlyList<MonitorSample> Window()
    {
        var samples = Monitor.Samples;
        return samples.Count <= MaxPoints ? samples : samples.Skip(samples.Count - MaxPoints).ToList();
    }

    private static double NiceCeiling(double v)
    {
        if (v <= 5) return 5;
        var exp = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (var m in new[] { 1, 2, 2.5, 5, 10 })
            if (m * exp >= v) return m * exp;
        return 10 * exp;
    }

    private void DrawChart()
    {
        _chart.Children.Clear();
        var w = _chart.ActualWidth;
        if (w <= 0) return;
        var samples = Window();
        var baseline = MonitorStats.Baseline(Monitor.Samples);
        const double plotTop = 16, plotBottom = ChartHeight - 12;
        var maxRtt = samples.Where(s => s.RttMs is not null && MonitorStats.IsSuccess(s)).Select(s => (double)s.RttMs!.Value).DefaultIfEmpty(0).Max();
        var top = NiceCeiling(Math.Max(maxRtt, baseline ?? 0) * 1.15);

        // 网格：顶线与底线
        AddLine(0, plotTop, w, plotTop, "GridLineBrush", 1);
        AddLine(0, plotBottom, w, plotBottom, "BorderLight", 1);
        var axis = Caption();
        axis.Text = $"0–{top:0.##} ms";
        Canvas.SetLeft(axis, 0);
        Canvas.SetTop(axis, 0);
        _chart.Children.Add(axis);

        if (samples.Count == 0)
        {
            var empty = Caption();
            empty.Text = Monitor.IsRunning ? "等待首次采样…" : "无采样";
            empty.FontSize = 12;
            Canvas.SetLeft(empty, w / 2 - 36);
            Canvas.SetTop(empty, ChartHeight / 2 - 8);
            _chart.Children.Add(empty);
            return;
        }

        double step = w / MaxPoints;
        double X(int i) => w - (samples.Count - i - 0.5) * step;
        double Y(double rtt) => plotBottom - (plotBottom - plotTop) * Math.Min(rtt, top) / top;

        // 采样缺口：浅色斜纹带；未成功：底部色块
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (MonitorStats.IsGap(s))
            {
                var band = new Rectangle { Width = Math.Max(2, step), Height = plotBottom - plotTop };
                band.SetResourceReference(Shape.FillProperty, "HatchBrush");
                Canvas.SetLeft(band, X(i) - step / 2);
                Canvas.SetTop(band, plotTop);
                _chart.Children.Add(band);
            }
            else if (!MonitorStats.IsSuccess(s))
            {
                var mark = new Rectangle { Width = Math.Max(3, step - 1), Height = 8, RadiusX = 1.5, RadiusY = 1.5 };
                mark.SetResourceReference(Shape.FillProperty, s.Level == ConclusionLevel.Fail ? "StatusFail" : "StatusUnconfirmed");
                Canvas.SetLeft(mark, X(i) - mark.Width / 2);
                Canvas.SetTop(mark, plotBottom - 8);
                _chart.Children.Add(mark);
            }
        }

        if (baseline is { } b)
        {
            var line = AddLine(0, Y(b), w, Y(b), "TextTertiary", 1);
            line.StrokeDashArray = [4, 3];
            var label = Caption();
            label.Text = $"基线 {b} ms";
            Canvas.SetRight(label, 0);
            Canvas.SetTop(label, 0);
            _chart.Children.Add(label);
        }

        // 时延曲线：未成功或缺口处断开
        var points = new PointCollection();
        void Flush()
        {
            if (points.Count == 0) return;
            if (points.Count == 1)
            {
                var dot = new Ellipse { Width = 4, Height = 4 };
                dot.SetResourceReference(Shape.FillProperty, "PrimaryBrush");
                Canvas.SetLeft(dot, points[0].X - 2);
                Canvas.SetTop(dot, points[0].Y - 2);
                _chart.Children.Add(dot);
            }
            else
            {
                var poly = new Polyline { Points = points, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
                poly.SetResourceReference(Shape.StrokeProperty, "PrimaryBrush");
                _chart.Children.Add(poly);
            }
            points = [];
        }
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (MonitorStats.IsSuccess(s) && s.RttMs is { } rtt) points.Add(new Point(X(i), Y(rtt)));
            else Flush();
        }
        Flush();

        // 悬停：竖线 + 点 + 提示
        if (_hover >= 0 && _hover < samples.Count)
        {
            var s = samples[_hover];
            var x = X(_hover);
            AddLine(x, plotTop, x, plotBottom, "BorderStrong", 1);
            if (MonitorStats.IsSuccess(s) && s.RttMs is { } rtt)
            {
                var dot = new Ellipse { Width = 9, Height = 9, StrokeThickness = 2 };
                dot.SetResourceReference(Shape.FillProperty, "PrimaryBrush");
                dot.SetResourceReference(Shape.StrokeProperty, "CardBackground");
                Canvas.SetLeft(dot, x - 4.5);
                Canvas.SetTop(dot, Y(rtt) - 4.5);
                _chart.Children.Add(dot);
            }
        }
    }

    private Line AddLine(double x1, double y1, double x2, double y2, string brush, double thickness)
    {
        var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, StrokeThickness = thickness, SnapsToDevicePixels = true };
        line.SetResourceReference(Shape.StrokeProperty, brush);
        _chart.Children.Add(line);
        return line;
    }

    private void Chart_MouseMove(object sender, MouseEventArgs e)
    {
        var samples = Window();
        var w = _chart.ActualWidth;
        if (samples.Count == 0 || w <= 0) return;
        var step = w / MaxPoints;
        var x = e.GetPosition(_chart).X;
        var index = (int)Math.Round(samples.Count - 0.5 - (w - x) / step);
        index = Math.Clamp(index, 0, samples.Count - 1);
        if (index == _hover) return;
        _hover = index;
        var s = samples[index];
        var text = $"{s.TimeUtc.ToLocalTime():HH:mm:ss}　" + (MonitorStats.IsGap(s)
            ? "采样缺口（不计入）"
            : MonitorStats.IsSuccess(s) ? $"连接成功　{s.RttMs} ms" : $"{UiText.Level(s.Level)}　{TransportNote(s.Note)}");
        _chart.ToolTip = text;
        DrawChart();
    }

    /// <summary>采样说明中的传输层结果名称转为中文。</summary>
    private static string TransportNote(string note) =>
        Enum.TryParse<TransportOutcome>(note, out var t) ? UiText.Transport(t) : note;
}
