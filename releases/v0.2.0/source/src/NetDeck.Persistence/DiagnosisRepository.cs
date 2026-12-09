using Microsoft.Data.Sqlite;
using NetDeck.Domain;

namespace NetDeck.Persistence;

/// <summary>
/// SQLite 诊断记录仓储。设计文档 7.2：
/// - 保存任务、探针、发现、证据元数据；原始证据独立文件不进 BLOB
/// - 迁移带版本号；受控单写队列；短事务
/// </summary>
public sealed partial class DiagnosisRepository : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SqliteConnection _connection;

    public DiagnosisRepository(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString());
    }

    /// <summary>数据库文件的绝对路径（需要在其同目录创建临时副本的服务使用）。</summary>
    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _connection.OpenAsync(ct).ConfigureAwait(false);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await MigrateAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- 迁移 ----

    private async Task MigrateAsync(CancellationToken ct)
    {
        await using var tx = await _connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var cmd = _connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_version (
              version INTEGER PRIMARY KEY,
              applied_utc TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS runs (
              id TEXT PRIMARY KEY,
              source_host TEXT NOT NULL,
              requested_target TEXT NOT NULL,
              resolved_addresses TEXT,
              adapter TEXT,
              scenario_id TEXT,
              scenario_name TEXT,
              scenario_version TEXT,
              scenario_json TEXT,
              start_utc TEXT,
              end_utc TEXT,
              app_version TEXT NOT NULL,
              elevated INTEGER NOT NULL DEFAULT 0,
              termination_reason TEXT);

            CREATE TABLE IF NOT EXISTS probes (
              id TEXT PRIMARY KEY,
              run_id TEXT NOT NULL REFERENCES runs(id),
              probe_type TEXT NOT NULL,
              state TEXT NOT NULL,
              transport TEXT NOT NULL,
              transport_detail TEXT,
              protocol TEXT NOT NULL,
              protocol_detail TEXT,
              source_address TEXT,
              error_code TEXT,
              parameters_json TEXT NOT NULL,
              start_utc TEXT, end_utc TEXT,
              resolved_addresses TEXT,
              stages_json TEXT,
              observations_json TEXT);

            CREATE TABLE IF NOT EXISTS findings (
              id TEXT PRIMARY KEY,
              run_id TEXT NOT NULL REFERENCES runs(id),
              severity TEXT NOT NULL,
              level TEXT NOT NULL,
              observed_facts TEXT NOT NULL,
              inference TEXT,
              limitations TEXT,
              next_steps TEXT,
              evidence_ids TEXT,
              rule_version TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS evidences (
              id TEXT PRIMARY KEY,
              run_id TEXT NOT NULL REFERENCES runs(id),
              probe_id TEXT,
              kind TEXT NOT NULL,
              side TEXT NOT NULL,
              captured_utc TEXT NOT NULL,
              artifact_path TEXT,
              summary TEXT,
              content_hash TEXT,
              redaction TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS artifacts (
              id TEXT PRIMARY KEY,
              run_id TEXT NOT NULL REFERENCES runs(id),
              format TEXT NOT NULL,
              absolute_path TEXT NOT NULL,
              size INTEGER NOT NULL,
              sha256 TEXT,
              retention TEXT NOT NULL);

            CREATE INDEX IF NOT EXISTS idx_probes_run ON probes(run_id);
            CREATE INDEX IF NOT EXISTS idx_findings_run ON findings(run_id);
            CREATE INDEX IF NOT EXISTS idx_evidences_run ON evidences(run_id);
            CREATE INDEX IF NOT EXISTS idx_runs_start ON runs(start_utc);

            -- schema v2：应用设置、端口包、最近输入（用户数据；升级只增表不动旧表）
            CREATE TABLE IF NOT EXISTS app_settings (
              key TEXT PRIMARY KEY,
              value TEXT NOT NULL,
              updated_utc TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS port_packs (
              id TEXT PRIMARY KEY,
              name TEXT NOT NULL UNIQUE,
              description TEXT NOT NULL DEFAULT '',
              entries TEXT NOT NULL,
              updated_utc TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS recent_inputs (
              kind TEXT NOT NULL,
              value TEXT NOT NULL,
              last_used_utc TEXT NOT NULL,
              PRIMARY KEY (kind, value));

            -- schema v3：目标清单（一行一个地址；tags 为逗号分隔）
            CREATE TABLE IF NOT EXISTS target_lists (
              id TEXT PRIMARY KEY,
              name TEXT NOT NULL UNIQUE,
              description TEXT NOT NULL DEFAULT '',
              tags TEXT NOT NULL DEFAULT '',
              hosts TEXT NOT NULL,
              updated_utc TEXT NOT NULL);

            -- schema v4：常用任务（目标 + 检查参数，一键运行）
            CREATE TABLE IF NOT EXISTS saved_tasks (
              id TEXT PRIMARY KEY,
              name TEXT NOT NULL UNIQUE,
              kind TEXT NOT NULL,
              targets TEXT NOT NULL,
              config_json TEXT NOT NULL DEFAULT '{}',
              updated_utc TEXT NOT NULL);

            INSERT OR IGNORE INTO schema_version (version, applied_utc) VALUES (2, datetime('now'));
            INSERT OR IGNORE INTO schema_version (version, applied_utc) VALUES (3, datetime('now'));
            INSERT OR IGNORE INTO schema_version (version, applied_utc) VALUES (4, datetime('now'));
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await EnsureRunMetaColumnsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// schema v4 为 runs 表增加标签与备注列。SQLite 的 ALTER TABLE ADD COLUMN 不支持 IF NOT EXISTS，
    /// 先读取现有列，只补缺失的列（重复执行安全）。
    /// </summary>
    private async Task EnsureRunMetaColumnsAsync(CancellationToken ct)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = _connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(runs)";
            await using var reader = await info.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                columns.Add(reader.GetString(1));
        }

        foreach (var (name, ddl) in new[]
        {
            ("tags", "ALTER TABLE runs ADD COLUMN tags TEXT NOT NULL DEFAULT ''"),
            ("note", "ALTER TABLE runs ADD COLUMN note TEXT NOT NULL DEFAULT ''"),
        })
        {
            if (columns.Contains(name)) continue;
            await using var alter = _connection.CreateCommand();
            alter.CommandText = ddl;
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    // ---- 写入（单写队列 + 短事务）----

    public async Task SaveRunAsync(DiagnosisRun run, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var tx = await _connection.BeginTransactionAsync(ct).ConfigureAwait(false);

            await ExecAsync(tx, ct,
                """
                INSERT OR REPLACE INTO runs
                (id, source_host, requested_target, resolved_addresses, adapter,
                 scenario_id, scenario_name, scenario_version, scenario_json,
                 start_utc, end_utc, app_version, elevated, termination_reason, tags, note)
                VALUES ($id,$sh,$rt,$ra,$ad,$sid,$sn,$sv,$sj,$su,$eu,$av,$el,$tr,$tg,$nt)
                """,
                ("$id", run.Id.ToString()),
                ("$sh", run.SourceHost),
                ("$rt", run.RequestedTarget),
                ("$ra", string.Join('|', run.ResolvedAddresses)),
                ("$ad", run.Adapter),
                ("$sid", run.Scenario?.TemplateId),
                ("$sn", run.Scenario?.TemplateName ?? run.Label),
                ("$sv", run.Scenario?.TemplateVersion),
                ("$sj", run.Scenario is null ? null : System.Text.Json.JsonSerializer.Serialize(run.Scenario)),
                ("$su", ToIso(run.StartUtc)),
                ("$eu", ToIso(run.EndUtc)),
                ("$av", run.AppVersion),
                ("$el", run.Elevated ? 1 : 0),
                ("$tr", run.TerminationReason),
                ("$tg", string.Join(',', run.Tags)),
                ("$nt", run.Note ?? ""));

            foreach (var p in run.Probes)
            {
                await ExecAsync(tx, ct,
                    """
                    INSERT OR REPLACE INTO probes
                    (id, run_id, probe_type, state, transport, transport_detail, protocol,
                     protocol_detail, source_address, error_code, parameters_json,
                     start_utc, end_utc, resolved_addresses, stages_json, observations_json)
                    VALUES ($id,$rid,$pt,$st,$tr,$td,$pr,$pd,$sa,$ec,$pj,$su,$eu,$raddr,$stg,$obs)
                    """,
                    ("$id", p.Id.ToString()),
                    ("$rid", p.RunId.ToString()),
                    ("$pt", p.Parameters.ProbeType.ToString()),
                    ("$st", p.State.ToString()),
                    ("$tr", p.Transport.ToString()),
                    ("$td", p.TransportDetail),
                    ("$pr", p.Protocol.ToString()),
                    ("$pd", p.ProtocolDetail),
                    ("$sa", p.SourceAddress),
                    ("$ec", p.ErrorCode),
                    ("$pj", System.Text.Json.JsonSerializer.Serialize(p.Parameters)),
                    ("$su", ToIso(p.StartUtc)),
                    ("$eu", ToIso(p.EndUtc)),
                    ("$raddr", string.Join('|', p.ResolvedAddresses)),
                    ("$stg", System.Text.Json.JsonSerializer.Serialize(p.Stages)),
                    ("$obs", System.Text.Json.JsonSerializer.Serialize(p.Observations)));
            }

            foreach (var f in run.Findings)
            {
                await ExecAsync(tx, ct,
                    """
                    INSERT OR REPLACE INTO findings
                    (id, run_id, severity, level, observed_facts, inference, limitations,
                     next_steps, evidence_ids, rule_version)
                    VALUES ($id,$rid,$se,$le,$of,$inf,$lim,$ns,$eid,$rv)
                    """,
                    ("$id", f.Id.ToString()),
                    ("$rid", f.RunId.ToString()),
                    ("$se", f.Severity.ToString()),
                    ("$le", f.Level.ToString()),
                    ("$of", System.Text.Json.JsonSerializer.Serialize(f.ObservedFacts)),
                    ("$inf", f.Inference),
                    ("$lim", System.Text.Json.JsonSerializer.Serialize(f.Limitations)),
                    ("$ns", System.Text.Json.JsonSerializer.Serialize(f.NextSteps)),
                    ("$eid", System.Text.Json.JsonSerializer.Serialize(f.SupportingEvidenceIds.Select(e => e.ToString()))),
                    ("$rv", f.RuleVersion));
            }

            foreach (var e in run.Evidences)
            {
                await ExecAsync(tx, ct,
                    """
                    INSERT OR REPLACE INTO evidences
                    (id, run_id, probe_id, kind, side, captured_utc, artifact_path,
                     summary, content_hash, redaction)
                    VALUES ($id,$rid,$pid,$kind,$side,$cap,$path,$sum,$hash,$red)
                    """,
                    ("$id", e.Id.ToString()),
                    ("$rid", e.RunId.ToString()),
                    ("$pid", e.ProbeId?.ToString()),
                    ("$kind", e.Kind.ToString()),
                    ("$side", e.Side.ToString()),
                    ("$cap", ToIso(e.CapturedUtc)),
                    ("$path", e.ArtifactPath),
                    ("$sum", e.Summary),
                    ("$hash", e.ContentHash),
                    ("$red", e.Redaction.ToString()));
            }

            foreach (var a in run.Artifacts)
            {
                await ExecAsync(tx, ct,
                    """
                    INSERT OR REPLACE INTO artifacts
                    (id, run_id, format, absolute_path, size, sha256, retention)
                    VALUES ($id,$rid,$fmt,$path,$size,$hash,$ret)
                    """,
                    ("$id", a.Id.ToString()),
                    ("$rid", a.RunId.ToString()),
                    ("$fmt", a.Format),
                    ("$path", a.AbsolutePath),
                    ("$size", a.Size),
                    ("$hash", a.Sha256),
                    ("$ret", a.Retention.ToString()));
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- 查询 ----

    public async Task<IReadOnlyList<(string Id, string Target, DateTimeOffset? Start, string? ScenarioName,
        string? ScenarioId, IReadOnlyList<string> Tags, string? Note)>>
        ListRunsAsync(int limit = 200, CancellationToken ct = default)
    {
        // Microsoft.Data.Sqlite 的连接不支持并发使用：读路径同样经单写队列串行化
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT id, requested_target, start_utc,
                       COALESCE(scenario_name,''), COALESCE(scenario_id,''),
                       COALESCE(tags,''), COALESCE(note,'') FROM runs
                ORDER BY start_utc DESC LIMIT $lim
                """;
            cmd.Parameters.AddWithValue("$lim", limit);
            var result = new List<(string, string, DateTimeOffset?, string?, string?, IReadOnlyList<string>, string?)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // start_utc 为空（检查点早期中断的任务）按 null 处理，不抛格式异常
                var startIso = reader.IsDBNull(2) ? "" : reader.GetString(2);
                string[] tags = reader.IsDBNull(5)
                    ? []
                    : reader.GetString(5).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                result.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    string.IsNullOrEmpty(startIso) ? null : DateTimeOffset.Parse(startIso),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    tags,
                    reader.IsDBNull(6) || reader.GetString(6).Length == 0 ? null : reader.GetString(6)));
            }
            return result;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>读取记录列表的分级计数，无需加载观察、证据和报告。</summary>
    public async Task<Dictionary<string, Dictionary<ConclusionLevel, int>>> ReadConclusionCountsAsync(
        IReadOnlyList<string> runIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, Dictionary<ConclusionLevel, int>>(StringComparer.OrdinalIgnoreCase);
        if (runIds.Count == 0) return result;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT run_id, state, transport, protocol, COUNT(*)
                FROM probes WHERE run_id IN (SELECT value FROM json_each($ids))
                GROUP BY run_id, state, transport, protocol
                """;
            cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(runIds));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var transport = Enum.TryParse<TransportOutcome>(reader.GetString(2), out var tr)
                    ? tr : TransportOutcome.NotExecuted;
                var protocol = Enum.TryParse<ProtocolOutcome>(reader.GetString(3), out var pr)
                    ? pr : ProtocolOutcome.NotExecuted;
                var level = reader.GetString(1) == nameof(ProbeState.Canceled)
                    ? ConclusionLevel.Canceled : ConclusionEvaluator.Evaluate(transport, protocol).Level;
                if (!result.TryGetValue(id, out var counts))
                    result[id] = counts = new Dictionary<ConclusionLevel, int>();
                counts[level] = counts.GetValueOrDefault(level) + reader.GetInt32(4);
            }
        }
        finally
        {
            _writeLock.Release();
        }
        return result;
    }

    /// <summary>更新一条记录的标签与备注（历史页编辑），只改这两列。</summary>
    public async Task<bool> UpdateRunMetaAsync(string runId, IEnumerable<string> tags, string? note,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE runs SET tags = $tg, note = $nt WHERE id = $id";
            cmd.Parameters.AddWithValue("$tg", string.Join(',', tags));
            cmd.Parameters.AddWithValue("$nt", note ?? "");
            cmd.Parameters.AddWithValue("$id", runId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>留存清理：删除超期的 runs 及关联行。返回受影响 run 数。</summary>
    public async Task<int> PurgeOlderThanAsync(
        DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var tx = await _connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var ids = new List<string>();
            var select = _connection.CreateCommand();
            select.Transaction = (SqliteTransaction)tx;
            select.CommandText = "SELECT id FROM runs WHERE start_utc < $cut";
            select.Parameters.AddWithValue("$cut", ToIso(cutoffUtc));
            await using (var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    ids.Add(reader.GetString(0));
            }

            // 子表按 run_id 关联；runs 表自身的主键列是 id（此前对 runs 也用 run_id，SQL 报错导致整个清理回滚）
            foreach (var (table, keyColumn) in new[]
            {
                ("probes", "run_id"), ("findings", "run_id"), ("evidences", "run_id"),
                ("artifacts", "run_id"), ("runs", "id"),
            })
            {
                await using var del = _connection.CreateCommand();
                del.Transaction = (SqliteTransaction)tx;
                del.CommandText = keyColumn == "id"
                    ? "DELETE FROM runs WHERE start_utc < $cut"
                    : $"DELETE FROM {table} WHERE {keyColumn} IN (SELECT id FROM runs WHERE start_utc < $cut)";
                del.Parameters.AddWithValue("$cut", ToIso(cutoffUtc));
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return ids.Count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- 工具 ----

    private async Task ExecAsync(
        System.Data.Common.DbTransaction tx, CancellationToken ct, string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string ToIso(DateTimeOffset? t) =>
        t?.UtcDateTime.ToString("o") ?? "";

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}
