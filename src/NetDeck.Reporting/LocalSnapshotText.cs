using System.Globalization;
using System.Text;
using NetDeck.Domain;

namespace NetDeck.Reporting;

public sealed record SnapshotSection(string Title, IReadOnlyList<SnapshotGroup> Groups, string? RowLabel = null);
public sealed record SnapshotGroup(string? Title, IReadOnlyList<SnapshotField> Fields);
public sealed record SnapshotField(string Label, string Value, bool Unavailable = false);

/// <summary>预览和 TXT 使用同一份显示数据；可按需隐藏计算机名、用户和网络标识。</summary>
public static class LocalSnapshotText
{
    public static IReadOnlyList<SnapshotSection> Describe(LocalSnapshot snapshot, bool hideIdentifiers = false)
    {
        var system = snapshot.System;
        var affiliationLabel = system?.DomainJoined switch { true => "域", false => "工作组", _ => "域或工作组" };
        return
        [
            new SnapshotSection("设备与系统", [new SnapshotGroup(null,
            [
                Field("计算机名", Identifier(snapshot.ComputerName, hideIdentifiers)),
                Field("当前用户", Identifier(snapshot.UserName, hideIdentifiers)),
                Field(affiliationLabel, Identifier(system?.Affiliation, hideIdentifiers)),
                Field("操作系统", system?.OsName),
                Field("系统内部版本", system?.Build),
                Field("系统架构", snapshot.OsArchitecture),
            ])]),
            new SnapshotSection("处理器与内存", [new SnapshotGroup(null,
            [
                Field("处理器", system?.Processors is { Count: > 0 } processors ? string.Join(Environment.NewLine, processors) : null),
                Field("逻辑处理器", system?.LogicalProcessors?.ToString(CultureInfo.CurrentCulture)),
                Field("总内存", Size(system?.TotalMemoryBytes)),
                Field("可用内存", Size(system?.AvailableMemoryBytes)),
            ])]),
            new SnapshotSection("固定磁盘", snapshot.Volumes switch
            {
                null => [new SnapshotGroup(null, [Field("磁盘", null)])],
                { Count: 0 } => [new SnapshotGroup(null, [Field("磁盘", "没有固定磁盘")])],
                var volumes => volumes.Select(v => new SnapshotGroup(v.Drive,
                    [Field("文件系统", v.Format), Field("总容量", Size(v.TotalBytes)), Field("可用空间", Size(v.FreeBytes))])).ToArray(),
            }, RowLabel: "驱动器"),
            new SnapshotSection("网络配置", snapshot.Adapters switch
            {
                null => [new SnapshotGroup(null, [Field("网卡", null)])],
                { Count: 0 } => [new SnapshotGroup(null, [Field("网卡", "没有可显示的网卡")])],
                var adapters => adapters.Select((a, i) => new SnapshotGroup(
                    $"{(hideIdentifiers ? $"网卡 {i + 1}" : a.Name)} · {a.Status}",
                    [
                        Field("IP 地址", Addresses(a.Addresses, hideIdentifiers)),
                        Field("默认网关", Addresses(a.Gateways, hideIdentifiers)),
                        Field("DNS 服务器", Addresses(a.DnsServers, hideIdentifiers)),
                    ])).ToArray(),
            }, RowLabel: "网卡"),
        ];
    }

    public static string FormatTime(DateTimeOffset capturedAt) =>
        capturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    public static string Build(LocalSnapshot snapshot, bool hideIdentifiers = false)
    {
        var text = new StringBuilder();
        text.AppendLine("NetDeck 本机快照");
        text.AppendLine($"采集时间　{FormatTime(snapshot.CapturedAt)}");
        text.AppendLine(hideIdentifiers ? "计算机名、用户、域或工作组、网卡名称和网络地址已隐藏。"
            : "此文件包含计算机名、用户和网络地址。");
        foreach (var section in Describe(snapshot, hideIdentifiers))
        {
            text.AppendLine().AppendLine($"【{section.Title}】");
            foreach (var group in section.Groups)
            {
                if (group.Title is { } title) text.AppendLine(title);
                foreach (var field in group.Fields) text.AppendLine($"  {field.Label}　{field.Value.Replace(Environment.NewLine, Environment.NewLine + "    ")}");
            }
        }
        return text.ToString();
    }

    public static async Task SaveAsync(LocalSnapshot snapshot, string path, bool hideIdentifiers = false)
    {
        var text = Build(snapshot, hideIdentifiers);
        path = Path.GetFullPath(path);
        var staging = Path.Combine(Path.GetDirectoryName(path)!, $".netdeck-{Guid.NewGuid():N}.tmp");
        var ownsStaging = false;
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                ownsStaging = true;
                await using var writer = new StreamWriter(file, Encoding.UTF8);
                await writer.WriteAsync(text).ConfigureAwait(false);
            }
            File.Move(staging, path);
            ownsStaging = false;
        }
        finally
        {
            if (ownsStaging)
            {
                try { File.Delete(staging); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"无法清理本机快照临时文件（{ex.GetType().Name}）。");
                }
            }
        }
    }

    private static SnapshotField Field(string label, string? value) => string.IsNullOrWhiteSpace(value)
        ? new SnapshotField(label, "未能读取", Unavailable: true) : new SnapshotField(label, value);

    private static string? Identifier(string? value, bool hide) =>
        hide && !string.IsNullOrWhiteSpace(value) ? "已隐藏" : value;

    private static string Addresses(IReadOnlyList<string> values, bool hide) => values.Count == 0 ? "无"
        : hide ? $"已隐藏（{values.Count} 项）" : string.Join(Environment.NewLine, values);

    private static string? Size(ulong? bytes)
    {
        if (bytes is not { } count) return null;
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        double scaled = count;
        var unit = 0;
        while (scaled >= 1024 && unit < units.Length - 1)
        {
            scaled /= 1024;
            unit++;
        }
        return $"{scaled:0.##} {units[unit]}";
    }
}
