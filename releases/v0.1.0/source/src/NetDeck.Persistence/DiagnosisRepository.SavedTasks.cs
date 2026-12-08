using Microsoft.Data.Sqlite;

namespace NetDeck.Persistence;

/// <summary>常用任务记录（targets 一行一个地址；config_json 为附加参数）。</summary>
public sealed record SavedTaskRecord(
    string Id, string Name, string Kind, string Targets, string ConfigJson, DateTimeOffset UpdatedUtc);

/// <summary>常用任务与应用数据存储。</summary>
public sealed partial class DiagnosisRepository
{
    public async Task<IReadOnlyList<SavedTaskRecord>> ListSavedTasksAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT id, name, kind, targets, config_json, updated_utc FROM saved_tasks
                ORDER BY name COLLATE NOCASE
                """;
            var list = new List<SavedTaskRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new SavedTaskRecord(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), DateTimeOffset.Parse(reader.GetString(5))));
            }
            return list;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>按 Id 新增或覆盖常用任务。名称与其他任务重复时抛 <see cref="InvalidOperationException"/>。</summary>
    public async Task UpsertSavedTaskAsync(SavedTaskRecord task, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO saved_tasks (id, name, kind, targets, config_json, updated_utc)
                VALUES ($id, $name, $kind, $targets, $config, $t)
                ON CONFLICT(id) DO UPDATE SET
                  name = $name, kind = $kind, targets = $targets, config_json = $config, updated_utc = $t
                """;
            cmd.Parameters.AddWithValue("$id", task.Id);
            cmd.Parameters.AddWithValue("$name", task.Name);
            cmd.Parameters.AddWithValue("$kind", task.Kind);
            cmd.Parameters.AddWithValue("$targets", task.Targets);
            cmd.Parameters.AddWithValue("$config", task.ConfigJson);
            cmd.Parameters.AddWithValue("$t", ToIso(task.UpdatedUtc));
            try
            {
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT（name 唯一）
            {
                throw new InvalidOperationException($"已存在同名常用任务：{task.Name}", ex);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> DeleteSavedTaskAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM saved_tasks WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
