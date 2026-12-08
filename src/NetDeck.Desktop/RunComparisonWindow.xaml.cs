using System.Text;
using System.Windows;
using System.Windows.Media;
using NetDeck.Application;

namespace NetDeck.Desktop;

/// <summary>两次诊断结果的逐项对比窗口。</summary>
public partial class RunComparisonWindow : Window
{
    /// <summary>对比明细行（界面展示用；颜色随变化类型）。</summary>
    public sealed record Row(
        string Target,
        string Check,
        string KindText,
        string Before,
        string After,
        string Elapsed,
        string Note,
        Brush KindBrush,
        Brush KindSoftBrush)
    {
        public override string ToString() => $"{Target}，{Check}，{KindText}";
    }

    private readonly RunComparisonResult _result;
    private readonly List<Row> _rows;

    public RunComparisonWindow(RunComparisonResult result)
    {
        InitializeComponent();
        _result = result;
        _rows = result.Rows.Select(r => new Row(
            r.Target,
            r.Check,
            RunComparison.KindText(r.Kind),
            r.Before,
            r.After,
            ElapsedText(r.BeforeMs, r.AfterMs),
            r.Note,
            BrushFor(r.Kind, soft: false),
            BrushFor(r.Kind, soft: true))).ToList();
        ComparisonGrid.ItemsSource = _rows;

        RunsText.Text = $"较早：{Describe(result.BeforeRun)}　→　较新：{Describe(result.AfterRun)}";
        SetChip(ImprovedChip, ImprovedText, "改善", result.Count(ComparisonKind.Improved));
        SetChip(WorsenedChip, WorsenedText, "变差", result.Count(ComparisonKind.Worsened));
        SetChip(ChangedChip, ChangedText, "耗时变化", result.Count(ComparisonKind.Changed));
        SetChip(AddedChip, AddedText, "新增", result.Count(ComparisonKind.Added));
        SetChip(RemovedChip, RemovedText, "消失", result.Count(ComparisonKind.Removed));
        SetChip(SameChip, SameText, "相同", result.Count(ComparisonKind.Same));

        if (result.Count(ComparisonKind.Worsened) > 0)
            StatusText.Text = "存在变差的检查项，请展开查看说明并打开本次报告确认。";
        else if (result.Count(ComparisonKind.Improved) > 0)
            StatusText.Text = "结论较上次有所改善。";
        else
            StatusText.Text = result.Summary;

        ApplyFilter();
    }

    private static string Describe(NetDeck.Domain.DiagnosisRun run)
    {
        var time = run.StartUtc is { } start ? start.LocalDateTime.ToString("MM-dd HH:mm:ss") : "时间未知";
        return $"{time}　{run.RequestedTarget}";
    }

    private static string ElapsedText(int? before, int? after) => (before, after) switch
    {
        ({ } b, { } a) => $"{b} → {a} ms",
        ({ } b, null) => $"{b} ms → —",
        (null, { } a) => $"— → {a} ms",
        _ => "—",
    };

    private static Brush BrushFor(ComparisonKind kind, bool soft)
    {
        var key = kind switch
        {
            ComparisonKind.Improved => soft ? "PassSoftBackground" : "StatusPass",
            ComparisonKind.Worsened => soft ? "FailSoftBackground" : "StatusFail",
            ComparisonKind.Changed => soft ? "WarnSoftBackground" : "StatusWarning",
            _ => soft ? "NavActiveBackground" : "TextSecondary",
        };
        return System.Windows.Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    private static void SetChip(FrameworkElement chip, System.Windows.Controls.TextBlock text, string label, int count)
    {
        chip.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        text.Text = $"{label} {count}";
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (ComparisonGrid is null) return;
        var onlyChanged = OnlyChangedCheck.IsChecked == true;
        var shown = onlyChanged
            ? _rows.Where(r => r.KindText != RunComparison.KindText(ComparisonKind.Same)).ToList()
            : _rows;
        ComparisonGrid.ItemsSource = shown;
        CountText.Text = onlyChanged && shown.Count != _rows.Count
            ? $"显示 {shown.Count} 项，共 {_rows.Count} 项"
            : $"共 {_rows.Count} 项";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var rows = ComparisonGrid.ItemsSource as IEnumerable<Row> ?? _rows;
        var text = new StringBuilder();
        text.AppendLine("目标\t检查项\t变化\t上次\t本次\t耗时\t说明");
        foreach (var r in rows)
            text.AppendLine($"{r.Target}\t{r.Check}\t{r.KindText}\t{r.Before}\t{r.After}\t{r.Elapsed}\t{r.Note}");
        try
        {
            Clipboard.SetText(text.ToString());
            StatusText.Text = $"已复制 {rows.Count()} 项对比结果，可粘贴到 Excel 或邮件。";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            StatusText.Text = "无法访问剪贴板，请关闭占用剪贴板的程序后重试。";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
