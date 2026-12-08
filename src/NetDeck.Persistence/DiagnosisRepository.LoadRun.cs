using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetDeck.Domain;

namespace NetDeck.Persistence;

/// <summary>按任务 ID 加载完整诊断记录（供历史页重新生成报告、汇总导出）。</summary>
public sealed partial class DiagnosisRepository
{
    /// <summary>
    /// 读取一条任务及其检查项、结论、证据元数据与产物清单。任务不存在返回 null。
    /// 单个字段损坏（JSON 无法解析等）只丢弃该字段，不让整条记录不可用。
    /// </summary>
    public async Task<DiagnosisRun?> LoadRunAsync(string runId, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(runId, "N", out var runGuid)) return null;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var run = await ReadRunRowAsync(runId, new RunId(runGuid), ct).ConfigureAwait(false);
            if (run is null) return null;

            await ReadProbesAsync(run, runId, ct).ConfigureAwait(false);
            // “请求源地址”本身不入库；检查项记录的是实际绑定的源地址，取第一个作为回填，
            // 避免报告把已绑定源网卡的任务显示为“自动”
            run.RequestedSourceAddress = run.Probes
                .Select(p => p.SourceAddress)
                .FirstOrDefault(a => !string.IsNullOrEmpty(a));
            await ReadFindingsAsync(run, runId, ct).ConfigureAwait(false);
            await ReadEvidencesAsync(run, runId, ct).ConfigureAwait(false);
            await ReadArtifactsAsync(run, runId, ct).ConfigureAwait(false);
            return run;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>某任务已登记的产物路径（按格式），用于打开已导出的报告。</summary>
    public async Task<string?> GetArtifactPathAsync(string runId, string format, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _connection.CreateCommand();
            // 同一任务可能多次导出：取最近登记的一份
            cmd.CommandText =
                "SELECT absolute_path FROM artifacts WHERE run_id = $r AND format = $f ORDER BY rowid DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$r", runId);
            cmd.Parameters.AddWithValue("$f", format);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<DiagnosisRun?> ReadRunRowAsync(string runId, RunId id, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT source_host, requested_target, resolved_addresses, adapter, scenario_name,
                   scenario_json, start_utc, end_utc, app_version, elevated, termination_reason,
                   COALESCE(tags,''), COALESCE(note,'')
            FROM runs WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;

        var scenarioName = Str(reader, 4);
        var scenario = Json<ScenarioSnapshot>(Str(reader, 5));
        var run = new DiagnosisRun
        {
            Id = id,
            SourceHost = Str(reader, 0) ?? "",
            RequestedTarget = Str(reader, 1) ?? "",
            ResolvedAddresses = SplitBar(Str(reader, 2)),
            Adapter = Str(reader, 3),
            Scenario = scenario,
            // 无场景模板的任务：scenario_name 存的是任务类别（快速测试 / 批量任务）
            Label = scenario is null ? scenarioName : null,
            StartUtc = Time(Str(reader, 6)),
            EndUtc = Time(Str(reader, 7)),
            AppVersion = Str(reader, 8) ?? "",
            Elevated = !reader.IsDBNull(9) && reader.GetInt64(9) != 0,
            TerminationReason = Str(reader, 10),
            State = RunState.Completed,
            Note = Str(reader, 12),
        };
        foreach (var tag in SplitComma(Str(reader, 11))) run.Tags.Add(tag);
        return run;
    }

    private async Task ReadProbesAsync(DiagnosisRun run, string runId, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, probe_type, state, transport, transport_detail, protocol, protocol_detail,
                   source_address, error_code, parameters_json, start_utc, end_utc,
                   resolved_addresses, stages_json, observations_json
            FROM probes WHERE run_id = $r ORDER BY start_utc, rowid
            """;
        cmd.Parameters.AddWithValue("$r", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var type = Enum.TryParse<ProbeType>(Str(reader, 1), out var t) ? t : ProbeType.TcpConnect;
            var parameters = Json<ProbeParameters>(Str(reader, 9))
                ?? new ProbeParameters { ProbeType = type, RequestedTarget = run.RequestedTarget };

            var probe = new ProbeRun
            {
                Id = Guid.TryParseExact(Str(reader, 0), "N", out var pid) ? new ProbeId(pid) : ProbeId.New(),
                RunId = run.Id,
                Parameters = parameters,
                State = Enum.TryParse<ProbeState>(Str(reader, 2), out var st) ? st : ProbeState.Completed,
                Transport = Enum.TryParse<TransportOutcome>(Str(reader, 3), out var tr) ? tr : TransportOutcome.NotExecuted,
                TransportDetail = Str(reader, 4),
                Protocol = Enum.TryParse<ProtocolOutcome>(Str(reader, 5), out var pr) ? pr : ProtocolOutcome.NotExecuted,
                ProtocolDetail = Str(reader, 6),
                SourceAddress = Str(reader, 7),
                ErrorCode = Str(reader, 8),
                StartUtc = Time(Str(reader, 10)),
                EndUtc = Time(Str(reader, 11)),
                ResolvedAddresses = SplitBar(Str(reader, 12)),
                Stages = Json<List<StageTiming>>(Str(reader, 13)) ?? [],
            };
            foreach (var obs in Json<List<Observation>>(Str(reader, 14)) ?? [])
                probe.AddObservation(obs);
            run.Probes.Add(probe);
        }
    }

    private async Task ReadFindingsAsync(DiagnosisRun run, string runId, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, severity, level, observed_facts, inference, limitations, next_steps,
                   evidence_ids, rule_version
            FROM findings WHERE run_id = $r ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$r", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var evidenceIds = (Json<List<string>>(Str(reader, 7)) ?? [])
                .Where(s => Guid.TryParseExact(s, "N", out _))
                .Select(s => new EvidenceId(Guid.ParseExact(s, "N")))
                .ToList();
            run.Findings.Add(new Finding
            {
                Id = Guid.TryParseExact(Str(reader, 0), "N", out var fid) ? new FindingId(fid) : FindingId.New(),
                RunId = run.Id,
                Severity = Enum.TryParse<Severity>(Str(reader, 1), out var sev) ? sev : Severity.Info,
                Level = Enum.TryParse<ConclusionLevel>(Str(reader, 2), out var lvl) ? lvl : ConclusionLevel.Unconfirmed,
                ObservedFacts = Json<List<string>>(Str(reader, 3)) ?? [],
                Inference = Str(reader, 4),
                Limitations = Json<List<string>>(Str(reader, 5)) ?? [],
                NextSteps = Json<List<string>>(Str(reader, 6)) ?? [],
                SupportingEvidenceIds = evidenceIds,
                RuleVersion = Str(reader, 8) ?? "",
            });
        }
    }

    private async Task ReadEvidencesAsync(DiagnosisRun run, string runId, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, probe_id, kind, side, captured_utc, artifact_path, summary, content_hash, redaction
            FROM evidences WHERE run_id = $r ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$r", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            run.Evidences.Add(new Evidence
            {
                Id = Guid.TryParseExact(Str(reader, 0), "N", out var eid) ? new EvidenceId(eid) : EvidenceId.New(),
                RunId = run.Id,
                ProbeId = Guid.TryParseExact(Str(reader, 1), "N", out var pid) ? new ProbeId(pid) : null,
                Kind = Enum.TryParse<EvidenceKind>(Str(reader, 2), out var kind) ? kind : EvidenceKind.ProbeRawOutput,
                Side = Enum.TryParse<SourceSide>(Str(reader, 3), out var side) ? side : SourceSide.Local,
                CapturedUtc = Time(Str(reader, 4)) ?? DateTimeOffset.UtcNow,
                ArtifactPath = Str(reader, 5),
                Summary = Str(reader, 6),
                ContentHash = Str(reader, 7),
                Redaction = Enum.TryParse<RedactionLevel>(Str(reader, 8), out var red) ? red : RedactionLevel.Redacted,
            });
        }
    }

    private async Task ReadArtifactsAsync(DiagnosisRun run, string runId, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, format, absolute_path, size, sha256, retention
            FROM artifacts WHERE run_id = $r ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$r", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            run.Artifacts.Add(new Artifact
            {
                Id = Guid.TryParseExact(Str(reader, 0), "N", out var aid) ? new ArtifactId(aid) : ArtifactId.New(),
                RunId = run.Id,
                Format = Str(reader, 1) ?? "",
                AbsolutePath = Str(reader, 2) ?? "",
                Size = reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                Sha256 = Str(reader, 4),
                Retention = Enum.TryParse<RetentionPolicy>(Str(reader, 5), out var ret) ? ret : RetentionPolicy.Default,
            });
        }
    }

    // ---- 读取辅助 ----

    private static string? Str(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? Time(string? iso) =>
        !string.IsNullOrEmpty(iso) &&
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t : null;

    private static IReadOnlyList<string> SplitBar(string? value) =>
        string.IsNullOrEmpty(value) ? [] : value.Split('|', StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlyList<string> SplitComma(string? value) =>
        string.IsNullOrEmpty(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static T? Json<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
