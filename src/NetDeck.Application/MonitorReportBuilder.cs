using System.Text;
using NetDeck.Domain;

namespace NetDeck.Application;

/// <summary>监测目标及其样本（可用性报告的数据来源）。</summary>
public sealed record MonitorReportTarget(
    MonitorTask Task,
    IReadOnlyList<MonitorSample> Samples,
    MonitorStatus Status,
    bool Running);

/// <summary>一份可用性报告的导出结果。</summary>
public sealed record MonitorReportResult(string Directory, string HtmlPath, string CsvPath);

/// <summary>
/// 监测可用性报告：把当前监测目标的采样结果整理成 HTML（自包含）与 CSV。
/// 报告只统计进程内已采集的样本；程序退出后样本不保留，报告中会注明起止时间。
/// </summary>
public static class MonitorReportBuilder
{
    public static string BuildBaseName(IReadOnlyList<MonitorReportTarget> targets, DateTimeOffset now)
    {
        var host = targets.Count == 1 ? ReportNaming.HostOf(targets[0].Task.Target) : $"{targets.Count}个目标";
        var time = now.ToLocalTime().ToString("yyyy-MM-dd_HHmmss");
        return ReportNaming.Sanitize($"{time}_{host}_监测可用性");
    }

    public static MonitorReportResult Write(IReadOnlyList<MonitorReportTarget> targets, string reportRoot,
        DateTimeOffset now)
    {
        var baseName = BuildBaseName(targets, now);
        var staging = Path.Combine(reportRoot, $".netdeck-monitor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var html = BuildHtml(targets, now);
            var csv = BuildCsv(targets);
            for (var n = 1; ; n++)
            {
                var name = n == 1 ? baseName : $"{baseName}_{n}";
                var destination = Path.Combine(reportRoot, name);
                if (Directory.Exists(destination) || File.Exists(destination)) continue;

                var pending = Path.Combine(staging, name);
                Directory.CreateDirectory(pending);
                var htmlPath = Path.Combine(pending, name + ".html");
                var csvPath = Path.Combine(pending, name + ".csv");
                File.WriteAllText(htmlPath, html, new UTF8Encoding(false));
                File.WriteAllText(csvPath, csv, new UTF8Encoding(true));
                try { Directory.Move(pending, destination); }
                catch (IOException) when (Directory.Exists(destination) || File.Exists(destination)) { continue; }

                return new MonitorReportResult(destination,
                    Path.Combine(destination, name + ".html"),
                    Path.Combine(destination, name + ".csv"));
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"无法清理监测报告临时文件夹（{ex.GetType().Name}）。");
            }
        }
    }

    // ---- CSV ----

    public static string BuildCsv(IReadOnlyList<MonitorReportTarget> targets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("目标,端口,状态,采样数,成功,缺口,连通率,基线（毫秒）,中断次数,累计中断（秒）,最长中断(秒),开始时间,最近采样");
        foreach (var t in targets)
        {
            var summary = Summarize(t);
            sb.AppendLine(string.Join(',',
                Cell($"{t.Task.Target}:{t.Task.Port}"),
                Cell(t.Task.Port.ToString()),
                Cell(MonitorStats.Label(t.Status.State)),
                Cell(summary.Samples.ToString()),
                Cell(summary.Successes.ToString()),
                Cell(t.Status.Gaps.ToString()),
                Cell(summary.RateText),
                Cell(t.Status.BaselineMs?.ToString() ?? ""),
                Cell(summary.Outages.Count.ToString()),
                Cell(((int)summary.TotalOutage.TotalSeconds).ToString()),
                Cell(((int)summary.LongestOutage.TotalSeconds).ToString()),
                Cell(TimeText(summary.FirstUtc)),
                Cell(TimeText(summary.LastUtc))));
        }
        return sb.ToString();
    }

    private static string Cell(string s) =>
        s.Length > 0 && s[0] is '=' or '+' or '-' or '@' ? "'" + s : s;

    // ---- HTML ----

    public static string BuildHtml(IReadOnlyList<MonitorReportTarget> targets, DateTimeOffset now)
    {
        var sb = new StringBuilder(32 * 1024);
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">")
          .Append("<title>").Append(E(NetDeckInfo.ProductName)).Append(" 监测可用性报告</title>")
          .Append("<style>").Append(Css).Append("</style></head><body>");
        sb.Append("<h1>").Append(E(NetDeckInfo.ProductName)).Append(" 监测可用性报告</h1>");
        sb.Append("<p class='muted'>生成时间：").Append(E(now.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss")))
          .Append("｜共 ").Append(targets.Count).Append(" 个监测目标</p>");
        sb.Append("<p class='muted'>监测为低频 TCP 连接采样（默认 1 分钟），只反映 TCP 端口可达性与时延；")
          .Append("中断按各目标当前规则统计。零星失败影响连通率，达到连续未成功阈值才计为中断。")
          .Append("采样缺口不计为失败。样本保存在内存中，程序退出后不再保留。</p>");

        sb.Append("<h2>总览</h2><table><tr><th>目标</th><th>端口</th><th>状态</th><th>采样</th><th>成功</th>")
          .Append("<th>连通率</th><th>基线</th><th>中断次数</th><th>累计中断</th><th>最长中断</th><th>监测时段</th></tr>");
        foreach (var t in targets)
        {
            var s = Summarize(t);
            sb.Append("<tr><td>").Append(E(t.Task.Target)).Append("</td><td>").Append(t.Task.Port)
              .Append("</td><td class='st-").Append(E(t.Status.State.ToString())).Append("'>")
              .Append(E(MonitorStats.Label(t.Status.State)))
              .Append(t.Status.State == MonitorState.Stopped ? "（已停止）" : "")
              .Append("</td><td>").Append(s.Samples)
              .Append("</td><td>").Append(s.Successes)
              .Append("</td><td>").Append(E(s.RateText))
              .Append("</td><td>").Append(t.Status.BaselineMs is { } b ? $"{b} ms" : "—")
              .Append("</td><td>").Append(s.Outages.Count)
              .Append("</td><td>").Append(E(Display(s.TotalOutage)))
              .Append("</td><td>").Append(E(Display(s.LongestOutage)))
              .Append("</td><td>").Append(E(Period(s.FirstUtc, s.LastUtc)))
              .Append("</td></tr>");
        }
        sb.Append("</table>");

        foreach (var t in targets)
        {
            var s = Summarize(t);
            sb.Append("<h2>").Append(E(t.Task.Endpoint)).Append("</h2>");
            sb.Append("<table>");
            sb.Append(Row("采样间隔", $"{t.Task.IntervalSeconds} 秒"));
            sb.Append(Row("源网卡", t.Task.SourceAdapterName ?? "系统路由选择"));
            sb.Append(Row("连通率", s.RateText));
            sb.Append(Row("基线时延", t.Status.BaselineMs is { } b ? $"{b} ms" : "—"));
            sb.Append(Row("中断次数", $"{s.Outages.Count} 次"));
            sb.Append(Row("累计中断", Display(s.TotalOutage)));
            sb.Append(Row("最长中断", Display(s.LongestOutage)));
            sb.Append(Row("告警规则", t.Task.Rules.Description));
            sb.Append("</table>");

            sb.Append("<h3>中断时段</h3>");
            if (s.Outages.Count == 0)
                sb.Append("<p class='muted'>尚无达到中断阈值的时段。</p>");
            else
            {
                sb.Append("<table><tr><th>开始</th><th>结束</th><th>时长</th><th>连续未成功</th></tr>");
                foreach (var o in s.Outages)
                    sb.Append("<tr><td>").Append(E(TimeText(o.StartUtc)))
                      .Append("</td><td>").Append(o.EndUtc is { } end ? E(TimeText(end))
                          : t.Running ? "截至最近采样仍未恢复" : "采样已暂停")
                      .Append("</td><td>").Append(E(Display(o.Duration)))
                      .Append("</td><td>").Append(o.FailedSamples).Append("</td></tr>");
                sb.Append("</table>");
            }
        }

        sb.Append("<hr><p class='muted'>").Append(E(NetDeckInfo.ProductName)).Append(" v")
          .Append(E(NetDeckInfo.Version))
          .Append("｜本报告完全离线生成。连通率 = 成功采样 / 有效采样（不含缺口）。</p></body></html>");
        return sb.ToString();
    }

    private sealed record Summary(
        int Samples, int Successes, string RateText, IReadOnlyList<MonitorOutage> Outages,
        TimeSpan TotalOutage, TimeSpan LongestOutage, DateTimeOffset? FirstUtc, DateTimeOffset? LastUtc);

    private static Summary Summarize(MonitorReportTarget target)
    {
        var real = target.Samples.Where(s => !MonitorStats.IsGap(s)).ToList();
        var successes = real.Count(MonitorStats.IsSuccess);
        var rate = real.Count == 0 ? "—" : $"{successes * 100.0 / real.Count:0.0}%";
        var outages = MonitorStats.Outages(target.Samples,
            MonitorRules.Normalize(target.Task.Rules).ConsecutiveFailures);
        var total = TimeSpan.FromTicks(outages.Sum(o => o.Duration.Ticks));
        var longest = outages.Count == 0 ? TimeSpan.Zero : outages.Max(o => o.Duration);
        return new Summary(real.Count, successes, rate, outages, total, longest,
            target.Samples.Count == 0 ? null : target.Samples[0].TimeUtc,
            target.Samples.Count == 0 ? null : target.Samples[^1].TimeUtc);
    }

    private static string Display(TimeSpan span) => span.TotalSeconds < 1
        ? "0 秒"
        : span.TotalHours >= 1
            ? $"{(int)span.TotalHours} 小时 {span.Minutes} 分"
            : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} 分 {span.Seconds} 秒" : $"{(int)span.TotalSeconds} 秒";

    private static string TimeText(DateTimeOffset? t) =>
        t is { } v ? v.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";

    private static string Period(DateTimeOffset? first, DateTimeOffset? last) =>
        first is null || last is null ? "—" : $"{TimeText(first)[5..16]} 至 {TimeText(last)[5..16]}";

    private static string Row(string key, string value) =>
        $"<tr><th scope='row'>{E(key)}</th><td>{E(value)}</td></tr>";

    private static string E(string s) => System.Net.WebUtility.HtmlEncode(s);

    private const string Css = """
        body{font-family:'Segoe UI',system-ui,sans-serif;margin:24px auto;max-width:1100px;color:#1a1a1a;line-height:1.5}
        h1{font-size:1.5em;border-bottom:2px solid #2563eb;padding-bottom:8px}
        h2{font-size:1.15em;margin-top:24px}
        h3{font-size:1em;margin-top:16px}
        table{border-collapse:collapse;width:100%;margin:8px 0}
        th,td{border:1px solid #ddd;padding:6px 10px;text-align:left}
        th{background:#f3f4f6}
        .muted{color:#6b7280;font-size:.92em}
        .st-Interrupted{color:#991b1b;font-weight:600}
        .st-RecentFailure{color:#92400e}
        .st-LatencyElevated{color:#92400e}
        .st-Normal{color:#166534}
        """;
}
