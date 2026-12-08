using NetDeck.Application;
using Xunit;

namespace NetDeck.Domain.Tests;

/// <summary>目标清单文本格式、标签与旧清单文件导入。</summary>
public class TargetListTests
{
    [Fact]
    public void Parse_一行一个地址_忽略注释与空行_去重()
    {
        var result = TargetListText.Parse("""
            # 生产环境
            192.0.2.11
            192.0.2.15   fs01
            dc01.corp.example.com

            192.0.2.11
            """);

        Assert.Empty(result.Errors);
        Assert.Equal(["192.0.2.11", "192.0.2.15", "dc01.corp.example.com"], result.Hosts);
    }

    [Fact]
    public void Parse_行内说明不参与测试_保留host_port写法()
    {
        var result = TargetListText.Parse("fs01:445 只测 SMB\n[::1]:443");

        Assert.Empty(result.Errors);
        Assert.Equal(["fs01:445", "[::1]:443"], result.Hosts);
    }

    [Fact]
    public void Parse_无法识别的行报行号_不进入结果()
    {
        var result = TargetListText.Parse("192.0.2.11\n这不是主机名!\n192.0.2.15");

        Assert.Equal(["192.0.2.11", "192.0.2.15"], result.Hosts);
        var error = Assert.Single(result.Errors);
        Assert.Contains("第 2 行", error);
        Assert.Contains("这不是主机名!", error);
    }

    [Fact]
    public void Parse_空文本返回空结果()
    {
        var result = TargetListText.Parse(null);
        Assert.Empty(result.Hosts);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void ParseTags_按分隔符拆分_去重_最多五个_每个截断到12字符()
    {
        var tags = TargetListText.ParseTags("域控, 生产、域控;测试 环境 这真的很长的标签名称");

        Assert.Equal(["域控", "生产", "测试", "环境", "这真的很长的标签名称"], tags);
    }

    [Fact]
    public void Format_往返一致()
    {
        var hosts = new[] { "192.0.2.11", "fs01", "[::1]:443" };
        Assert.Equal(hosts, TargetListText.Parse(TargetListText.Format(hosts)).Hosts);
    }

    [Fact]
    public void ImportFile_读取每行一个地址的文本清单()
    {
        var path = Path.Combine(Path.GetTempPath(), "netdeck-servers-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(path, "192.0.2.11\r\n192.0.2.15\r\n");
            var imported = TargetListText.ImportFile(path);
            Assert.Null(imported.ReadError);
            Assert.Equal(["192.0.2.11", "192.0.2.15"], imported.Hosts);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { /* 清理失败不影响结果 */ }
        }
    }

    [Fact]
    public void ImportFile_文件不存在时返回可显示的错误()
    {
        var imported = TargetListText.ImportFile(Path.Combine(Path.GetTempPath(), "netdeck-missing-" + Guid.NewGuid().ToString("N")));
        Assert.NotNull(imported.ReadError);
        Assert.Empty(imported.Hosts);
    }
}
