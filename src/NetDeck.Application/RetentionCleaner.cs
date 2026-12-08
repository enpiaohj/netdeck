using System.Text.RegularExpressions;
using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>
/// 留存清理：删除超过留存天数的报告文件夹与证据文件夹。
/// 只处理本工具创建的、名称与内容都符合特征的文件夹，绝不触碰其他文件——
/// 报告输出位置可由用户指定，其中可能有用户自己的文件。
/// </summary>
public static partial class RetentionCleaner
{
    /// <summary>证据文件夹名为 32 位十六进制的任务 ID。</summary>
    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex RunDirName();

    /// <summary>报告文件夹名以“日期_时间_”开头，如 2026-09-29_153012_…。</summary>
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}_\d{6}_")]
    private static partial Regex ReportDirName();

    /// <summary>按日期归档的子目录名（yyyy-MM-dd）。</summary>
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DayDirName();

    private static readonly HashSet<string> ReportFileExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".html", ".json", ".csv", ".xlsx" };

    /// <summary>清理证据根目录下超期的任务文件夹，返回删除数量。</summary>
    public static int PurgeEvidence(string evidenceRoot, DateTime cutoffUtc)
    {
        // 早期布局：证据根下以任务 ID 命名的文件夹
        var deleted = Purge(evidenceRoot, cutoffUtc, name => RunDirName().IsMatch(name), _ => true);
        if (!Directory.Exists(evidenceRoot)) return deleted;

        // 当前布局：证据根\日期\“日期_时间_…”抓包文件夹，且文件夹内有本工具的抓包标识文件
        foreach (var dayDir in Directory.EnumerateDirectories(evidenceRoot))
        {
            if (!DayDirName().IsMatch(Path.GetFileName(dayDir))) continue;
            deleted += Purge(dayDir, cutoffUtc, name => ReportDirName().IsMatch(name), HasCaptureMarker);
            // 日期目录清空后一并移除（仅当确实为空）
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dayDir).Any()) Directory.Delete(dayDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"移除空日期文件夹失败（已跳过）：{dayDir}：{ex.Message}");
            }
        }
        return deleted;
    }

    private const string CaptureParamsFile = "capture-params.json";

    private static bool HasCaptureMarker(string dir) => File.Exists(Path.Combine(dir, CaptureParamsFile));

    /// <summary>
    /// 清理报告根目录下超期的报告文件夹，返回删除数量。
    /// 报告按日期归档在 yyyy-MM-dd 子目录中，因此同时扫描根目录与这些日期子目录；
    /// 只删除名称与内容都符合报告特征的文件夹，不动日期目录本身。
    /// </summary>
    public static int PurgeReports(string reportRoot, DateTime cutoffUtc)
    {
        var deleted = Purge(reportRoot, cutoffUtc, name => ReportDirName().IsMatch(name), OnlyReportFiles);
        if (!Directory.Exists(reportRoot)) return deleted;

        foreach (var dayDir in Directory.EnumerateDirectories(reportRoot))
        {
            if (!DayDirName().IsMatch(Path.GetFileName(dayDir))) continue;
            deleted += Purge(dayDir, cutoffUtc, name => ReportDirName().IsMatch(name), OnlyReportFiles);
        }
        return deleted;
    }

    /// <summary>
    /// 删除某个已登记产物所在的报告文件夹（用户删除历史记录并选择同时删除文件时使用）。
    /// 与留存清理相同的保护：文件夹名须以“日期_时间_”开头，且只含 HTML/JSON/CSV/Excel、无子文件夹。
    /// 返回是否删除。
    /// </summary>
    public static bool TryDeleteReportFolder(string artifactPath)
    {
        var dir = Path.GetDirectoryName(artifactPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
        if (!ReportDirName().IsMatch(Path.GetFileName(dir))) return false;
        return TryDelete(dir, OnlyReportFiles);
    }

    /// <summary>删除某任务在证据根目录下的文件夹（任务 ID 必须是 32 位十六进制）。</summary>
    public static bool TryDeleteEvidenceFolder(string evidenceRoot, string runId)
    {
        if (!RunDirName().IsMatch(runId)) return false;
        var dir = Path.Combine(evidenceRoot, runId);
        if (Directory.Exists(dir)) return TryDelete(dir, _ => true);

        // 当前布局：在日期目录下查找抓包参数文件中记录了该任务 ID 的文件夹
        if (!Directory.Exists(evidenceRoot)) return false;
        foreach (var dayDir in Directory.EnumerateDirectories(evidenceRoot))
        {
            if (!DayDirName().IsMatch(Path.GetFileName(dayDir))) continue;
            foreach (var captureDir in Directory.EnumerateDirectories(dayDir))
            {
                if (!ReportDirName().IsMatch(Path.GetFileName(captureDir))) continue;
                var marker = Path.Combine(captureDir, CaptureParamsFile);
                try
                {
                    if (File.Exists(marker) && File.ReadAllText(marker).Contains(runId, StringComparison.OrdinalIgnoreCase))
                        return TryDelete(captureDir, HasCaptureMarker);
                }
                catch (IOException) { /* 读不到标识文件则跳过该文件夹 */ }
            }
        }
        return false;
    }

    private static bool TryDelete(string dir, Func<string, bool> contentMatches)
    {
        try
        {
            if (!contentMatches(dir)) return false;
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"删除文件夹失败（已跳过）：{dir}：{ex.Message}");
            return false;
        }
    }

    /// <summary>文件夹内只有本工具导出的 HTML/JSON/CSV/Excel 文件，才认定为可清理的报告。</summary>
    private static bool OnlyReportFiles(string dir)
    {
        if (Directory.EnumerateDirectories(dir).Any()) return false;
        return Directory.EnumerateFiles(dir).All(f => ReportFileExtensions.Contains(Path.GetExtension(f)));
    }

    private static int Purge(string root, DateTime cutoffUtc, Func<string, bool> nameMatches, Func<string, bool> contentMatches)
    {
        if (!Directory.Exists(root)) return 0;

        var deleted = 0;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (!nameMatches(Path.GetFileName(dir))) continue;
            if (Directory.GetLastWriteTimeUtc(dir) >= cutoffUtc) continue;
            try
            {
                if (!contentMatches(dir)) continue;
                Directory.Delete(dir, recursive: true);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"清理文件夹失败（已跳过）：{dir}：{ex.Message}");
            }
        }
        return deleted;
    }
}
