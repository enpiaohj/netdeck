using System.Text.Json;
using NetDeck.Domain;
using NetDeck.Persistence;

namespace NetDeck.Application;

/// <summary>常用任务的附加参数（与目标一起保存；按任务类型取用其中相关字段）。</summary>
public sealed record SavedTaskConfig
{
    /// <summary>端口包 Id；空 = 不使用端口包。</summary>
    public string PortPackId { get; init; } = "";

    /// <summary>附加端口文本（一行一个或逗号分隔，如 tcp/8080）。</summary>
    public string ExtraPorts { get; init; } = "";

    /// <summary>端口测试是否验证应用协议。</summary>
    public bool VerifyProtocol { get; init; } = true;

    /// <summary>解析目标名称使用的 DNS 服务器；未指定时使用系统解析。</summary>
    public string? TargetDnsServer { get; init; }

    /// <summary>场景模板 Id。</summary>
    public string ScenarioId { get; init; } = "";

    /// <summary>场景诊断使用的域名。</summary>
    public string Domain { get; init; } = "";

    /// <summary>协议专项的测试类型：tcp / udp / dns / http / ping / ntp。</summary>
    public string QuickTab { get; init; } = "tcp";

    /// <summary>协议专项的端口（TCP / UDP）。</summary>
    public int? QuickPort { get; init; }

    /// <summary>保存时的源网卡名；不可用时由用户重新选择。</summary>
    public string SourceAdapterName { get; init; } = "";
}

/// <summary>常用任务：目标与检查内容的一键运行组合（首页显示，测试页保存）。</summary>
public sealed record SavedTask
{
    public const int MaxNameLength = 40;

    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>porttest / scenario / quicktest。</summary>
    public required string Kind { get; init; }

    public IReadOnlyList<string> Targets { get; init; } = [];

    public SavedTaskConfig Config { get; init; } = new();

    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string KindLabel => Kind switch
    {
        "scenario" => "场景诊断",
        "quicktest" => "协议专项",
        _ => "端口测试",
    };

    /// <summary>列表项说明，如“端口测试 · 3 个目标 · 端口包 客户端→AD”。</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string> { KindLabel, $"{Targets.Count} 个目标" };
            if (Kind == "scenario" && Config.ScenarioId.Length > 0)
                parts.Add(Config.ScenarioId);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>导航到对应页面时使用的页面键。</summary>
    public string PageKey => Kind switch
    {
        "scenario" => "scenario",
        "quicktest" => "quicktest",
        _ => "porttest",
    };

    public override string ToString() => $"{Name}，{Summary}";
}

/// <summary>
/// 常用任务存储：持久化到 SQLite（saved_tasks 表）。数据库不可用时仅在本次运行内有效。
/// 名称不区分大小写唯一；保存同名任务时覆盖原任务。
/// </summary>
public sealed class SavedTaskStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly DiagnosisRepository? _repository;
    private readonly List<SavedTask> _items = [];
    private readonly object _lock = new();

    public SavedTaskStore(DiagnosisRepository? repository)
    {
        _repository = repository;
        Load();
    }

    public bool IsPersistent => _repository is not null;

    public event EventHandler? Changed;

    public IReadOnlyList<SavedTask> All
    {
        get { lock (_lock) return [.. _items.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)]; }
    }

    public SavedTask? Find(string id)
    {
        lock (_lock) return _items.FirstOrDefault(t => t.Id == id);
    }

    private void Load()
    {
        if (_repository is null) return;
        try
        {
            foreach (var record in _repository.ListSavedTasksAsync().GetAwaiter().GetResult())
            {
                var targets = TargetListText.Parse(record.Targets).Hosts;
                if (targets.Count == 0) continue;
                _items.Add(new SavedTask
                {
                    Id = record.Id,
                    Name = record.Name,
                    Kind = record.Kind,
                    Targets = targets,
                    Config = ParseConfig(record.ConfigJson),
                    UpdatedUtc = record.UpdatedUtc,
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"常用任务读取失败（已忽略）：{ex.Message}");
        }
    }

    private static SavedTaskConfig ParseConfig(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SavedTaskConfig>(json, JsonOptions) ?? new SavedTaskConfig();
        }
        catch (JsonException)
        {
            return new SavedTaskConfig();
        }
    }

    /// <summary>
    /// 保存常用任务。name 与已有任务重名时覆盖该任务（保留其 Id），否则新建。
    /// 校验失败抛 <see cref="InvalidOperationException"/>，消息可直接展示给用户。
    /// </summary>
    public async Task<SavedTask> SaveAsync(
        string name, string kind, IEnumerable<string> targets, SavedTaskConfig config,
        CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("请填写常用任务名称");
        if (name.Length > SavedTask.MaxNameLength)
            throw new InvalidOperationException($"名称过长（最多 {SavedTask.MaxNameLength} 个字符）");

        var hostList = targets
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (hostList.Count == 0) throw new InvalidOperationException("常用任务至少需要一个目标");
        if (hostList.Count > TargetListText.MaxTargets)
            throw new InvalidOperationException($"目标过多（最多 {TargetListText.MaxTargets} 个）");

        SavedTask item;
        lock (_lock)
        {
            var existing = _items.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            item = new SavedTask
            {
                Id = existing?.Id ?? $"task.{Guid.NewGuid():N}",
                Name = name,
                Kind = kind,
                Targets = hostList,
                Config = config,
                UpdatedUtc = DateTimeOffset.UtcNow,
            };
        }

        if (_repository is not null)
        {
            await _repository.UpsertSavedTaskAsync(new SavedTaskRecord(
                item.Id, item.Name, item.Kind, TargetListText.Format(item.Targets),
                JsonSerializer.Serialize(item.Config), item.UpdatedUtc), ct).ConfigureAwait(false);
        }

        lock (_lock)
        {
            var index = _items.FindIndex(t => t.Id == item.Id);
            if (index >= 0) _items[index] = item; else _items.Add(item);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        bool removed;
        lock (_lock) removed = _items.RemoveAll(t => t.Id == id) > 0;
        if (removed && _repository is not null)
            await _repository.DeleteSavedTaskAsync(id, ct).ConfigureAwait(false);
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }
}
