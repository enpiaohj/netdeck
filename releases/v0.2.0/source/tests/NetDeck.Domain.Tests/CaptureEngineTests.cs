using NetDeck.Capture;

namespace NetDeck.Domain.Tests;

public class CaptureEngineTests
{
    [Fact]
    public void Netsh候选_带目标IP与截断字节()
    {
        var c = CaptureHostProgram.BuildNetshStartArgCandidates(@"C:\w\a.etl", "192.0.2.11", 256, 128);
        Assert.Equal(3, c.Count);
        Assert.Contains("capture=yes", c[0]);
        Assert.Contains(@"tracefile=C:\w\a.etl", c[0]);
        Assert.Contains("maxsize=256", c[0]);
        Assert.Contains("IPv4.Address=192.0.2.11", c[0]);
        Assert.Contains("packettruncatebytes=128", c[0]);
        Assert.DoesNotContain(c[1], x => x.StartsWith("packettruncatebytes"));
        Assert.DoesNotContain("report=disabled", c[2]);
    }

    [Fact]
    public void Netsh候选_IPv6使用IPv6地址过滤且零截断不传参数()
    {
        var c = CaptureHostProgram.BuildNetshStartArgCandidates(@"C:\w\a.etl", "2001:db8::1", 64, 0);
        Assert.Equal(2, c.Count);
        Assert.Contains("IPv6.Address=2001:db8::1", c[0]);
        Assert.DoesNotContain(c[0], x => x.StartsWith("packettruncatebytes"));
    }

    [Fact]
    public void 参数校验_netsh不支持实时显示且引擎值受限()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nd-cap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CaptureParams P(string engine, string mode) => new()
            {
                RunId = "0123456789abcdef", WorkingDirectory = dir, StopEventName = "Local-x",
                Engine = engine, Mode = mode,
            };
            Assert.Empty(P("netsh", "record").Validate());
            Assert.Empty(P("pktmon", "live").Validate());
            Assert.Contains(P("netsh", "live").Validate(), e => e.Contains("netsh"));
            Assert.Contains(P("other", "record").Validate(), e => e.Contains("引擎"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 引擎解析_显式选择优先()
    {
        Assert.Equal("netsh", PktmonCaptureController.ResolveEngine("netsh"));
        Assert.Equal("pktmon", PktmonCaptureController.ResolveEngine("pktmon"));
        Assert.Contains(PktmonCaptureController.ResolveEngine("auto"), new[] { "pktmon", "netsh" });
    }
}
