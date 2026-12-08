using System.IO;
using NetDeck.Application;
using NetDeck.Domain;

namespace NetDeck.Desktop.Services;

/// <summary>删除或清空的结果；Message 直接显示给用户。</summary>
public sealed record DataOutcome(bool Success, string Message, int Records = 0);

/// <summary>“清空数据”要清除的内容。应用设置（含 AI 密钥）默认保留，需单独选择。</summary>
public sealed record ClearScope(
    bool History, bool Files, bool RecentInputs, bool CustomPortPacks, bool CustomTargetLists, bool Settings)
{
    public bool IsEmpty => !(History || Files || RecentInputs || CustomPortPacks || CustomTargetLists || Settings);
}

/// <summary>
/// 删除历史记录与清空数据。文件类删除一律经 <see cref="RetentionCleaner"/>：
/// 只处理本工具创建的、名称与内容都符合特征的文件夹，输出位置中的其他文件不会被触碰。
/// </summary>
public static class DataActions
{
    /// <summary>
    /// 删除指定的诊断记录。deleteFiles 为 true 时同时删除这些任务对应的报告文件夹和抓包证据；
    /// 汇总报告不属于单个任务，不会被删除。
    /// </summary>
    public static async Task<DataOutcome> DeleteRunsAsync(IReadOnlyList<string> runIds, bool deleteFiles)
    {
        var services = AppServices.Instance;
        if (!services.PersistenceReady || services.Repository is not { } repository)
            return new DataOutcome(false, "本地数据库不可用，无法删除历史记录。");
        if (runIds.Count == 0) return new DataOutcome(false, "请先选择要删除的记录。");

        try
        {
            // 先取关联文件路径，再删记录：即使文件清理失败，也不会留下指向缺失文件的记录
            var artifactPaths = new List<string>();
            if (deleteFiles)
            {
                foreach (var id in runIds)
                    artifactPaths.AddRange(await repository.ListArtifactPathsAsync(id).ConfigureAwait(true));
            }

            var records = await repository.DeleteRunsAsync(runIds).ConfigureAwait(true);

            int reports = 0, evidence = 0;
            if (deleteFiles)
            {
                var evidenceRoots = new[] { services.EvidenceRoot, services.LegacyEvidenceRoot }.Distinct().ToList();
                (reports, evidence) = await Task.Run(() =>
                {
                    var r = artifactPaths.Distinct().Count(RetentionCleaner.TryDeleteReportFolder);
                    var e = runIds.Sum(id => evidenceRoots.Count(root => RetentionCleaner.TryDeleteEvidenceFolder(root, id)));
                    return (r, e);
                }).ConfigureAwait(true);
            }

            var message = $"已删除 {records} 条诊断记录" +
                (deleteFiles ? $"，并删除 {reports} 个报告文件夹和 {evidence} 个证据文件夹。" : "，报告和证据文件已保留。");
            return new DataOutcome(true, message, records);
        }
        catch (Exception ex)
        {
            AppLog.Error("删除历史记录失败", ex);
            return new DataOutcome(false, $"无法删除历史记录：{ex.Message}");
        }
    }

    /// <summary>诊断历史记录条数（确认提示用）；数据库不可用时为 0。</summary>
    public static async Task<int> CountHistoryAsync()
    {
        var services = AppServices.Instance;
        if (!services.PersistenceReady || services.Repository is not { } repository) return 0;
        try
        {
            return await repository.CountRunsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"无法统计历史记录：{ex.Message}");
            return 0;
        }
    }

    /// <summary>按所选范围清空数据。各项相互独立，某一项失败不影响其余项，结果逐项说明。</summary>
    public static async Task<DataOutcome> ClearAsync(ClearScope scope)
    {
        var services = AppServices.Instance;
        var done = new List<string>();
        var failed = new List<string>();

        if (scope.History)
        {
            if (!services.PersistenceReady || services.Repository is not { } repository)
            {
                failed.Add("历史记录（本地数据库不可用）");
            }
            else
            {
                try
                {
                    // 截止时间取未来：清除全部任务（含开始时间为空的早期中断任务）
                    var n = await repository.PurgeOlderThanAsync(DateTimeOffset.UtcNow.AddYears(100)).ConfigureAwait(true);
                    done.Add($"{n} 条历史记录");
                }
                catch (Exception ex)
                {
                    AppLog.Error("清空历史记录失败", ex);
                    failed.Add($"历史记录（{ex.Message}）");
                }
            }
        }

        if (scope.Files)
        {
            try
            {
                var cutoff = DateTime.UtcNow.AddDays(1);
                var reportRoot = ReportActions.ResolveLocation(create: false).Root;
                var evidenceRoots = new[] { services.EvidenceRoot, services.LegacyEvidenceRoot }.Distinct().ToList();
                var (reports, evidence) = await Task.Run(() =>
                    (RetentionCleaner.PurgeReports(reportRoot, cutoff),
                     evidenceRoots.Sum(root => RetentionCleaner.PurgeEvidence(root, cutoff)))).ConfigureAwait(true);
                done.Add($"{reports} 个报告文件夹、{evidence} 个证据文件夹");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("清空报告与证据失败", ex);
                failed.Add($"报告与证据文件（{ex.Message}）");
            }
        }

        if (scope.RecentInputs)
        {
            UiState.ClearRecent();
            done.Add("输入历史");
        }

        if (scope.CustomPortPacks)
        {
            var custom = services.PortPacks.All.Where(p => !p.IsBuiltin).ToList();
            foreach (var pack in custom) await services.PortPacks.DeleteAsync(pack.Id).ConfigureAwait(true);
            done.Add($"{custom.Count} 个自定义端口包");
        }

        if (scope.CustomTargetLists)
        {
            var lists = services.TargetLists.All.ToList();
            foreach (var list in lists) await services.TargetLists.DeleteAsync(list.Id).ConfigureAwait(true);
            done.Add($"{lists.Count} 个目标清单");
        }

        if (scope.Settings)
        {
            // 恢复默认值，同时清除以 DPAPI 加密保存的 AI 密钥
            await services.Settings.UpdateAsync(_ => new AppSettings()).ConfigureAwait(true);
            done.Add("应用设置与 AI 密钥");
        }

        var message = done.Count > 0 ? $"已清除：{string.Join("；", done)}。" : "";
        if (failed.Count > 0) message += $"以下内容未能清除：{string.Join("；", failed)}。";
        return new DataOutcome(failed.Count == 0, message.Length > 0 ? message : "没有需要清除的内容。");
    }
}
