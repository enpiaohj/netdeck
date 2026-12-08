using Microsoft.Data.Sqlite;

namespace NetDeck.Persistence;

/// <summary>诊断记录的删除与存在性检查。</summary>
public sealed partial class DiagnosisRepository
{
    /// <summary>与任务关联、需要一并删除的表（按外键依赖，先子表后 runs）。</summary>
    private static readonly string[] RunChildTables = ["probes", "findings", "evidences", "artifacts"];

    /// <summary>
    /// 删除指定任务及其检查项、结论、证据元数据、产物清单，同一事务内完成（要么全删要么不删）。
    /// 只删数据库记录，不触碰磁盘文件。返回实际删除的任务数。
    /// </summary>
    public async Task<int> DeleteRunsAsync(IReadOnlyCollection<string> runIds, CancellationToken ct = default)
    {
        if (runIds.Count == 0) return 0;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var tx = await _connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var deleted = 0;
            foreach (var id in runIds)
            {
                foreach (var table in RunChildTables)
                    await ExecAsync(tx, ct, $"DELETE FROM {table} WHERE run_id = $r", ("$r", id)).ConfigureAwait(false);

                await using var cmd = _connection.CreateCommand();
                cmd.Transaction = (SqliteTransaction)tx;
                cmd.CommandText = "DELETE FROM runs WHERE id = $r";
                cmd.Parameters.AddWithValue("$r", id);
                deleted += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>某任务已登记的全部产物路径（删除记录前用来定位关联文件）。</summary>
    public async Task<IReadOnlyList<string>> ListArtifactPathsAsync(string runId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT absolute_path FROM artifacts WHERE run_id = $r";
            cmd.Parameters.AddWithValue("$r", runId);
            var paths = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                paths.Add(reader.GetString(0));
            return paths;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>任务是否仍在数据库中（已被用户删除的任务不应因导出报告而重新写回）。</summary>
    public async Task<bool> RunExistsAsync(string runId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM runs WHERE id = $r LIMIT 1";
            cmd.Parameters.AddWithValue("$r", runId);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>数据库中的任务总数（清空数据前的确认提示使用）。</summary>
    public async Task<int> CountRunsAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM runs";
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
