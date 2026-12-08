using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetDeck.Domain;
using NetDeck.Persistence;

namespace NetDeck.Application;

public sealed record MonitorGroup(string Name, IReadOnlyList<MonitorTask> Targets)
{
    public override string ToString() => $"{Name}（{Targets.Count} 个目标）";
}

/// <summary>使用独立 SQLite 设置项保存监测组，每次写入完整快照。</summary>
public sealed class MonitorGroupStore
{
    public const int MaxNameLength = 40;
    private const string StorageKey = "monitor.groups";
    private readonly DiagnosisRepository? _repository;
    private readonly SemaphoreSlim _writeGate = new(1);
    private volatile IReadOnlyList<MonitorGroup> _all = [];

    public MonitorGroupStore(DiagnosisRepository? repository)
    {
        _repository = repository;
        if (repository is null) return;
        try
        {
            var json = repository.GetSettingAsync(StorageKey).GetAwaiter().GetResult();
            _all = Array.AsReadOnly(ReadGroups(json));
        }
        catch (Exception ex) when (ex is JsonException or SqliteException or InvalidOperationException)
        {
            AppLog.Warn($"无法读取监测组：{ex.Message}");
            _repository = null;
        }
    }

    public IReadOnlyList<MonitorGroup> All => _all;
    public bool IsPersistent => _repository is not null;

    public async Task<MonitorGroup> SaveAsync(string name, IEnumerable<MonitorTask> targets, bool replace = false)
    {
        var entries = targets.Select(t => t with { Id = "" }).ToArray();
        var group = new MonitorGroup(name.Trim(), Array.AsReadOnly(entries));
        if (!IsValid(group)) throw new ArgumentException("请填写有效的组名，并保存至少一个有效的监测目标。");

        await ChangeAsync(groups =>
        {
            var prior = groups.FirstOrDefault(g => g.Name.Equals(group.Name, StringComparison.OrdinalIgnoreCase));
            if (prior is not null && !replace)
                throw new InvalidOperationException("已有同名监测组。请使用其他名称，或确认更新该组。");
            return groups.Where(g => g != prior).Append(group)
                .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }).ConfigureAwait(false);
        return group;
    }

    public Task DeleteAsync(string name) => ChangeAsync(groups =>
        groups.Where(g => !g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray());

    private async Task ChangeAsync(Func<IReadOnlyList<MonitorGroup>, MonitorGroup[]> change)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_repository is null)
            {
                _all = Array.AsReadOnly(change(_all));
                return;
            }
            IReadOnlyList<MonitorGroup>? saved = null;
            await _repository.UpdateSettingAsync(StorageKey, json =>
            {
                var groups = change(ReadGroups(json));
                saved = Array.AsReadOnly(groups);
                return JsonSerializer.Serialize(groups);
            }).ConfigureAwait(false);
            _all = saved!;
        }
        finally { _writeGate.Release(); }
    }

    private static MonitorGroup[] ReadGroups(string? json)
    {
        if (json is null) return [];
        var groups = JsonSerializer.Deserialize<MonitorGroup[]>(json) ?? throw new JsonException("监测组数据无效。");
        if (groups.Any(g => g is null || !IsValid(g))
            || groups.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != groups.Length)
            throw new JsonException("监测组数据无效。");
        return groups.Select(g => g with { Targets = Array.AsReadOnly(g.Targets.ToArray()) }).ToArray();
    }

    private static bool IsValid(MonitorGroup group)
    {
        if (group.Name is not { Length: > 0 and <= MaxNameLength } || string.IsNullOrWhiteSpace(group.Name)
            || group.Targets is not { Count: > 0 }) return false;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return group.Targets.All(t => t is { Target.Length: > 0, Port: >= 1 and <= 65535, IntervalSeconds: >= 30 and <= 600 }
            && !string.IsNullOrWhiteSpace(t.SourceAdapterName) && t.Timeout > TimeSpan.Zero && t.Timeout <= TimeSpan.FromMinutes(1)
            && TargetTokens.Parse(t.Endpoint).IsValid && keys.Add(t.Endpoint));
    }
}
