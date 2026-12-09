using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using NetDeck.Application;
using NetDeck.Domain;
using NetDeck.Probes;
using NetDeck.Probes.DnsProtocol;
using NetDeck.Reporting;
using Xunit;

namespace NetDeck.Domain.Tests;

/// <summary>常用任务、两次结果对比、Excel 导出、DNS 对比与源地址对比报告命名。</summary>
public sealed class FeatureTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "netdeck-feature-tests-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    // ---- 构造辅助 ----

    private static ProbeRun Probe(
        RunId id, string target, int port, TransportOutcome transport,
        ProtocolOutcome protocol = ProtocolOutcome.NotExecuted, int elapsedMs = 30)
    {
        return new ProbeRun
        {
            RunId = id,
            Parameters = new ProbeParameters
            {
                ProbeType = ProbeType.TcpConnect,
                RequestedTarget = $"{target}:{port}",
                Port = port,
            },
            State = ProbeState.Completed,
            Transport = transport,
            Protocol = protocol,
            StartUtc = Start,
            EndUtc = Start.AddMilliseconds(elapsedMs),
            SourceAddress = "192.0.2.100",
        };
    }

    private static DiagnosisRun Run(string target, int port, TransportOutcome transport,
        int elapsedMs = 30, string label = RunLabels.QuickTest)
    {
        var id = RunId.New();
        var run = new DiagnosisRun
        {
            Id = id,
            SourceHost = "test-host",
            RequestedTarget = $"{target}:{port}",
            AppVersion = "0.1.0-dev.test",
            Label = label,
            StartUtc = Start,
            EndUtc = Start.AddSeconds(1),
            State = RunState.Completed,
        };
        run.Probes.Add(Probe(id, target, port, transport, elapsedMs: elapsedMs));
        return run;
    }

    // ---- 常用任务 ----

    [Fact]
    public async Task SavedTaskStore_OverwritesSameName_AndKeepsId()
    {
        var store = new SavedTaskStore(null);
        var first = await store.SaveAsync("机房巡检", "porttest", ["fs01", "dc01"],
            new SavedTaskConfig { ExtraPorts = "tcp/445" });
        var second = await store.SaveAsync("机房巡检", "porttest", ["fs01"],
            new SavedTaskConfig { ExtraPorts = "tcp/443" });

        Assert.Equal(first.Id, second.Id);
        var item = Assert.Single(store.All);
        Assert.Equal(["fs01"], item.Targets);
        Assert.Equal("tcp/443", item.Config.ExtraPorts);
        Assert.Equal("端口测试", item.KindLabel);
        Assert.Equal("porttest", item.PageKey);
    }

    [Fact]
    public async Task SavedTaskStore_ValidatesNameAndTargets()
    {
        var store = new SavedTaskStore(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync("  ", "porttest", ["fs01"], new SavedTaskConfig()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync("空任务", "porttest", [" ", ""], new SavedTaskConfig()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync(new string('a', SavedTask.MaxNameLength + 1), "porttest", ["fs01"],
                new SavedTaskConfig()));
    }

    [Fact]
    public async Task SavedTaskStore_Delete_And_ScenariosMapToScenarioPage()
    {
        var store = new SavedTaskStore(null);
        var task = await store.SaveAsync("域控登录", "scenario", ["dc01"],
            new SavedTaskConfig { ScenarioId = "builtin.ad-client-dc", Domain = "corp.example.com" });
        Assert.Equal("scenario", task.PageKey);
        Assert.Equal("场景诊断", task.KindLabel);

        Assert.True(await store.DeleteAsync(task.Id));
        Assert.Empty(store.All);
        Assert.False(await store.DeleteAsync(task.Id));
    }

    // ---- 两次结果对比 ----

    [Fact]
    public void RunComparison_FlagsWorsenedImprovedAndLatencyChange()
    {
        var before = Run("10.0.0.5", 445, TransportOutcome.Success, elapsedMs: 30);
        var after = Run("10.0.0.5", 445, TransportOutcome.Refused, elapsedMs: 30);

        var comparison = RunComparison.Compare(before, after);
        var row = Assert.Single(comparison.Rows);
        Assert.Equal(ComparisonKind.Worsened, row.Kind);
        Assert.Equal("变差", RunComparison.KindText(row.Kind));
        Assert.Equal(1, comparison.Count(ComparisonKind.Worsened));
        Assert.Contains("变差", comparison.Summary);

        var improved = RunComparison.Compare(after, before);
        Assert.Equal(ComparisonKind.Improved, Assert.Single(improved.Rows).Kind);
    }

    [Fact]
    public void RunComparison_ReportsLatencyChangeOnlyAboveThreshold()
    {
        var baseline = Run("10.0.0.5", 445, TransportOutcome.Success, elapsedMs: 40);
        var slower = Run("10.0.0.5", 445, TransportOutcome.Success, elapsedMs: 200);
        var similar = Run("10.0.0.5", 445, TransportOutcome.Success, elapsedMs: 45);

        Assert.Equal(ComparisonKind.Changed, Assert.Single(RunComparison.Compare(baseline, slower).Rows).Kind);
        Assert.Equal(ComparisonKind.Same, Assert.Single(RunComparison.Compare(baseline, similar).Rows).Kind);
    }

    [Fact]
    public void RunComparison_MatchesDuplicatesAndMissingChecks()
    {
        var id = RunId.New();
        var before = new DiagnosisRun
        {
            Id = id, SourceHost = "h", RequestedTarget = "10.0.0.5", AppVersion = "t", StartUtc = Start,
        };
        before.Probes.Add(Probe(id, "10.0.0.5", 445, TransportOutcome.Success));
        before.Probes.Add(Probe(id, "10.0.0.5", 445, TransportOutcome.Success));

        var after = new DiagnosisRun
        {
            Id = RunId.New(), SourceHost = "h", RequestedTarget = "10.0.0.5", AppVersion = "t",
            StartUtc = Start.AddMinutes(5),
        };
        after.Probes.Add(Probe(after.Id, "10.0.0.5", 445, TransportOutcome.Success));
        after.Probes.Add(Probe(after.Id, "10.0.0.5", 3389, TransportOutcome.Success));

        var rows = RunComparison.Compare(before, after).Rows;
        Assert.Single(rows, r => r.Kind == ComparisonKind.Same);
        Assert.Single(rows, r => r.Kind == ComparisonKind.Added);
        Assert.Single(rows, r => r.Kind == ComparisonKind.Removed);
    }

    // ---- Excel 导出 ----

    [Fact]
    public void Xlsx_HasFrozenHeaderInlineStringsAndNoInvalidXmlCharacters()
    {
        var run = Run("10.0.0.5", 445, TransportOutcome.Success);
        var bytes = ReportBuilder.BuildXlsx(run);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("[Content_Types].xml"));
        Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
        var sheet = ReadEntry(zip, "xl/worksheets/sheet1.xml");

        var doc = XDocument.Parse(sheet);
        Assert.Contains("TCP 连接 445", sheet);
        Assert.Contains("10.0.0.5", sheet);
        Assert.Contains("可连接", sheet);
        Assert.Contains("下一步", sheet);
        Assert.Contains("对应的协议检查", sheet);
        Assert.Contains("inlineStr", sheet);
        Assert.NotNull(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "pane"));
        Assert.NotNull(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "autoFilter"));

        // 控制字符不得写入 XML（Excel 会判定文件损坏）
        var dirty = XlsxWriter.Build(new XlsxSheet("测试", ["列"],
            [[new XlsxCell("前\u0001后")]]));
        using var dirtyZip = new ZipArchive(new MemoryStream(dirty), ZipArchiveMode.Read);
        var dirtySheet = ReadEntry(dirtyZip, "xl/worksheets/sheet1.xml");
        Assert.DoesNotContain('\u0001', dirtySheet);
        Assert.Contains("前后", dirtySheet);
    }

    [Fact]
    public void SummaryXlsx_IncludesEveryRun()
    {
        var runs = new[]
        {
            Run("10.0.0.5", 445, TransportOutcome.Success),
            Run("10.0.0.6", 1433, TransportOutcome.Timeout),
        };

        var bytes = ReportBuilder.BuildSummaryXlsx(runs);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var sheet = ReadEntry(zip, "xl/worksheets/sheet1.xml");
        Assert.Contains("10.0.0.5", sheet);
        Assert.Contains("10.0.0.6", sheet);
        Assert.Contains("检查项", sheet);
    }

    private static string ReadEntry(ZipArchive zip, string path)
    {
        using var reader = new StreamReader(zip.GetEntry(path)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ---- DNS 对比 ----

    [Fact]
    public void DnsComparison_DetectsInconsistentAnswerSets()
    {
        var same = new DnsComparison("fs01.corp.example.com", DnsRecordType.A,
        [
            Result("10.0.0.1", ["10.0.0.10"], DnsQueryStatus.Success),
            Result("10.0.0.2", ["10.0.0.10"], DnsQueryStatus.Success),
        ]);
        Assert.False(same.Inconsistent);
        Assert.Equal("10.0.0.10", same.CommonAddresses);
        Assert.Contains("一致", same.Summary);

        var different = new DnsComparison("fs01.corp.example.com", DnsRecordType.A,
        [
            Result("10.0.0.1", ["10.0.0.10"], DnsQueryStatus.Success),
            Result("10.0.0.2", ["10.0.0.20"], DnsQueryStatus.Success),
        ]);
        Assert.True(different.Inconsistent);
        Assert.Null(different.CommonAddresses);
        Assert.Contains("不一致", different.Summary);

        var mixed = new DnsComparison("fs01.corp.example.com", DnsRecordType.A,
        [
            Result("10.0.0.1", ["10.0.0.10"], DnsQueryStatus.Success),
            Result("10.0.0.2", [], DnsQueryStatus.NameError),
        ]);
        Assert.False(mixed.Inconsistent);
        Assert.Contains("1 台返回结果", mixed.Summary);
    }

    private static DnsQueryResult Result(string server, string[] addresses, DnsQueryStatus status) =>
        new(server, status, addresses, 5, status == DnsQueryStatus.Success ? "NOERROR" : "NXDOMAIN",
            status == DnsQueryStatus.Success ? "已返回地址" : "名称不存在");

    [Fact]
    public void DnsCompareService_ParsesMixedServerText()
    {
        var (servers, invalid) = DnsCompareService.ParseServers("10.0.0.1; 10.0.0.2\nbogus, 2001:db8::53");
        Assert.Equal(3, servers.Count);
        Assert.Single(invalid);
    }

    // ---- 源地址对比的报告命名 ----

    [Fact]
    public void SourceCompareRun_ReportNameUsesEndpointAndCategory()
    {
        var id = RunId.New();
        var run = new DiagnosisRun
        {
            Id = id, SourceHost = "h", RequestedTarget = "10.0.0.5、10.0.0.6（2 张网卡）",
            AppVersion = "t", Label = RunLabels.SourceCompare, StartUtc = Start,
        };
        run.Probes.Add(Probe(id, "10.0.0.5", 445, TransportOutcome.Success));
        run.Probes.Add(Probe(id, "10.0.0.6", 443, TransportOutcome.Success));

        var name = ReportNaming.BuildBaseName(run);
        Assert.Contains("源地址对比", name);
        Assert.DoesNotContain("2 张网卡", name);
    }
}
