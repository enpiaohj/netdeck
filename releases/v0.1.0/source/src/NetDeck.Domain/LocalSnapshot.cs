namespace NetDeck.Domain;

/// <summary>在一次本地只读采集中获得的系统与网络配置。</summary>
public sealed record LocalSnapshot(DateTimeOffset CapturedAt, string ComputerName, string UserName,
    string OsArchitecture, SnapshotSystem? System, IReadOnlyList<SnapshotVolume>? Volumes,
    IReadOnlyList<SnapshotAdapter>? Adapters);

public sealed record SnapshotSystem(string? OsName, string? Build, string? Affiliation, bool? DomainJoined,
    IReadOnlyList<string>? Processors, int? LogicalProcessors, ulong? TotalMemoryBytes, ulong? AvailableMemoryBytes);

public sealed record SnapshotVolume(string Drive, string? Format, ulong? TotalBytes, ulong? FreeBytes);

public sealed record SnapshotAdapter(string Name, string Status, IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Gateways, IReadOnlyList<string> DnsServers);
