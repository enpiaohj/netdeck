using NetDeck.Application;
using NetDeck.Capture;

namespace NetDeck.Domain.Tests;

public class CaptureFolderNamingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nd-capname-" + Guid.NewGuid().ToString("N"));

    public CaptureFolderNamingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private static readonly DateTimeOffset Now = new(2026, 12, 8, 15, 30, 12, TimeSpan.Zero);

    [Fact]
    public void 文件夹名_日期时间类型目标()
    {
        var local = Now.ToLocalTime();
        Assert.Equal($"{local:yyyy-MM-dd_HHmmss}_抓包_192.0.2.11", CaptureFolderNaming.FolderName(Now, "192.0.2.11", false));
        Assert.Equal($"{local:yyyy-MM-dd_HHmmss}_实时抓包_192.0.2.11", CaptureFolderNaming.FolderName(Now, "192.0.2.11", true));
    }

    [Fact]
    public void 文件夹名_IPv6冒号替换为连字符()
    {
        Assert.EndsWith("_抓包_2001-db8-1", CaptureFolderNaming.FolderName(Now, "2001:db8::1", false));
    }

    [Fact]
    public void 路径_按日期归档且同名不覆盖()
    {
        var first = CaptureFolderNaming.UniquePath(_root, Now, "10.0.0.1", false);
        Assert.Equal(CaptureFolderNaming.DayFolder(Now), Path.GetFileName(Path.GetDirectoryName(first)));
        Directory.CreateDirectory(first);
        var second = CaptureFolderNaming.UniquePath(_root, Now, "10.0.0.1", false);
        Assert.NotEqual(first, second);
        Assert.EndsWith("-2", second);
    }

    private string MakeCapture(string runId, DateTimeOffset when)
    {
        var dir = CaptureFolderNaming.UniquePath(_root, when, "10.0.0.1", false);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, CaptureFolderNaming.ParamsFileName), "{\"RunId\":\"" + runId + "\"}");
        File.WriteAllText(Path.Combine(dir, "capture.etl"), "x");
        return dir;
    }

    [Fact]
    public void 清理_删除超期的新布局抓包文件夹并移除空日期目录_保留用户文件()
    {
        var old = MakeCapture(Guid.NewGuid().ToString("N"), Now.AddDays(-60));
        var recent = MakeCapture(Guid.NewGuid().ToString("N"), DateTimeOffset.Now);
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-60));
        var userDir = Path.Combine(_root, CaptureFolderNaming.DayFolder(Now.AddDays(-60)), "2020-01-01_000000_我的文件");
        Directory.CreateDirectory(userDir);
        File.WriteAllText(Path.Combine(userDir, "keep.txt"), "x");
        Directory.SetLastWriteTimeUtc(userDir, DateTime.UtcNow.AddDays(-60));

        var deleted = RetentionCleaner.PurgeEvidence(_root, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
        Assert.True(File.Exists(Path.Combine(userDir, "keep.txt"))); // 没有抓包标识文件，不动
    }

    [Fact]
    public void 按任务ID删除_能找到新布局的抓包文件夹()
    {
        var id = Guid.NewGuid().ToString("N");
        var dir = MakeCapture(id, Now);
        var other = MakeCapture(Guid.NewGuid().ToString("N"), Now.AddMinutes(5));

        Assert.True(RetentionCleaner.TryDeleteEvidenceFolder(_root, id));
        Assert.False(Directory.Exists(dir));
        Assert.True(Directory.Exists(other));
        Assert.False(RetentionCleaner.TryDeleteEvidenceFolder(_root, Guid.NewGuid().ToString("N")));
    }
}
