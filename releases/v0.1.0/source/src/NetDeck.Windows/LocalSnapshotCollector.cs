using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using NetDeck.Domain;

namespace NetDeck.Windows;

public static class LocalSnapshotCollector
{
    private const string Script = """
        [Console]::Error.WriteLine($PSVersionTable.PSVersion.ToString());
        try { $os = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop }
        catch { [Console]::Error.WriteLine('Win32_OperatingSystem') }
        try { $system = Get-CimInstance Win32_ComputerSystem -ErrorAction Stop }
        catch { [Console]::Error.WriteLine('Win32_ComputerSystem') }
        try { $processors = @(Get-CimInstance Win32_Processor -ErrorAction Stop | ForEach-Object { $_.Name }) }
        catch { [Console]::Error.WriteLine('Win32_Processor') }
        try {
            $volumes = @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType = 3' -ErrorAction Stop | ForEach-Object {
                [pscustomobject]@{ Drive=$_.DeviceID; Format=$_.FileSystem; TotalBytes=$_.Size; FreeBytes=$_.FreeSpace }
            });
        }
        catch { [Console]::Error.WriteLine('Win32_LogicalDisk') }
        [pscustomobject]@{
            OsName=$os.Caption; Build=$os.BuildNumber; Affiliation=$system.Domain; DomainJoined=$system.PartOfDomain;
            Processors=$processors; LogicalProcessors=$system.NumberOfLogicalProcessors;
            TotalMemoryBytes=$(if ($null -ne $os.TotalVisibleMemorySize) { $os.TotalVisibleMemorySize * 1KB });
            AvailableMemoryBytes=$(if ($null -ne $os.FreePhysicalMemory) { $os.FreePhysicalMemory * 1KB });
            Volumes=$volumes
        } | ConvertTo-Json -Compress -Depth 4
        """;

    public static async Task<LocalSnapshot> CollectAsync(CancellationToken ct = default)
    {
        var captured = DateTimeOffset.Now;
        var hardwareTask = ReadSystemAsync(ct);
        var adaptersTask = Task.Run(ReadAdapters, ct);
        await Task.WhenAll(hardwareTask, adaptersTask).ConfigureAwait(false);
        var (system, volumes) = await hardwareTask.ConfigureAwait(false);
        return new LocalSnapshot(captured, Environment.MachineName, Environment.UserName,
            RuntimeInformation.OSArchitecture.ToString(), system, volumes, await adaptersTask.ConfigureAwait(false));
    }

    private static async Task<(SnapshotSystem?, IReadOnlyList<SnapshotVolume>?)> ReadSystemAsync(CancellationToken ct)
    {
        try
        {
            var result = await ProcessRunner.RunPowerShellAsync(Script, TimeSpan.FromSeconds(15), ct)
                .ConfigureAwait(false);
            var stderr = result.StandardError.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var version = Version.TryParse(stderr.FirstOrDefault(), out var parsedVersion) ? parsedVersion.ToString() : "未知";
            AppLog.Info($"本机快照系统查询：Windows PowerShell {version}，退出码 {result.ExitCode}，超时 {result.TimedOut}。");
            if (!result.Succeeded) return (null, null);
            if (stderr.Length > 1) AppLog.Warn("部分本机系统信息无法读取。");
            return ParseSystem(result.StandardOutput);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // 命令输出含本机标识，不写入日志。
            AppLog.Warn($"无法读取本机系统信息（{ex.GetType().Name}）。");
            return (null, null);
        }
    }

    public static (SnapshotSystem System, IReadOnlyList<SnapshotVolume>? Volumes) ParseSystem(string json)
    {
        using var document = JsonDocument.Parse(json);
        var j = document.RootElement;
        if (j.ValueKind != JsonValueKind.Object) throw new JsonException("本机系统信息格式无效。");
        var processors = Field(j, "Processors");
        var system = new SnapshotSystem(Text(j, "OsName"), Text(j, "Build"), Text(j, "Affiliation"),
            Field(j, "DomainJoined").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null },
            processors.ValueKind == JsonValueKind.Array
                ? processors.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String)
                    .Select(p => p.GetString()!.Trim()).Where(p => p.Length > 0).Distinct().ToArray() : null,
            Unsigned(j, "LogicalProcessors") is > 0 and <= int.MaxValue and var count ? (int)count : null,
            Unsigned(j, "TotalMemoryBytes"), Unsigned(j, "AvailableMemoryBytes"));
        var volumes = Field(j, "Volumes");
        return (system, volumes.ValueKind == JsonValueKind.Array
            ? volumes.EnumerateArray().Select(v =>
            {
                var total = Unsigned(v, "TotalBytes");
                var free = Unsigned(v, "FreeBytes");
                return Text(v, "Drive") is { } drive
                    ? new SnapshotVolume(drive, Text(v, "Format"), total, free > total ? null : free) : null;
            }).OfType<SnapshotVolume>().OrderBy(v => v.Drive).ToArray() : null);
    }

    private static IReadOnlyList<SnapshotAdapter>? ReadAdapters()
    {
        try
        {
            return NetworkProfileCollector.CollectAdapters().Where(a => !a.IsLoopback)
                .OrderByDescending(a => a.Status == OperationalStatus.Up)
                .ThenByDescending(a => a.Gateways.Count > 0)
                .ThenByDescending(a => a.Ipv4Prefixes.Count > 0 || a.Ipv6Addresses.Count > 0)
                .ThenBy(a => a.Name)
                .Select(a => new SnapshotAdapter(a.Name, a.Status switch
                {
                    OperationalStatus.Up => "已连接",
                    OperationalStatus.Down or OperationalStatus.LowerLayerDown => "已断开",
                    OperationalStatus.Dormant => "休眠",
                    _ => "未确认",
                }, [.. a.Ipv4Prefixes, .. a.Ipv6Addresses], a.Gateways, a.DnsServers)).ToArray();
        }
        catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
        {
            AppLog.Warn($"无法读取本机网络信息（{ex.GetType().Name}）。");
            return null;
        }
    }

    private static JsonElement Field(JsonElement j, string key) => j.ValueKind == JsonValueKind.Object
        && j.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement j, string key) => Field(j, key) is { ValueKind: JsonValueKind.String } value
        && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static ulong? Unsigned(JsonElement j, string key)
    {
        var value = Field(j, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var number) ? number
            : value.ValueKind == JsonValueKind.String && ulong.TryParse(value.GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out number) ? number : null;
    }
}
