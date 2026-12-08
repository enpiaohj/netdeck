using System.Diagnostics;
using System.IO;
using System.Windows;
using NetDeck.Application;
using NetDeck.Domain;
using NetDeck.Reporting;
using NetDeck.Windows;

namespace NetDeck.Desktop.Services;

/// <summary>导出、复制、打开报告的结果；Message 直接显示给用户。</summary>
public sealed record ReportOutcome(bool Success, string Message, string? HtmlPath = null, string? Folder = null);

/// <summary>
/// 各页面共用的报告操作：导出到报告位置、登记到历史、复制到剪贴板、在资源管理器中定位。
/// 页面只负责显示 <see cref="ReportOutcome.Message"/>，不各自实现路径与异常处理。
/// </summary>
public static class ReportActions
{
    private static string? _lastNotice;

    /// <summary>
    /// 当前生效的报告位置（自定义 → 程序所在文件夹 → %LOCALAPPDATA%），报告写入其中的日期子目录。
    /// create 为 false 时只探测、不创建目录（用于显示与扫描）。
    /// </summary>
    public static ReportLocationResult ResolveLocation(bool create = true)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var executableDir = Path.GetDirectoryName(Environment.ProcessPath);
        var location = ReportLocation.Resolve(
            AppServices.Instance.Settings.Current.ReportOutputDirectory, executableDir, appData, create: create);

        // 回退说明在顶栏也提示一次（同一说明不重复打扰）
        if (location.Notice is { } notice && notice != _lastNotice)
        {
            _lastNotice = notice;
            AppServices.Instance.PublishStatus(notice);
        }
        return location;
    }

    /// <summary>
    /// 测试完成后按设置自动生成完整报告（HTML/JSON/CSV/Excel）。关闭时只写历史，不生成文件；
    /// 仍可在历史记录或当前页手动导出。
    /// </summary>
    public static async Task<ReportOutcome> AutoExportIfEnabledAsync(DiagnosisRun run)
    {
        if (!AppServices.Instance.Settings.Current.AutoExportReports)
            return new ReportOutcome(true, "报告未自动生成。可在历史记录中手动导出。");
        return await ExportRunAsync(run).ConfigureAwait(true);
    }

    /// <summary>普通报告登记到历史，附有快照的报告作为独立导出副本保存在报告文件夹。</summary>
    public static async Task<ReportOutcome> ExportRunAsync(DiagnosisRun run, bool includeSnapshot = false)
    {
        var services = AppServices.Instance;
        try
        {
            if (!includeSnapshot && run.Artifacts.LastOrDefault(a => a.Format == "html" && File.Exists(a.AbsolutePath)) is { } existing)
                return Exported(existing.AbsolutePath, "报告已存在", null);

            var snapshot = includeSnapshot ? await CollectSnapshotAsync() : null;
            if (includeSnapshot && snapshot is null) return SnapshotUnavailable();
            var location = ResolveLocation();
            var artifacts = await Task.Run(() => services.ReportExport.ExportAll(run, location.Root, snapshot))
                .ConfigureAwait(true);
            var html = artifacts.First(a => a.Format == "html").AbsolutePath;
            if (includeSnapshot) return Exported(html, "已导出附有本机快照的报告", location.Notice);

            run.Artifacts.AddRange(artifacts);
            // 用户已在历史页删除该任务（如它仍显示在快速测试的累计结果中）时，不再把它写回数据库
            if (!services.PersistenceReady || services.Repository is null ||
                await services.Repository.RunExistsAsync(run.Id.ToString()).ConfigureAwait(true))
            {
                await services.SaveRunSafeAsync(run).ConfigureAwait(true);
            }

            return Exported(html, "报告已导出", location.Notice);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("报告导出失败", ex);
            return new ReportOutcome(false, $"无法导出报告：{ex.Message}。请检查报告输出位置是否可写。");
        }
    }

    /// <summary>把多个任务合并为一份汇总报告。</summary>
    public static async Task<ReportOutcome> ExportSummaryAsync(IReadOnlyList<DiagnosisRun> runs, bool includeSnapshot = false)
    {
        try
        {
            var snapshot = includeSnapshot ? await CollectSnapshotAsync() : null;
            if (includeSnapshot && snapshot is null) return SnapshotUnavailable();
            var location = ResolveLocation();
            var set = await Task.Run(() => AppServices.Instance.ReportExport.ExportSummary(runs, location.Root, snapshot))
                .ConfigureAwait(true);
            var message = includeSnapshot ? $"已导出 {runs.Count} 项任务的汇总报告（附本机快照）"
                : $"已导出 {runs.Count} 项任务的汇总报告";
            return Exported(set.HtmlPath, message, location.Notice);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("汇总报告导出失败", ex);
            return new ReportOutcome(false, $"无法导出报告：{ex.Message}。请检查报告输出位置是否可写。");
        }
    }

    private static async Task<LocalSnapshot?> CollectSnapshotAsync()
    {
        try { return await LocalSnapshotCollector.CollectAsync(); }
        catch (Exception ex)
        {
            AppLog.Warn($"无法采集报告附带的本机快照（{ex.GetType().Name}）。");
            return null;
        }
    }

    private static ReportOutcome SnapshotUnavailable() =>
        new(false, "无法采集本机快照。请重新导出，或取消勾选本机快照后再导出。");

    /// <summary>
    /// 取得历史中某任务的报告：已导出且文件仍在则直接返回；否则从数据库重新生成
    /// （原文件被移动、清理或该任务从未导出时也能打开）。
    /// </summary>
    public static async Task<ReportOutcome> EnsureReportAsync(string runId)
    {
        var services = AppServices.Instance;
        if (services.PersistenceReady && services.Repository is { } repository)
        {
            var registered = await repository.GetArtifactPathAsync(runId, "html").ConfigureAwait(true);
            if (registered is not null && File.Exists(registered))
                return Exported(registered, "报告已存在", null);

            // 旧版本把报告放在 证据文件夹\任务 ID\report.html
            var legacy = Path.Combine(services.LegacyEvidenceRoot, runId, "report.html");
            if (File.Exists(legacy)) return Exported(legacy, "报告已存在", null);

            var run = await repository.LoadRunAsync(runId).ConfigureAwait(true);
            if (run is null) return new ReportOutcome(false, "找不到该任务的记录，可能已被清理。");
            return await ExportRunAsync(run).ConfigureAwait(true);
        }
        return new ReportOutcome(false, "本地数据库不可用，无法读取历史记录。");
    }

    /// <summary>加载所选任务的完整记录（跳过已不存在的）。</summary>
    public static async Task<IReadOnlyList<DiagnosisRun>> LoadRunsAsync(IEnumerable<string> runIds)
    {
        var services = AppServices.Instance;
        var runs = new List<DiagnosisRun>();
        if (!services.PersistenceReady || services.Repository is not { } repository) return runs;
        foreach (var id in runIds)
        {
            if (await repository.LoadRunAsync(id).ConfigureAwait(true) is { } run) runs.Add(run);
        }
        // 按开始时间排列，报告与复制的顺序与执行顺序一致
        return [.. runs.OrderBy(r => r.StartUtc)];
    }

    /// <summary>复制检查结果表（制表符分隔，含表头）到剪贴板。</summary>
    public static ReportOutcome CopyRuns(IReadOnlyList<DiagnosisRun> runs)
    {
        if (runs.Count == 0) return new ReportOutcome(false, "没有可复制的结果。");
        var rows = runs.Sum(r => r.Probes.Count);
        try
        {
            Clipboard.SetDataObject(ReportBuilder.BuildClipboardTable(runs), copy: true);
            return new ReportOutcome(true, $"已复制 {rows} 项检查结果，可粘贴到 Excel、邮件或聊天工具。");
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            AppLog.Warn($"无法访问剪贴板：{ex.Message}");
            return new ReportOutcome(false, "无法访问剪贴板，请关闭占用剪贴板的程序后重试。");
        }
    }

    // ---- 打开 ----

    public static string? OpenFile(string path) => Launch(new ProcessStartInfo(path) { UseShellExecute = true });

    public static string? OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        return Launch(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    /// <summary>在资源管理器中打开并选中文件。</summary>
    public static string? Reveal(string path) =>
        Launch(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" });

    /// <summary>启动外部程序；失败返回给用户的说明，成功返回 null。</summary>
    private static string? Launch(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info);
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or FileNotFoundException)
        {
            AppLog.Warn($"无法打开：{info.FileName}：{ex.Message}");
            return $"无法打开：{ex.Message}";
        }
    }

    private static ReportOutcome Exported(string htmlPath, string lead, string? notice)
    {
        var folder = Path.GetDirectoryName(htmlPath)!;
        var message = $"{lead}：{folder}";
        if (notice is not null) message += $"。{notice}";
        return new ReportOutcome(true, message, htmlPath, folder);
    }
}
