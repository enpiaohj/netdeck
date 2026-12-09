using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using NetDeck.Application;
using Xunit;

namespace NetDeck.Domain.Tests;

public sealed class UpdateInstallTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "netdeck-upd-" + Guid.NewGuid().ToString("N"));

    public UpdateInstallTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Write(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class FakeHandler(byte[] body, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new ByteArrayContent(body) });
    }

    private const string Release = """
        {"tag_name":"v0.2.0","html_url":"https://github.com/enpiaohj/netdeck/releases/tag/v0.2.0","assets":[
         {"name":"NetDeck-v0.2.0-win-x64.exe","browser_download_url":"https://github.com/x/e.exe","size":10,"digest":"sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"},
         {"name":"NetDeck-v0.2.0-win-x64.zip","browser_download_url":"https://github.com/x/z.zip","size":5,"digest":"sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]}
        """;

    [Fact]
    public void Parse_优先选择带摘要的ZIP()
    {
        var r = UpdateChecker.Parse(Release, "0.1.0");
        Assert.Equal("NetDeck-v0.2.0-win-x64.zip", r.Asset!.Name);
        Assert.Equal(new string('b', 64), r.Asset.Sha256);
    }

    [Fact]
    public void Parse_没有摘要时不提供自动更新()
    {
        var json = """{"tag_name":"v0.2.0","assets":[{"name":"NetDeck-v0.2.0-win-x64.exe","browser_download_url":"https://github.com/x/e.exe","size":10}]}""";
        Assert.Null(UpdateChecker.Parse(json, "0.1.0").Asset);
    }

    [Fact]
    public async Task Download_校验通过并解出ZIP内的exe()
    {
        var exe = "MZ-fake-exe"u8.ToArray();
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var w = z.CreateEntry("NetDeck-v0.2.0-win-x64.exe").Open()) w.Write(exe);
            using (var other = z.CreateEntry("../evil.txt").Open()) other.Write("x"u8);
        }
        var zip = ms.ToArray();
        var asset = new UpdateAsset("NetDeck-v0.2.0-win-x64.zip", "https://github.com/x/z.zip", zip.Length, Sha(zip));
        var path = await UpdateDownloader.DownloadAsync(asset, null, default, new FakeHandler(zip), _dir);
        Assert.Equal(exe, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(_dir, "NetDeck-v0.2.0-win-x64.zip.download")));
    }

    [Fact]
    public async Task Download_摘要不一致时丢弃()
    {
        var data = "abc"u8.ToArray();
        var asset = new UpdateAsset("NetDeck-v0.2.0-win-x64.exe", "https://github.com/x/e.exe", data.Length, new string('0', 64));
        await Assert.ThrowsAsync<UpdateVerificationException>(() =>
            UpdateDownloader.DownloadAsync(asset, null, default, new FakeHandler(data), _dir));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Download_拒绝非GitHub地址()
    {
        var asset = new UpdateAsset("a.exe", "https://evil.example/a.exe", 1, new string('0', 64));
        await Assert.ThrowsAsync<UpdateVerificationException>(() =>
            UpdateDownloader.DownloadAsync(asset, null, default, new FakeHandler([1]), _dir));
    }

    [Theory]
    [InlineData("NetDeck-v0.1.0-win-x64.exe", "NetDeck-v0.2.0-win-x64.exe.download", "NetDeck-v0.2.0-win-x64.exe")]
    [InlineData("NetDeck-v0.2.0-rc.1-win-x64.exe", "NetDeck-v0.2.0-win-x64.exe.download", "NetDeck-v0.2.0-win-x64.exe")]
    [InlineData("NetDeck.exe", "NetDeck-v0.2.0-win-x64.exe.download", "NetDeck.exe")]
    public void ResolveNewPath_文件名跟随版本或保持原名(string current, string package, string expected) =>
        Assert.Equal(Path.Combine(_dir, expected),
            UpdateInstaller.ResolveNewPath(Path.Combine(_dir, current), Path.Combine(_dir, package)));

    [Fact]
    public void Install_文件名变化时并排落地并留下善后标记()
    {
        var current = Write("NetDeck-v0.1.0-win-x64.exe", "old");
        var package = Write("NetDeck-v0.2.0-win-x64.exe.download", "new-content");
        var target = Path.Combine(_dir, "NetDeck-v0.2.0-win-x64.exe");
        Assert.True(UpdateInstaller.Install(current, target, package));
        Assert.Equal("new-content", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(current));
        Assert.False(File.Exists(package));

        UpdateInstaller.CleanupPreviousVersion(target);
        Assert.False(File.Exists(current));
        Assert.False(File.Exists(target + ".replaces"));
    }

    [Fact]
    public void Install_原地替换并在善后时删除旧文件()
    {
        var current = Write("NetDeck.exe", "old");
        var package = Write("NetDeck-v0.2.0-win-x64.exe.download", "new-content");
        Assert.True(UpdateInstaller.Install(current, current, package));
        Assert.Equal("new-content", File.ReadAllText(current));
        Assert.Equal("old", File.ReadAllText(current + ".old"));
        UpdateInstaller.CleanupPreviousVersion(current);
        Assert.False(File.Exists(current + ".old"));
    }

    [Fact]
    public void Cleanup_不信任标记中的路径()
    {
        var current = Write("NetDeck-v0.2.0-win-x64.exe", "x");
        var victim = Write("keep.txt", "keep");
        File.WriteAllText(current + ".replaces", @"..\keep.txt");
        UpdateInstaller.CleanupPreviousVersion(current);
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public void FailureMarker_只报告一次()
    {
        var current = Write("NetDeck.exe", "x");
        File.WriteAllText(current + ".update-failed", "t");
        Assert.True(UpdateInstaller.ConsumeFailureMarker(current));
        Assert.False(UpdateInstaller.ConsumeFailureMarker(current));
    }
}
