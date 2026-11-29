using System.Text;
using Hive.Domain.Operations;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public interface IForensicOperationsRepository
{
    Task<AdapterCapabilityRecord> UpsertAdapterAsync(
        AdapterCapabilityRecord adapter,
        CancellationToken cancellationToken = default);

    Task<AdapterCapabilityRecord?> FindAdapterAsync(
        string productName,
        string productVersion,
        string adapterSource,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdapterCapabilityRecord>> ListAdaptersAsync(
        CancellationToken cancellationToken = default);

    Task<ForensicOperationRecord?> GetOperationByIdAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<ForensicOperationRecord> UpsertOperationWithEventAsync(
        ForensicOperationRecord record,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ForensicOperationRecord>> ListOperationsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        bool? activeLockOnly = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<ForensicOperationRecord?> ReleaseProtectionLockAsync(
        Guid operationId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);
}

public sealed class InMemoryForensicOperationsRepository : IForensicOperationsRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryForensicOperationsRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<AdapterCapabilityRecord> UpsertAdapterAsync(
        AdapterCapabilityRecord adapter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        lock (_store.SyncRoot)
        {
            var existing = _store.ForensicAdapters.Values.FirstOrDefault(a =>
                string.Equals(a.ProductName, adapter.ProductName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.ProductVersion, adapter.ProductVersion, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.AdapterSource, adapter.AdapterSource, StringComparison.OrdinalIgnoreCase));

            var targetId = existing?.AdapterId ?? adapter.AdapterId;
            var stored = adapter with { AdapterId = targetId };
            _store.ForensicAdapters[targetId] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<AdapterCapabilityRecord?> FindAdapterAsync(
        string productName,
        string productVersion,
        string adapterSource,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var found = _store.ForensicAdapters.Values.FirstOrDefault(a =>
                string.Equals(a.ProductName, productName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.ProductVersion, productVersion.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.AdapterSource, adapterSource.Trim(), StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(found);
        }
    }

    public Task<IReadOnlyList<AdapterCapabilityRecord>> ListAdaptersAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<AdapterCapabilityRecord> items = _store.ForensicAdapters.Values
                .OrderBy(a => a.ProductName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.ProductVersion, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<ForensicOperationRecord?> GetOperationByIdAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.ForensicOperations.TryGetValue(operationId, out var op);
            return Task.FromResult(op);
        }
    }

    public Task<ForensicOperationRecord> UpsertOperationWithEventAsync(
        ForensicOperationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_store.SyncRoot)
        {
            _store.ForensicOperations[record.OperationId] = record;
            return Task.FromResult(record);
        }
    }

    public Task<IReadOnlyList<ForensicOperationRecord>> ListOperationsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        bool? activeLockOnly = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<ForensicOperationRecord> items = _store.ForensicOperations.Values
                .Where(op => SoftwareCentreSerialization.IsSiteAuthorized(op.SiteId, siteId, allowedSiteIds, allSites))
                .Where(op => !deviceId.HasValue || op.DeviceId == deviceId.Value)
                .Where(op => !activeLockOnly.HasValue || !activeLockOnly.Value || op.ProtectionLockActive)
                .OrderByDescending(op => op.LastUpdatedAtUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<ForensicOperationRecord?> ReleaseProtectionLockAsync(
        Guid operationId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.ForensicOperations.TryGetValue(operationId, out var existing))
            {
                return Task.FromResult<ForensicOperationRecord?>(null);
            }

            var updated = existing with
            {
                ProtectionLockActive = false,
                LastUpdatedAtUtc = nowUtc
            };
            _store.ForensicOperations[operationId] = updated;
            return Task.FromResult<ForensicOperationRecord?>(updated);
        }
    }
}

public sealed class PostgresForensicOperationsRepository : IForensicOperationsRepository
{
    private const string OperationColumns = """
        operation_id, device_id, site_id, adapter_source, product_name, product_version,
        operation_type, status, confidence, last_sequence, progress_percent, eta_seconds,
        eta_methodology, phase_name, safe_error_category, protection_lease_id,
        protection_lock_active, started_at_utc, last_updated_at_utc,
        last_progress_changed_at_utc, completed_at_utc
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresForensicOperationsRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<AdapterCapabilityRecord> UpsertAdapterAsync(
        AdapterCapabilityRecord adapter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO forensic_adapters (
                adapter_id, product_name, product_version, adapter_source, schema_version,
                supports_confirmed_status, supports_progress, supports_eta, polling_budget_seconds,
                is_approved, updated_at_utc
            )
            VALUES (
                @adapter_id, @product_name, @product_version, @adapter_source, @schema_version,
                @supports_confirmed_status, @supports_progress, @supports_eta, @polling_budget_seconds,
                @is_approved, @updated_at_utc
            )
            ON CONFLICT (product_name, product_version, adapter_source) DO UPDATE SET
                schema_version = EXCLUDED.schema_version,
                supports_confirmed_status = EXCLUDED.supports_confirmed_status,
                supports_progress = EXCLUDED.supports_progress,
                supports_eta = EXCLUDED.supports_eta,
                polling_budget_seconds = EXCLUDED.polling_budget_seconds,
                is_approved = EXCLUDED.is_approved,
                updated_at_utc = EXCLUDED.updated_at_utc
            RETURNING adapter_id, product_name, product_version, adapter_source, schema_version,
                      supports_confirmed_status, supports_progress, supports_eta, polling_budget_seconds,
                      is_approved, updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("adapter_id", adapter.AdapterId);
        cmd.Parameters.AddWithValue("product_name", adapter.ProductName);
        cmd.Parameters.AddWithValue("product_version", adapter.ProductVersion);
        cmd.Parameters.AddWithValue("adapter_source", adapter.AdapterSource);
        cmd.Parameters.AddWithValue("schema_version", adapter.SchemaVersion);
        cmd.Parameters.AddWithValue("supports_confirmed_status", adapter.SupportsConfirmedStatus);
        cmd.Parameters.AddWithValue("supports_progress", adapter.SupportsProgress);
        cmd.Parameters.AddWithValue("supports_eta", adapter.SupportsEta);
        cmd.Parameters.AddWithValue("polling_budget_seconds", adapter.PollingBudgetSeconds);
        cmd.Parameters.AddWithValue("is_approved", adapter.IsApproved);
        cmd.Parameters.AddWithValue("updated_at_utc", adapter.UpdatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadAdapter(reader);
    }

    public async Task<AdapterCapabilityRecord?> FindAdapterAsync(
        string productName,
        string productVersion,
        string adapterSource,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT adapter_id, product_name, product_version, adapter_source, schema_version,
                   supports_confirmed_status, supports_progress, supports_eta, polling_budget_seconds,
                   is_approved, updated_at_utc
            FROM forensic_adapters
            WHERE lower(product_name) = lower(@product_name)
              AND lower(product_version) = lower(@product_version)
              AND lower(adapter_source) = lower(@adapter_source)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("product_name", productName.Trim());
        cmd.Parameters.AddWithValue("product_version", productVersion.Trim());
        cmd.Parameters.AddWithValue("adapter_source", adapterSource.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAdapter(reader) : null;
    }

    public async Task<IReadOnlyList<AdapterCapabilityRecord>> ListAdaptersAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT adapter_id, product_name, product_version, adapter_source, schema_version,
                   supports_confirmed_status, supports_progress, supports_eta, polling_budget_seconds,
                   is_approved, updated_at_utc
            FROM forensic_adapters
            ORDER BY product_name ASC, product_version ASC;
            """;

        var items = new List<AdapterCapabilityRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadAdapter(reader));
        }

        return items;
    }

    public async Task<ForensicOperationRecord?> GetOperationByIdAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {OperationColumns} FROM forensic_operations WHERE operation_id = @id;";
        cmd.Parameters.AddWithValue("id", operationId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadOperation(reader) : null;
    }

    public async Task<ForensicOperationRecord> UpsertOperationWithEventAsync(
        ForensicOperationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        ForensicOperationRecord stored;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                INSERT INTO forensic_operations (
                    operation_id, device_id, site_id, adapter_source, product_name, product_version,
                    operation_type, status, confidence, last_sequence, progress_percent, eta_seconds,
                    eta_methodology, phase_name, safe_error_category, protection_lease_id,
                    protection_lock_active, started_at_utc, last_updated_at_utc,
                    last_progress_changed_at_utc, completed_at_utc
                )
                VALUES (
                    @operation_id, @device_id, @site_id, @adapter_source, @product_name, @product_version,
                    @operation_type, @status, @confidence, @last_sequence, @progress_percent, @eta_seconds,
                    @eta_methodology, @phase_name, @safe_error_category, @protection_lease_id,
                    @protection_lock_active, @started_at_utc, @last_updated_at_utc,
                    @last_progress_changed_at_utc, @completed_at_utc
                )
                ON CONFLICT (operation_id) DO UPDATE SET
                    status = EXCLUDED.status,
                    confidence = EXCLUDED.confidence,
                    last_sequence = EXCLUDED.last_sequence,
                    progress_percent = EXCLUDED.progress_percent,
                    eta_seconds = EXCLUDED.eta_seconds,
                    eta_methodology = EXCLUDED.eta_methodology,
                    phase_name = EXCLUDED.phase_name,
                    safe_error_category = EXCLUDED.safe_error_category,
                    protection_lease_id = EXCLUDED.protection_lease_id,
                    protection_lock_active = EXCLUDED.protection_lock_active,
                    last_updated_at_utc = EXCLUDED.last_updated_at_utc,
                    last_progress_changed_at_utc = EXCLUDED.last_progress_changed_at_utc,
                    completed_at_utc = EXCLUDED.completed_at_utc
                RETURNING {OperationColumns};
                """;
            cmd.Parameters.AddWithValue("operation_id", record.OperationId);
            cmd.Parameters.AddWithValue("device_id", record.DeviceId);
            cmd.Parameters.AddWithValue("site_id", record.SiteId);
            cmd.Parameters.AddWithValue("adapter_source", record.AdapterSource);
            cmd.Parameters.AddWithValue("product_name", record.ProductName);
            cmd.Parameters.AddWithValue("product_version", record.ProductVersion);
            cmd.Parameters.AddWithValue("operation_type", record.OperationType.ToString());
            cmd.Parameters.AddWithValue("status", record.Status.ToString());
            cmd.Parameters.AddWithValue("confidence", record.Confidence.ToString());
            cmd.Parameters.AddWithValue("last_sequence", record.LastSequence);
            cmd.Parameters.AddWithValue("progress_percent", (object?)record.ProgressPercent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("eta_seconds", (object?)record.EtaSeconds ?? DBNull.Value);
            cmd.Parameters.AddWithValue("eta_methodology", (object?)record.EtaMethodology ?? DBNull.Value);
            cmd.Parameters.AddWithValue("phase_name", (object?)record.PhaseName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("safe_error_category", (object?)record.SafeErrorCategory ?? DBNull.Value);
            cmd.Parameters.AddWithValue("protection_lease_id", (object?)record.ProtectionLeaseId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("protection_lock_active", record.ProtectionLockActive);
            cmd.Parameters.AddWithValue("started_at_utc", record.StartedAtUtc);
            cmd.Parameters.AddWithValue("last_updated_at_utc", record.LastUpdatedAtUtc);
            cmd.Parameters.AddWithValue("last_progress_changed_at_utc", record.LastProgressChangedAtUtc);
            cmd.Parameters.AddWithValue("completed_at_utc", (object?)record.CompletedAtUtc ?? DBNull.Value);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            stored = ReadOperation(reader);
        }

        await using (var evtCmd = conn.CreateCommand())
        {
            evtCmd.Transaction = tx;
            evtCmd.CommandText = """
                INSERT INTO forensic_operation_events (
                    event_id, operation_id, sequence, status, confidence,
                    progress_percent, eta_seconds, occurred_at_utc
                )
                VALUES (
                    @event_id, @operation_id, @sequence, @status, @confidence,
                    @progress_percent, @eta_seconds, @occurred_at_utc
                )
                ON CONFLICT (operation_id, sequence) DO NOTHING;
                """;
            evtCmd.Parameters.AddWithValue("event_id", Guid.NewGuid());
            evtCmd.Parameters.AddWithValue("operation_id", record.OperationId);
            evtCmd.Parameters.AddWithValue("sequence", record.LastSequence);
            evtCmd.Parameters.AddWithValue("status", record.Status.ToString());
            evtCmd.Parameters.AddWithValue("confidence", record.Confidence.ToString());
            evtCmd.Parameters.AddWithValue("progress_percent", (object?)record.ProgressPercent ?? DBNull.Value);
            evtCmd.Parameters.AddWithValue("eta_seconds", (object?)record.EtaSeconds ?? DBNull.Value);
            evtCmd.Parameters.AddWithValue("occurred_at_utc", record.LastUpdatedAtUtc);
            await evtCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return stored;
    }

    public async Task<IReadOnlyList<ForensicOperationRecord>> ListOperationsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        bool? activeLockOnly = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"SELECT {OperationColumns} FROM forensic_operations WHERE TRUE");
        if (deviceId.HasValue)
        {
            sql.Append(" AND device_id = @device_id");
            cmd.Parameters.AddWithValue("device_id", deviceId.Value);
        }

        if (activeLockOnly == true)
        {
            sql.Append(" AND protection_lock_active = TRUE");
        }

        sql.Append(" ORDER BY last_updated_at_utc DESC;");
        cmd.CommandText = sql.ToString();

        var items = new List<ForensicOperationRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadOperation(reader);
            if (SoftwareCentreSerialization.IsSiteAuthorized(item.SiteId, siteId, allowedSiteIds, allSites))
            {
                items.Add(item);
            }
        }

        return items;
    }

    public async Task<ForensicOperationRecord?> ReleaseProtectionLockAsync(
        Guid operationId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE forensic_operations
            SET protection_lock_active = FALSE,
                last_updated_at_utc = @now_utc
            WHERE operation_id = @id
            RETURNING {OperationColumns};
            """;
        cmd.Parameters.AddWithValue("id", operationId);
        cmd.Parameters.AddWithValue("now_utc", nowUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadOperation(reader) : null;
    }

    private static AdapterCapabilityRecord ReadAdapter(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            r.GetString(4),
            r.GetBoolean(5),
            r.GetBoolean(6),
            r.GetBoolean(7),
            r.GetInt32(8),
            r.GetBoolean(9),
            r.GetFieldValue<DateTimeOffset>(10));

    private static ForensicOperationRecord ReadOperation(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetString(2),
            r.GetString(3),
            r.GetString(4),
            r.GetString(5),
            Enum.Parse<ForensicOperationType>(r.GetString(6), ignoreCase: true),
            Enum.Parse<ForensicOperationStatus>(r.GetString(7), ignoreCase: true),
            Enum.Parse<ForensicOperationConfidence>(r.GetString(8), ignoreCase: true),
            r.GetInt64(9),
            r.IsDBNull(10) ? null : r.GetDouble(10),
            r.IsDBNull(11) ? null : r.GetInt32(11),
            r.IsDBNull(12) ? null : r.GetString(12),
            r.IsDBNull(13) ? null : r.GetString(13),
            r.IsDBNull(14) ? null : r.GetString(14),
            r.IsDBNull(15) ? null : r.GetGuid(15),
            r.GetBoolean(16),
            r.GetFieldValue<DateTimeOffset>(17),
            r.GetFieldValue<DateTimeOffset>(18),
            r.GetFieldValue<DateTimeOffset>(19),
            r.IsDBNull(20) ? null : r.GetFieldValue<DateTimeOffset>(20));
}
