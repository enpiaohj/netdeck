using System.Text.Json;
using NetDeck.Domain;
using NetDeck.Reporting;
using NetDeck.Windows;

namespace NetDeck.Domain.Tests;

public sealed class LocalSnapshotTests
{
    private static readonly LocalSnapshot Sample = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero),
        "dc01", "sample-user", "X64",
        new SnapshotSystem("Windows", "26000", "corp.example.com", true, ["示例处理器"], 8, 17179869184, 8589934592),
        [new SnapshotVolume("C:", "NTFS", 1073741824, 0)],
        [new SnapshotAdapter("示例内网网卡", "已连接", ["192.0.2.11/24", "2001:db8::11/64"], ["192.0.2.1"], ["2001:db8::53"])]);

    [Fact]
    public void PreviewAndTextShowFullIdentifiersByDefaultAndCanHide()
    {
        var preview = LocalSnapshotText.Describe(Sample);
        var text = LocalSnapshotText.Build(Sample);
        var previewText = string.Join('\n', preview.SelectMany(s => s.Groups)
            .SelectMany(g => g.Fields.Select(f => f.Value).Prepend(g.Title)));
        var hidden = LocalSnapshotText.Build(Sample, hideIdentifiers: true);
        var values = new[] { "dc01", "sample-user", "corp.example.com", "示例内网网卡", "192.0.2.11", "2001:db8::11", "192.0.2.1", "2001:db8::53" };
        foreach (var value in values)
        {
            Assert.Contains(value, text);
            Assert.Contains(value, previewText);
            Assert.DoesNotContain(value, hidden);
        }
        Assert.Contains("此文件包含计算机名、用户和网络地址。", text);
        Assert.Contains("已隐藏（2 项）", hidden);
        Assert.Contains("16 GiB", text);
        Assert.Contains("可用空间　0 B", text);
    }

    [Fact]
    public void ParseSystemPreservesEmptyAndUnavailableSections()
    {
        var (system, volumes) = LocalSnapshotCollector.ParseSystem("""
            { "OsName":"Windows", "DomainJoined":false, "Affiliation":"WORKGROUP", "Processors":["示例处理器"],
              "LogicalProcessors":8, "TotalMemoryBytes":"17179869184", "AvailableMemoryBytes":0,
              "Volumes":[{"Drive":"D:","Format":null,"TotalBytes":null,"FreeBytes":null},
                           {"Drive":"C:","Format":"NTFS","TotalBytes":1024,"FreeBytes":0}] }
            """);
        Assert.False(system.DomainJoined);
        Assert.Equal(8, system.LogicalProcessors);
        Assert.Equal(0UL, system.AvailableMemoryBytes);
        Assert.Collection(volumes!, v => Assert.Equal(0UL, v.FreeBytes), v => Assert.Null(v.TotalBytes));
        Assert.Empty(LocalSnapshotCollector.ParseSystem("""{"Volumes":[]}""").Volumes!);
        Assert.Null(LocalSnapshotCollector.ParseSystem("""{"Volumes":null}""").Volumes);
        Assert.Throws<JsonException>(() => LocalSnapshotCollector.ParseSystem("[]"));

        var empty = LocalSnapshotText.Build(Sample with { System = system, Volumes = [], Adapters = null });
        Assert.Contains("工作组　WORKGROUP", empty);
        Assert.Contains("没有固定磁盘", empty);
        Assert.Contains("网卡　未能读取", empty);
    }

    [Fact]
    public async Task SavePublishesCompleteTextAndPreservesExistingFile()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "本机快照.txt");
            await LocalSnapshotText.SaveAsync(Sample, path);
            var saved = await File.ReadAllTextAsync(path);
            Assert.Equal(LocalSnapshotText.Build(Sample), saved);
            await Assert.ThrowsAsync<IOException>(() => LocalSnapshotText.SaveAsync(Sample, path, hideIdentifiers: true));
            Assert.Equal(saved, await File.ReadAllTextAsync(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally { directory.Delete(recursive: true); }
    }
}
