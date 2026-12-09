using NetDeck.Application;
using Xunit;

namespace NetDeck.Domain.Tests;

public sealed class UpdateCheckerTests
{
    [Theory]
    [InlineData("0.1.0", "v0.2.0", true)]
    [InlineData("0.2.0", "v0.2.0", false)]
    [InlineData("0.2.0-rc.1", "v0.2.0", true)]
    [InlineData("0.2.0", "v0.2.0-rc.2", false)]
    [InlineData("0.2.0-dev.abc1234", "0.2.0", true)]
    [InlineData("0.10.0", "v0.9.9", false)]
    [InlineData("0.1.0", "垃圾", false)]
    public void IsNewer_按语义版本比较(string current, string latest, bool expected) =>
        Assert.Equal(expected, UpdateChecker.IsNewer(current, latest));

    [Fact]
    public void Parse_读取标签与链接()
    {
        var r = UpdateChecker.Parse(
            """{"tag_name":"v0.2.0","html_url":"https://github.com/enpiaohj/netdeck/releases/tag/v0.2.0"}""", "0.1.0");
        Assert.True(r.IsNewer);
        Assert.Equal("0.2.0", r.LatestVersion);
        Assert.EndsWith("/v0.2.0", r.ReleaseUrl);
    }

    [Fact]
    public void Parse_链接不在本仓库时回退到发布页()
    {
        var r = UpdateChecker.Parse("""{"tag_name":"v0.2.0","html_url":"https://evil.example/x"}""", "0.1.0");
        Assert.Equal("https://github.com/enpiaohj/netdeck/releases", r.ReleaseUrl);
    }

    [Fact]
    public void Parse_无效响应抛出异常() =>
        Assert.Throws<InvalidOperationException>(() => UpdateChecker.Parse("""{"tag_name":"abc"}""", "0.1.0"));

    [Fact]
    public void 自动检查更新默认关闭() => Assert.False(new AppSettings().AutoCheckUpdates);

    [Fact]
    public void DescribeFailure_区分频率受限与超时()
    {
        Assert.Contains("频率", UpdateChecker.DescribeFailure(
            new HttpRequestException("x", null, System.Net.HttpStatusCode.Forbidden)));
        Assert.Contains("超时", UpdateChecker.DescribeFailure(new TaskCanceledException()));
    }
}
