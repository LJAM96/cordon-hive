using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Benchmarks;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public interface IBenchmarkRepository
{
    Task<SignedBenchmarkProfileEnvelopeDto> SaveProfileAsync(
        SignedBenchmarkProfileEnvelopeDto envelope,
        CancellationToken cancellationToken = default);

    Task<SignedBenchmarkProfileEnvelopeDto?> GetProfileByIdAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SignedBenchmarkProfileEnvelopeDto>> ListProfilesAsync(
        CancellationToken cancellationToken = default);

    Task<BenchmarkRunRecord> CreateRunAsync(
        BenchmarkRunRecord run,
        CancellationToken cancellationToken = default);

    Task<BenchmarkRunRecord?> GetRunByIdAsync(
        Guid runId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BenchmarkRunRecord>> ListRunsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<BenchmarkRunRecord?> UpdateRunAsync(
        BenchmarkRunRecord run,
        CancellationToken cancellationToken = default);

    Task<(BenchmarkRunRecord? Updated, BenchmarkRunRecord? Current)> TryTransitionRunFromRunningAsync(
        BenchmarkRunRecord updatedRun,
        CancellationToken cancellationToken = default);
}

internal static class BenchmarkSerialization
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string SerializeSamples(IReadOnlyList<BenchmarkSampleDto> samples) =>
        JsonSerializer.Serialize(samples, JsonOptions);

    public static IReadOnlyList<BenchmarkSampleDto> DeserializeSamples(string json) =>
        JsonSerializer.Deserialize<BenchmarkSampleDto[]>(json, JsonOptions) ?? Array.Empty<BenchmarkSampleDto>();
}

public sealed class InMemoryBenchmarkRepository : IBenchmarkRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryBenchmarkRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<SignedBenchmarkProfileEnvelopeDto> SaveProfileAsync(
        SignedBenchmarkProfileEnvelopeDto envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        lock (_store.SyncRoot)
        {
            _store.BenchmarkProfiles[envelope.Profile.ProfileId] = envelope;
            return Task.FromResult(envelope);
        }
    }

    public Task<SignedBenchmarkProfileEnvelopeDto?> GetProfileByIdAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.BenchmarkProfiles.TryGetValue(profileId, out var env);
            return Task.FromResult(env);
        }
    }

    public Task<IReadOnlyList<SignedBenchmarkProfileEnvelopeDto>> ListProfilesAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<SignedBenchmarkProfileEnvelopeDto> items = _store.BenchmarkProfiles.Values
                .OrderByDescending(p => p.Profile.IssuedUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<BenchmarkRunRecord> CreateRunAsync(
        BenchmarkRunRecord run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_store.SyncRoot)
        {
            _store.BenchmarkRuns[run.RunId] = run;
            return Task.FromResult(run);
        }
    }

    public Task<BenchmarkRunRecord?> GetRunByIdAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.BenchmarkRuns.TryGetValue(runId, out var run);
            return Task.FromResult(run);
        }
    }

    public Task<IReadOnlyList<BenchmarkRunRecord>> ListRunsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<BenchmarkRunRecord> items = _store.BenchmarkRuns.Values
                .Where(r => SoftwareCentreSerialization.IsSiteAuthorized(r.SiteId, siteId, allowedSiteIds, allSites))
                .Where(r => !deviceId.HasValue || r.DeviceId == deviceId.Value)
                .OrderByDescending(r => r.StartedAtUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<BenchmarkRunRecord?> UpdateRunAsync(
        BenchmarkRunRecord run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_store.SyncRoot)
        {
            if (!_store.BenchmarkRuns.ContainsKey(run.RunId))
            {
                return Task.FromResult<BenchmarkRunRecord?>(null);
            }

            _store.BenchmarkRuns[run.RunId] = run;
            return Task.FromResult<BenchmarkRunRecord?>(run);
        }
    }

    public Task<(BenchmarkRunRecord? Updated, BenchmarkRunRecord? Current)> TryTransitionRunFromRunningAsync(
        BenchmarkRunRecord updatedRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatedRun);
        lock (_store.SyncRoot)
        {
            if (!_store.BenchmarkRuns.TryGetValue(updatedRun.RunId, out var existing))
            {
                return Task.FromResult<(BenchmarkRunRecord?, BenchmarkRunRecord?)>((null, null));
            }

            if (existing.Status != BenchmarkRunStatus.Running)
            {
                return Task.FromResult<(BenchmarkRunRecord?, BenchmarkRunRecord?)>((null, existing));
            }

            _store.BenchmarkRuns[updatedRun.RunId] = updatedRun;
            return Task.FromResult<(BenchmarkRunRecord?, BenchmarkRunRecord?)>((updatedRun, updatedRun));
        }
    }
}

public sealed class PostgresBenchmarkRepository : IBenchmarkRepository
{
    private const string RunColumns = """
        run_id, device_id, site_id, profile_id, profile_version, workload_kind, dataset_sha256,
        scratch_root_path, status, reason_code, is_valid_for_comparison, scratch_cleaned,
        median_value, variance_value, units, environment_summary, power_plan, peak_temp_celsius,
        requested_by_sid, samples_json::text, started_at_utc, completed_at_utc
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresBenchmarkRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<SignedBenchmarkProfileEnvelopeDto> SaveProfileAsync(
        SignedBenchmarkProfileEnvelopeDto envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var p = envelope.Profile;
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO benchmark_profiles (
                profile_id, name, profile_version, workload_kind, tool_version,
                synthetic_dataset_bytes, dataset_sha256, repeat_count, max_temp_celsius,
                min_free_space_bytes, issued_utc, expires_utc, key_id, canonical_json,
                signature_base64, algorithm, public_key_pem
            )
            VALUES (
                @profile_id, @name, @profile_version, @workload_kind, @tool_version,
                @synthetic_dataset_bytes, @dataset_sha256, @repeat_count, @max_temp_celsius,
                @min_free_space_bytes, @issued_utc, @expires_utc, @key_id, @canonical_json,
                @signature_base64, @algorithm, @public_key_pem
            )
            ON CONFLICT (profile_id) DO UPDATE SET
                expires_utc = EXCLUDED.expires_utc,
                canonical_json = EXCLUDED.canonical_json,
                signature_base64 = EXCLUDED.signature_base64
            RETURNING profile_id, name, profile_version, workload_kind, tool_version,
                      synthetic_dataset_bytes, dataset_sha256, repeat_count, max_temp_celsius,
                      min_free_space_bytes, issued_utc, expires_utc, key_id, canonical_json,
                      signature_base64, algorithm, public_key_pem;
            """;
        cmd.Parameters.AddWithValue("profile_id", p.ProfileId);
        cmd.Parameters.AddWithValue("name", p.Name);
        cmd.Parameters.AddWithValue("profile_version", p.ProfileVersion);
        cmd.Parameters.AddWithValue("workload_kind", p.WorkloadKind);
        cmd.Parameters.AddWithValue("tool_version", p.ToolVersion);
        cmd.Parameters.AddWithValue("synthetic_dataset_bytes", p.SyntheticDatasetBytes);
        cmd.Parameters.AddWithValue("dataset_sha256", p.DatasetSha256);
        cmd.Parameters.AddWithValue("repeat_count", p.RepeatCount);
        cmd.Parameters.AddWithValue("max_temp_celsius", p.MaxTempCelsius);
        cmd.Parameters.AddWithValue("min_free_space_bytes", p.MinFreeSpaceBytes);
        cmd.Parameters.AddWithValue("issued_utc", p.IssuedUtc);
        cmd.Parameters.AddWithValue("expires_utc", p.ExpiresUtc);
        cmd.Parameters.AddWithValue("key_id", p.KeyId);
        cmd.Parameters.AddWithValue("canonical_json", envelope.CanonicalJson);
        cmd.Parameters.AddWithValue("signature_base64", envelope.SignatureBase64);
        cmd.Parameters.AddWithValue("algorithm", envelope.Algorithm);
        cmd.Parameters.AddWithValue("public_key_pem", envelope.PublicKeyPem);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadProfile(reader);
    }

    public async Task<SignedBenchmarkProfileEnvelopeDto?> GetProfileByIdAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT profile_id, name, profile_version, workload_kind, tool_version,
                   synthetic_dataset_bytes, dataset_sha256, repeat_count, max_temp_celsius,
                   min_free_space_bytes, issued_utc, expires_utc, key_id, canonical_json,
                   signature_base64, algorithm, public_key_pem
            FROM benchmark_profiles
            WHERE profile_id = @id;
            """;
        cmd.Parameters.AddWithValue("id", profileId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadProfile(reader) : null;
    }

    public async Task<IReadOnlyList<SignedBenchmarkProfileEnvelopeDto>> ListProfilesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT profile_id, name, profile_version, workload_kind, tool_version,
                   synthetic_dataset_bytes, dataset_sha256, repeat_count, max_temp_celsius,
                   min_free_space_bytes, issued_utc, expires_utc, key_id, canonical_json,
                   signature_base64, algorithm, public_key_pem
            FROM benchmark_profiles
            ORDER BY issued_utc DESC;
            """;

        var items = new List<SignedBenchmarkProfileEnvelopeDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadProfile(reader));
        }

        return items;
    }

    public async Task<BenchmarkRunRecord> CreateRunAsync(
        BenchmarkRunRecord run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO benchmark_runs (
                run_id, device_id, site_id, profile_id, profile_version, workload_kind, dataset_sha256,
                scratch_root_path, status, reason_code, is_valid_for_comparison, scratch_cleaned,
                median_value, variance_value, units, environment_summary, power_plan, peak_temp_celsius,
                requested_by_sid, samples_json, started_at_utc, completed_at_utc
            )
            VALUES (
                @run_id, @device_id, @site_id, @profile_id, @profile_version, @workload_kind, @dataset_sha256,
                @scratch_root_path, @status, @reason_code, @is_valid_for_comparison, @scratch_cleaned,
                @median_value, @variance_value, @units, @environment_summary, @power_plan, @peak_temp_celsius,
                @requested_by_sid, @samples_json::jsonb, @started_at_utc, @completed_at_utc
            )
            RETURNING {RunColumns};
            """;
        BindRunParameters(cmd, run);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadRun(reader);
    }

    public async Task<BenchmarkRunRecord?> GetRunByIdAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {RunColumns} FROM benchmark_runs WHERE run_id = @run_id;";
        cmd.Parameters.AddWithValue("run_id", runId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRun(reader) : null;
    }

    public async Task<IReadOnlyList<BenchmarkRunRecord>> ListRunsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"SELECT {RunColumns} FROM benchmark_runs WHERE TRUE");
        if (deviceId.HasValue)
        {
            sql.Append(" AND device_id = @device_id");
            cmd.Parameters.AddWithValue("device_id", deviceId.Value);
        }

        sql.Append(" ORDER BY started_at_utc DESC;");
        cmd.CommandText = sql.ToString();

        var items = new List<BenchmarkRunRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var run = ReadRun(reader);
            if (SoftwareCentreSerialization.IsSiteAuthorized(run.SiteId, siteId, allowedSiteIds, allSites))
            {
                items.Add(run);
            }
        }

        return items;
    }

    public async Task<BenchmarkRunRecord?> UpdateRunAsync(
        BenchmarkRunRecord run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE benchmark_runs
            SET status = @status,
                reason_code = @reason_code,
                is_valid_for_comparison = @is_valid_for_comparison,
                scratch_cleaned = @scratch_cleaned,
                median_value = @median_value,
                variance_value = @variance_value,
                units = @units,
                environment_summary = @environment_summary,
                power_plan = @power_plan,
                peak_temp_celsius = @peak_temp_celsius,
                samples_json = @samples_json::jsonb,
                completed_at_utc = @completed_at_utc
            WHERE run_id = @run_id
            RETURNING {RunColumns};
            """;
        BindRunParameters(cmd, run);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRun(reader) : null;
    }

    public async Task<(BenchmarkRunRecord? Updated, BenchmarkRunRecord? Current)> TryTransitionRunFromRunningAsync(
        BenchmarkRunRecord updatedRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatedRun);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE benchmark_runs
            SET status = @status,
                reason_code = @reason_code,
                is_valid_for_comparison = @is_valid_for_comparison,
                scratch_cleaned = @scratch_cleaned,
                median_value = @median_value,
                variance_value = @variance_value,
                units = @units,
                environment_summary = @environment_summary,
                power_plan = @power_plan,
                peak_temp_celsius = @peak_temp_celsius,
                samples_json = @samples_json::jsonb,
                completed_at_utc = @completed_at_utc
            WHERE run_id = @run_id
              AND status = @expected_running
            RETURNING {RunColumns};
            """;
        BindRunParameters(cmd, updatedRun);
        cmd.Parameters.AddWithValue("expected_running", BenchmarkRunStatus.Running.ToString());

        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                var updated = ReadRun(reader);
                return (updated, updated);
            }
        }

        var current = await GetRunByIdAsync(updatedRun.RunId, cancellationToken);
        return (null, current);
    }

    private static void BindRunParameters(NpgsqlCommand cmd, BenchmarkRunRecord run)
    {
        cmd.Parameters.AddWithValue("run_id", run.RunId);
        cmd.Parameters.AddWithValue("device_id", run.DeviceId);
        cmd.Parameters.AddWithValue("site_id", run.SiteId);
        cmd.Parameters.AddWithValue("profile_id", run.ProfileId);
        cmd.Parameters.AddWithValue("profile_version", run.ProfileVersion);
        cmd.Parameters.AddWithValue("workload_kind", run.WorkloadKind);
        cmd.Parameters.AddWithValue("dataset_sha256", run.DatasetSha256);
        cmd.Parameters.AddWithValue("scratch_root_path", run.ScratchRootPath);
        cmd.Parameters.AddWithValue("status", run.Status.ToString());
        cmd.Parameters.AddWithValue("reason_code", run.ReasonCode);
        cmd.Parameters.AddWithValue("is_valid_for_comparison", run.IsValidForComparison);
        cmd.Parameters.AddWithValue("scratch_cleaned", run.ScratchCleaned);
        cmd.Parameters.AddWithValue("median_value", (object?)run.MedianValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("variance_value", (object?)run.VarianceValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("units", run.Units);
        cmd.Parameters.AddWithValue("environment_summary", (object?)run.EnvironmentSummary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("power_plan", (object?)run.PowerPlan ?? DBNull.Value);
        cmd.Parameters.AddWithValue("peak_temp_celsius", (object?)run.PeakTempCelsius ?? DBNull.Value);
        cmd.Parameters.AddWithValue("requested_by_sid", run.RequestedBySid);
        cmd.Parameters.AddWithValue("samples_json", BenchmarkSerialization.SerializeSamples(run.Samples));
        cmd.Parameters.AddWithValue("started_at_utc", run.StartedAtUtc);
        cmd.Parameters.AddWithValue("completed_at_utc", (object?)run.CompletedAtUtc ?? DBNull.Value);
    }

    private static SignedBenchmarkProfileEnvelopeDto ReadProfile(NpgsqlDataReader r)
    {
        var canonicalJson = r.GetString(13);
        var profile = BenchmarkProfileCrypto.DeserializeCanonical(canonicalJson)
            ?? new BenchmarkProfileDto(
                r.GetGuid(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetInt64(5),
                r.GetString(6),
                r.GetInt32(7),
                r.GetDouble(8),
                r.GetInt64(9),
                r.GetFieldValue<DateTimeOffset>(10),
                r.GetFieldValue<DateTimeOffset>(11),
                r.GetString(12));

        return new SignedBenchmarkProfileEnvelopeDto(
            profile,
            canonicalJson,
            r.GetString(14),
            r.GetString(15),
            r.GetString(16));
    }

    private static BenchmarkRunRecord ReadRun(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetString(2),
            r.GetGuid(3),
            r.GetString(4),
            r.GetString(5),
            r.GetString(6),
            r.GetString(7),
            Enum.Parse<BenchmarkRunStatus>(r.GetString(8), ignoreCase: true),
            r.GetString(9),
            r.GetBoolean(10),
            r.GetBoolean(11),
            r.IsDBNull(12) ? null : r.GetDouble(12),
            r.IsDBNull(13) ? null : r.GetDouble(13),
            r.GetString(14),
            r.IsDBNull(15) ? null : r.GetString(15),
            r.IsDBNull(16) ? null : r.GetString(16),
            r.IsDBNull(17) ? null : r.GetDouble(17),
            r.GetString(18),
            BenchmarkSerialization.DeserializeSamples(r.GetString(19)),
            r.GetFieldValue<DateTimeOffset>(20),
            r.IsDBNull(21) ? null : r.GetFieldValue<DateTimeOffset>(21));
}
