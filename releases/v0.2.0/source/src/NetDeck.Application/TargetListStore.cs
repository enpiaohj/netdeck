using NetDeck.Domain;
using NetDeck.Persistence;

namespace NetDeck.Application;

/// <summary>
/// 目标清单存储：自定义清单持久化到 SQLite（target_lists 表）。
/// 数据库不可用时清单仅在本次运行内有效（<see cref="IsPersistent"/> 为 false）。
/// </summary>
public sealed class TargetListStore
{
    public const int MaxNameLength = 40;

    private readonly DiagnosisRepository? _repository;
    private readonly List<TargetList> _items = [];
    private readonly object _lock = new();

    public TargetListStore(DiagnosisRepository? repository)
    {
        _repository = repository;
        Load();
    }

    public bool IsPersistent => _repository is not null;

    /// <summary>清单变化（新增/覆盖/删除）。</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<TargetList> All
    {
        get { lock (_lock) return [.. _items]; }
    }

    public TargetList? Find(string id)
    {
        lock (_lock) return _items.FirstOrDefault(t => t.Id == id);
    }

    private void Load()
    {
        if (_repository is null) return;
        try
        {
            var records = _repository.ListTargetListsAsync().GetAwaiter().GetResult();
            lock (_lock)
            {
                _items.Clear();
                foreach (var r in records)
                {
                    var hosts = TargetListText.Parse(r.Hosts).Hosts;
                    if (hosts.Count == 0) continue; // 损坏记录不展示，不影响其它
                    _items.Add(new TargetList
                    {
                        Id = r.Id, Name = r.Name, Description = r.Description,
                        Tags = TargetListText.ParseTags(r.Tags), Hosts = hosts, UpdatedUtc = r.UpdatedUtc,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"目标清单读取失败（已忽略）：{ex.Message}");
        }
    }

    /// <summary>
    /// 保存清单。existingId 为已有清单的 Id 时覆盖，否则新建。
    /// 校验失败抛 <see cref="InvalidOperationException"/>，消息可直接展示给用户。
    /// </summary>
    public async Task<TargetList> SaveAsync(
        string? existingId, string name, string description, string tagsText, string hostsText,
        CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("请填写清单名称");
        if (name.Length > MaxNameLength) throw new InvalidOperationException($"名称过长（最多 {MaxNameLength} 个字符）");

        var parsed = TargetListText.Parse(hostsText);
        if (parsed.Errors.Count > 0) throw new InvalidOperationException(string.Join("\n", parsed.Errors));
        if (parsed.Hosts.Count == 0) throw new InvalidOperationException("清单至少需要一个目标");

        var isExisting = existingId is not null && All.Any(t => t.Id == existingId);
        var id = isExisting ? existingId! : $"user.{Guid.NewGuid():N}";

        lock (_lock)
        {
            if (_items.Any(t => t.Id != id && t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"已存在同名清单：{name}");
        }

        var tags = TargetListText.ParseTags(tagsText);
        var item = new TargetList
        {
            Id = id, Name = name, Description = description.Trim(), Tags = tags,
            Hosts = parsed.Hosts, UpdatedUtc = DateTimeOffset.UtcNow,
        };
        if (_repository is not null)
        {
            await _repository.UpsertTargetListAsync(new TargetListRecord(
                id, name, item.Description, TargetListText.FormatTags(tags), TargetListText.Format(item.Hosts),
                item.UpdatedUtc), ct).ConfigureAwait(false);
        }

        lock (_lock)
        {
            var index = _items.FindIndex(t => t.Id == id);
            if (index >= 0) _items[index] = item; else _items.Add(item);
            _items.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        bool removed;
        lock (_lock) removed = _items.RemoveAll(t => t.Id == id) > 0;
        if (removed && _repository is not null)
            await _repository.DeleteTargetListAsync(id, ct).ConfigureAwait(false);
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }
}
