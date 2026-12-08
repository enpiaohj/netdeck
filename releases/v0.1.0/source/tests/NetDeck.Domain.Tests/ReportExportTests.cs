using System.Net;
using System.Text.Json;
using NetDeck.Application;
using NetDeck.Domain;
using NetDeck.Persistence;
using NetDeck.Reporting;
using Xunit;

namespace NetDeck.Domain.Tests;

/// <summary>报告命名、输出位置、任务记录构建、数据库往返、报告与剪贴板文本。</summary>
public sealed class ReportExportTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "netdeck-report-tests-" + Guid.NewGuid().ToString("N"));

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

    private static readonly DateTimeOffset Start = new(2026, 9, 29, 7, 30, 12, TimeSpan.Zero);

    private static ProbeRun Probe(RunId id, ProbeType type, string target, int? port,
        TransportOutcome transport, ProtocolOutcome protocol = ProtocolOutcome.NotExecuted)
    {
        var probe = new ProbeRun
        {
            RunId = id,
            Parameters = new ProbeParameters { ProbeType = type, RequestedTarget = target, Port = port },
            State = ProbeState.Completed,
            Transport = transport,
            Protocol = protocol,
            StartUtc = Start,
            EndUtc = Start.AddMilliseconds(42),
            ResolvedAddresses = ["192.0.2.15"],
            SourceAddress = "192.0.2.100",
        };
        probe.AddObservation(Observation.Now("已发送 SYN，已收到 SYN/ACK", "TcpConnect"));
        return probe;
    }

    private static DiagnosisRun QuickTcp(string target = "192.0.2.15:445", int port = 445,
        TransportOutcome transport = TransportOutcome.Success)
    {
        var id = RunId.New();
        return FreeRunFactory.Create(id, RunLabels.QuickTest, target,
            [Probe(id, ProbeType.TcpConnect, target.Split(':')[0], port, transport)],
            IPAddress.Parse("192.0.2.100"), Start);
    }

    private static DiagnosisRun Batch(params (string Host, int Port, TransportOutcome Outcome)[] items)
    {
        var id = RunId.New();
        var probes = items.Select(i => Probe(id, ProbeType.TcpConnect, $"{i.Host}:{i.Port}", i.Port, i.Outcome)).ToList();
        return FreeRunFactory.Create(id, RunLabels.Batch, "批量任务", probes, null, Start);
    }

    // ---- 命名 ----

    [Fact]
    public void BaseName_QuickTcp_UsesTimeSourceTargetAndPort()
    {
        var run = QuickTcp();
        var name = ReportNaming.BuildBaseName(run);

        var expectedTime = Start.ToLocalTime().ToString("yyyy-MM-dd_HHmmss");
        Assert.Equal($"{expectedTime}_192.0.2.100→192.0.2.15_TCP-445", name);
    }

    [Fact]
    public void BaseName_WithoutSourceAddress_FallsBackToSourceHost()
    {
        var id = RunId.New();
        var run = FreeRunFactory.Create(id, RunLabels.QuickTest, "10.0.0.7:445",
            [Probe(id, ProbeType.TcpConnect, "10.0.0.7", 445, TransportOutcome.Success)], null, Start);

        var name = ReportNaming.BuildBaseName(run);

        Assert.Contains($"_{Environment.MachineName}→10.0.0.7_TCP-445", name);
    }

    [Theory]
    [InlineData("192.0.2.15:445", "192.0.2.15")]
    [InlineData("dc01.corp.example.com", "dc01.corp.example.com")]
    [InlineData("[fe80::1]:445", "fe80::1")]
    [InlineData("fe80::1", "fe80::1")]
    [InlineData("https://example.com:8443/path?q=1", "example.com")]
    [InlineData("  10.0.0.1  ", "10.0.0.1")]
    [InlineData("", "未知目标")]
    public void HostOf_HandlesCommonTargetForms(string input, string expected) =>
        Assert.Equal(expected, ReportNaming.HostOf(input));

    [Fact]
    public void BaseName_Ipv6Target_HasNoInvalidFileNameChars()
    {
        var id = RunId.New();
        var run = FreeRunFactory.Create(id, RunLabels.QuickTest, "fe80::1",
            [Probe(id, ProbeType.IcmpPing, "fe80::1", null, TransportOutcome.Success)], null, Start);

        var name = ReportNaming.BuildBaseName(run);

        Assert.DoesNotContain(':', name);
        Assert.All(name, c => Assert.DoesNotContain(c, Path.GetInvalidFileNameChars()));
        Assert.EndsWith("_Ping", name);
    }

    [Fact]
    public void BaseName_PingWithTrace_And_HttpWithTls_JoinShortLabels()
    {
        var id = RunId.New();
        var ping = FreeRunFactory.Create(id, RunLabels.QuickTest, "10.0.0.1",
            [Probe(id, ProbeType.IcmpPing, "10.0.0.1", null, TransportOutcome.Success),
             Probe(id, ProbeType.TraceRoute, "10.0.0.1", null, TransportOutcome.Success)], null, Start);
        var http = FreeRunFactory.Create(id, RunLabels.QuickTest, "example.com",
            [Probe(id, ProbeType.Http, "example.com", null, TransportOutcome.Success),
             Probe(id, ProbeType.Tls, "example.com", null, TransportOutcome.Success)], null, Start);

        Assert.EndsWith("→10.0.0.1_Ping-路径", ReportNaming.BuildBaseName(ping));
        Assert.EndsWith("→example.com_HTTP-TLS", ReportNaming.BuildBaseName(http));
    }

    [Fact]
    public void BaseName_Batch_MultipleHosts_ShowsHostCountAndItemCount()
    {
        var run = Batch(("10.0.0.1", 445, TransportOutcome.Success), ("10.0.0.2", 445, TransportOutcome.Timeout),
            ("10.0.0.2", 1433, TransportOutcome.Success));

        Assert.EndsWith("→2台主机_批量-3项", ReportNaming.BuildBaseName(run));
    }

    [Fact]
    public void BaseName_SingleHostBatch_UsesHostName() =>
        Assert.Contains("→10.0.0.9_批量-2项", ReportNaming.BuildBaseName(
            Batch(("10.0.0.9", 445, TransportOutcome.Success), ("10.0.0.9", 3389, TransportOutcome.Success))));

    [Fact]
    public void BaseName_Scenario_UsesTemplateName()
    {
        var run = QuickTcp();
        run.Scenario = new ScenarioSnapshot
        {
            TemplateId = "sql", TemplateName = "SQL Server", TemplateVersion = "1.0.0", Direction = "客户端 → 服务器", Steps = [],
        };

        Assert.EndsWith("→192.0.2.15_SQL-Server", ReportNaming.BuildBaseName(run));
    }

    [Fact]
    public void BaseName_IsTruncatedToLimit()
    {
        var id = RunId.New();
        var host = new string('a', 300) + ".example.com";
        var run = FreeRunFactory.Create(id, RunLabels.QuickTest, host,
            [Probe(id, ProbeType.Dns, host, null, TransportOutcome.Success)], null, Start);

        Assert.True(ReportNaming.BuildBaseName(run).Length <= ReportNaming.MaxBaseNameLength);
    }

    [Fact]
    public void SummaryBaseName_CountsDistinctHostsAndRuns()
    {
        var runs = new[] { QuickTcp("10.0.0.1:445"), QuickTcp("10.0.0.2:445"), QuickTcp("10.0.0.2:1433", 1433) };

        Assert.EndsWith("_汇总_2台主机_3项任务", ReportNaming.BuildSummaryBaseName(runs, Start));
    }

    // ---- 输出位置 ----

    [Fact]
    public void Location_DefaultsToExecutableFolder_WithDateSubfolder()
    {
        var exeDir = Path.Combine(_dir, "app");
        Directory.CreateDirectory(exeDir);
        var day = new DateTime(2026, 12, 5);

        var result = ReportLocation.Resolve("", exeDir, Path.Combine(_dir, "appdata"), day);

        Assert.Equal(exeDir, result.BaseRoot);
        Assert.Equal(Path.Combine(exeDir, "2026-12-05"), result.Root);
        Assert.Equal(Path.Combine(exeDir, "evidence"), result.EvidenceRoot);
        Assert.False(result.IsCustom);
        Assert.Null(result.Notice);
        Assert.True(Directory.Exists(result.Root));
    }

    [Fact]
    public void Location_CustomDirectory_IsUsedAndCreated()
    {
        var custom = Path.Combine(_dir, "my reports", "sub");
        var day = new DateTime(2026, 12, 5);

        var result = ReportLocation.Resolve(custom, Path.Combine(_dir, "app"), Path.Combine(_dir, "appdata"), day);

        Assert.Equal(custom, result.BaseRoot);
        Assert.Equal(Path.Combine(custom, "2026-12-05"), result.Root);
        Assert.Equal(Path.Combine(custom, "evidence"), result.EvidenceRoot);
        Assert.True(result.IsCustom);
        Assert.True(Directory.Exists(result.Root));
    }

    [Fact]
    public void Location_RelativeCustomPath_FallsBackWithNotice()
    {
        var exeDir = Path.Combine(_dir, "app");
        Directory.CreateDirectory(exeDir);
        var day = new DateTime(2026, 12, 5);

        var result = ReportLocation.Resolve(@"reports\mine", exeDir, Path.Combine(_dir, "appdata"), day);

        Assert.False(result.IsCustom);
        Assert.Equal(exeDir, result.BaseRoot);
        Assert.Equal(Path.Combine(exeDir, "2026-12-05"), result.Root);
        Assert.Contains("不是完整路径", result.Notice);
    }

    [Fact]
    public void Location_UnwritableCustomAndExecutable_FallsBackToAppData()
    {
        // 用“文件”占位使其下无法创建目录：模拟只读的程序目录与无效的自定义位置
        var blockedExe = Path.Combine(_dir, "exe-is-a-file");
        var blockedCustom = Path.Combine(_dir, "custom-is-a-file");
        File.WriteAllText(blockedExe, "x");
        File.WriteAllText(blockedCustom, "x");
        var appData = Path.Combine(_dir, "appdata");
        var day = new DateTime(2026, 12, 5);

        var result = ReportLocation.Resolve(blockedCustom, blockedExe, appData, day);

        Assert.Equal(Path.Combine(appData, "NetDeck", "reports"), result.BaseRoot);
        Assert.Equal(Path.Combine(appData, "NetDeck", "reports", "2026-12-05"), result.Root);
        Assert.False(result.IsCustom);
        Assert.Contains("无法写入自定义报告位置", result.Notice);
        Assert.Contains("程序所在文件夹不可写", result.Notice);
        Assert.True(Directory.Exists(result.Root));
    }

    [Fact]
    public void Settings_Normalize_TrimsReportOutputDirectory_AndToleratesNull()
    {
        Assert.Equal(@"D:\Reports",
            AppSettingsStore.Normalize(new AppSettings { ReportOutputDirectory = @"  D:\Reports  " }).ReportOutputDirectory);
        Assert.Equal("", AppSettingsStore.Normalize(new AppSettings { ReportOutputDirectory = null! }).ReportOutputDirectory);
    }

    [Fact]
    public async Task Settings_ReportOutputDirectory_PersistsAcrossStores()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "set.db"));
        await repository.InitializeAsync();
        await new AppSettingsStore(repository).UpdateAsync(s => s with { ReportOutputDirectory = @"D:\Reports" });

        Assert.Equal(@"D:\Reports", new AppSettingsStore(repository).Current.ReportOutputDirectory);
    }

    [Fact]
    public void Location_NoCreate_DoesNotCreateDirectories_ButStillDetectsUnwritable()
    {
        var exeDir = Path.Combine(_dir, "app2");
        Directory.CreateDirectory(exeDir);
        var day = new DateTime(2026, 12, 5);

        var result = ReportLocation.Resolve("", exeDir, Path.Combine(_dir, "appdata2"), day, create: false);

        Assert.Equal(Path.Combine(exeDir, "2026-12-05"), result.Root);
        Assert.False(Directory.Exists(result.Root));
        Assert.False(Directory.Exists(Path.Combine(_dir, "appdata2")));

        // 程序目录不可写（用文件占位）时，不创建也能判定并回退，且不创建回退目录
        var blocked = Path.Combine(_dir, "exe-file");
        File.WriteAllText(blocked, "x");
        var fallback = ReportLocation.Resolve("", blocked, Path.Combine(_dir, "appdata3"), day, create: false);
        Assert.Equal(Path.Combine(_dir, "appdata3", "NetDeck", "reports", "2026-12-05"), fallback.Root);
        Assert.False(Directory.Exists(fallback.Root));
        Assert.Contains("程序所在文件夹不可写", fallback.Notice);
    }

    [Fact]
    public void EvidenceRoot_IsSubfolderOfReportRoot() =>
        Assert.Equal(Path.Combine(@"D:\Reports", "evidence"), ReportLocation.EvidenceRootOf(@"D:\Reports"));

    // ---- 留存清理 ----

    private static DateTime Old => DateTime.UtcNow.AddDays(-40);

    private string MakeDir(string root, string name, DateTime lastWriteUtc, params string[] files)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        foreach (var f in files) File.WriteAllText(Path.Combine(dir, f), "x");
        Directory.SetLastWriteTimeUtc(dir, lastWriteUtc);
        return dir;
    }

    [Fact]
    public void PurgeReports_AlsoScansDateSubfolders()
    {
        var root = Path.Combine(_dir, "purge-dated");
        var dayDir = Path.Combine(root, "2026-08-01");
        var oldReport = Path.Combine(dayDir, "2026-08-01_101010_10.0.0.1_TCP-445");
        var freshReport = Path.Combine(root, "2026-12-05", "2026-12-05_101010_10.0.0.1_TCP-445");
        var foreign = Path.Combine(dayDir, "2026-08-01_101011_notes.docx");
        Directory.CreateDirectory(oldReport);
        Directory.CreateDirectory(freshReport);
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(oldReport, "a.html"), "x");
        File.WriteAllText(Path.Combine(freshReport, "a.html"), "x");
        File.WriteAllText(Path.Combine(foreign, "notes.docx"), "x");
        Directory.SetLastWriteTimeUtc(oldReport, Old);
        Directory.SetLastWriteTimeUtc(dayDir, Old);
        Directory.SetLastWriteTimeUtc(foreign, Old);

        var deleted = RetentionCleaner.PurgeReports(root, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(oldReport));
        Assert.True(Directory.Exists(freshReport));
        Assert.True(Directory.Exists(foreign));      // 名称不符，不删
        Assert.True(Directory.Exists(dayDir));       // 日期目录本身保留
    }

    [Fact]
    public void PurgeReports_DeletesOnlyOldReportFolders_ProducedByThisTool()
    {
        var root = Path.Combine(_dir, "purge-reports");
        var oldReport = MakeDir(root, "2026-08-01_101010_10.0.0.1_TCP-445", Old, "a.html", "a.json", "a.csv", "a.xlsx");
        var oldSummary = MakeDir(root, "2026-08-01_101011_汇总_2台主机_2项任务", Old, "s.html");
        var fresh = MakeDir(root, "2026-09-29_101010_10.0.0.1_TCP-445", DateTime.UtcNow, "a.html");
        var otherName = MakeDir(root, "my-own-folder", Old, "a.html");
        var foreignFile = MakeDir(root, "2026-08-01_101012_10.0.0.2_TCP-445", Old, "a.html", "notes.docx");
        var withSubdir = MakeDir(root, "2026-08-01_101013_10.0.0.3_TCP-445", Old, "a.html");
        Directory.CreateDirectory(Path.Combine(withSubdir, "nested"));
        Directory.SetLastWriteTimeUtc(withSubdir, Old);
        File.WriteAllText(Path.Combine(root, "loose.html"), "x");

        var deleted = RetentionCleaner.PurgeReports(root, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(2, deleted);
        Assert.False(Directory.Exists(oldReport));
        Assert.False(Directory.Exists(oldSummary));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(otherName));      // 名称不符
        Assert.True(Directory.Exists(foreignFile));    // 含用户自己的文件
        Assert.True(Directory.Exists(withSubdir));     // 含子文件夹
        Assert.True(File.Exists(Path.Combine(root, "loose.html")));
    }

    [Fact]
    public void PurgeEvidence_DeletesOnlyOldRunIdFolders()
    {
        var root = Path.Combine(_dir, "purge-evidence");
        var oldRun = MakeDir(root, Guid.NewGuid().ToString("N"), Old, "capture.pcapng");
        var freshRun = MakeDir(root, Guid.NewGuid().ToString("N"), DateTime.UtcNow, "capture.pcapng");
        var other = MakeDir(root, "keep-me", Old, "x.txt");

        var deleted = RetentionCleaner.PurgeEvidence(root, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(oldRun));
        Assert.True(Directory.Exists(freshRun));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void Purge_MissingRoot_ReturnsZero()
    {
        Assert.Equal(0, RetentionCleaner.PurgeReports(Path.Combine(_dir, "nope"), DateTime.UtcNow));
        Assert.Equal(0, RetentionCleaner.PurgeEvidence(Path.Combine(_dir, "nope"), DateTime.UtcNow));
    }

    // ---- 任务记录构建 ----

    [Fact]
    public void FreeRun_BuildsSavableRunWithFindingsAndEvidence()
    {
        var run = QuickTcp(transport: TransportOutcome.Timeout);

        Assert.Equal(RunLabels.QuickTest, run.Label);
        Assert.Null(run.Scenario);
        Assert.Single(run.Probes);
        Assert.Single(run.Evidences);
        Assert.NotEmpty(run.Findings);
        Assert.Equal(new[] { "192.0.2.15" }, run.ResolvedAddresses);
        Assert.NotNull(run.EndUtc);
        Assert.Equal(NetDeckInfo.Version, run.AppVersion);
    }

    [Fact]
    public void FreeRun_Canceled_RecordsReason()
    {
        var id = RunId.New();
        var run = FreeRunFactory.Create(id, RunLabels.Batch, "批量任务", [], null, Start, FreeRunFactory.CanceledReason);

        Assert.Equal("用户取消", run.TerminationReason);
        Assert.Contains(run.Findings, f => f.Level == ConclusionLevel.Canceled);
    }

    // ---- 数据库往返 ----

    [Fact]
    public async Task Repository_LoadRun_RoundTripsAllParts()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "rt.db"));
        await repository.InitializeAsync();

        var run = QuickTcp(transport: TransportOutcome.Timeout);
        run.Artifacts.Add(new Artifact { RunId = run.Id, Format = "html", AbsolutePath = @"C:\r\a.html", Size = 12, Sha256 = "ab" });
        await repository.SaveRunAsync(run);

        var loaded = await repository.LoadRunAsync(run.Id.ToString());

        Assert.NotNull(loaded);
        Assert.Equal(run.Id, loaded!.Id);
        Assert.Equal(RunLabels.QuickTest, loaded.Label);
        Assert.Null(loaded.Scenario);
        Assert.Equal(run.RequestedTarget, loaded.RequestedTarget);
        Assert.Equal(run.Probes.Count, loaded.Probes.Count);
        var p = loaded.Probes[0];
        Assert.Equal(ProbeType.TcpConnect, p.Parameters.ProbeType);
        Assert.Equal(445, p.Parameters.Port);
        Assert.Equal(TransportOutcome.Timeout, p.Transport);
        Assert.Equal(TimeSpan.FromMilliseconds(42), p.Elapsed);
        Assert.Single(p.Observations);
        Assert.Contains("SYN", p.Observations[0].Text);
        Assert.Equal(run.Findings.Count, loaded.Findings.Count);
        Assert.Equal(run.Evidences.Count, loaded.Evidences.Count);
        Assert.Single(loaded.Artifacts);
        // 请求源地址不入库：从检查项记录的实际源地址回填，报告不应显示“自动”
        Assert.Equal("192.0.2.100", loaded.RequestedSourceAddress);
        Assert.Equal(@"C:\r\a.html", await repository.GetArtifactPathAsync(run.Id.ToString(), "html"));
        Assert.Null(await repository.GetArtifactPathAsync(run.Id.ToString(), "json"));
    }

    [Fact]
    public async Task Repository_LoadRun_ScenarioRun_KeepsSnapshot()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "sc.db"));
        await repository.InitializeAsync();

        var run = QuickTcp();
        run.Label = null;
        run.Scenario = new ScenarioSnapshot
        {
            TemplateId = "smb", TemplateName = "SMB 文件共享", TemplateVersion = "1.0.0", Direction = "客户端 → 服务器",
            Steps = [new ScenarioStep { Name = "TCP 445", ProbeType = ProbeType.TcpConnect }],
        };
        await repository.SaveRunAsync(run);

        var loaded = await repository.LoadRunAsync(run.Id.ToString());

        Assert.Equal("SMB 文件共享", loaded!.Scenario!.TemplateName);
        Assert.Single(loaded.Scenario.Steps);
        Assert.Null(loaded.Label);
    }

    [Fact]
    public async Task Repository_LoadRun_UnknownOrMalformedId_ReturnsNull()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "nf.db"));
        await repository.InitializeAsync();

        Assert.Null(await repository.LoadRunAsync(Guid.NewGuid().ToString("N")));
        Assert.Null(await repository.LoadRunAsync("not-a-guid"));
        Assert.Null(await repository.LoadRunAsync("'; DROP TABLE runs;--"));
    }

    [Fact]
    public async Task Repository_ListRuns_ShowsLabelAsScenarioName()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "list.db"));
        await repository.InitializeAsync();
        await repository.SaveRunAsync(QuickTcp());
        await repository.SaveRunAsync(Batch(("10.0.0.1", 445, TransportOutcome.Success)));

        var rows = await repository.ListRunsAsync();

        Assert.Contains(rows, r => r.ScenarioName == RunLabels.QuickTest && r.ScenarioId is null or "");
        Assert.Contains(rows, r => r.ScenarioName == RunLabels.Batch);
    }

    // ---- 删除 ----

    [Fact]
    public async Task Repository_DeleteRuns_RemovesRunAndChildren_LeavesOthers()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "del.db"));
        await repository.InitializeAsync();
        var keep = QuickTcp("10.0.0.1:445");
        var drop1 = QuickTcp("10.0.0.2:445");
        var drop2 = Batch(("10.0.0.3", 445, TransportOutcome.Timeout));
        drop1.Artifacts.Add(new Artifact { RunId = drop1.Id, Format = "html", AbsolutePath = @"C:\r\x\a.html" });
        drop1.Artifacts.Add(new Artifact { RunId = drop1.Id, Format = "json", AbsolutePath = @"C:\r\x\a.json" });
        foreach (var r in new[] { keep, drop1, drop2 }) await repository.SaveRunAsync(r);
        Assert.Equal(3, await repository.CountRunsAsync());

        var paths = await repository.ListArtifactPathsAsync(drop1.Id.ToString());
        var deleted = await repository.DeleteRunsAsync([drop1.Id.ToString(), drop2.Id.ToString(), Guid.NewGuid().ToString("N")]);

        Assert.Equal(2, paths.Count);
        Assert.Equal(2, deleted);                                   // 不存在的 ID 不计数、不报错
        Assert.Equal(1, await repository.CountRunsAsync());
        Assert.False(await repository.RunExistsAsync(drop1.Id.ToString()));
        Assert.True(await repository.RunExistsAsync(keep.Id.ToString()));
        Assert.Null(await repository.LoadRunAsync(drop2.Id.ToString()));
        Assert.Empty(await repository.ListArtifactPathsAsync(drop1.Id.ToString()));
        var kept = await repository.LoadRunAsync(keep.Id.ToString());
        Assert.Single(kept!.Probes);                                // 保留任务的子表未受影响
        Assert.NotEmpty(kept.Findings);
        Assert.Equal(0, await repository.DeleteRunsAsync([]));
    }

    [Fact]
    public async Task Repository_PurgeOlderThan_RemovesOldRunsWithChildren_KeepsRecent()
    {
        await using var repository = new DiagnosisRepository(Path.Combine(_dir, "purge.db"));
        await repository.InitializeAsync();
        var old = QuickTcp("10.0.0.1:445");
        old.StartUtc = DateTimeOffset.UtcNow.AddDays(-60);
        var recent = QuickTcp("10.0.0.2:445");
        recent.StartUtc = DateTimeOffset.UtcNow;
        await repository.SaveRunAsync(old);
        await repository.SaveRunAsync(recent);

        var purged = await repository.PurgeOlderThanAsync(DateTimeOffset.UtcNow.AddDays(-30));

        Assert.Equal(1, purged);
        Assert.Null(await repository.LoadRunAsync(old.Id.ToString()));
        Assert.NotNull(await repository.LoadRunAsync(recent.Id.ToString()));
        Assert.Equal(1, await repository.CountRunsAsync());

        // 截止时间取未来即清除全部（“清空数据”使用）
        Assert.Equal(1, await repository.PurgeOlderThanAsync(DateTimeOffset.UtcNow.AddYears(100)));
        Assert.Equal(0, await repository.CountRunsAsync());
    }

    [Fact]
    public void TryDeleteReportFolder_OnlyDeletesToolCreatedFolders()
    {
        var root = Path.Combine(_dir, "del-reports");
        var ours = MakeDir(root, "2026-09-29_101010_10.0.0.1_TCP-445", DateTime.UtcNow, "a.html", "a.json", "a.csv");
        var foreign = MakeDir(root, "2026-09-29_101011_10.0.0.2_TCP-445", DateTime.UtcNow, "a.html", "notes.docx");
        var otherName = MakeDir(root, "my-folder", DateTime.UtcNow, "a.html");

        Assert.False(RetentionCleaner.TryDeleteReportFolder(Path.Combine(foreign, "a.html")));
        Assert.False(RetentionCleaner.TryDeleteReportFolder(Path.Combine(otherName, "a.html")));
        Assert.False(RetentionCleaner.TryDeleteReportFolder(Path.Combine(root, "no-such", "a.html")));
        Assert.True(RetentionCleaner.TryDeleteReportFolder(Path.Combine(ours, "a.html")));
        Assert.False(RetentionCleaner.TryDeleteReportFolder(Path.Combine(ours, "a.json")));   // 已删除
        Assert.False(Directory.Exists(ours));
        Assert.True(Directory.Exists(foreign));
        Assert.True(Directory.Exists(otherName));
    }

    [Fact]
    public void TryDeleteEvidenceFolder_RequiresValidRunId()
    {
        var root = Path.Combine(_dir, "del-evidence");
        var id = Guid.NewGuid().ToString("N");
        MakeDir(root, id, DateTime.UtcNow, "capture.pcapng");
        MakeDir(root, "keep-me", DateTime.UtcNow, "x.txt");

        Assert.False(RetentionCleaner.TryDeleteEvidenceFolder(root, "keep-me"));
        Assert.False(RetentionCleaner.TryDeleteEvidenceFolder(root, @"..\keep-me"));
        Assert.False(RetentionCleaner.TryDeleteEvidenceFolder(root, Guid.NewGuid().ToString("N")));
        Assert.True(RetentionCleaner.TryDeleteEvidenceFolder(root, id));
        Assert.False(Directory.Exists(Path.Combine(root, id)));
        Assert.True(Directory.Exists(Path.Combine(root, "keep-me")));
    }

    // ---- 导出 ----

    [Fact]
    public void Export_WritesNamedFolderAndFiles_AndNeverOverwrites()
    {
        var service = new ReportExportService();
        var run = QuickTcp();

        var first = service.ExportAll(run, _dir);
        var second = service.ExportAll(run, _dir);

        Assert.All(first.Concat(second), a => Assert.True(File.Exists(a.AbsolutePath)));
        var folder1 = Path.GetDirectoryName(first[0].AbsolutePath)!;
        var folder2 = Path.GetDirectoryName(second[0].AbsolutePath)!;
        Assert.NotEqual(folder1, folder2);
        Assert.EndsWith("→192.0.2.15_TCP-445", Path.GetFileName(folder1));
        Assert.EndsWith("_TCP-445_2", Path.GetFileName(folder2));
        // 文件与文件夹同名
        Assert.Equal(Path.GetFileName(folder1) + ".html", Path.GetFileName(first.Single(a => a.Format == "html").AbsolutePath));
        Assert.Equal(new[] { "csv", "html", "json", "xlsx" }, first.Select(a => a.Format).OrderBy(f => f));
    }

    [Fact]
    public void Export_Csv_HasUtf8Bom_ForExcel()
    {
        var artifacts = new ReportExportService().ExportAll(QuickTcp(), _dir);
        var bytes = File.ReadAllBytes(artifacts.Single(a => a.Format == "csv").AbsolutePath);

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
    }

    [Fact]
    public void Export_Summary_CombinesRunsIntoOneFolder()
    {
        var runs = new[]
        {
            QuickTcp("10.0.0.1:445"),
            QuickTcp("10.0.0.2:445", transport: TransportOutcome.Timeout),
            Batch(("10.0.0.3", 1433, TransportOutcome.Success)),
        };

        var set = new ReportExportService().ExportSummary(runs, _dir);

        Assert.Equal(4, set.Files.Count);
        Assert.All(set.Files, f => Assert.True(File.Exists(f)));
        Assert.Contains("_汇总_3台主机_3项任务", set.Directory);
        var html = File.ReadAllText(set.HtmlPath);
        Assert.Contains("10.0.0.1", html);
        Assert.Contains("10.0.0.2", html);
        Assert.Contains("10.0.0.3", html);
        Assert.Contains("共 3 项任务", html);
        using var json = JsonDocument.Parse(File.ReadAllText(set.Files.Single(f => f.EndsWith(".json"))));
        Assert.Equal(ReportBuilder.SummarySchemaVersion, json.RootElement.GetProperty("schema").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("runs").GetArrayLength());
    }

    [Fact]
    public void Export_Summary_EmptyList_Throws() =>
        Assert.Throws<ArgumentException>(() => new ReportExportService().ExportSummary([], _dir));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Export_SnapshotOnlyOnRequest_AndKeepsIdentifiers(bool summary)
    {
        var run = QuickTcp();
        var snapshot = new LocalSnapshot(Start.AddHours(3), "snapshot-host", "snapshot-user", "X64",
            new SnapshotSystem("Windows <示例>", "26000", "snapshot.example.com", true, ["示例 CPU"], 8, 1024, null),
            [new SnapshotVolume("C:", "NTFS", 2048, 1024)],
            [new SnapshotAdapter("snapshot-adapter", "已连接", ["2001:db8::2/64"], ["192.0.2.1"], ["192.0.2.53"])]);
        var exporter = new ReportExportService();
        IReadOnlyList<string> Export(LocalSnapshot? value) => summary
            ? exporter.ExportSummary([run, QuickTcp("192.0.2.20:445")], _dir, value).Files
            : exporter.ExportAll(run, _dir, value).Select(a => a.AbsolutePath).ToArray();

        var standard = Export(null);
        var attached = Export(snapshot);
        var plainHtmlPath = standard.Single(f => f.EndsWith(".html"));
        var attachedHtmlPath = attached.Single(f => f.EndsWith(".html"));
        Assert.NotEqual(plainHtmlPath, attachedHtmlPath);
        Assert.DoesNotContain("local-snapshot", File.ReadAllText(plainHtmlPath));
        using var plainJson = JsonDocument.Parse(File.ReadAllText(standard.Single(f => f.EndsWith(".json"))));
        Assert.False(plainJson.RootElement.TryGetProperty("localSnapshot", out _));

        var html = File.ReadAllText(attachedHtmlPath);
        var json = File.ReadAllText(attached.Single(f => f.EndsWith(".json")));
        foreach (var raw in new[] { "snapshot-host", "snapshot-user", "snapshot.example.com", "snapshot-adapter", "2001:db8::2", "192.0.2.1", "192.0.2.53" })
        {
            Assert.Contains(raw, html);
            Assert.Contains(raw, json);
        }
        Assert.Single(html.Split("id='local-snapshot'").Skip(1));
        Assert.Contains("导出报告时从当前设备采集", html);
        Assert.Contains("Windows &lt;示例&gt;", html);
        Assert.Contains("未能读取", html);
        Assert.Equal(File.ReadAllBytes(standard.Single(f => f.EndsWith(".csv"))),
            File.ReadAllBytes(attached.Single(f => f.EndsWith(".csv"))));

        using var attachedJson = JsonDocument.Parse(json);
        var properties = attachedJson.RootElement.GetProperty("localSnapshot");
        Assert.False(properties.GetProperty("redacted").GetBoolean());
        Assert.Equal("exportingDevice", properties.GetProperty("source").GetString());
        Assert.Equal(snapshot.CapturedAt, properties.GetProperty("capturedUtc").GetDateTimeOffset());
        if (summary)
            Assert.All(attachedJson.RootElement.GetProperty("runs").EnumerateArray(),
                item => Assert.False(item.TryGetProperty("localSnapshot", out _)));
    }

    [Fact]
    public async Task Export_ConcurrentRequestsPublishSeparateCompleteReports()
    {
        var run = QuickTcp();
        var exporter = new ReportExportService();
        var exports = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => exporter.ExportAll(run, _dir))));
        var directories = Directory.GetDirectories(_dir);
        Assert.Equal(4, directories.Length);
        Assert.Equal(4, exports.Select(files => files[0].AbsolutePath).Distinct().Count());
        Assert.All(directories, directory => Assert.Equal(4, Directory.GetFiles(directory).Length));
        Assert.All(exports.SelectMany(files => files), file => Assert.True(File.Exists(file.AbsolutePath)));
    }

    // ---- 报告内容与用词 ----

    [Fact]
    public void Html_UsesChineseWording_NotInternalEnumNames()
    {
        var html = ReportBuilder.BuildHtml(QuickTcp(transport: TransportOutcome.Timeout));

        Assert.Contains("TCP 连接 445", html);
        Assert.Contains("超时", html);
        Assert.Contains("未确认", html);
        Assert.Contains("快速测试", html);
        Assert.DoesNotContain(">TcpConnect<", html);
        Assert.DoesNotContain(">Timeout<", html);
        Assert.DoesNotContain(">ProbeRawOutput<", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Html_ShowsObservationsVerbatim_AndKeepsAttachments(bool summary)
    {
        var run = QuickTcp();
        run.Artifacts.Add(new Artifact
        {
            RunId = run.Id, Format = "pcapng", AbsolutePath = Path.Combine(_dir, "capture.pcapng"), Size = 42,
            Sha256 = new string('A', 64),
        });
        run.Probes[0].AddObservation(Observation.Now("Password: synthetic-report-placeholder", "测试"));

        var html = summary ? ReportBuilder.BuildSummaryHtml([run]) : ReportBuilder.BuildHtml(run);

        Assert.DoesNotContain("证据索引", html);
        Assert.DoesNotContain("<th>脱敏</th>", html);
        Assert.Contains("已发送 SYN，已收到 SYN/ACK", html);
        Assert.Contains("Password: synthetic-report-placeholder", html);
        Assert.Contains("附件清单", html);
        Assert.Contains("capture.pcapng", html);
        Assert.Contains("SHA-256", html);
        Assert.Contains("对外分享前请先检查", html);
    }

    [Fact]
    public void Json_RetainsStructuredEvidenceAndHash()
    {
        var run = QuickTcp();
        using var json = JsonDocument.Parse(ReportBuilder.BuildJson(run));
        var evidence = Assert.Single(json.RootElement.GetProperty("evidences").EnumerateArray());
        var recordedHash = Assert.Single(run.Evidences).ContentHash;
        Assert.False(string.IsNullOrWhiteSpace(recordedHash));
        Assert.Equal(recordedHash, evidence.GetProperty("ContentHash").GetString());
    }

    [Fact]
    public void Html_GroupsProbesByTargetHost()
    {
        var run = Batch(("192.0.2.11", 445, TransportOutcome.Success),
            ("192.0.2.11", 3389, TransportOutcome.Success), ("192.0.2.12", 445, TransportOutcome.Timeout));

        var html = ReportBuilder.BuildHtml(run);

        // 检查项与逐项详情各有一套主机分组标题：2 台 × 2 = 4
        Assert.Equal(4, html.Split("class='host-group'").Length - 1);
        Assert.Contains("192.0.2.100 -> 192.0.2.11", html);
        Assert.Contains("可连接 2", html);
        Assert.Contains("192.0.2.100 -> 192.0.2.12", html);
        Assert.Contains("未确认 1", html);
        Assert.Contains("检查项（3 项，2 台目标）", html);
    }

    [Fact]
    public void Html_SingleHost_KeepsOneTableWithoutGroupHeading()
    {
        var html = ReportBuilder.BuildHtml(QuickTcp());

        Assert.DoesNotContain("class='host-group'", html);
        Assert.Contains("检查项（1 项）", html);
    }

    [Fact]
    public void Html_Overview_StartsWithOneSentenceSummary()
    {
        var run = Batch(("10.0.0.2", 445, TransportOutcome.Timeout), ("10.0.0.3", 445, TransportOutcome.Success));

        var html = ReportBuilder.BuildHtml(run);

        Assert.Contains("class='summary-line'>本次共检查 2 项：", html);
        Assert.Contains("项需要处理", html);
        Assert.Contains("请先查看下方“优先查看”。", html);
        Assert.Contains("运行权限", html);
        Assert.DoesNotContain("以标准权限运行", html);
    }

    [Fact]
    public void SummaryHtml_GroupsOverviewRowsByTaskAndHost()
    {
        var run = Batch(("10.0.0.2", 445, TransportOutcome.Timeout), ("10.0.0.3", 445, TransportOutcome.Success));

        var html = ReportBuilder.BuildSummaryHtml([run]);

        Assert.Contains("class='group'", html);
        Assert.Contains(">批量任务</a> · 192.0.2.100 -> 10.0.0.2（1 项）", html);
        Assert.Contains(">批量任务</a> · 192.0.2.100 -> 10.0.0.3（1 项）", html);
    }

    [Fact]
    public void Html_PrioritizesAttentionAndLinksToCollapsedEvidence()
    {
        var report = Batch(("host-a.example.com", 445, TransportOutcome.Success),
            ("host-b.example.com", 445, TransportOutcome.Timeout), ("host-c.example.com", 443, TransportOutcome.Refused));

        var html = ReportBuilder.BuildHtml(report);
        var overview = html[html.IndexOf("<section class='overview'", StringComparison.Ordinal)..
            html.IndexOf("<section id='checks'>", StringComparison.Ordinal)];

        Assert.Contains("<dt>通过</dt><dd>0</dd>", overview);
        Assert.Contains("<dt>可连接</dt><dd>1</dd>", overview);
        Assert.Contains("<dt>需关注</dt><dd>2</dd>", overview);
        Assert.Contains("下一步", overview);
        Assert.Contains("href='#check-1-3'", overview);
        Assert.Contains("href='#check-1-2'", overview);
        Assert.True(overview.IndexOf("href='#check-1-3'", StringComparison.Ordinal)
            < overview.IndexOf("href='#check-1-2'", StringComparison.Ordinal));
        Assert.DoesNotContain("href='#check-1-1'", overview);
        Assert.Contains("<details class='evidence'><summary>", html);
        Assert.Contains("</summary><div class='evidence-body' id='check-1-3'>", html);
    }

    [Fact]
    public void SummaryHtml_UsesUniqueEvidenceLinksAndReportsEarlyTermination()
    {
        var first = QuickTcp(transport: TransportOutcome.Timeout);
        var second = QuickTcp(transport: TransportOutcome.Refused);
        second.State = RunState.Canceled;

        var html = ReportBuilder.BuildSummaryHtml([first, second]);

        Assert.Contains("有 1 项任务提前结束", html);
        Assert.Contains("href='#check-1-1'", html);
        Assert.Contains("href='#check-2-1'", html);
        Assert.Equal(1, html.Split("id='check-1-1'").Length - 1);
        Assert.Equal(1, html.Split("id='check-2-1'").Length - 1);
        Assert.Contains("任务终止原因</dt><dd>已取消。", html);
    }

    [Fact]
    public void Html_HandlesMissingChecksWithoutPassingAndShowsShortAttachmentHash()
    {
        var run = QuickTcp();
        run.Probes.Clear();
        run.Artifacts.Add(new Artifact
        {
            RunId = run.Id, Format = "pcapng", AbsolutePath = Path.Combine(_dir, "sample.pcapng"), Size = 10,
            Sha256 = "AABB",
        });

        var html = ReportBuilder.BuildHtml(run);

        Assert.Contains("本次没有检查结果", html);
        Assert.DoesNotContain("本次执行的检查符合所选预期", html);
        Assert.Contains("SHA-256 AABB", html);
    }

    [Fact]
    public void Html_EscapesUserSuppliedTarget()
    {
        var id = RunId.New();
        var evil = "<script>alert(1)</script>";
        var run = FreeRunFactory.Create(id, RunLabels.QuickTest, evil,
            [Probe(id, ProbeType.Dns, evil, null, TransportOutcome.NameResolutionFailed)], null, Start);

        var html = ReportBuilder.BuildHtml(run);
        var summary = ReportBuilder.BuildSummaryHtml([run]);

        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<script>", summary);
    }

    [Fact]
    public void Csv_NeutralizesFormulaInjection_AndQuotesCommas()
    {
        var id = RunId.New();
        var run = FreeRunFactory.Create(id, RunLabels.QuickTest, "=HYPERLINK(\"x\"),y",
            [Probe(id, ProbeType.Dns, "=HYPERLINK(\"x\"),y", null, TransportOutcome.Success)], null, Start);

        var csv = ReportBuilder.BuildCsv(run);

        Assert.Contains("\"'=HYPERLINK(\"\"x\"\"),y\"", csv);
        Assert.StartsWith("目标,检查项,结论", csv);
    }

    [Fact]
    public void ClipboardTable_HasHeader_OneRowPerProbe_AndIsTabSeparated()
    {
        var runs = new[]
        {
            QuickTcp("10.0.0.1:445"),
            Batch(("10.0.0.2", 445, TransportOutcome.Timeout), ("10.0.0.2", 3389, TransportOutcome.Success)),
        };

        var lines = ReportBuilder.BuildClipboardTable(runs)
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, lines.Length);
        Assert.Equal("开始时间\t任务\t目标\t检查项\t结论\t传输层\t协议层\t耗时\t说明", lines[0]);
        Assert.All(lines, l => Assert.Equal(8, l.Count(c => c == '\t')));
        Assert.Contains("\t快速测试\t10.0.0.1\t", lines[1]);
        Assert.Contains("\t批量任务\t10.0.0.2:445\tTCP 连接 445\t", lines[2]);
        Assert.Contains("超时", lines[2]);
    }

    [Fact]
    public void ClipboardTable_StripsTabsAndNewlinesFromCells()
    {
        var id = RunId.New();
        var run = FreeRunFactory.Create(id, RunLabels.QuickTest, "a\tb\nc",
            [Probe(id, ProbeType.Dns, "a\tb\nc", null, TransportOutcome.Success)], null, Start);

        var lines = ReportBuilder.BuildClipboardTable([run]).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.Equal(8, lines[1].Count(c => c == '\t'));
    }
}
