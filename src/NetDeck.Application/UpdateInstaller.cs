using System.Diagnostics;
using System.Text.RegularExpressions;

namespace NetDeck.Application;

/// <summary>
/// 更新落地。发布形态是单文件 exe，运行期间会按需从自身读取内容，所以<b>一切只在进程退出的最后一步进行</b>：
/// <see cref="Apply"/> 只确认目录可写并登记更新包，落地由 <see cref="CompletePendingUpdateOnExit"/> 完成。
/// 文件名跟随版本：当前文件名是发布产物形式时，新版本以自己的产物名写到同一目录，旧文件由新版本启动后删除；
/// 文件名是用户改过的则原地替换（旧文件暂存为 .old）。新文件先写成 .new 并核对大小，再改名到位，
/// 任何时刻目录里都不会出现名字正确但内容不完整的 exe；失败时原文件保持可用并留下失败标记。
/// </summary>
public static partial class UpdateInstaller
{
    private const string BackupSuffix = ".old";
    private const string ReplacesSuffix = ".replaces";
    private const string FailedSuffix = ".update-failed";
    private const string StagingSuffix = ".new";
    private const string DownloadSuffix = ".download";

    private static string? s_stagedPackage;
    private static bool s_restartPending;

    /// <summary>仅单文件发布形态支持应用内更新；开发态（exe 旁有独立 dll）下替换 exe 会弄坏运行目录。</summary>
    public static bool CanSelfUpdate =>
        Environment.ProcessPath is { Length: > 0 } path && !File.Exists(Path.ChangeExtension(path, ".dll"));

    /// <summary>是否已登记待落地的更新包。</summary>
    public static bool HasStagedPackage => s_stagedPackage is not null;

    /// <summary>登记已校验的更新包。现在就确认目录可写：退出时已没有界面可以报错。</summary>
    public static void Apply(string verifiedPackagePath)
    {
        var target = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前可执行文件路径。");
        using (File.Create(target + ".update-probe", 1, FileOptions.DeleteOnClose)) { }
        s_stagedPackage = verifiedPackagePath;
    }

    /// <summary>登记“退出后重新启动”的意图；调用方随后关闭程序。</summary>
    public static void RequestRestart() => s_restartPending = true;

    /// <summary>退出被拦下时撤销待重启；更新包仍登记，下次退出照常落地。</summary>
    public static void CancelRestart() => s_restartPending = false;

    public static string ResolveNewPath(string currentPath, string packagePath)
    {
        var packageName = Path.GetFileName(packagePath);
        if (packageName.EndsWith(DownloadSuffix, StringComparison.OrdinalIgnoreCase))
            packageName = packageName[..^DownloadSuffix.Length];
        if (!ReleaseArtifactName().IsMatch(Path.GetFileName(currentPath)) || !ReleaseArtifactName().IsMatch(packageName))
            return currentPath;
        return Path.Combine(Path.GetDirectoryName(currentPath) ?? string.Empty, packageName);
    }

    /// <summary>退出收尾的最后一步调用：落地已登记的更新包；用户点了“立即重启”则随后拉起程序。</summary>
    public static void CompletePendingUpdateOnExit()
    {
        var package = s_stagedPackage;
        var restart = s_restartPending;
        s_stagedPackage = null;
        s_restartPending = false;
        if (Environment.ProcessPath is not { Length: > 0 } current) return;

        var launchPath = current;
        if (package is not null)
        {
            var newPath = ResolveNewPath(current, package);
            if (Install(current, newPath, package))
            {
                launchPath = newPath;
            }
            else
            {
                launchPath = File.Exists(current) || !File.Exists(current + BackupSuffix) ? current : current + BackupSuffix;
                TryRun(() => File.WriteAllText(launchPath + FailedSuffix, DateTimeOffset.Now.ToString("O")));
            }
        }

        if (!restart) return;
        try
        {
            // 程序以管理员权限启动（manifest），必须经 ShellExecute 才能触发 UAC
            Process.Start(new ProcessStartInfo(launchPath) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 拉不起来（如用户在 UAC 中取消）：手动再开即可
        }
    }

    /// <summary>把更新包落地到 newPath。成功返回 true；失败时 current 保持可用。</summary>
    public static bool Install(string current, string newPath, string package)
    {
        var sideBySide = !string.Equals(newPath, current, StringComparison.OrdinalIgnoreCase);
        var staging = newPath + StagingSuffix;
        try
        {
            File.Copy(package, staging, overwrite: true);
            if (new FileInfo(staging).Length != new FileInfo(package).Length)
            {
                TryDelete(staging);
                return false;
            }
        }
        catch (Exception)
        {
            TryDelete(staging);
            return false;
        }

        if (sideBySide)
        {
            try { File.Move(staging, newPath, overwrite: true); }
            catch (Exception)
            {
                TryDelete(staging);
                return false;
            }
            TryRun(() => File.WriteAllText(newPath + ReplacesSuffix, Path.GetFileName(current)));
        }
        else
        {
            var backup = current + BackupSuffix;
            try
            {
                TryDelete(backup);
                File.Move(current, backup);
            }
            catch (Exception)
            {
                TryDelete(staging);
                return false;
            }
            try { File.Move(staging, current); }
            catch (Exception)
            {
                TryRun(() => File.Move(backup, current));
                TryDelete(staging);
                return false;
            }
        }

        TryDelete(package);
        return true;
    }

    /// <summary>上次退出时更新是否落地失败（只报告一次：读取后即清除标记）。</summary>
    public static bool ConsumeFailureMarker()
    {
        if (Environment.ProcessPath is not { Length: > 0 } path) return false;
        return ConsumeFailureMarker(path);
    }

    public static bool ConsumeFailureMarker(string path)
    {
        var marker = path + FailedSuffix;
        if (!File.Exists(marker)) return false;
        TryDelete(marker);
        return true;
    }

    /// <summary>启动时善后：清掉 .old / .new；文件名变了的更新按标记删除旧版本文件（删不掉就保留标记，下次再试）。</summary>
    public static void CleanupPreviousVersion()
    {
        if (Environment.ProcessPath is { Length: > 0 } path) CleanupPreviousVersion(path);
    }

    public static void CleanupPreviousVersion(string path)
    {
        TryDelete(path + BackupSuffix);
        TryDelete(path + StagingSuffix);
        var marker = path + ReplacesSuffix;
        if (!File.Exists(marker)) return;
        try
        {
            var oldName = File.ReadAllText(marker).Trim();
            // 只处理同目录、符合发布产物命名、且不是自己的文件：标记内容不可信时什么都不动
            if (oldName.Length > 0 && oldName == Path.GetFileName(oldName) &&
                ReleaseArtifactName().IsMatch(oldName) &&
                !string.Equals(oldName, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
            {
                var oldPath = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, oldName);
                if (File.Exists(oldPath)) File.Delete(oldPath);
            }
            File.Delete(marker);
        }
        catch (Exception)
        {
            // 旧文件仍被占用等：保留标记，下次启动再试
        }
    }

    private static void TryRun(Action action)
    {
        try { action(); } catch (Exception) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    [GeneratedRegex(@"^NetDeck-v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?-win-x64\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseArtifactName();
}
