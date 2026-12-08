using System.Text;

namespace NetDeck.Capture;

/// <summary>
/// 抓包文件夹命名与位置：证据根目录下按日期归档，文件夹名为“日期_时间_类型_目标”，
/// 如 <c>evidence\2026-12-08\2026-12-08_153012_抓包_192.0.2.11</c>。
/// 与报告文件夹采用同一套“日期_时间_”前缀，按时间排序，名称即可看出抓了什么。
/// </summary>
public static class CaptureFolderNaming
{
    /// <summary>抓包文件夹内的标识文件：清理与遗留检测据此确认是本工具创建的文件夹。</summary>
    public const string ParamsFileName = "capture-params.json";

    public static string DayFolder(DateTimeOffset now) => now.ToLocalTime().ToString("yyyy-MM-dd");

    /// <summary>文件夹名：类型为“抓包”或“实时抓包”；目标中的冒号等非法字符换成连字符。</summary>
    public static string FolderName(DateTimeOffset now, string target, bool live)
    {
        var kind = live ? "实时抓包" : "抓包";
        var name = $"{now.ToLocalTime():yyyy-MM-dd_HHmmss}_{kind}_{Sanitize(target)}";
        return name.Length > 96 ? name[..96].TrimEnd('-', '.', ' ', '_') : name;
    }

    /// <summary>在证据根目录下取一个未被占用的文件夹路径（同名追加 -2、-3…，不覆盖已有内容）。</summary>
    public static string UniquePath(string evidenceRoot, DateTimeOffset now, string target, bool live)
    {
        var day = Path.Combine(evidenceRoot, DayFolder(now));
        var name = FolderName(now, target, live);
        var path = Path.Combine(day, name);
        for (var i = 2; Directory.Exists(path); i++)
            path = Path.Combine(day, $"{name}-{i}");
        return path;
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        var lastDash = false;
        foreach (var ch in value.Trim())
        {
            var c = char.IsWhiteSpace(ch) || ch == ':' || Array.IndexOf(invalid, ch) >= 0 ? '-' : ch;
            if (c == '-' && lastDash) continue;
            sb.Append(c);
            lastDash = c == '-';
        }
        var result = sb.ToString().Trim('-', '.', ' ');
        return result.Length == 0 ? "全部流量" : result;
    }
}
