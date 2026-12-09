using System.Text;
using NetDeck.Domain;
using NetDeck.Reporting;

namespace NetDeck.Application;

/// <summary>一次汇总导出的结果。</summary>
/// <param name="Directory">报告所在文件夹。</param>
/// <param name="Files">生成的全部文件（HTML、JSON、CSV、Excel）。</param>
/// <param name="HtmlPath">可直接打开阅读的 HTML 报告。</param>
public sealed record ExportedSet(string Directory, IReadOnlyList<string> Files, string HtmlPath);

/// <summary>报告导出服务：写入报告文件并登记为产物（设计文档第 9 节）。</summary>
public sealed class ReportExportService
{

    /// <summary>
    /// 导出 HTML/JSON/CSV/Excel 四件套到“报告根目录\日期_时间_目标_协议端口\”，文件与文件夹同名，
    /// 返回产物清单。同名文件夹已存在时追加序号，不覆盖已有报告。
    /// </summary>
    public IReadOnlyList<Artifact> ExportAll(DiagnosisRun run, string reportRoot, LocalSnapshot? snapshot = null)
    {
        var files = new List<Output>
        {
            Text("html", ReportBuilder.BuildHtml(run, snapshot)),
            Text("json", ReportBuilder.BuildJson(run, snapshot)),
            Text("csv", ReportBuilder.BuildCsv(run)),
            new("xlsx", ReportBuilder.BuildXlsx(run)),
        };
        var set = WriteReport(reportRoot, ReportNaming.BuildBaseName(run), files);
        return files.Select((file, i) => new Artifact
        {
            RunId = run.Id,
            Format = file.Format,
            AbsolutePath = set.Files[i],
            Size = new FileInfo(set.Files[i]).Length,
            Sha256 = RedactionService.Sha256(file.Data),
        }).ToArray();
    }

    /// <summary>把多个任务合并成一份汇总报告（HTML + JSON + CSV + Excel），快照作为整份报告的附件。</summary>
    public ExportedSet ExportSummary(IReadOnlyList<DiagnosisRun> runs, string reportRoot, LocalSnapshot? snapshot = null)
    {
        if (runs.Count == 0) throw new ArgumentException("没有可导出的任务。", nameof(runs));

        return WriteReport(reportRoot, ReportNaming.BuildSummaryBaseName(runs, DateTimeOffset.Now),
        [
            Text("html", ReportBuilder.BuildSummaryHtml(runs, snapshot)),
            Text("json", ReportBuilder.BuildSummaryJson(runs, snapshot)),
            Text("csv", ReportBuilder.BuildSummaryCsv(runs)),
            new("xlsx", ReportBuilder.BuildSummaryXlsx(runs)),
        ]);
    }

    private sealed record Output(string Format, byte[] Data);

    // CSV 用带 BOM 的 UTF-8：Excel 才会把中文表头识别为 UTF-8，否则显示乱码
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(true);

    private static Output Text(string format, string content) =>
        // Encoding.GetBytes 不含 BOM，CSV 需显式前置 UTF-8 前导码
        new(format, format == "csv"
            ? [.. Utf8Bom.GetPreamble(), .. Utf8.GetBytes(content)]
            : Utf8.GetBytes(content));

    private static ExportedSet WriteReport(string root, string baseName, IReadOnlyList<Output> files)
    {
        var staging = Path.Combine(root, $".netdeck-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            for (var n = 1; ; n++)
            {
                var name = n == 1 ? baseName : $"{baseName}_{n}";
                var destination = Path.Combine(root, name);
                if (Directory.Exists(destination) || File.Exists(destination)) continue;

                var pending = Path.Combine(staging, name);
                Directory.CreateDirectory(pending);
                var names = files.Select(file => name + "." + file.Format).ToArray();
                for (var i = 0; i < files.Count; i++)
                    File.WriteAllBytes(Path.Combine(pending, names[i]), files[i].Data);

                // 发布完整目录。同一任务同时导出时，先写成的报告保留原名，另一份继续使用下一个序号。
                try { Directory.Move(pending, destination); }
                catch (IOException) when (Directory.Exists(destination) || File.Exists(destination)) { continue; }

                var paths = names.Select(file => Path.Combine(destination, file)).ToArray();
                return new ExportedSet(destination, paths, paths[0]);
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"无法清理报告临时文件夹（{ex.GetType().Name}）。");
            }
        }
    }
}
