namespace NetDeck.Application;

/// <summary>报告输出位置的解析结果。</summary>
/// <param name="BaseRoot">位置根：程序所在文件夹或用户选择的自定义文件夹。</param>
/// <param name="Root">实际报告目录：位置根下的日期子目录（yyyy-MM-dd）。</param>
/// <param name="EvidenceRoot">抓包证据目录：位置根下的 evidence，不随日期变化。</param>
/// <param name="IsCustom">是否使用了用户选择的自定义位置。</param>
/// <param name="Notice">发生回退时的说明（无回退为 null），应展示给用户。</param>
public sealed record ReportLocationResult(
    string BaseRoot, string Root, string EvidenceRoot, bool IsCustom, string? Notice);

/// <summary>
/// 报告输出位置：默认放在程序所在文件夹（按日期建立子目录）；也可在设置中选择自定义文件夹。
/// 程序所在文件夹不可写时回退到 %LOCALAPPDATA%\NetDeck\reports，并给出说明，而不是导出失败。
/// 抓包证据固定在位置根下的 evidence 子文件夹，不进入日期目录。
/// </summary>
public static class ReportLocation
{
    /// <summary>报告/证据根目录下存放抓包证据的子文件夹。</summary>
    public const string EvidenceFolderName = "evidence";

    /// <summary>日期子目录名（本地日期，yyyy-MM-dd）。</summary>
    public static string DateFolderName(DateTime day) => day.ToString("yyyy-MM-dd");

    /// <summary>默认位置根：执行文件所在文件夹。</summary>
    public static string DefaultBaseRoot(string? executableDirectory) =>
        string.IsNullOrEmpty(executableDirectory) ? AppContext.BaseDirectory : executableDirectory;

    /// <summary>回退位置根：当前用户的本地数据目录（保留 reports 子目录，避免与数据文件混放）。</summary>
    public static string FallbackBaseRoot(string appDataDirectory) =>
        Path.Combine(appDataDirectory, "NetDeck", "reports");

    /// <summary>某个位置根下的证据文件夹。</summary>
    public static string EvidenceRootOf(string baseRoot) => Path.Combine(baseRoot, EvidenceFolderName);

    /// <param name="day">日期子目录使用的本地日期；默认今天。</param>
    /// <param name="create">
    /// true：确认位置可用时创建日期目录（导出、抓包前使用）。
    /// false：只做写入探测、不创建目录（界面显示、启动扫描使用）。
    /// </param>
    public static ReportLocationResult Resolve(
        string? customDirectory, string? executableDirectory, string appDataDirectory,
        DateTime? day = null, bool create = true)
    {
        var date = DateFolderName((day ?? DateTime.Today).Date);
        string? notice = null;
        var custom = customDirectory?.Trim();

        if (!string.IsNullOrEmpty(custom))
        {
            if (!Path.IsPathFullyQualified(custom))
            {
                notice = $"自定义报告位置“{custom}”不是完整路径，已改用程序所在文件夹。";
            }
            else if (TryPrepare(custom, create))
            {
                return Build(custom, IsCustom: true, notice, date, create);
            }
            else
            {
                notice = $"无法写入自定义报告位置“{custom}”，已改用程序所在文件夹。";
            }
        }

        var primary = DefaultBaseRoot(executableDirectory);
        if (TryPrepare(primary, create))
            return Build(primary, IsCustom: false, notice, date, create);

        var fallback = FallbackBaseRoot(appDataDirectory);
        if (create) Directory.CreateDirectory(fallback);
        var reason = $"程序所在文件夹不可写（{primary}），报告已保存到 {fallback}。可在“设置 → 数据与隐私”中指定其他位置。";
        return Build(fallback, IsCustom: false, notice is null ? reason : $"{notice}{reason}", date, create);
    }

    private static ReportLocationResult Build(string baseRoot, bool IsCustom, string? notice, string date, bool create)
    {
        var root = Path.Combine(baseRoot, date);
        if (create) Directory.CreateDirectory(root);
        return new ReportLocationResult(baseRoot, root, EvidenceRootOf(baseRoot), IsCustom, notice);
    }

    /// <summary>目录可创建且可写（写入并删除一个临时文件）才算可用。</summary>
    public static bool TryPrepare(string directory) => TryPrepare(directory, create: true);

    private static bool TryPrepare(string directory, bool create)
    {
        try
        {
            if (create)
            {
                Directory.CreateDirectory(directory);
                return CanWriteInto(directory);
            }

            // 不创建：目录已存在则探测它；否则探测其最近的已存在上级目录（将来创建时需要的权限）
            var probe = directory;
            while (!Directory.Exists(probe))
            {
                // 路径上有同名文件：将来无法在其下创建目录
                if (File.Exists(probe)) return false;
                probe = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(probe)) return false;
            }
            return CanWriteInto(probe);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                       or NotSupportedException or ArgumentException
                                       or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool CanWriteInto(string directory)
    {
        var file = Path.Combine(directory, $".netdeck-write-test-{Guid.NewGuid():N}");
        File.WriteAllBytes(file, []);
        File.Delete(file);
        return true;
    }
}
