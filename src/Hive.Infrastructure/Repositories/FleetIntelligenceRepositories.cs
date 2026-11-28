using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Fleet;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public sealed record HardwareStateResult(
    HardwareObservationRequest? LatestObservation,
    IReadOnlyList<HardwareChangeDto> RecentChanges);

public sealed record HealthIngestionResult(
    int Accepted,
    int Duplicates,
    int TotalStored);

public sealed record DeviceHealthStateResult(
    IReadOnlyList<HealthEventRecord> Events,
    bool HasRecentLogGap);

public interface IFleetIntelligenceRepository
{
    Task<IReadOnlyList<HardwareChangeDto>> SaveHardwareObservationAsync(
        Guid deviceId,
        HardwareObservationRequest obs,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<HardwareStateResult> GetHardwareAsync(
        Guid deviceId,
        int maxChanges = 50,
        CancellationToken cancellationToken = default);

    Task SaveOsObservationAsync(
        Guid deviceId,
        OsObservationRequest obs,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<OsObservationRecord?> GetOsObservationAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task CreateOsPolicyAsync(OsPolicy policy, CancellationToken cancellationToken = default);

    Task<OsPolicy?> GetOsPolicyByIdAsync(Guid policyId, CancellationToken cancellationToken = default);

    Task<OsPolicy?> ActivateOsPolicyAsync(Guid policyId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OsPolicy>> ListOsPoliciesAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default);

    Task CreateOsExceptionAsync(OsPolicyException exception, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OsPolicyException>> ListExceptionsForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<HealthIngestionResult> IngestHealthEventsAsync(
        Guid deviceId,
        HealthEventBatchRequest batch,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<DeviceHealthStateResult> GetHealthStateAsync(
        Guid deviceId,
        int limit = 100,
        DateTimeOffset? utcNow = null,
        CancellationToken cancellationToken = default);

    Task CreateHealthRuleAsync(HealthRule rule, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HealthRule>> ListHealthRulesAsync(CancellationToken cancellationToken = default);
}

internal static class FleetSerialization
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    internal static readonly TimeSpan LogGapRecencyWindow = TimeSpan.FromHours(24);

    public static HardwareObservationRequest NormalizeHardware(HardwareObservationRequest obs) =>
        obs with
        {
            Gpus = (obs.Gpus ?? Array.Empty<GpuHardwareDto>()).ToArray(),
            ManagedDisks = (obs.ManagedDisks ?? Array.Empty<ManagedDiskDto>()).ToArray(),
            NetworkAdapters = (obs.NetworkAdapters ?? Array.Empty<NetworkAdapterDto>()).ToArray(),
            Displays = (obs.Displays ?? Array.Empty<DisplayDeviceDto>()).ToArray(),
            Source = string.IsNullOrWhiteSpace(obs.Source) ? "Unknown" : obs.Source.Trim(),
            Confidence = string.IsNullOrWhiteSpace(obs.Confidence) ? "Unknown" : obs.Confidence.Trim()
        };

    public static OsObservationRequest SanitizeOsObservation(OsObservationRequest obs) =>
        obs with
        {
            Edition = RepositoryNormalization.NormalizeOptional(obs.Edition),
            Architecture = RepositoryNormalization.NormalizeOptional(obs.Architecture),
            DisplayVersion = RepositoryNormalization.NormalizeOptional(obs.DisplayVersion),
            ObservedKbs = (obs.ObservedKbs ?? Array.Empty<string>())
                .Where(static k => !string.IsNullOrWhiteSpace(k))
                .Select(static k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            BitLockerStatus = WindowsOsPolicyEvaluator.SanitizeBitLockerStatus(obs.BitLockerStatus),
            Source = string.IsNullOrWhiteSpace(obs.Source) ? "Unknown" : obs.Source.Trim(),
            Confidence = string.IsNullOrWhiteSpace(obs.Confidence) ? "Unknown" : obs.Confidence.Trim()
        };

    public static bool IsLogGapRecent(DateTimeOffset? lastLogGapAtUtc, DateTimeOffset? utcNow)
    {
        if (!lastLogGapAtUtc.HasValue)
        {
            return false;
        }

        if (!utcNow.HasValue)
        {
            return true;
        }

        return utcNow.Value - lastLogGapAtUtc.Value <= LogGapRecencyWindow;
    }
}

public sealed class InMemoryFleetIntelligenceRepository : IFleetIntelligenceRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryFleetIntelligenceRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<IReadOnlyList<HardwareChangeDto>> SaveHardwareObservationAsync(
        Guid deviceId,
        HardwareObservationRequest obs,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obs);
        var normalized = FleetSerialization.NormalizeHardware(obs);

        lock (_store.SyncRoot)
        {
            var previous = _store.HardwareObservations.TryGetValue(deviceId, out var existingRecord)
                ? existingRecord.Observation
                : null;

            var changes = HardwareChangeDetector.Diff(deviceId, previous, normalized, utcNow);
            _store.HardwareObservations[deviceId] = new HardwareObservationRecord(deviceId, normalized, utcNow);

            if (changes.Count > 0)
            {
                if (!_store.HardwareChanges.TryGetValue(deviceId, out var history))
                {
                    history = new List<HardwareChangeDto>();
                    _store.HardwareChanges[deviceId] = history;
                }

                history.AddRange(changes);
            }

            return Task.FromResult(changes);
        }
    }

    public Task<HardwareStateResult> GetHardwareAsync(
        Guid deviceId,
        int maxChanges = 50,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(maxChanges, 1, 200);

        lock (_store.SyncRoot)
        {
            var latest = _store.HardwareObservations.TryGetValue(deviceId, out var record)
                ? record.Observation
                : null;

            IReadOnlyList<HardwareChangeDto> changes = _store.HardwareChanges.TryGetValue(deviceId, out var history)
                ? history
                    .AsEnumerable()
                    .Reverse()
                    .OrderByDescending(c => c.DetectedAtUtc)
                    .Take(safeLimit)
                    .ToArray()
                : Array.Empty<HardwareChangeDto>();

            return Task.FromResult(new HardwareStateResult(latest, changes));
        }
    }

    public Task SaveOsObservationAsync(
        Guid deviceId,
        OsObservationRequest obs,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obs);
        var sanitized = FleetSerialization.SanitizeOsObservation(obs);

        lock (_store.SyncRoot)
        {
            _store.OsObservations[deviceId] = new OsObservationRecord(deviceId, sanitized, utcNow);
        }

        return Task.CompletedTask;
    }

    public Task<OsObservationRecord?> GetOsObservationAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.OsObservations.TryGetValue(deviceId, out var record);
            return Task.FromResult(record);
        }
    }

    public Task CreateOsPolicyAsync(OsPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var cloned = policy with
        {
            RequiredKbs = policy.RequiredKbs.ToArray()
        };

        lock (_store.SyncRoot)
        {
            _store.OsPolicies[cloned.PolicyId] = cloned;
        }

        return Task.CompletedTask;
    }

    public Task<OsPolicy?> GetOsPolicyByIdAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.OsPolicies.TryGetValue(policyId, out var policy);
            return Task.FromResult(policy);
        }
    }

    public Task<OsPolicy?> ActivateOsPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.OsPolicies.TryGetValue(policyId, out var existing))
            {
                return Task.FromResult<OsPolicy?>(null);
            }

            var updated = existing.State == OsPolicyState.Active
                ? existing
                : existing with { State = OsPolicyState.Active };
            _store.OsPolicies[policyId] = updated;
            return Task.FromResult<OsPolicy?>(updated);
        }
    }

    public Task<IReadOnlyList<OsPolicy>> ListOsPoliciesAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<OsPolicy> query = _store.OsPolicies.Values;
            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmed = siteId.Trim();
                query = query.Where(p =>
                    string.Equals(p.ScopeSiteId, trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.ScopeSiteId, "*", StringComparison.Ordinal));
            }

            IReadOnlyList<OsPolicy> result = query
                .OrderByDescending(p => p.CreatedAtUtc)
                .ThenBy(p => p.PolicyId)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task CreateOsExceptionAsync(OsPolicyException exception, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);

        lock (_store.SyncRoot)
        {
            _store.OsExceptions[exception.ExceptionId] = exception;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OsPolicyException>> ListExceptionsForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<OsPolicyException> result = _store.OsExceptions.Values
                .Where(e => e.DeviceId == deviceId)
                .OrderByDescending(e => e.ExpiresAtUtc)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task<HealthIngestionResult> IngestHealthEventsAsync(
        Guid deviceId,
        HealthEventBatchRequest batch,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        lock (_store.SyncRoot)
        {
            var activeRules = _store.HealthRules.Values
                .Where(static r => r.IsEnabled)
                .ToArray();

            if (!_store.HealthEvents.TryGetValue(deviceId, out var deviceEvents))
            {
                deviceEvents = new List<HealthEventRecord>();
                _store.HealthEvents[deviceId] = deviceEvents;
            }

            if (!_store.HealthEventFingerprints.TryGetValue(deviceId, out var seenFingerprints))
            {
                seenFingerprints = new HashSet<string>(StringComparer.Ordinal);
                _store.HealthEventFingerprints[deviceId] = seenFingerprints;
            }

            var accepted = 0;
            var duplicates = 0;

            foreach (var ev in batch.Events ?? Array.Empty<SanitizedHealthEventDto>())
            {
                if (ev is null || !EventHealthSanitizer.IsEventAllowed(ev.Channel, ev.Provider, activeRules))
                {
                    continue;
                }

                var fingerprint = EventHealthSanitizer.ComputeFingerprint(
                    ev.Channel,
                    ev.Provider,
                    ev.ChannelGeneration,
                    ev.RecordId);

                if (!seenFingerprints.Add(fingerprint))
                {
                    duplicates++;
                    continue;
                }

                var sanitizedReason = EventHealthSanitizer.SanitizeReason(ev.SanitisedReason);
                var record = new HealthEventRecord(
                    Guid.NewGuid(),
                    deviceId,
                    fingerprint,
                    ev.Channel.Trim(),
                    ev.Provider.Trim(),
                    ev.EventId,
                    string.IsNullOrWhiteSpace(ev.Level) ? "Information" : ev.Level.Trim(),
                    string.IsNullOrWhiteSpace(ev.Category) ? "General" : ev.Category.Trim(),
                    sanitizedReason,
                    ev.RecordId,
                    ev.ChannelGeneration,
                    ev.OccurredAtUtc,
                    Math.Max(1, ev.OccurrenceCount));

                deviceEvents.Add(record);
                accepted++;
            }

            if (batch.LogGapDetected)
            {
                _store.HealthLastLogGapAtUtc[deviceId] = utcNow;
            }

            return Task.FromResult(new HealthIngestionResult(accepted, duplicates, deviceEvents.Count));
        }
    }

    public Task<DeviceHealthStateResult> GetHealthStateAsync(
        Guid deviceId,
        int limit = 100,
        DateTimeOffset? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);

        lock (_store.SyncRoot)
        {
            IReadOnlyList<HealthEventRecord> events = _store.HealthEvents.TryGetValue(deviceId, out var list)
                ? list
                    .OrderByDescending(e => e.OccurredAtUtc)
                    .ThenByDescending(e => e.RecordId)
                    .Take(safeLimit)
                    .ToArray()
                : Array.Empty<HealthEventRecord>();

            _store.HealthLastLogGapAtUtc.TryGetValue(deviceId, out var lastGapAt);
            var hasRecentLogGap = FleetSerialization.IsLogGapRecent(lastGapAt, utcNow);

            return Task.FromResult(new DeviceHealthStateResult(events, hasRecentLogGap));
        }
    }

    public Task CreateHealthRuleAsync(HealthRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        lock (_store.SyncRoot)
        {
            _store.HealthRules[rule.RuleId] = rule;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HealthRule>> ListHealthRulesAsync(CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<HealthRule> result = _store.HealthRules.Values
                .OrderBy(r => r.Channel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.EventId)
                .ToArray();

            return Task.FromResult(result);
        }
    }
}

public sealed class PostgresFleetIntelligenceRepository : IFleetIntelligenceRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresFleetIntelligenceRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<IReadOnlyList<HardwareChangeDto>> SaveHardwareObservationAsync(
        Guid deviceId,
        HardwareObservationRequest obs,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obs);
        var normalized = FleetSerialization.NormalizeHardware(obs);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        HardwareObservationRequest? previous = null;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = """
                SELECT observation_json::text
                FROM hardware_observations
                WHERE device_id = @device_id
                FOR UPDATE;
                """;
            selectCmd.Parameters.AddWithValue("device_id", deviceId);

            var existingJson = await selectCmd.ExecuteScalarAsync(cancellationToken) as string;
            if (!string.IsNullOrWhiteSpace(existingJson))
            {
                previous = JsonSerializer.Deserialize<HardwareObservationRequest>(existingJson, FleetSerialization.JsonOptions);
            }
        }

        var changes = HardwareChangeDetector.Diff(deviceId, previous, normalized, utcNow);
        var observationJson = JsonSerializer.Serialize(normalized, FleetSerialization.JsonOptions);

        await using (var upsertCmd = conn.CreateCommand())
        {
            upsertCmd.Transaction = tx;
            upsertCmd.CommandText = """
                INSERT INTO hardware_observations (
                    device_id, boot_id, sequence, observed_at_utc, received_at_utc,
                    source, confidence, observation_json
                )
                VALUES (
                    @device_id, @boot_id, @sequence, @observed_at_utc, @received_at_utc,
                    @source, @confidence, @observation_json::jsonb
                )
                ON CONFLICT (device_id) DO UPDATE SET
                    boot_id = EXCLUDED.boot_id,
                    sequence = EXCLUDED.sequence,
                    observed_at_utc = EXCLUDED.observed_at_utc,
                    received_at_utc = EXCLUDED.received_at_utc,
                    source = EXCLUDED.source,
                    confidence = EXCLUDED.confidence,
                    observation_json = EXCLUDED.observation_json;
                """;
            upsertCmd.Parameters.AddWithValue("device_id", deviceId);
            upsertCmd.Parameters.AddWithValue("boot_id", normalized.BootId);
            upsertCmd.Parameters.AddWithValue("sequence", normalized.Sequence);
            upsertCmd.Parameters.AddWithValue("observed_at_utc", normalized.ObservedAtUtc);
            upsertCmd.Parameters.AddWithValue("received_at_utc", utcNow);
            upsertCmd.Parameters.AddWithValue("source", normalized.Source);
            upsertCmd.Parameters.AddWithValue("confidence", normalized.Confidence);
            upsertCmd.Parameters.AddWithValue("observation_json", observationJson);
            await upsertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var change in changes)
        {
            await using var changeCmd = conn.CreateCommand();
            changeCmd.Transaction = tx;
            changeCmd.CommandText = """
                INSERT INTO hardware_changes (
                    change_id, device_id, component_category, component_key,
                    change_type, before_json, after_json, confidence, detected_at_utc
                )
                VALUES (
                    @change_id, @device_id, @component_category, @component_key,
                    @change_type, @before_json, @after_json, @confidence, @detected_at_utc
                );
                """;
            changeCmd.Parameters.AddWithValue("change_id", change.ChangeId);
            changeCmd.Parameters.AddWithValue("device_id", change.DeviceId);
            changeCmd.Parameters.AddWithValue("component_category", change.ComponentCategory);
            changeCmd.Parameters.AddWithValue("component_key", change.ComponentKey);
            changeCmd.Parameters.AddWithValue("change_type", change.ChangeType);
            PostgresMapping.AddNullableParameter(changeCmd, "before_json", change.BeforeJson);
            PostgresMapping.AddNullableParameter(changeCmd, "after_json", change.AfterJson);
            changeCmd.Parameters.AddWithValue("confidence", change.Confidence);
            changeCmd.Parameters.AddWithValue("detected_at_utc", change.DetectedAtUtc);
            await changeCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return changes;
    }

    public async Task<HardwareStateResult> GetHardwareAsync(
        Guid deviceId,
        int maxChanges = 50,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(maxChanges, 1, 200);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        HardwareObservationRequest? latest = null;
        await using (var obsCmd = conn.CreateCommand())
        {
            obsCmd.CommandText = """
                SELECT observation_json::text
                FROM hardware_observations
                WHERE device_id = @device_id;
                """;
            obsCmd.Parameters.AddWithValue("device_id", deviceId);

            var json = await obsCmd.ExecuteScalarAsync(cancellationToken) as string;
            if (!string.IsNullOrWhiteSpace(json))
            {
                latest = JsonSerializer.Deserialize<HardwareObservationRequest>(json, FleetSerialization.JsonOptions);
            }
        }

        var changes = new List<HardwareChangeDto>();
        await using (var changesCmd = conn.CreateCommand())
        {
            changesCmd.CommandText = """
                SELECT change_id, device_id, component_category, component_key,
                       change_type, before_json, after_json, confidence, detected_at_utc
                FROM hardware_changes
                WHERE device_id = @device_id
                ORDER BY detected_at_utc DESC
                LIMIT @limit;
                """;
            changesCmd.Parameters.AddWithValue("device_id", deviceId);
            changesCmd.Parameters.AddWithValue("limit", safeLimit);

            await using var reader = await changesCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                changes.Add(new HardwareChangeDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }

        return new HardwareStateResult(latest, changes);
    }

    public async Task SaveOsObservationAsync(
        Guid deviceId,
        OsObservationRequest obs,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obs);
        var sanitized = FleetSerialization.SanitizeOsObservation(obs);
        var kbsJson = JsonSerializer.Serialize(sanitized.ObservedKbs, FleetSerialization.JsonOptions);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO os_observations (
                device_id, boot_id, sequence, observed_at_utc, received_at_utc,
                edition, architecture, display_version, build_number, ubr,
                install_date_utc, observed_kbs_json, pending_restart, bitlocker_status,
                source, confidence
            )
            VALUES (
                @device_id, @boot_id, @sequence, @observed_at_utc, @received_at_utc,
                @edition, @architecture, @display_version, @build_number, @ubr,
                @install_date_utc, @observed_kbs_json::jsonb, @pending_restart, @bitlocker_status,
                @source, @confidence
            )
            ON CONFLICT (device_id) DO UPDATE SET
                boot_id = EXCLUDED.boot_id,
                sequence = EXCLUDED.sequence,
                observed_at_utc = EXCLUDED.observed_at_utc,
                received_at_utc = EXCLUDED.received_at_utc,
                edition = EXCLUDED.edition,
                architecture = EXCLUDED.architecture,
                display_version = EXCLUDED.display_version,
                build_number = EXCLUDED.build_number,
                ubr = EXCLUDED.ubr,
                install_date_utc = EXCLUDED.install_date_utc,
                observed_kbs_json = EXCLUDED.observed_kbs_json,
                pending_restart = EXCLUDED.pending_restart,
                bitlocker_status = EXCLUDED.bitlocker_status,
                source = EXCLUDED.source,
                confidence = EXCLUDED.confidence;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("boot_id", sanitized.BootId);
        cmd.Parameters.AddWithValue("sequence", sanitized.Sequence);
        cmd.Parameters.AddWithValue("observed_at_utc", sanitized.ObservedAtUtc);
        cmd.Parameters.AddWithValue("received_at_utc", utcNow);
        PostgresMapping.AddNullableParameter(cmd, "edition", sanitized.Edition);
        PostgresMapping.AddNullableParameter(cmd, "architecture", sanitized.Architecture);
        PostgresMapping.AddNullableParameter(cmd, "display_version", sanitized.DisplayVersion);
        PostgresMapping.AddNullableParameter(cmd, "build_number", sanitized.BuildNumber);
        PostgresMapping.AddNullableParameter(cmd, "ubr", sanitized.Ubr);
        PostgresMapping.AddNullableParameter(cmd, "install_date_utc", sanitized.InstallDateUtc);
        cmd.Parameters.AddWithValue("observed_kbs_json", kbsJson);
        PostgresMapping.AddNullableParameter(cmd, "pending_restart", sanitized.PendingRestart);
        cmd.Parameters.AddWithValue("bitlocker_status", sanitized.BitLockerStatus);
        cmd.Parameters.AddWithValue("source", sanitized.Source);
        cmd.Parameters.AddWithValue("confidence", sanitized.Confidence);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OsObservationRecord?> GetOsObservationAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT device_id, boot_id, sequence, observed_at_utc, received_at_utc,
                   edition, architecture, display_version, build_number, ubr,
                   install_date_utc, observed_kbs_json::text, pending_restart, bitlocker_status,
                   source, confidence
            FROM os_observations
            WHERE device_id = @device_id;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var kbs = JsonSerializer.Deserialize<string[]>(reader.GetString(11), FleetSerialization.JsonOptions)
            ?? Array.Empty<string>();

        var obs = new OsObservationRequest(
            reader.GetGuid(1),
            reader.GetInt64(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            kbs,
            reader.IsDBNull(12) ? null : reader.GetBoolean(12),
            reader.GetString(13),
            reader.GetString(14),
            reader.GetString(15));

        return new OsObservationRecord(
            reader.GetGuid(0),
            obs,
            reader.GetFieldValue<DateTimeOffset>(4));
    }

    public async Task CreateOsPolicyAsync(OsPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var kbsJson = JsonSerializer.Serialize(policy.RequiredKbs, FleetSerialization.JsonOptions);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO os_policies (
                policy_id, name, scope_site_id, target_edition, target_architecture,
                min_build_number, min_ubr, max_build_number, max_ubr, required_kbs_json,
                state, revision, effective_from_utc, effective_until_utc,
                created_by_sid, created_at_utc
            )
            VALUES (
                @policy_id, @name, @scope_site_id, @target_edition, @target_architecture,
                @min_build_number, @min_ubr, @max_build_number, @max_ubr, @required_kbs_json::jsonb,
                @state, @revision, @effective_from_utc, @effective_until_utc,
                @created_by_sid, @created_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("policy_id", policy.PolicyId);
        cmd.Parameters.AddWithValue("name", policy.Name);
        cmd.Parameters.AddWithValue("scope_site_id", policy.ScopeSiteId);
        PostgresMapping.AddNullableParameter(cmd, "target_edition", policy.TargetEdition);
        PostgresMapping.AddNullableParameter(cmd, "target_architecture", policy.TargetArchitecture);
        cmd.Parameters.AddWithValue("min_build_number", policy.MinBuildNumber);
        cmd.Parameters.AddWithValue("min_ubr", policy.MinUbr);
        PostgresMapping.AddNullableParameter(cmd, "max_build_number", policy.MaxBuildNumber);
        PostgresMapping.AddNullableParameter(cmd, "max_ubr", policy.MaxUbr);
        cmd.Parameters.AddWithValue("required_kbs_json", kbsJson);
        cmd.Parameters.AddWithValue("state", policy.State.ToString());
        cmd.Parameters.AddWithValue("revision", policy.Revision);
        cmd.Parameters.AddWithValue("effective_from_utc", policy.EffectiveFromUtc);
        PostgresMapping.AddNullableParameter(cmd, "effective_until_utc", policy.EffectiveUntilUtc);
        cmd.Parameters.AddWithValue("created_by_sid", policy.CreatedBySid);
        cmd.Parameters.AddWithValue("created_at_utc", policy.CreatedAtUtc);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OsPolicy?> GetOsPolicyByIdAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT policy_id, name, scope_site_id, target_edition, target_architecture,
                   min_build_number, min_ubr, max_build_number, max_ubr, required_kbs_json::text,
                   state, revision, effective_from_utc, effective_until_utc,
                   created_by_sid, created_at_utc
            FROM os_policies
            WHERE policy_id = @policy_id;
            """;
        cmd.Parameters.AddWithValue("policy_id", policyId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadOsPolicy(reader) : null;
    }

    public async Task<OsPolicy?> ActivateOsPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE os_policies
            SET state = @active_state
            WHERE policy_id = @policy_id
            RETURNING policy_id, name, scope_site_id, target_edition, target_architecture,
                      min_build_number, min_ubr, max_build_number, max_ubr, required_kbs_json::text,
                      state, revision, effective_from_utc, effective_until_utc,
                      created_by_sid, created_at_utc;
            """;
        cmd.Parameters.AddWithValue("policy_id", policyId);
        cmd.Parameters.AddWithValue("active_state", OsPolicyState.Active.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadOsPolicy(reader) : null;
    }

    public async Task<IReadOnlyList<OsPolicy>> ListOsPoliciesAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder("""
            SELECT policy_id, name, scope_site_id, target_edition, target_architecture,
                   min_build_number, min_ubr, max_build_number, max_ubr, required_kbs_json::text,
                   state, revision, effective_from_utc, effective_until_utc,
                   created_by_sid, created_at_utc
            FROM os_policies
            WHERE 1=1
            """);

        if (!string.IsNullOrWhiteSpace(siteId))
        {
            sql.Append(" AND (lower(scope_site_id) = lower(@site_id) OR scope_site_id = '*')");
            cmd.Parameters.AddWithValue("site_id", siteId.Trim());
        }

        sql.Append(" ORDER BY created_at_utc DESC, policy_id ASC;");
        cmd.CommandText = sql.ToString();

        var policies = new List<OsPolicy>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            policies.Add(ReadOsPolicy(reader));
        }

        return policies;
    }

    public async Task CreateOsExceptionAsync(OsPolicyException exception, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO os_exceptions (
                exception_id, device_id, policy_id, reason, approved_by_sid, created_at_utc, expires_at_utc
            )
            VALUES (
                @exception_id, @device_id, @policy_id, @reason, @approved_by_sid, @created_at_utc, @expires_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("exception_id", exception.ExceptionId);
        cmd.Parameters.AddWithValue("device_id", exception.DeviceId);
        cmd.Parameters.AddWithValue("policy_id", exception.PolicyId);
        cmd.Parameters.AddWithValue("reason", exception.Reason);
        cmd.Parameters.AddWithValue("approved_by_sid", exception.ApprovedBySid);
        cmd.Parameters.AddWithValue("created_at_utc", exception.CreatedAtUtc);
        cmd.Parameters.AddWithValue("expires_at_utc", exception.ExpiresAtUtc);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OsPolicyException>> ListExceptionsForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT exception_id, device_id, policy_id, reason, approved_by_sid, created_at_utc, expires_at_utc
            FROM os_exceptions
            WHERE device_id = @device_id
            ORDER BY expires_at_utc DESC;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);

        var exceptions = new List<OsPolicyException>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            exceptions.Add(new OsPolicyException(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return exceptions;
    }

    public async Task<HealthIngestionResult> IngestHealthEventsAsync(
        Guid deviceId,
        HealthEventBatchRequest batch,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var allRules = await ListHealthRulesAsync(cancellationToken);
        var activeRules = allRules.Where(static r => r.IsEnabled).ToArray();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var accepted = 0;
        var duplicates = 0;

        foreach (var ev in batch.Events ?? Array.Empty<SanitizedHealthEventDto>())
        {
            if (ev is null || !EventHealthSanitizer.IsEventAllowed(ev.Channel, ev.Provider, activeRules))
            {
                continue;
            }

            var fingerprint = EventHealthSanitizer.ComputeFingerprint(
                ev.Channel,
                ev.Provider,
                ev.ChannelGeneration,
                ev.RecordId);
            var sanitizedReason = EventHealthSanitizer.SanitizeReason(ev.SanitisedReason);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO health_events (
                    event_record_id, device_id, fingerprint, channel, provider, event_id,
                    level, category, sanitised_reason, record_id, channel_generation,
                    occurred_at_utc, occurrence_count, received_at_utc
                )
                VALUES (
                    @event_record_id, @device_id, @fingerprint, @channel, @provider, @event_id,
                    @level, @category, @sanitised_reason, @record_id, @channel_generation,
                    @occurred_at_utc, @occurrence_count, @received_at_utc
                )
                ON CONFLICT (device_id, fingerprint) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("event_record_id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("device_id", deviceId);
            cmd.Parameters.AddWithValue("fingerprint", fingerprint);
            cmd.Parameters.AddWithValue("channel", ev.Channel.Trim());
            cmd.Parameters.AddWithValue("provider", ev.Provider.Trim());
            cmd.Parameters.AddWithValue("event_id", ev.EventId);
            cmd.Parameters.AddWithValue("level", string.IsNullOrWhiteSpace(ev.Level) ? "Information" : ev.Level.Trim());
            cmd.Parameters.AddWithValue("category", string.IsNullOrWhiteSpace(ev.Category) ? "General" : ev.Category.Trim());
            cmd.Parameters.AddWithValue("sanitised_reason", sanitizedReason);
            cmd.Parameters.AddWithValue("record_id", ev.RecordId);
            cmd.Parameters.AddWithValue("channel_generation", ev.ChannelGeneration);
            cmd.Parameters.AddWithValue("occurred_at_utc", ev.OccurredAtUtc);
            cmd.Parameters.AddWithValue("occurrence_count", Math.Max(1, ev.OccurrenceCount));
            cmd.Parameters.AddWithValue("received_at_utc", utcNow);

            var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
            if (rows > 0)
            {
                accepted++;
            }
            else
            {
                duplicates++;
            }
        }

        if (batch.LogGapDetected)
        {
            await using var gapCmd = conn.CreateCommand();
            gapCmd.Transaction = tx;
            gapCmd.CommandText = """
                INSERT INTO device_health_states (device_id, last_log_gap_at_utc, last_gap_reason, updated_at_utc)
                VALUES (@device_id, @last_log_gap_at_utc, @last_gap_reason, @updated_at_utc)
                ON CONFLICT (device_id) DO UPDATE SET
                    last_log_gap_at_utc = EXCLUDED.last_log_gap_at_utc,
                    last_gap_reason = EXCLUDED.last_gap_reason,
                    updated_at_utc = EXCLUDED.updated_at_utc;
                """;
            gapCmd.Parameters.AddWithValue("device_id", deviceId);
            gapCmd.Parameters.AddWithValue("last_log_gap_at_utc", utcNow);
            PostgresMapping.AddNullableParameter(
                gapCmd,
                "last_gap_reason",
                string.IsNullOrWhiteSpace(batch.GapReason) ? null : EventHealthSanitizer.SanitizeReason(batch.GapReason));
            gapCmd.Parameters.AddWithValue("updated_at_utc", utcNow);
            await gapCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        int totalStored;
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*)::integer FROM health_events WHERE device_id = @device_id;";
            countCmd.Parameters.AddWithValue("device_id", deviceId);
            totalStored = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken) ?? 0);
        }

        await tx.CommitAsync(cancellationToken);
        return new HealthIngestionResult(accepted, duplicates, totalStored);
    }

    public async Task<DeviceHealthStateResult> GetHealthStateAsync(
        Guid deviceId,
        int limit = 100,
        DateTimeOffset? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        var events = new List<HealthEventRecord>();
        await using (var eventsCmd = conn.CreateCommand())
        {
            eventsCmd.CommandText = """
                SELECT event_record_id, device_id, fingerprint, channel, provider, event_id,
                       level, category, sanitised_reason, record_id, channel_generation,
                       occurred_at_utc, occurrence_count
                FROM health_events
                WHERE device_id = @device_id
                ORDER BY occurred_at_utc DESC, record_id DESC
                LIMIT @limit;
                """;
            eventsCmd.Parameters.AddWithValue("device_id", deviceId);
            eventsCmd.Parameters.AddWithValue("limit", safeLimit);

            await using var reader = await eventsCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new HealthEventRecord(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetInt64(9),
                    reader.GetInt64(10),
                    reader.GetFieldValue<DateTimeOffset>(11),
                    reader.GetInt32(12)));
            }
        }

        DateTimeOffset? lastLogGapAtUtc = null;
        await using (var gapCmd = conn.CreateCommand())
        {
            gapCmd.CommandText = "SELECT last_log_gap_at_utc FROM device_health_states WHERE device_id = @device_id;";
            gapCmd.Parameters.AddWithValue("device_id", deviceId);
            var scalar = await gapCmd.ExecuteScalarAsync(cancellationToken);
            if (scalar is DateTimeOffset dto)
            {
                lastLogGapAtUtc = dto;
            }
            else if (scalar is DateTime dt)
            {
                lastLogGapAtUtc = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            }
        }

        return new DeviceHealthStateResult(
            events,
            FleetSerialization.IsLogGapRecent(lastLogGapAtUtc, utcNow));
    }

    public async Task CreateHealthRuleAsync(HealthRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO health_rules (
                rule_id, channel, provider, event_id, category, severity,
                window_minutes, threshold_count, is_enabled, created_at_utc
            )
            VALUES (
                @rule_id, @channel, @provider, @event_id, @category, @severity,
                @window_minutes, @threshold_count, @is_enabled, @created_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("rule_id", rule.RuleId);
        cmd.Parameters.AddWithValue("channel", rule.Channel);
        cmd.Parameters.AddWithValue("provider", rule.Provider);
        cmd.Parameters.AddWithValue("event_id", rule.EventId);
        cmd.Parameters.AddWithValue("category", rule.Category);
        cmd.Parameters.AddWithValue("severity", rule.Severity);
        cmd.Parameters.AddWithValue("window_minutes", rule.WindowMinutes);
        cmd.Parameters.AddWithValue("threshold_count", rule.ThresholdCount);
        cmd.Parameters.AddWithValue("is_enabled", rule.IsEnabled);
        cmd.Parameters.AddWithValue("created_at_utc", DateTimeOffset.UtcNow);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HealthRule>> ListHealthRulesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT rule_id, channel, provider, event_id, category, severity,
                   window_minutes, threshold_count, is_enabled
            FROM health_rules
            ORDER BY channel ASC, provider ASC, event_id ASC;
            """;

        var rules = new List<HealthRule>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rules.Add(new HealthRule(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetBoolean(8)));
        }

        return rules;
    }

    private static OsPolicy ReadOsPolicy(NpgsqlDataReader reader)
    {
        var requiredKbs = JsonSerializer.Deserialize<string[]>(reader.GetString(9), FleetSerialization.JsonOptions)
            ?? Array.Empty<string>();

        return new OsPolicy(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8),
            requiredKbs,
            Enum.Parse<OsPolicyState>(reader.GetString(10), ignoreCase: true),
            reader.GetInt32(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            reader.GetString(14),
            reader.GetFieldValue<DateTimeOffset>(15));
    }
}
