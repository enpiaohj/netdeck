using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NetDeck.Application;
using NetDeck.Domain;

namespace NetDeck.Desktop.Controls;

/// <summary>矩阵中的一格。Grade 为 null 表示尚未完成（等待中 / 检测中）。</summary>
public sealed record MatrixCell(ResultGrade? Grade, bool Running, string Label, string Sub, string Name)
{
    /// <summary>该组合不在测试范围内（如 host:port 只测一个端口）：留空显示。</summary>
    public bool Absent { get; init; }

    /// <summary>与上次同范围测试相比的变化（仅在打开“与上次对比”时设置）。</summary>
    public ResultChange Change { get; init; }
}

/// <summary>一行的整行错误（如名称无法解析）：整行显示原因，不再显示一排相同的失败格；ActionLabel 提供行内快捷动作。</summary>
public sealed record MatrixRowError(string Message, string? ActionLabel = null);

/// <summary>
/// 结果矩阵：行标题与列标题固定，正文滚动；可用为淡绿、可连接为淡蓝、异常为实心色块、未确认为灰色虚线。
/// 整个矩阵只占一个 Tab 停靠点，方向键在格子间移动，选中格变化时触发 <see cref="SelectionChanged"/>。
/// 颜色全部以资源引用设置，切换主题时自动更新。
/// </summary>
public sealed class ResultMatrix : Grid
{
    public const double CellHeight = 40;
    private const double Gap = 4;

    private readonly ScrollViewer _headerScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Focusable = false,
    };
    private readonly ScrollViewer _rowScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        Focusable = false,
    };
    private readonly ScrollViewer _bodyScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Focusable = false,
    };
    private readonly Grid _header = new();
    private readonly StackPanel _rowHeaders = new();
    private readonly Grid _body = new();
    private readonly TextBlock _corner = new();

    private Border[,] _cells = new Border[0, 0];
    private int _rows, _cols;
    private double _colWidth = 82;
    private Func<int, int, MatrixCell>? _cellAt;
    private Func<int, MatrixRowError?>? _rowError;

    public int SelectedRow { get; private set; } = -1;
    public int SelectedColumn { get; private set; } = -1;

    public event EventHandler? SelectionChanged;

    /// <summary>整行错误行内的快捷动作被点击（参数为行号）。仅在非转置、行为主机时触发。</summary>
    public event EventHandler<int>? RowErrorAction;

    public ResultMatrix()
    {
        Focusable = true;
        FocusVisualStyle = null;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        AutomationProperties.SetName(this, "结果矩阵");
        _bodyScroll.SetResourceReference(StyleProperty, "PageScrollViewerStyle");
        _headerScroll.SetResourceReference(StyleProperty, "PageScrollViewerStyle");
        _rowScroll.SetResourceReference(StyleProperty, "PageScrollViewerStyle");

        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());

        _corner.FontSize = 12;
        _corner.VerticalAlignment = VerticalAlignment.Bottom;
        _corner.Margin = new Thickness(2, 0, 12, 10);
        _corner.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        Children.Add(_corner);

        _headerScroll.Content = _header;
        SetColumn(_headerScroll, 1);
        Children.Add(_headerScroll);

        _rowScroll.Content = _rowHeaders;
        SetRow(_rowScroll, 1);
        Children.Add(_rowScroll);

        _bodyScroll.Content = _body;
        SetRow(_bodyScroll, 1);
        SetColumn(_bodyScroll, 1);
        Children.Add(_bodyScroll);

        _bodyScroll.ScrollChanged += (_, e) =>
        {
            // 表头和行名使用与正文相同的视口边界，避免滚到底时滚动偏移被各自限制。
            _headerScroll.Margin = new Thickness(0, 0, Math.Max(0, _bodyScroll.ActualWidth - e.ViewportWidth), 0);
            _rowScroll.Margin = new Thickness(0, 0, 0, Math.Max(0, _bodyScroll.ActualHeight - e.ViewportHeight));
            _headerScroll.ScrollToHorizontalOffset(e.HorizontalOffset);
            _rowScroll.ScrollToVerticalOffset(e.VerticalOffset);
            SnapToColumns(e);
        };
        SizeChanged += (_, _) => UpdateViewportWidth();
        // 行标题区域的滚轮也滚动正文
        _rowScroll.PreviewMouseWheel += (_, e) =>
        {
            _bodyScroll.ScrollToVerticalOffset(_bodyScroll.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        };
    }

    /// <summary>
    /// 列放不下时，把可视宽度取整为整列，避免右侧露出被截断的半列；放得下时占满可用宽度。
    /// </summary>
    private int _visibleCols;

    private void SetViewportWidth(double width, HorizontalAlignment alignment)
    {
        foreach (var scroll in new[] { _bodyScroll, _headerScroll })
        {
            scroll.Width = width;
            scroll.HorizontalAlignment = alignment;
        }
    }

    /// <summary>滚动停在整列边界上：滚动条宽度随纵向滚动条出现与否变化，需补偿后可视区才是整列。</summary>
    private void SnapToColumns(ScrollChangedEventArgs e)
    {
        if (_visibleCols <= 0 || _colWidth <= 0) return;
        var want = _visibleCols * _colWidth + Math.Max(0, _bodyScroll.ActualWidth - e.ViewportWidth);
        if (Math.Abs(_bodyScroll.Width - want) > 0.5) SetViewportWidth(want, HorizontalAlignment.Left);
        var snapped = Math.Round(e.HorizontalOffset / _colWidth) * _colWidth;
        if (Math.Abs(snapped - e.HorizontalOffset) > 0.5 && snapped <= _bodyScroll.ScrollableWidth + 0.5)
            _bodyScroll.ScrollToHorizontalOffset(snapped);
    }

    private void UpdateViewportWidth()
    {
        var available = ActualWidth - ColumnDefinitions[0].ActualWidth;
        if (_cols > 0 && available > 0 && _cols * _colWidth > available)
        {
            var bar = SystemParameters.VerticalScrollBarWidth;
            _visibleCols = (int)Math.Max(1, Math.Floor((available - bar) / _colWidth));
            SetViewportWidth(_visibleCols * _colWidth + bar, HorizontalAlignment.Left);
        }
        else
        {
            _visibleCols = 0;
            SetViewportWidth(double.NaN, HorizontalAlignment.Stretch);
        }
    }

    /// <summary>
    /// 重建矩阵。rowTitles / columnTitles 为（主标题，副标题）；groups 为列分组（标题，起始列，列数），可为空。
    /// </summary>
    public void Build(
        string corner,
        IReadOnlyList<(string Title, string Sub)> rowTitles,
        IReadOnlyList<(string Title, string Sub)> columnTitles,
        IReadOnlyList<(string Title, int Start, int Count)> groups,
        Func<int, int, MatrixCell> cellAt,
        Func<int, MatrixRowError?> rowError,
        double columnWidth)
    {
        _rows = rowTitles.Count;
        _cols = columnTitles.Count;
        _cellAt = cellAt;
        _rowError = rowError;
        _colWidth = columnWidth;
        _corner.Text = corner;

        // 列标题：可选分组行 + 端口行
        _header.Children.Clear();
        _header.ColumnDefinitions.Clear();
        _header.RowDefinitions.Clear();
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var c = 0; c < _cols; c++)
            _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_colWidth) });
        foreach (var (title, start, count) in groups)
        {
            var g = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 2),
                Margin = new Thickness(Gap / 2, 0, Gap / 2, 4),
                Child = new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 3) },
            };
            g.SetResourceReference(Border.BorderBrushProperty, "BorderLight");
            ((TextBlock)g.Child).SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
            SetColumn(g, start);
            SetColumnSpan(g, count);
            _header.Children.Add(g);
        }
        for (var c = 0; c < _cols; c++)
        {
            var (title, sub) = columnTitles[c];
            var panel = new StackPanel { Margin = new Thickness(Gap / 2, 0, Gap / 2, 8), ToolTip = sub.Length > 0 ? $"{title} {sub}" : title };
            var t1 = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            t1.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            var t2 = new TextBlock { Text = sub, FontSize = 11, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            t2.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
            panel.Children.Add(t1);
            panel.Children.Add(t2);
            SetRow(panel, 1);
            SetColumn(panel, c);
            _header.Children.Add(panel);
        }

        // 行标题宽度按最长标题估算
        var longest = rowTitles.Count == 0 ? 0 : rowTitles.Max(r => Math.Max(Estimate(r.Title, 13), Estimate(r.Sub, 11)));
        var rowHeaderWidth = Math.Clamp(longest + 20, 96, 240);
        _rowHeaders.Children.Clear();
        _rowHeaders.Width = rowHeaderWidth;
        foreach (var (title, sub) in rowTitles)
        {
            var panel = new StackPanel { Height = CellHeight + Gap, VerticalAlignment = VerticalAlignment.Center, ToolTip = title };
            var inner = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 12, 0) };
            var t1 = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            t1.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            inner.Children.Add(t1);
            if (sub.Length > 0)
            {
                var t2 = new TextBlock { Text = sub, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                t2.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
                inner.Children.Add(t2);
            }
            var holder = new Grid { Height = CellHeight + Gap };
            holder.Children.Add(inner);
            _rowHeaders.Children.Add(holder);
        }

        // 正文
        _body.Children.Clear();
        _body.ColumnDefinitions.Clear();
        _body.RowDefinitions.Clear();
        for (var c = 0; c < _cols; c++)
            _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_colWidth) });
        for (var r = 0; r < _rows; r++)
            _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CellHeight + Gap) });
        _cells = new Border[_rows, _cols];
        for (var r = 0; r < _rows; r++) RefreshRow(r);

        if (SelectedRow >= _rows || SelectedColumn >= _cols) { SelectedRow = -1; SelectedColumn = -1; }
        UpdateSelectionVisual();
        UpdateViewportWidth();
    }

    private static double Estimate(string text, double size) =>
        text.Sum(ch => ch > 0x2E80 ? size : size * 0.58);

    /// <summary>刷新一行（含整行错误的合并显示）。</summary>
    public void RefreshRow(int r)
    {
        if (_cellAt is null || r < 0 || r >= _rows) return;
        foreach (var old in _body.Children.OfType<FrameworkElement>().Where(e => GetRow(e) == r).ToList())
            _body.Children.Remove(old);

        if (_rowError?.Invoke(r) is { } error)
        {
            var text = new TextBlock
            {
                Text = error.Message,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = error.Message,
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(text);
            if (error.ActionLabel is { } actionLabel)
            {
                var action = new Button
                {
                    Content = actionLabel,
                    Style = (Style)System.Windows.Application.Current.FindResource("CompactButtonStyle"),
                    Margin = new Thickness(10, 3, 0, 3),
                    VerticalAlignment = VerticalAlignment.Center,
                    FocusVisualStyle = null,
                };
                AutomationProperties.SetName(action, actionLabel);
                ToolTipService.SetToolTip(action, actionLabel);
                var rowIndex = r;
                action.Click += (_, _) => RowErrorAction?.Invoke(this, rowIndex);
                panel.Children.Add(action);
            }
            var bar = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(4, 0, 0, 0),
                Margin = new Thickness(Gap / 2),
                Padding = new Thickness(12, 0, 12, 0),
                Child = panel,
            };
            bar.SetResourceReference(Border.BackgroundProperty, "FailSoftBackground");
            bar.SetResourceReference(Border.BorderBrushProperty, "StatusFail");
            text.SetResourceReference(TextBlock.ForegroundProperty, "FailInk");
            AutomationProperties.SetName(bar, error.Message);
            bar.MouseLeftButtonDown += (_, _) => Select(r, 0);
            SetRow(bar, r);
            SetColumnSpan(bar, Math.Max(1, _cols));
            _body.Children.Add(bar);
            for (var c = 0; c < _cols; c++) _cells[r, c] = bar;
            UpdateSelectionVisual();
            return;
        }

        for (var c = 0; c < _cols; c++)
        {
            var cell = BuildCell(_cellAt(r, c));
            var (row, col) = (r, c);
            cell.MouseLeftButtonDown += (_, e) => { Select(row, col); Focus(); e.Handled = true; };
            SetRow(cell, r);
            SetColumn(cell, c);
            _body.Children.Add(cell);
            _cells[r, c] = cell;
        }
        UpdateSelectionVisual();
    }

    /// <summary>刷新一格；所在行是整行错误时刷新整行。</summary>
    public void RefreshCell(int r, int c)
    {
        if (_cellAt is null || r < 0 || r >= _rows || c < 0 || c >= _cols) return;
        if (_rowError?.Invoke(r) is not null || _cells[r, c] is not { Child: Grid })
        {
            RefreshRow(r);
            return;
        }
        _body.Children.Remove(_cells[r, c]);
        var cell = BuildCell(_cellAt(r, c));
        cell.MouseLeftButtonDown += (_, e) => { Select(r, c); Focus(); e.Handled = true; };
        SetRow(cell, r);
        SetColumn(cell, c);
        _body.Children.Add(cell);
        _cells[r, c] = cell;
        UpdateSelectionVisual();
    }

    /// <summary>外层为选中框，内层为色块。</summary>
    private static Border BuildCell(MatrixCell data)
    {
        var shape = new Rectangle { RadiusX = 6, RadiusY = 6, StrokeThickness = 1 };
        var label = new TextBlock { Text = data.Label, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var sub = new TextBlock { Text = data.Sub, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85 };
        string fill, stroke, ink;
        var weight = FontWeights.Normal;
        switch (data.Absent ? (ResultGrade?)null : data.Grade)
        {
            case null when data.Absent:
                fill = "CardBackground"; stroke = "CardBackground"; ink = "TextPlaceholder";
                break;
            // 可用：淡绿底，表示应用协议已验证；
            // 可连接：淡蓝底，表示只确认到传输层，与“失败”明显区分。
            case ResultGrade.Usable: fill = "PassSoftBackground"; stroke = "StatusPass"; ink = "PassInk"; weight = FontWeights.SemiBold; break;
            case ResultGrade.Connectable: fill = "NavActiveBackground"; stroke = "PrimaryBrush"; ink = "PrimaryBrush"; break;
            case ResultGrade.Warning: fill = "StatusWarning"; stroke = "StatusWarning"; ink = "OnWarningBrush"; weight = FontWeights.SemiBold; break;
            case ResultGrade.Fail: fill = "StatusFail"; stroke = "StatusFail"; ink = "OnFailBrush"; weight = FontWeights.SemiBold; break;
            case ResultGrade.Unconfirmed:
                fill = "SubtleBackground"; stroke = "BorderStrong"; ink = "TextSecondary";
                shape.StrokeDashArray = [3, 2];
                break;
            case ResultGrade.NotChecked: fill = "HatchBrush"; stroke = "BorderLight"; ink = "TextTertiary"; break;
            default:
                fill = data.Running ? "NavActiveBackground" : "CardBackground";
                stroke = data.Running ? "PrimaryBrush" : "BorderInput";
                ink = data.Running ? "PrimaryBrush" : "TextTertiary";
                shape.StrokeDashArray = [1, 2];
                break;
        }
        shape.SetResourceReference(Shape.FillProperty, fill);
        shape.SetResourceReference(Shape.StrokeProperty, stroke);
        label.SetResourceReference(TextBlock.ForegroundProperty, ink);
        sub.SetResourceReference(TextBlock.ForegroundProperty, ink);
        label.FontWeight = weight;

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
        text.Children.Add(label);
        if (data.Sub.Length > 0) text.Children.Add(sub);
        // 行高包含外边距、选中框和内边距，内容在剩余空间内拉伸。
        var inner = new Grid();
        inner.Children.Add(shape);
        inner.Children.Add(text);
        if (data.Change != ResultChange.None)
        {
            // 右上角小箭头：↑ 比上次改善，↓ 比上次变差
            var improved = data.Change == ResultChange.Improved;
            var mark = new TextBlock
            {
                Text = improved ? "↑" : "↓",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 7, 0),
                ToolTip = improved ? "比上次改善" : "比上次变差",
            };
            mark.SetResourceReference(TextBlock.ForegroundProperty, ink);
            AutomationProperties.SetName(mark, improved ? "比上次改善" : "比上次变差");
            inner.Children.Add(mark);
        }

        var outer = new Border
        {
            Margin = new Thickness(Gap / 2),
            Padding = new Thickness(1),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Child = inner,
            Cursor = data.Absent ? Cursors.Arrow : Cursors.Hand,
        };
        var description = data.Change switch
        {
            ResultChange.Improved => data.Name + "；比上次改善",
            ResultChange.Degraded => data.Name + "；比上次变差",
            _ => data.Name,
        };
        AutomationProperties.SetName(outer, description);
        outer.ToolTip = description;
        return outer;
    }

    public void Select(int r, int c)
    {
        if (r < 0 || r >= _rows || c < 0 || c >= _cols) return;
        if (r == SelectedRow && c == SelectedColumn) return;
        SelectedRow = r;
        SelectedColumn = c;
        UpdateSelectionVisual();
        _cells[r, c]?.BringIntoView();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        SelectedRow = -1;
        SelectedColumn = -1;
        UpdateSelectionVisual();
    }

    private void UpdateSelectionVisual()
    {
        for (var r = 0; r < _rows; r++)
            for (var c = 0; c < _cols; c++)
            {
                if (_cells[r, c] is not { Child: Grid } cell) continue;
                if (r == SelectedRow && c == SelectedColumn)
                    cell.SetResourceReference(Border.BorderBrushProperty, "PrimaryBrush");
                else
                    cell.BorderBrush = Brushes.Transparent;
            }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_rows == 0 || _cols == 0) return;
        var (r, c) = SelectedRow < 0 ? (0, 0) : (SelectedRow, SelectedColumn);
        var start = SelectedRow < 0;
        switch (e.Key)
        {
            case Key.Left: c = Math.Max(0, c - 1); break;
            case Key.Right: c = Math.Min(_cols - 1, c + (start ? 0 : 1)); break;
            case Key.Up: r = Math.Max(0, r - 1); break;
            case Key.Down: r = Math.Min(_rows - 1, r + (start ? 0 : 1)); break;
            case Key.Home: c = 0; break;
            case Key.End: c = _cols - 1; break;
            default: return;
        }
        Select(r, c);
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (SelectedRow < 0 && _rows > 0 && _cols > 0) Select(0, 0);
    }
}
