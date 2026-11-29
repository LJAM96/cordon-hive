using System.Globalization;
using System.Text;
using Hive.Contracts;
using Microsoft.Data.Sqlite;

namespace Hive.Infrastructure.Sqlite;

public sealed record AgentDeviceState(
    Guid? DeviceId,
    string? SiteId,
    string? CertificateThumbprint,
    string EnrollmentState,
    long PolicyRevision,
    DateTimeOffset? LastHeartbeatUtc,
    bool ProtectedModeActive,
    DateTimeOffset UpdatedAtUtc);

public sealed record OutboundQueueItem(
    long Id,
    string ItemType,
    string? CoalesceKey,
    bool IsCritical,
    string PayloadJson,
    DateTimeOffset CreatedAtUtc,
    int RetryCount);

public interface IAgentLocalStore : IAsyncDisposable
{
    int MaxQueueItems { get; }

    long MaxQueueBytes { get; }

    long CriticalReservedBytes { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<AgentDeviceState?> GetDeviceStateAsync(CancellationToken cancellationToken = default);

    Task SaveDeviceStateAsync(AgentDeviceState state, CancellationToken cancellationToken = default);

    Task UpdateEnrollmentStateAsync(
        string enrollmentState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<long?> EnqueueOutboundAsync(
        string itemType,
        string payloadJson,
        bool isCritical = false,
        string? coalesceKey = null,
        DateTimeOffset? createdAtUtc = null,
        CancellationToken cancellationToken = default);

    Task<long?> EnqueueResilientEventAsync(
        ResilientEventEnvelopeDto envelope,
        string? coalesceKey = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OutboundQueueItem>> GetPendingOutboundAsync(int limit = 50, CancellationToken cancellationToken = default);

    Task RemoveOutboundAsync(long id, CancellationToken cancellationToken = default);

    Task RemoveOutboundBatchAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default);

    Task IncrementRetryCountAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default);

    Task<int> GetOutboundCountAsync(CancellationToken cancellationToken = default);

    Task<LocalQueueHealthDto> GetQueueHealthAsync(DateTimeOffset? nowUtc = null, CancellationToken cancellationToken = default);

    Task RecordSyncSuccessAsync(DateTimeOffset localUtc, DateTimeOffset centralUtc, CancellationToken cancellationToken = default);

    Task SetCriticalDegradedStateAsync(bool isDegraded, string? reason, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);

    Task<int> PruneExpiredRoutineAsync(TimeSpan maxRoutineAge, DateTimeOffset nowUtc, CancellationToken cancellationToken = default);

    Task<(DateTimeOffset? LastLocalSyncUtc, DateTimeOffset? LastCentralTimestampUtc)> GetLastSyncTimestampsAsync(CancellationToken cancellationToken = default);

    Task<string?> GetSyncCursorAsync(string streamName, CancellationToken cancellationToken = default);

    Task SaveSyncCursorAsync(
        string streamName,
        string cursorValue,
        DateTimeOffset? updatedAtUtc = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Durable SQLite store for Windows Agent local machine state, bounded outbound queue,
/// E11 byte/age quotas with critical reserve &amp; gap counters, and sync cursors.
/// </summary>
public sealed class AgentLocalStore : IAgentLocalStore
{
    public const long DefaultMaxQueueBytes = 16L * 1024L * 1024L;
    public const long DefaultCriticalReservedBytes = 4L * 1024L * 1024L;

    private readonly string _connectionString;
    private readonly int _maxQueueItems;
    private readonly long _maxQueueBytes;
    private readonly long _criticalReservedBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AgentLocalStore(
        string connectionString,
        int maxQueueItems = 1000,
        long maxQueueBytes = DefaultMaxQueueBytes,
        long criticalReservedBytes = DefaultCriticalReservedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (maxQueueItems <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueueItems), "MaxQueueItems must be positive.");
        }

        if (maxQueueBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueueBytes), "MaxQueueBytes must be positive.");
        }

        if (criticalReservedBytes < 0 || criticalReservedBytes > maxQueueBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(criticalReservedBytes), "CriticalReservedBytes must be between 0 and MaxQueueBytes.");
        }

        _connectionString = connectionString;
        _maxQueueItems = maxQueueItems;
        _maxQueueBytes = maxQueueBytes;
        _criticalReservedBytes = criticalReservedBytes;
    }

    public static AgentLocalStore FromFilePath(
        string databasePath,
        int maxQueueItems = 1000,
        long maxQueueBytes = DefaultMaxQueueBytes,
        long criticalReservedBytes = DefaultCriticalReservedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        return new AgentLocalStore(builder.ToString(), maxQueueItems, maxQueueBytes, criticalReservedBytes);
    }

    public int MaxQueueItems => _maxQueueItems;

    public long MaxQueueBytes => _maxQueueBytes;

    public long CriticalReservedBytes => _criticalReservedBytes;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);

            if (!_connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                await using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode=WAL;";
                await pragma.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS device_state (
                        id INTEGER PRIMARY KEY CHECK (id = 1),
                        device_id TEXT NULL,
                        site_id TEXT NULL,
                        certificate_thumbprint TEXT NULL,
                        enrollment_state TEXT NOT NULL,
                        policy_revision INTEGER NOT NULL,
                        last_heartbeat_utc TEXT NULL,
                        protected_mode_active INTEGER NOT NULL DEFAULT 0,
                        updated_at_utc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS outbound_queue (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        item_type TEXT NOT NULL,
                        coalesce_key TEXT NULL,
                        is_critical INTEGER NOT NULL DEFAULT 0,
                        payload_json TEXT NOT NULL,
                        created_at_utc TEXT NOT NULL,
                        retry_count INTEGER NOT NULL DEFAULT 0,
                        event_id TEXT NULL,
                        boot_id TEXT NULL,
                        sequence_number INTEGER NOT NULL DEFAULT 0,
                        source TEXT NOT NULL DEFAULT 'agent',
                        schema_version INTEGER NOT NULL DEFAULT 1,
                        payload_bytes INTEGER NOT NULL DEFAULT 0,
                        occurred_at_utc TEXT NULL
                    );

                    CREATE INDEX IF NOT EXISTS ix_outbound_queue_coalesce_key
                        ON outbound_queue (coalesce_key)
                        WHERE coalesce_key IS NOT NULL;

                    CREATE TABLE IF NOT EXISTS sync_cursor (
                        stream_name TEXT PRIMARY KEY,
                        cursor_value TEXT NOT NULL,
                        updated_at_utc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS queue_metrics (
                        id INTEGER PRIMARY KEY CHECK (id = 1),
                        dropped_routine_count INTEGER NOT NULL DEFAULT 0,
                        dropped_expired_count INTEGER NOT NULL DEFAULT 0,
                        coalesced_count INTEGER NOT NULL DEFAULT 0,
                        critical_persistence_degraded INTEGER NOT NULL DEFAULT 0,
                        degraded_reason TEXT NULL,
                        last_successful_sync_utc TEXT NULL,
                        last_central_timestamp_utc TEXT NULL,
                        updated_at_utc TEXT NOT NULL
                    );
                    """;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await EnsureOutboundQueueColumnsAsync(conn, cancellationToken);

            await using (var seedCmd = conn.CreateCommand())
            {
                seedCmd.CommandText = """
                    INSERT OR IGNORE INTO queue_metrics (
                        id, dropped_routine_count, dropped_expired_count, coalesced_count,
                        critical_persistence_degraded, degraded_reason,
                        last_successful_sync_utc, last_central_timestamp_utc, updated_at_utc
                    )
                    VALUES (1, 0, 0, 0, 0, NULL, NULL, NULL, @now);
                    """;
                seedCmd.Parameters.AddWithValue("@now", FormatIso(DateTimeOffset.UtcNow));
                await seedCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task EnsureOutboundQueueColumnsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = conn.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(outbound_queue);";
            await using var reader = await infoCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        (string Name, string Definition)[] requiredColumns =
        [
            ("event_id", "TEXT NULL"),
            ("boot_id", "TEXT NULL"),
            ("sequence_number", "INTEGER NOT NULL DEFAULT 0"),
            ("source", "TEXT NOT NULL DEFAULT 'agent'"),
            ("schema_version", "INTEGER NOT NULL DEFAULT 1"),
            ("payload_bytes", "INTEGER NOT NULL DEFAULT 0"),
            ("occurred_at_utc", "TEXT NULL")
        ];

        foreach (var (name, def) in requiredColumns)
        {
            if (existingColumns.Contains(name))
            {
                continue;
            }

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = $"ALTER TABLE outbound_queue ADD COLUMN {name} {def};";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<AgentDeviceState?> GetDeviceStateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT device_id, site_id, certificate_thumbprint, enrollment_state,
                       policy_revision, last_heartbeat_utc, protected_mode_active, updated_at_utc
                FROM device_state
                WHERE id = 1;
                """;

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return new AgentDeviceState(
                reader.IsDBNull(0) ? null : Guid.Parse(reader.GetString(0)),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : ParseIso(reader.GetString(5)),
                reader.GetInt64(6) != 0,
                ParseIso(reader.GetString(7)));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveDeviceStateAsync(AgentDeviceState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await SaveDeviceStateInternalAsync(conn, state, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateEnrollmentStateAsync(
        string enrollmentState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(enrollmentState);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            AgentDeviceState? existing = null;

            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.CommandText = """
                    SELECT device_id, site_id, certificate_thumbprint, enrollment_state,
                           policy_revision, last_heartbeat_utc, protected_mode_active, updated_at_utc
                    FROM device_state
                    WHERE id = 1;
                    """;

                await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existing = new AgentDeviceState(
                        reader.IsDBNull(0) ? null : Guid.Parse(reader.GetString(0)),
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.GetString(3),
                        reader.GetInt64(4),
                        reader.IsDBNull(5) ? null : ParseIso(reader.GetString(5)),
                        reader.GetInt64(6) != 0,
                        ParseIso(reader.GetString(7)));
                }
            }

            var updated = existing is not null
                ? existing with { EnrollmentState = enrollmentState.Trim(), UpdatedAtUtc = updatedAtUtc }
                : new AgentDeviceState(
                    DeviceId: null,
                    SiteId: null,
                    CertificateThumbprint: null,
                    EnrollmentState: enrollmentState.Trim(),
                    PolicyRevision: 0,
                    LastHeartbeatUtc: null,
                    ProtectedModeActive: false,
                    UpdatedAtUtc: updatedAtUtc);

            await SaveDeviceStateInternalAsync(conn, updated, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task SaveDeviceStateInternalAsync(
        SqliteConnection conn,
        AgentDeviceState state,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO device_state (
                id, device_id, site_id, certificate_thumbprint, enrollment_state,
                policy_revision, last_heartbeat_utc, protected_mode_active, updated_at_utc
            )
            VALUES (
                1, @device_id, @site_id, @certificate_thumbprint, @enrollment_state,
                @policy_revision, @last_heartbeat_utc, @protected_mode_active, @updated_at_utc
            )
            ON CONFLICT (id) DO UPDATE SET
                device_id = excluded.device_id,
                site_id = excluded.site_id,
                certificate_thumbprint = excluded.certificate_thumbprint,
                enrollment_state = excluded.enrollment_state,
                policy_revision = excluded.policy_revision,
                last_heartbeat_utc = excluded.last_heartbeat_utc,
                protected_mode_active = excluded.protected_mode_active,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("@device_id", (object?)state.DeviceId?.ToString("D") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@site_id", (object?)state.SiteId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@certificate_thumbprint", (object?)state.CertificateThumbprint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@enrollment_state", state.EnrollmentState);
        cmd.Parameters.AddWithValue("@policy_revision", state.PolicyRevision);
        cmd.Parameters.AddWithValue("@last_heartbeat_utc", state.LastHeartbeatUtc is { } hb ? FormatIso(hb) : DBNull.Value);
        cmd.Parameters.AddWithValue("@protected_mode_active", state.ProtectedModeActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@updated_at_utc", FormatIso(state.UpdatedAtUtc));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<long?> EnqueueOutboundAsync(
        string itemType,
        string payloadJson,
        bool isCritical = false,
        string? coalesceKey = null,
        DateTimeOffset? createdAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemType);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);

        var timestamp = createdAtUtc ?? DateTimeOffset.UtcNow;
        return EnqueueInternalAsync(
            itemType.Trim(),
            payloadJson,
            isCritical,
            coalesceKey,
            timestamp,
            eventId: null,
            bootId: null,
            sequenceNumber: 0,
            source: "agent",
            schemaVersion: 1,
            occurredAtUtc: timestamp,
            cancellationToken);
    }

    public Task<long?> EnqueueResilientEventAsync(
        ResilientEventEnvelopeDto envelope,
        string? coalesceKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.ItemType);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.PayloadJson);

        return EnqueueInternalAsync(
            envelope.ItemType.Trim(),
            envelope.PayloadJson,
            envelope.IsCritical,
            coalesceKey,
            envelope.OccurredAtUtc,
            envelope.EventId,
            envelope.BootId,
            envelope.SequenceNumber,
            string.IsNullOrWhiteSpace(envelope.Source) ? "agent" : envelope.Source.Trim(),
            envelope.SchemaVersion,
            envelope.OccurredAtUtc,
            cancellationToken);
    }

    private async Task<long?> EnqueueInternalAsync(
        string itemType,
        string payloadJson,
        bool isCritical,
        string? coalesceKey,
        DateTimeOffset createdAtUtc,
        Guid? eventId,
        Guid? bootId,
        long sequenceNumber,
        string source,
        int schemaVersion,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(coalesceKey) ? null : coalesceKey.Trim();
        var payloadBytes = Math.Max(1, Encoding.UTF8.GetByteCount(payloadJson));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

            if (normalizedKey is not null)
            {
                await using var coalesceCmd = conn.CreateCommand();
                coalesceCmd.Transaction = tx;
                coalesceCmd.CommandText = "DELETE FROM outbound_queue WHERE coalesce_key = @coalesce_key;";
                coalesceCmd.Parameters.AddWithValue("@coalesce_key", normalizedKey);
                var coalesced = await coalesceCmd.ExecuteNonQueryAsync(cancellationToken);
                if (coalesced > 0)
                {
                    await IncrementMetricAsync(conn, tx, "coalesced_count", coalesced, createdAtUtc, cancellationToken);
                }
            }

            if (payloadBytes > _maxQueueBytes || (!isCritical && payloadBytes > (_maxQueueBytes - _criticalReservedBytes)))
            {
                if (isCritical)
                {
                    await SetCriticalDegradedInternalAsync(conn, tx, true, "Critical event payload exceeds configured local queue byte quota.", createdAtUtc, cancellationToken);
                }
                else
                {
                    await IncrementMetricAsync(conn, tx, "dropped_routine_count", 1, createdAtUtc, cancellationToken);
                }

                await tx.CommitAsync(cancellationToken);
                return null;
            }

            var currentCount = await GetCountInternalAsync(conn, tx, cancellationToken);
            var (totalBytes, routineBytes) = await GetQueueByteTotalsInternalAsync(conn, tx, cancellationToken);
            var routineByteLimit = _maxQueueBytes - _criticalReservedBytes;

            while (currentCount >= _maxQueueItems ||
                   (totalBytes + payloadBytes) > _maxQueueBytes ||
                   (!isCritical && (routineBytes + payloadBytes) > routineByteLimit))
            {
                var deleted = await DeleteOldestAsync(conn, tx, nonCriticalOnly: true, cancellationToken);
                if (deleted is not null)
                {
                    currentCount--;
                    totalBytes = Math.Max(0, totalBytes - deleted.Value.Bytes);
                    routineBytes = Math.Max(0, routineBytes - deleted.Value.Bytes);
                    await IncrementMetricAsync(conn, tx, "dropped_routine_count", 1, createdAtUtc, cancellationToken);
                    continue;
                }

                if (!isCritical)
                {
                    // Critical items fill quota or reserved space; drop incoming routine item with explicit gap counter.
                    await IncrementMetricAsync(conn, tx, "dropped_routine_count", 1, createdAtUtc, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return null;
                }

                if (payloadBytes > _maxQueueBytes)
                {
                    await SetCriticalDegradedInternalAsync(conn, tx, true, "Critical queue exhausted; unable to persist event.", createdAtUtc, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return null;
                }

                deleted = await DeleteOldestAsync(conn, tx, nonCriticalOnly: false, cancellationToken);
                if (deleted is null)
                {
                    await SetCriticalDegradedInternalAsync(conn, tx, true, "Critical queue exhausted; unable to free space for critical event.", createdAtUtc, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return null;
                }

                await SetCriticalDegradedInternalAsync(conn, tx, true, "Critical queue capacity exceeded; oldest critical entry evicted.", createdAtUtc, cancellationToken);
                currentCount--;
                totalBytes = Math.Max(0, totalBytes - deleted.Value.Bytes);
            }

            await using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO outbound_queue (
                    item_type, coalesce_key, is_critical, payload_json, created_at_utc, retry_count,
                    event_id, boot_id, sequence_number, source, schema_version, payload_bytes, occurred_at_utc
                )
                VALUES (
                    @item_type, @coalesce_key, @is_critical, @payload_json, @created_at_utc, 0,
                    @event_id, @boot_id, @sequence_number, @source, @schema_version, @payload_bytes, @occurred_at_utc
                );
                SELECT last_insert_rowid();
                """;
            insertCmd.Parameters.AddWithValue("@item_type", itemType);
            insertCmd.Parameters.AddWithValue("@coalesce_key", (object?)normalizedKey ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@is_critical", isCritical ? 1 : 0);
            insertCmd.Parameters.AddWithValue("@payload_json", payloadJson);
            insertCmd.Parameters.AddWithValue("@created_at_utc", FormatIso(createdAtUtc));
            insertCmd.Parameters.AddWithValue("@event_id", (object?)eventId?.ToString("D") ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@boot_id", (object?)bootId?.ToString("D") ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@sequence_number", sequenceNumber);
            insertCmd.Parameters.AddWithValue("@source", source);
            insertCmd.Parameters.AddWithValue("@schema_version", schemaVersion);
            insertCmd.Parameters.AddWithValue("@payload_bytes", payloadBytes);
            insertCmd.Parameters.AddWithValue("@occurred_at_utc", FormatIso(occurredAtUtc));

            var insertedId = Convert.ToInt64(await insertCmd.ExecuteScalarAsync(cancellationToken));
            await tx.CommitAsync(cancellationToken);
            return insertedId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OutboundQueueItem>> GetPendingOutboundAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, item_type, coalesce_key, is_critical, payload_json, created_at_utc, retry_count
                FROM outbound_queue
                ORDER BY is_critical DESC, id ASC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", safeLimit);

            var items = new List<OutboundQueueItem>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new OutboundQueueItem(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt64(3) != 0,
                    reader.GetString(4),
                    ParseIso(reader.GetString(5)),
                    reader.GetInt32(6)));
            }

            return items;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveOutboundAsync(long id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM outbound_queue WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveOutboundBatchAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinctIds = ids.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM outbound_queue WHERE id = @id;";
            var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (var id in distinctIds)
            {
                idParam.Value = id;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> GetOutboundCountAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            return await GetCountInternalAsync(conn, null, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task IncrementRetryCountAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinctIds = ids.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE outbound_queue SET retry_count = retry_count + 1 WHERE id = @id;";
            var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (var id in distinctIds)
            {
                idParam.Value = id;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalQueueHealthDto> GetQueueHealthAsync(
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var capturedAt = nowUtc ?? DateTimeOffset.UtcNow;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);

            var totalCount = 0;
            var criticalCount = 0;
            var routineCount = 0;
            long totalBytes = 0;
            DateTimeOffset? oldestPending = null;

            await using (var qCmd = conn.CreateCommand())
            {
                qCmd.CommandText = """
                    SELECT
                        COUNT(*),
                        COALESCE(SUM(CASE WHEN is_critical = 1 THEN 1 ELSE 0 END), 0),
                        COALESCE(SUM(CASE WHEN is_critical = 0 THEN 1 ELSE 0 END), 0),
                        COALESCE(SUM(CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END), 0),
                        MIN(COALESCE(occurred_at_utc, created_at_utc))
                    FROM outbound_queue;
                    """;
                await using var reader = await qCmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    totalCount = reader.GetInt32(0);
                    criticalCount = reader.GetInt32(1);
                    routineCount = reader.GetInt32(2);
                    totalBytes = reader.GetInt64(3);
                    if (!reader.IsDBNull(4))
                    {
                        oldestPending = ParseIso(reader.GetString(4));
                    }
                }
            }

            long droppedRoutine = 0;
            long droppedExpired = 0;
            long coalesced = 0;
            var criticalDegraded = false;
            string? degradedReason = null;
            DateTimeOffset? lastSuccessfulSyncUtc = null;

            await using (var mCmd = conn.CreateCommand())
            {
                mCmd.CommandText = """
                    SELECT dropped_routine_count, dropped_expired_count, coalesced_count,
                           critical_persistence_degraded, degraded_reason, last_successful_sync_utc
                    FROM queue_metrics
                    WHERE id = 1;
                    """;
                await using var reader = await mCmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    droppedRoutine = reader.GetInt64(0);
                    droppedExpired = reader.GetInt64(1);
                    coalesced = reader.GetInt64(2);
                    criticalDegraded = reader.GetInt64(3) != 0;
                    degradedReason = reader.IsDBNull(4) ? null : reader.GetString(4);
                    lastSuccessfulSyncUtc = reader.IsDBNull(5) ? null : ParseIso(reader.GetString(5));
                }
            }

            return new LocalQueueHealthDto(
                totalCount,
                criticalCount,
                routineCount,
                totalBytes,
                _maxQueueBytes,
                droppedRoutine,
                droppedExpired,
                coalesced,
                criticalDegraded,
                degradedReason,
                lastSuccessfulSyncUtc,
                oldestPending,
                capturedAt);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordSyncSuccessAsync(
        DateTimeOffset localUtc,
        DateTimeOffset centralUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE queue_metrics
                SET last_successful_sync_utc = @local_utc,
                    last_central_timestamp_utc = @central_utc,
                    updated_at_utc = @local_utc
                WHERE id = 1;
                """;
            cmd.Parameters.AddWithValue("@local_utc", FormatIso(localUtc));
            cmd.Parameters.AddWithValue("@central_utc", FormatIso(centralUtc));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetCriticalDegradedStateAsync(
        bool isDegraded,
        string? reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await SetCriticalDegradedInternalAsync(conn, null, isDegraded, reason, updatedAtUtc, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> PruneExpiredRoutineAsync(
        TimeSpan maxRoutineAge,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        if (maxRoutineAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRoutineAge), "MaxRoutineAge must be positive.");
        }

        var cutoffIso = FormatIso(nowUtc - maxRoutineAge);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

            var expiredIds = new List<long>();
            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = """
                    SELECT id, created_at_utc
                    FROM outbound_queue
                    WHERE is_critical = 0;
                    """;
                await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
                var cutoff = nowUtc - maxRoutineAge;
                while (await reader.ReadAsync(cancellationToken))
                {
                    var created = ParseIso(reader.GetString(1));
                    if (created < cutoff)
                    {
                        expiredIds.Add(reader.GetInt64(0));
                    }
                }
            }

            if (expiredIds.Count > 0)
            {
                await using var deleteCmd = conn.CreateCommand();
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = "DELETE FROM outbound_queue WHERE id = @id;";
                var idParam = deleteCmd.Parameters.Add("@id", SqliteType.Integer);
                foreach (var id in expiredIds)
                {
                    idParam.Value = id;
                    await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                await IncrementMetricAsync(conn, tx, "dropped_expired_count", expiredIds.Count, nowUtc, cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return expiredIds.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(DateTimeOffset? LastLocalSyncUtc, DateTimeOffset? LastCentralTimestampUtc)> GetLastSyncTimestampsAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT last_successful_sync_utc, last_central_timestamp_utc
                FROM queue_metrics
                WHERE id = 1;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return (null, null);
            }

            return (
                reader.IsDBNull(0) ? null : ParseIso(reader.GetString(0)),
                reader.IsDBNull(1) ? null : ParseIso(reader.GetString(1)));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetSyncCursorAsync(string streamName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT cursor_value FROM sync_cursor WHERE stream_name = @stream_name;";
            cmd.Parameters.AddWithValue("@stream_name", streamName.Trim());
            var result = await cmd.ExecuteScalarAsync(cancellationToken);
            return result is null or DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSyncCursorAsync(
        string streamName,
        string cursorValue,
        DateTimeOffset? updatedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        ArgumentNullException.ThrowIfNull(cursorValue);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sync_cursor (stream_name, cursor_value, updated_at_utc)
                VALUES (@stream_name, @cursor_value, @updated_at_utc)
                ON CONFLICT (stream_name) DO UPDATE SET
                    cursor_value = excluded.cursor_value,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("@stream_name", streamName.Trim());
            cmd.Parameters.AddWithValue("@cursor_value", cursorValue);
            cmd.Parameters.AddWithValue("@updated_at_utc", FormatIso(updatedAtUtc ?? DateTimeOffset.UtcNow));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        return conn;
    }

    private static async Task<int> GetCountInternalAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM outbound_queue;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task<(long TotalBytes, long RoutineBytes)> GetQueueByteTotalsInternalAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT
                COALESCE(SUM(CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END), 0),
                COALESCE(SUM(CASE WHEN is_critical = 0 THEN (CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END) ELSE 0 END), 0)
            FROM outbound_queue;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (0, 0);
        }

        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<(long Id, long Bytes)?> DeleteOldestAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        bool nonCriticalOnly,
        CancellationToken cancellationToken)
    {
        long? targetId = null;
        long targetBytes = 0;

        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = nonCriticalOnly
                ? """
                  SELECT id, CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END
                  FROM outbound_queue
                  WHERE is_critical = 0
                  ORDER BY created_at_utc ASC, id ASC
                  LIMIT 1;
                  """
                : """
                  SELECT id, CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END
                  FROM outbound_queue
                  ORDER BY created_at_utc ASC, id ASC
                  LIMIT 1;
                  """;
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                targetId = reader.GetInt64(0);
                targetBytes = reader.GetInt64(1);
            }
        }

        if (targetId is null)
        {
            return null;
        }

        await using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM outbound_queue WHERE id = @id;";
            delCmd.Parameters.AddWithValue("@id", targetId.Value);
            var affected = await delCmd.ExecuteNonQueryAsync(cancellationToken);
            return affected > 0 ? (targetId.Value, targetBytes) : null;
        }
    }

    private static async Task IncrementMetricAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string columnName,
        long delta,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        if (delta <= 0)
        {
            return;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            UPDATE queue_metrics
            SET {columnName} = {columnName} + @delta,
                updated_at_utc = @updated_at_utc
            WHERE id = 1;
            """;
        cmd.Parameters.AddWithValue("@delta", delta);
        cmd.Parameters.AddWithValue("@updated_at_utc", FormatIso(updatedAtUtc));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SetCriticalDegradedInternalAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        bool isDegraded,
        string? reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE queue_metrics
            SET critical_persistence_degraded = @degraded,
                degraded_reason = @reason,
                updated_at_utc = @updated_at_utc
            WHERE id = 1;
            """;
        cmd.Parameters.AddWithValue("@degraded", isDegraded ? 1 : 0);
        cmd.Parameters.AddWithValue("@reason", isDegraded ? (object?)reason ?? "Critical queue persistence degraded." : DBNull.Value);
        cmd.Parameters.AddWithValue("@updated_at_utc", FormatIso(updatedAtUtc));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string FormatIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseIso(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
