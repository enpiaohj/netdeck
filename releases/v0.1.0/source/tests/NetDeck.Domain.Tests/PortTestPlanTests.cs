using NetDeck.Application;

namespace NetDeck.Domain.Tests;

/// <summary>端口测试的目标解析与“主机 × 端口”展开。</summary>
public class PortTestPlanTests
{
    [Fact]
    public void 按空白逗号分号换行拆分并忽略注释()
    {
        var items = TargetTokens.Split("dc01, fs01；10.0.0.5:1433\n# 注释\nweb01 # 备注\r\n");
        Assert.Equal(["dc01", "fs01", "10.0.0.5:1433", "web01"], items);
    }

    [Theory]
    [InlineData("dc01", "dc01", null)]
    [InlineData("dc01.corp.example.com", "dc01.corp.example.com", null)]
    [InlineData("192.0.2.11", "192.0.2.11", null)]
    [InlineData("fs01:445", "fs01", 445)]
    [InlineData("[fe80::1]:3389", "fe80::1", 3389)]
    [InlineData("fe80::1", "fe80::1", null)]
    public void 有效目标(string text, string host, int? port)
    {
        var t = TargetTokens.Parse(text);
        Assert.True(t.IsValid, t.Error);
        Assert.Equal(host, t.Host);
        Assert.Equal(port, t.Port);
    }

    [Theory]
    [InlineData("192.168.1.300", "IP 地址无效")]
    [InlineData("10.0.0", "IP 地址无效")]
    [InlineData("fs01:70000", "端口应为 1–65535")]
    [InlineData("fs01:abc", "端口应为 1–65535")]
    [InlineData("bad host!", "无法识别的主机名")]
    [InlineData("-dc01", "无法识别的主机名")]
    [InlineData(":445", "主机为空")]
    public void 无效目标就地说明原因(string text, string error)
    {
        var t = TargetTokens.Parse(text);
        Assert.False(t.IsValid);
        Assert.Equal(error, t.Error);
    }

    private static readonly PortEntry Smb = new(PortProtocol.Tcp, 445, "SMB");
    private static readonly PortEntry Ldap = new(PortProtocol.Tcp, 389, "LDAP");

    [Fact]
    public void 主机乘端口展开且无效目标不参与()
    {
        var plan = PortTestPlans.Build(TargetTokens.ParseAll("dc01 fs01 bad! dc01"), [Ldap, Smb]);
        Assert.Null(plan.Error);
        Assert.Equal(["dc01", "fs01"], plan.Hosts);
        Assert.Equal(4, plan.Targets.Count);
        Assert.Equal([Ldap, Smb], plan.Columns);
    }

    [Fact]
    public void 带端口的目标只测该端口并追加列()
    {
        var plan = PortTestPlans.Build(TargetTokens.ParseAll("dc01 sql01:1433"), [Smb]);
        Assert.Equal(2, plan.Targets.Count);
        Assert.Equal([445, 1433], plan.Columns.Select(c => c.Port));
        Assert.Single(plan.Targets, t => t.Host == "sql01");
    }

    [Fact]
    public void 没有端口时给出可执行的提示()
    {
        var plan = PortTestPlans.Build(TargetTokens.ParseAll("dc01"), []);
        Assert.Empty(plan.Targets);
        Assert.Contains("端口包", plan.Error);
    }

    [Fact]
    public void 未使用的端口列不显示()
    {
        var plan = PortTestPlans.Build(TargetTokens.ParseAll("sql01:1433"), [Smb]);
        Assert.Equal([1433], plan.Columns.Select(c => c.Port));
    }
}
