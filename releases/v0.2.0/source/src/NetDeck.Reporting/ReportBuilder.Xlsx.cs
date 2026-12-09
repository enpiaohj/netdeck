using NetDeck.Domain;

namespace NetDeck.Reporting;

/// <summary>Excel（.xlsx）导出：按检查项提供可排序的结论、说明与下一步。</summary>
public static partial class ReportBuilder
{
    private static readonly string[] XlsxHeaders =
        ["开始时间", "任务", "目标", "检查项", "结论", "传输层", "协议层", "耗时（毫秒）", "结论说明", "状态", "错误码", "下一步"];

    private static readonly double[] XlsxWidths = [21, 16, 24, 26, 12, 12, 14, 10, 46, 10, 16, 46];

    /// <summary>单任务 Excel：首列为开始时间与任务，便于与其他导出的表格一致。</summary>
    public static byte[] BuildXlsx(DiagnosisRun run) => BuildSummaryXlsx([run]);

    /// <summary>多个任务合并的 Excel：一个工作表，全部检查项按任务顺序排列。</summary>
    public static byte[] BuildSummaryXlsx(IReadOnlyList<DiagnosisRun> runs)
    {
        var rows = new List<IReadOnlyList<XlsxCell>>();
        foreach (var run in runs)
        {
            foreach (var p in run.Probes)
            {
                var verdict = ConclusionEvaluator.Evaluate(p);
                rows.Add([
                    new XlsxCell(StartText(run)),
                    new XlsxCell(TaskName(run)),
                    new XlsxCell(p.Parameters.RequestedTarget),
                    new XlsxCell(DisplayText.ProbeTitle(p)),
                    new XlsxCell(ReportLabel(p, verdict.Level)),
                    new XlsxCell(DisplayText.Transport(p.Transport)),
                    new XlsxCell(DisplayText.Protocol(p)),
                    new XlsxCell(p.Elapsed is { } e ? ((int)e.TotalMilliseconds).ToString() : "", Numeric: true),
                    new XlsxCell(CheckNote(p, verdict)),
                    new XlsxCell(DisplayText.ProbeState(p.State)),
                    new XlsxCell(p.ErrorCode ?? ""),
                    new XlsxCell(NeedsCheckAction(p, verdict.Level) ? ResultGrading.NextStep(p) : ""),
                ]);
            }
        }

        return XlsxWriter.Build(new XlsxSheet("检查项", XlsxHeaders, rows, XlsxWidths));
    }
}
