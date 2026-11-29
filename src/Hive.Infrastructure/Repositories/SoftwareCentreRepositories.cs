using System.Text;
using System.Text.Json;
using Hive.Domain.Software;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public interface ISoftwareCentreRepository
{
    Task<SoftwareCatalogMetadata> UpsertCatalogMetadataAsync(
        SoftwareCatalogMetadata metadata,
        CancellationToken cancellationToken = default);

    Task<SoftwareCatalogMetadata?> GetCatalogMetadataAsync(
        Guid productId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SoftwareCatalogMetadata>> ListCatalogMetadataAsync(
        CancellationToken cancellationToken = default);

    Task<SoftwareCatalogMetadata?> TryReserveLicenceSeatAsync(
        Guid productId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<SoftwareReleaseMetadata> UpsertReleaseMetadataAsync(
        SoftwareReleaseMetadata metadata,
        CancellationToken cancellationToken = default);

    Task<SoftwareReleaseMetadata?> GetReleaseMetadataAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SoftwareReleaseMetadata>> ListReleaseMetadataAsync(
        CancellationToken cancellationToken = default);

    Task SetReleaseDependenciesAsync(
        Guid releaseId,
        IReadOnlyList<Guid> dependsOnReleaseIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetAllReleaseDependenciesAsync(
        CancellationToken cancellationToken = default);

    Task<MaintenanceWindow> CreateMaintenanceWindowAsync(
        MaintenanceWindow window,
        CancellationToken cancellationToken = default);

    Task<MaintenanceWindow?> GetMaintenanceWindowAsync(
        Guid windowId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaintenanceWindow>> ListMaintenanceWindowsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<MaintenanceWindow?> DeactivateMaintenanceWindowAsync(
        Guid windowId,
        CancellationToken cancellationToken = default);

    Task<SoftwareRolloutRing> UpsertRolloutRingAsync(
        SoftwareRolloutRing ring,
        CancellationToken cancellationToken = default);

    Task<SoftwareRolloutRing?> GetRolloutRingByIdAsync(
        Guid ringId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SoftwareRolloutRing>> ListRolloutRingsAsync(
        string? siteId = null,
        Guid? releaseId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<(SoftwareCentreRequestRecord Request, bool IsIdempotentReplay)> CreateRequestAsync(
        SoftwareCentreRequestRecord request,
        CancellationToken cancellationToken = default);

    Task<SoftwareCentreRequestRecord?> GetRequestByIdAsync(
        Guid requestId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SoftwareCentreRequestRecord>> ListRequestsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        string? requestedBySid = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<SoftwareCentreRequestRecord?> UpdateRequestAsync(
        SoftwareCentreRequestRecord request,
        CancellationToken cancellationToken = default);

    Task AppendHistoryAsync(
        SoftwareCentreHistoryRecord entry,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SoftwareCentreHistoryRecord>> ListHistoryAsync(
        Guid? deviceId = null,
        Guid? productId = null,
        IReadOnlySet<Guid>? scopedDeviceIds = null,
        CancellationToken cancellationToken = default);
}

internal static class SoftwareCentreSerialization
{
    public static string SerializeGuidList(IReadOnlyList<Guid> ids) =>
        JsonSerializer.Serialize(ids);

    public static IReadOnlyList<Guid> DeserializeGuidList(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? Array.Empty<Guid>()
            : JsonSerializer.Deserialize<Guid[]>(json) ?? Array.Empty<Guid>();

    public static bool IsSiteAuthorized(
        string entitySiteId,
        string? siteFilter,
        IReadOnlySet<string>? allowedSiteIds,
        bool allSites)
    {
        var isGlobal = string.Equals(entitySiteId, "*", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(siteFilter) &&
            !isGlobal &&
            !string.Equals(entitySiteId, siteFilter.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (allSites || isGlobal)
        {
            return true;
        }

        return allowedSiteIds is not null && allowedSiteIds.Contains(entitySiteId);
    }
}

public sealed class InMemorySoftwareCentreRepository : ISoftwareCentreRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemorySoftwareCentreRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<SoftwareCatalogMetadata> UpsertCatalogMetadataAsync(
        SoftwareCatalogMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        lock (_store.SyncRoot)
        {
            var used = _store.SoftwareCatalogMetadata.TryGetValue(metadata.ProductId, out var existing)
                ? existing.LicenceEntitlementUsed
                : metadata.LicenceEntitlementUsed;

            var stored = metadata with { LicenceEntitlementUsed = used };
            _store.SoftwareCatalogMetadata[metadata.ProductId] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<SoftwareCatalogMetadata?> GetCatalogMetadataAsync(
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.SoftwareCatalogMetadata.TryGetValue(productId, out var item);
            return Task.FromResult(item);
        }
    }

    public Task<IReadOnlyList<SoftwareCatalogMetadata>> ListCatalogMetadataAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<SoftwareCatalogMetadata> items = _store.SoftwareCatalogMetadata.Values.ToList();
            return Task.FromResult(items);
        }
    }

    public Task<SoftwareCatalogMetadata?> TryReserveLicenceSeatAsync(
        Guid productId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.SoftwareCatalogMetadata.TryGetValue(productId, out var existing))
            {
                return Task.FromResult<SoftwareCatalogMetadata?>(null);
            }

            if (existing.LicenceEntitlementLimit is int limit &&
                existing.LicenceEntitlementUsed >= limit)
            {
                return Task.FromResult<SoftwareCatalogMetadata?>(existing);
            }

            var updated = existing with
            {
                LicenceEntitlementUsed = existing.LicenceEntitlementUsed + 1,
                UpdatedAtUtc = utcNow
            };
            _store.SoftwareCatalogMetadata[productId] = updated;
            return Task.FromResult<SoftwareCatalogMetadata?>(updated);
        }
    }

    public Task<SoftwareReleaseMetadata> UpsertReleaseMetadataAsync(
        SoftwareReleaseMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        lock (_store.SyncRoot)
        {
            _store.SoftwareReleaseMetadata[metadata.ReleaseId] = metadata;
            return Task.FromResult(metadata);
        }
    }

    public Task<SoftwareReleaseMetadata?> GetReleaseMetadataAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.SoftwareReleaseMetadata.TryGetValue(releaseId, out var item);
            return Task.FromResult(item);
        }
    }

    public Task<IReadOnlyList<SoftwareReleaseMetadata>> ListReleaseMetadataAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<SoftwareReleaseMetadata> items = _store.SoftwareReleaseMetadata.Values.ToList();
            return Task.FromResult(items);
        }
    }

    public Task SetReleaseDependenciesAsync(
        Guid releaseId,
        IReadOnlyList<Guid> dependsOnReleaseIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dependsOnReleaseIds);

        lock (_store.SyncRoot)
        {
            _store.SoftwareReleaseDependencies[releaseId] = dependsOnReleaseIds
                .Where(id => id != Guid.Empty && id != releaseId)
                .Distinct()
                .ToList();
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetAllReleaseDependenciesAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var copy = new Dictionary<Guid, IReadOnlyList<Guid>>(_store.SoftwareReleaseDependencies.Count);
            foreach (var (key, list) in _store.SoftwareReleaseDependencies)
            {
                copy[key] = list.ToArray();
            }

            return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>>(copy);
        }
    }

    public Task<MaintenanceWindow> CreateMaintenanceWindowAsync(
        MaintenanceWindow window,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_store.SyncRoot)
        {
            _store.MaintenanceWindows[window.WindowId] = window;
            return Task.FromResult(window);
        }
    }

    public Task<MaintenanceWindow?> GetMaintenanceWindowAsync(
        Guid windowId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.MaintenanceWindows.TryGetValue(windowId, out var window);
            return Task.FromResult(window);
        }
    }

    public Task<IReadOnlyList<MaintenanceWindow>> ListMaintenanceWindowsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<MaintenanceWindow> items = _store.MaintenanceWindows.Values
                .Where(w => SoftwareCentreSerialization.IsSiteAuthorized(w.SiteId, siteId, allowedSiteIds, allSites))
                .OrderByDescending(w => w.StartsAtUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<MaintenanceWindow?> DeactivateMaintenanceWindowAsync(
        Guid windowId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.MaintenanceWindows.TryGetValue(windowId, out var existing))
            {
                return Task.FromResult<MaintenanceWindow?>(null);
            }

            var updated = existing with { IsActive = false };
            _store.MaintenanceWindows[windowId] = updated;
            return Task.FromResult<MaintenanceWindow?>(updated);
        }
    }

    public Task<SoftwareRolloutRing> UpsertRolloutRingAsync(
        SoftwareRolloutRing ring,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ring);

        lock (_store.SyncRoot)
        {
            var existingByNaturalKey = _store.SoftwareRolloutRings.Values.FirstOrDefault(r =>
                r.RingId == ring.RingId ||
                (string.Equals(r.SiteId, ring.SiteId, StringComparison.OrdinalIgnoreCase) &&
                 r.ProductId == ring.ProductId &&
                 r.ReleaseId == ring.ReleaseId &&
                 r.Stage == ring.Stage));

            var targetId = existingByNaturalKey?.RingId ?? ring.RingId;
            var stored = ring with { RingId = targetId };
            _store.SoftwareRolloutRings[targetId] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<SoftwareRolloutRing?> GetRolloutRingByIdAsync(
        Guid ringId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.SoftwareRolloutRings.TryGetValue(ringId, out var ring);
            return Task.FromResult(ring);
        }
    }

    public Task<IReadOnlyList<SoftwareRolloutRing>> ListRolloutRingsAsync(
        string? siteId = null,
        Guid? releaseId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<SoftwareRolloutRing> items = _store.SoftwareRolloutRings.Values
                .Where(r => SoftwareCentreSerialization.IsSiteAuthorized(r.SiteId, siteId, allowedSiteIds, allSites))
                .Where(r => !releaseId.HasValue || r.ReleaseId == releaseId.Value)
                .OrderBy(r => r.Stage)
                .ThenBy(r => r.RingId)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<(SoftwareCentreRequestRecord Request, bool IsIdempotentReplay)> CreateRequestAsync(
        SoftwareCentreRequestRecord request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_store.SyncRoot)
        {
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
            {
                var replay = _store.SoftwareCentreRequests.Values.FirstOrDefault(existing =>
                    string.Equals(existing.IdempotencyKey, request.IdempotencyKey, StringComparison.Ordinal) &&
                    string.Equals(existing.RequestedBySid, request.RequestedBySid, StringComparison.OrdinalIgnoreCase) &&
                    existing.DeviceId == request.DeviceId &&
                    existing.ReleaseId == request.ReleaseId);

                if (replay is not null)
                {
                    return Task.FromResult((replay, true));
                }
            }

            _store.SoftwareCentreRequests[request.RequestId] = request;
            return Task.FromResult((request, false));
        }
    }

    public Task<SoftwareCentreRequestRecord?> GetRequestByIdAsync(
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.SoftwareCentreRequests.TryGetValue(requestId, out var request);
            return Task.FromResult(request);
        }
    }

    public Task<IReadOnlyList<SoftwareCentreRequestRecord>> ListRequestsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        string? requestedBySid = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<SoftwareCentreRequestRecord> items = _store.SoftwareCentreRequests.Values
                .Where(r => SoftwareCentreSerialization.IsSiteAuthorized(r.SiteId, siteId, allowedSiteIds, allSites))
                .Where(r => !deviceId.HasValue || r.DeviceId == deviceId.Value)
                .Where(r => string.IsNullOrWhiteSpace(requestedBySid) ||
                            string.Equals(r.RequestedBySid, requestedBySid, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.UpdatedAtUtc)
                .ThenBy(r => r.RequestId)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<SoftwareCentreRequestRecord?> UpdateRequestAsync(
        SoftwareCentreRequestRecord request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_store.SyncRoot)
        {
            if (!_store.SoftwareCentreRequests.ContainsKey(request.RequestId))
            {
                return Task.FromResult<SoftwareCentreRequestRecord?>(null);
            }

            _store.SoftwareCentreRequests[request.RequestId] = request;
            return Task.FromResult<SoftwareCentreRequestRecord?>(request);
        }
    }

    public Task AppendHistoryAsync(
        SoftwareCentreHistoryRecord entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_store.SyncRoot)
        {
            _store.SoftwareCentreHistory.Add(entry);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SoftwareCentreHistoryRecord>> ListHistoryAsync(
        Guid? deviceId = null,
        Guid? productId = null,
        IReadOnlySet<Guid>? scopedDeviceIds = null,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<SoftwareCentreHistoryRecord> items = _store.SoftwareCentreHistory
                .Where(h => !deviceId.HasValue || h.DeviceId == deviceId.Value)
                .Where(h => !productId.HasValue || h.ProductId == productId.Value)
                .Where(h => scopedDeviceIds is null || scopedDeviceIds.Contains(h.DeviceId))
                .OrderByDescending(h => h.OccurredAtUtc)
                .ThenBy(h => h.EntryId)
                .Take(200)
                .ToList();
            return Task.FromResult(items);
        }
    }
}

public sealed class PostgresSoftwareCentreRepository : ISoftwareCentreRepository
{
    private const string CatalogColumns = """
        product_id, category, description, internal_support_ref,
        self_service_enabled, licence_entitlement_limit, licence_entitlement_used, updated_at_utc
        """;

    private const string ReleaseMetadataColumns = """
        release_id, release_notes_plain, is_historical_install_allowed, is_prohibited,
        prohibited_reason, installer_type, package_size_bytes, reboot_allowed,
        min_os_build, rollback_target_release_id, migration_notes, updated_at_utc
        """;

    private const string WindowColumns = """
        window_id, site_id, name, starts_at_utc, ends_at_utc, is_active, created_by_sid, created_at_utc
        """;

    private const string RingColumns = """
        ring_id, site_id, product_id, release_id, stage, status,
        max_concurrent_installs, max_bandwidth_kbps, max_failure_percent,
        active_count, succeeded_count, failed_count, pause_reason, updated_at_utc
        """;

    private const string RequestColumns = """
        request_id, site_id, device_id, product_id, release_id, kind, state,
        requested_by_sid, idempotency_key, maintenance_window_id, deferred_until_utc,
        linked_deployment_job_id, linked_deployment_target_id, linked_support_ticket_id,
        rollback_from_release_id, migration_notes, dependency_release_ids_json::text,
        reason_code, message, approved_by_sid, approved_at_utc, created_at_utc, updated_at_utc
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresSoftwareCentreRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<SoftwareCatalogMetadata> UpsertCatalogMetadataAsync(
        SoftwareCatalogMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO software_centre_catalog (
                product_id, category, description, internal_support_ref,
                self_service_enabled, licence_entitlement_limit, licence_entitlement_used, updated_at_utc
            )
            VALUES (
                @product_id, @category, @description, @internal_support_ref,
                @self_service_enabled, @licence_entitlement_limit, @licence_entitlement_used, @updated_at_utc
            )
            ON CONFLICT (product_id) DO UPDATE SET
                category = EXCLUDED.category,
                description = EXCLUDED.description,
                internal_support_ref = EXCLUDED.internal_support_ref,
                self_service_enabled = EXCLUDED.self_service_enabled,
                licence_entitlement_limit = EXCLUDED.licence_entitlement_limit,
                updated_at_utc = EXCLUDED.updated_at_utc
            RETURNING {CatalogColumns};
            """;
        cmd.Parameters.AddWithValue("product_id", metadata.ProductId);
        cmd.Parameters.AddWithValue("category", metadata.Category);
        cmd.Parameters.AddWithValue("description", metadata.Description);
        cmd.Parameters.AddWithValue("internal_support_ref", (object?)metadata.InternalSupportRef ?? DBNull.Value);
        cmd.Parameters.AddWithValue("self_service_enabled", metadata.SelfServiceEnabled);
        cmd.Parameters.AddWithValue("licence_entitlement_limit", (object?)metadata.LicenceEntitlementLimit ?? DBNull.Value);
        cmd.Parameters.AddWithValue("licence_entitlement_used", metadata.LicenceEntitlementUsed);
        cmd.Parameters.AddWithValue("updated_at_utc", metadata.UpdatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadCatalog(reader);
    }

    public async Task<SoftwareCatalogMetadata?> GetCatalogMetadataAsync(
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {CatalogColumns} FROM software_centre_catalog WHERE product_id = @product_id;";
        cmd.Parameters.AddWithValue("product_id", productId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCatalog(reader) : null;
    }

    public async Task<IReadOnlyList<SoftwareCatalogMetadata>> ListCatalogMetadataAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {CatalogColumns} FROM software_centre_catalog;";

        var list = new List<SoftwareCatalogMetadata>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadCatalog(reader));
        }

        return list;
    }

    public async Task<SoftwareCatalogMetadata?> TryReserveLicenceSeatAsync(
        Guid productId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE software_centre_catalog
            SET licence_entitlement_used = licence_entitlement_used + 1,
                updated_at_utc = @updated_at_utc
            WHERE product_id = @product_id
              AND (licence_entitlement_limit IS NULL OR licence_entitlement_used < licence_entitlement_limit)
            RETURNING {CatalogColumns};
            """;
        cmd.Parameters.AddWithValue("product_id", productId);
        cmd.Parameters.AddWithValue("updated_at_utc", utcNow);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return ReadCatalog(reader);
        }

        await reader.DisposeAsync();
        return await GetCatalogMetadataAsync(productId, cancellationToken);
    }

    public async Task<SoftwareReleaseMetadata> UpsertReleaseMetadataAsync(
        SoftwareReleaseMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO software_centre_release_metadata (
                release_id, release_notes_plain, is_historical_install_allowed, is_prohibited,
                prohibited_reason, installer_type, package_size_bytes, reboot_allowed,
                min_os_build, rollback_target_release_id, migration_notes, updated_at_utc
            )
            VALUES (
                @release_id, @release_notes_plain, @is_historical_install_allowed, @is_prohibited,
                @prohibited_reason, @installer_type, @package_size_bytes, @reboot_allowed,
                @min_os_build, @rollback_target_release_id, @migration_notes, @updated_at_utc
            )
            ON CONFLICT (release_id) DO UPDATE SET
                release_notes_plain = EXCLUDED.release_notes_plain,
                is_historical_install_allowed = EXCLUDED.is_historical_install_allowed,
                is_prohibited = EXCLUDED.is_prohibited,
                prohibited_reason = EXCLUDED.prohibited_reason,
                installer_type = EXCLUDED.installer_type,
                package_size_bytes = EXCLUDED.package_size_bytes,
                reboot_allowed = EXCLUDED.reboot_allowed,
                min_os_build = EXCLUDED.min_os_build,
                rollback_target_release_id = EXCLUDED.rollback_target_release_id,
                migration_notes = EXCLUDED.migration_notes,
                updated_at_utc = EXCLUDED.updated_at_utc
            RETURNING {ReleaseMetadataColumns};
            """;
        cmd.Parameters.AddWithValue("release_id", metadata.ReleaseId);
        cmd.Parameters.AddWithValue("release_notes_plain", metadata.ReleaseNotesPlain);
        cmd.Parameters.AddWithValue("is_historical_install_allowed", metadata.IsHistoricalInstallAllowed);
        cmd.Parameters.AddWithValue("is_prohibited", metadata.IsProhibited);
        cmd.Parameters.AddWithValue("prohibited_reason", (object?)metadata.ProhibitedReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("installer_type", metadata.InstallerType);
        cmd.Parameters.AddWithValue("package_size_bytes", metadata.PackageSizeBytes);
        cmd.Parameters.AddWithValue("reboot_allowed", metadata.RebootAllowed);
        cmd.Parameters.AddWithValue("min_os_build", (object?)metadata.MinOsBuild ?? DBNull.Value);
        cmd.Parameters.AddWithValue("rollback_target_release_id", (object?)metadata.RollbackTargetReleaseId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("migration_notes", (object?)metadata.MigrationNotes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at_utc", metadata.UpdatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadReleaseMetadata(reader);
    }

    public async Task<SoftwareReleaseMetadata?> GetReleaseMetadataAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ReleaseMetadataColumns} FROM software_centre_release_metadata WHERE release_id = @release_id;";
        cmd.Parameters.AddWithValue("release_id", releaseId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadReleaseMetadata(reader) : null;
    }

    public async Task<IReadOnlyList<SoftwareReleaseMetadata>> ListReleaseMetadataAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ReleaseMetadataColumns} FROM software_centre_release_metadata;";

        var list = new List<SoftwareReleaseMetadata>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadReleaseMetadata(reader));
        }

        return list;
    }

    public async Task SetReleaseDependenciesAsync(
        Guid releaseId,
        IReadOnlyList<Guid> dependsOnReleaseIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dependsOnReleaseIds);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var deleteCmd = conn.CreateCommand())
        {
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM software_release_dependencies WHERE release_id = @release_id;";
            deleteCmd.Parameters.AddWithValue("release_id", releaseId);
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var distinctDeps = dependsOnReleaseIds
            .Where(id => id != Guid.Empty && id != releaseId)
            .Distinct()
            .ToArray();

        for (var i = 0; i < distinctDeps.Length; i++)
        {
            await using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO software_release_dependencies (release_id, depends_on_release_id, sort_order)
                VALUES (@release_id, @depends_on_release_id, @sort_order);
                """;
            insertCmd.Parameters.AddWithValue("release_id", releaseId);
            insertCmd.Parameters.AddWithValue("depends_on_release_id", distinctDeps[i]);
            insertCmd.Parameters.AddWithValue("sort_order", i);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetAllReleaseDependenciesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT release_id, depends_on_release_id
            FROM software_release_dependencies
            ORDER BY release_id ASC, sort_order ASC;
            """;

        var map = new Dictionary<Guid, List<Guid>>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var relId = reader.GetGuid(0);
            var depId = reader.GetGuid(1);
            if (!map.TryGetValue(relId, out var list))
            {
                list = [];
                map[relId] = list;
            }

            list.Add(depId);
        }

        return map.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<Guid>)kvp.Value);
    }

    public async Task<MaintenanceWindow> CreateMaintenanceWindowAsync(
        MaintenanceWindow window,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO software_maintenance_windows (
                window_id, site_id, name, starts_at_utc, ends_at_utc, is_active, created_by_sid, created_at_utc
            )
            VALUES (
                @window_id, @site_id, @name, @starts_at_utc, @ends_at_utc, @is_active, @created_by_sid, @created_at_utc
            )
            RETURNING {WindowColumns};
            """;
        cmd.Parameters.AddWithValue("window_id", window.WindowId);
        cmd.Parameters.AddWithValue("site_id", window.SiteId);
        cmd.Parameters.AddWithValue("name", window.Name);
        cmd.Parameters.AddWithValue("starts_at_utc", window.StartsAtUtc);
        cmd.Parameters.AddWithValue("ends_at_utc", window.EndsAtUtc);
        cmd.Parameters.AddWithValue("is_active", window.IsActive);
        cmd.Parameters.AddWithValue("created_by_sid", window.CreatedBySid);
        cmd.Parameters.AddWithValue("created_at_utc", window.CreatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadWindow(reader);
    }

    public async Task<MaintenanceWindow?> GetMaintenanceWindowAsync(
        Guid windowId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {WindowColumns} FROM software_maintenance_windows WHERE window_id = @window_id;";
        cmd.Parameters.AddWithValue("window_id", windowId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadWindow(reader) : null;
    }

    public async Task<IReadOnlyList<MaintenanceWindow>> ListMaintenanceWindowsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {WindowColumns} FROM software_maintenance_windows ORDER BY starts_at_utc DESC;";

        var list = new List<MaintenanceWindow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadWindow(reader);
            if (SoftwareCentreSerialization.IsSiteAuthorized(item.SiteId, siteId, allowedSiteIds, allSites))
            {
                list.Add(item);
            }
        }

        return list;
    }

    public async Task<MaintenanceWindow?> DeactivateMaintenanceWindowAsync(
        Guid windowId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE software_maintenance_windows
            SET is_active = FALSE
            WHERE window_id = @window_id
            RETURNING {WindowColumns};
            """;
        cmd.Parameters.AddWithValue("window_id", windowId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadWindow(reader) : null;
    }

    public async Task<SoftwareRolloutRing> UpsertRolloutRingAsync(
        SoftwareRolloutRing ring,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ring);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO software_rollout_rings (
                ring_id, site_id, product_id, release_id, stage, status,
                max_concurrent_installs, max_bandwidth_kbps, max_failure_percent,
                active_count, succeeded_count, failed_count, pause_reason, updated_at_utc
            )
            VALUES (
                @ring_id, @site_id, @product_id, @release_id, @stage, @status,
                @max_concurrent_installs, @max_bandwidth_kbps, @max_failure_percent,
                @active_count, @succeeded_count, @failed_count, @pause_reason, @updated_at_utc
            )
            ON CONFLICT (site_id, product_id, release_id, stage) DO UPDATE SET
                status = EXCLUDED.status,
                max_concurrent_installs = EXCLUDED.max_concurrent_installs,
                max_bandwidth_kbps = EXCLUDED.max_bandwidth_kbps,
                max_failure_percent = EXCLUDED.max_failure_percent,
                active_count = EXCLUDED.active_count,
                succeeded_count = EXCLUDED.succeeded_count,
                failed_count = EXCLUDED.failed_count,
                pause_reason = EXCLUDED.pause_reason,
                updated_at_utc = EXCLUDED.updated_at_utc
            RETURNING {RingColumns};
            """;
        cmd.Parameters.AddWithValue("ring_id", ring.RingId);
        cmd.Parameters.AddWithValue("site_id", ring.SiteId);
        cmd.Parameters.AddWithValue("product_id", ring.ProductId);
        cmd.Parameters.AddWithValue("release_id", ring.ReleaseId);
        cmd.Parameters.AddWithValue("stage", ring.Stage.ToString());
        cmd.Parameters.AddWithValue("status", ring.Status.ToString());
        cmd.Parameters.AddWithValue("max_concurrent_installs", ring.MaxConcurrentInstalls);
        cmd.Parameters.AddWithValue("max_bandwidth_kbps", ring.MaxBandwidthKbps);
        cmd.Parameters.AddWithValue("max_failure_percent", ring.MaxFailurePercent);
        cmd.Parameters.AddWithValue("active_count", ring.ActiveCount);
        cmd.Parameters.AddWithValue("succeeded_count", ring.SucceededCount);
        cmd.Parameters.AddWithValue("failed_count", ring.FailedCount);
        cmd.Parameters.AddWithValue("pause_reason", (object?)ring.PauseReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at_utc", ring.UpdatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadRing(reader);
    }

    public async Task<SoftwareRolloutRing?> GetRolloutRingByIdAsync(
        Guid ringId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {RingColumns} FROM software_rollout_rings WHERE ring_id = @ring_id;";
        cmd.Parameters.AddWithValue("ring_id", ringId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRing(reader) : null;
    }

    public async Task<IReadOnlyList<SoftwareRolloutRing>> ListRolloutRingsAsync(
        string? siteId = null,
        Guid? releaseId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"SELECT {RingColumns} FROM software_rollout_rings WHERE TRUE");
        if (releaseId.HasValue)
        {
            sql.Append(" AND release_id = @release_id");
            cmd.Parameters.AddWithValue("release_id", releaseId.Value);
        }

        sql.Append(" ORDER BY updated_at_utc DESC;");
        cmd.CommandText = sql.ToString();

        var list = new List<SoftwareRolloutRing>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var ring = ReadRing(reader);
            if (SoftwareCentreSerialization.IsSiteAuthorized(ring.SiteId, siteId, allowedSiteIds, allSites))
            {
                list.Add(ring);
            }
        }

        return list;
    }

    public async Task<(SoftwareCentreRequestRecord Request, bool IsIdempotentReplay)> CreateRequestAsync(
        SoftwareCentreRequestRecord request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            await using var lookupCmd = conn.CreateCommand();
            lookupCmd.CommandText = $"""
                SELECT {RequestColumns}
                FROM software_centre_requests
                WHERE requested_by_sid = @requested_by_sid
                  AND device_id = @device_id
                  AND release_id = @release_id
                  AND idempotency_key = @idempotency_key
                LIMIT 1;
                """;
            lookupCmd.Parameters.AddWithValue("requested_by_sid", request.RequestedBySid);
            lookupCmd.Parameters.AddWithValue("device_id", request.DeviceId);
            lookupCmd.Parameters.AddWithValue("release_id", request.ReleaseId);
            lookupCmd.Parameters.AddWithValue("idempotency_key", request.IdempotencyKey);

            await using var lookupReader = await lookupCmd.ExecuteReaderAsync(cancellationToken);
            if (await lookupReader.ReadAsync(cancellationToken))
            {
                return (ReadRequest(lookupReader), true);
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO software_centre_requests (
                request_id, site_id, device_id, product_id, release_id, kind, state,
                requested_by_sid, idempotency_key, maintenance_window_id, deferred_until_utc,
                linked_deployment_job_id, linked_deployment_target_id, linked_support_ticket_id,
                rollback_from_release_id, migration_notes, dependency_release_ids_json,
                reason_code, message, approved_by_sid, approved_at_utc, created_at_utc, updated_at_utc
            )
            VALUES (
                @request_id, @site_id, @device_id, @product_id, @release_id, @kind, @state,
                @requested_by_sid, @idempotency_key, @maintenance_window_id, @deferred_until_utc,
                @linked_deployment_job_id, @linked_deployment_target_id, @linked_support_ticket_id,
                @rollback_from_release_id, @migration_notes, @dependency_release_ids_json::jsonb,
                @reason_code, @message, @approved_by_sid, @approved_at_utc, @created_at_utc, @updated_at_utc
            )
            RETURNING {RequestColumns};
            """;
        BindRequestParameters(cmd, request);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (ReadRequest(reader), false);
    }

    public async Task<SoftwareCentreRequestRecord?> GetRequestByIdAsync(
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {RequestColumns} FROM software_centre_requests WHERE request_id = @request_id;";
        cmd.Parameters.AddWithValue("request_id", requestId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRequest(reader) : null;
    }

    public async Task<IReadOnlyList<SoftwareCentreRequestRecord>> ListRequestsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        string? requestedBySid = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"SELECT {RequestColumns} FROM software_centre_requests WHERE TRUE");
        if (deviceId.HasValue)
        {
            sql.Append(" AND device_id = @device_id");
            cmd.Parameters.AddWithValue("device_id", deviceId.Value);
        }

        if (!string.IsNullOrWhiteSpace(requestedBySid))
        {
            sql.Append(" AND lower(requested_by_sid) = lower(@requested_by_sid)");
            cmd.Parameters.AddWithValue("requested_by_sid", requestedBySid);
        }

        sql.Append(" ORDER BY updated_at_utc DESC, request_id ASC;");
        cmd.CommandText = sql.ToString();

        var list = new List<SoftwareCentreRequestRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadRequest(reader);
            if (SoftwareCentreSerialization.IsSiteAuthorized(item.SiteId, siteId, allowedSiteIds, allSites))
            {
                list.Add(item);
            }
        }

        return list;
    }

    public async Task<SoftwareCentreRequestRecord?> UpdateRequestAsync(
        SoftwareCentreRequestRecord request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE software_centre_requests
            SET state = @state,
                maintenance_window_id = @maintenance_window_id,
                deferred_until_utc = @deferred_until_utc,
                linked_deployment_job_id = @linked_deployment_job_id,
                linked_deployment_target_id = @linked_deployment_target_id,
                linked_support_ticket_id = @linked_support_ticket_id,
                dependency_release_ids_json = @dependency_release_ids_json::jsonb,
                reason_code = @reason_code,
                message = @message,
                approved_by_sid = @approved_by_sid,
                approved_at_utc = @approved_at_utc,
                updated_at_utc = @updated_at_utc
            WHERE request_id = @request_id
            RETURNING {RequestColumns};
            """;
        BindRequestParameters(cmd, request);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRequest(reader) : null;
    }

    public async Task AppendHistoryAsync(
        SoftwareCentreHistoryRecord entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO software_centre_history (
                entry_id, request_id, device_id, product_id, release_id,
                action, state, actor_sid, reason_code, message, occurred_at_utc
            )
            VALUES (
                @entry_id, @request_id, @device_id, @product_id, @release_id,
                @action, @state, @actor_sid, @reason_code, @message, @occurred_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("entry_id", entry.EntryId);
        cmd.Parameters.AddWithValue("request_id", (object?)entry.RequestId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("device_id", entry.DeviceId);
        cmd.Parameters.AddWithValue("product_id", entry.ProductId);
        cmd.Parameters.AddWithValue("release_id", entry.ReleaseId);
        cmd.Parameters.AddWithValue("action", entry.Action);
        cmd.Parameters.AddWithValue("state", entry.State);
        cmd.Parameters.AddWithValue("actor_sid", entry.ActorSid);
        cmd.Parameters.AddWithValue("reason_code", entry.ReasonCode);
        cmd.Parameters.AddWithValue("message", (object?)entry.Message ?? DBNull.Value);
        cmd.Parameters.AddWithValue("occurred_at_utc", entry.OccurredAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SoftwareCentreHistoryRecord>> ListHistoryAsync(
        Guid? deviceId = null,
        Guid? productId = null,
        IReadOnlySet<Guid>? scopedDeviceIds = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT entry_id, request_id, device_id, product_id, release_id,
                   action, state, actor_sid, reason_code, message, occurred_at_utc
            FROM software_centre_history
            WHERE TRUE
            """);
        if (deviceId.HasValue)
        {
            sql.Append(" AND device_id = @device_id");
            cmd.Parameters.AddWithValue("device_id", deviceId.Value);
        }

        if (productId.HasValue)
        {
            sql.Append(" AND product_id = @product_id");
            cmd.Parameters.AddWithValue("product_id", productId.Value);
        }

        sql.Append(" ORDER BY occurred_at_utc DESC, entry_id ASC LIMIT 200;");
        cmd.CommandText = sql.ToString();

        var list = new List<SoftwareCentreHistoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var entry = new SoftwareCentreHistoryRecord(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetGuid(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetFieldValue<DateTimeOffset>(10));

            if (scopedDeviceIds is null || scopedDeviceIds.Contains(entry.DeviceId))
            {
                list.Add(entry);
            }
        }

        return list;
    }

    private static void BindRequestParameters(NpgsqlCommand cmd, SoftwareCentreRequestRecord request)
    {
        cmd.Parameters.AddWithValue("request_id", request.RequestId);
        cmd.Parameters.AddWithValue("site_id", request.SiteId);
        cmd.Parameters.AddWithValue("device_id", request.DeviceId);
        cmd.Parameters.AddWithValue("product_id", request.ProductId);
        cmd.Parameters.AddWithValue("release_id", request.ReleaseId);
        cmd.Parameters.AddWithValue("kind", request.Kind.ToString());
        cmd.Parameters.AddWithValue("state", request.State.ToString());
        cmd.Parameters.AddWithValue("requested_by_sid", request.RequestedBySid);
        cmd.Parameters.AddWithValue("idempotency_key", (object?)request.IdempotencyKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("maintenance_window_id", (object?)request.MaintenanceWindowId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("deferred_until_utc", (object?)request.DeferredUntilUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("linked_deployment_job_id", (object?)request.LinkedDeploymentJobId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("linked_deployment_target_id", (object?)request.LinkedDeploymentTargetId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("linked_support_ticket_id", (object?)request.LinkedSupportTicketId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("rollback_from_release_id", (object?)request.RollbackFromReleaseId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("migration_notes", (object?)request.MigrationNotes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("dependency_release_ids_json", SoftwareCentreSerialization.SerializeGuidList(request.DependencyReleaseIds));
        cmd.Parameters.AddWithValue("reason_code", request.ReasonCode);
        cmd.Parameters.AddWithValue("message", (object?)request.Message ?? DBNull.Value);
        cmd.Parameters.AddWithValue("approved_by_sid", (object?)request.ApprovedBySid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("approved_at_utc", (object?)request.ApprovedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("created_at_utc", request.CreatedAtUtc);
        cmd.Parameters.AddWithValue("updated_at_utc", request.UpdatedAtUtc);
    }

    private static SoftwareCatalogMetadata ReadCatalog(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetFieldValue<DateTimeOffset>(7));

    private static SoftwareReleaseMetadata ReadReleaseMetadata(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6),
            reader.GetBoolean(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetFieldValue<DateTimeOffset>(11));

    private static MaintenanceWindow ReadWindow(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetBoolean(5),
            reader.GetString(6),
            reader.GetFieldValue<DateTimeOffset>(7));

    private static SoftwareRolloutRing ReadRing(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            Enum.Parse<SoftwareRolloutRingStage>(reader.GetString(4), ignoreCase: true),
            Enum.Parse<SoftwareRingStatus>(reader.GetString(5), ignoreCase: true),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetDouble(8),
            reader.GetInt32(9),
            reader.GetInt32(10),
            reader.GetInt32(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.GetFieldValue<DateTimeOffset>(13));

    private static SoftwareCentreRequestRecord ReadRequest(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetGuid(4),
            Enum.Parse<SoftwareRequestKind>(reader.GetString(5), ignoreCase: true),
            Enum.Parse<SoftwareRequestState>(reader.GetString(6), ignoreCase: true),
            reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetGuid(11),
            reader.IsDBNull(12) ? null : reader.GetGuid(12),
            reader.IsDBNull(13) ? null : reader.GetGuid(13),
            reader.IsDBNull(14) ? null : reader.GetGuid(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            SoftwareCentreSerialization.DeserializeGuidList(reader.IsDBNull(16) ? null : reader.GetString(16)),
            reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19),
            reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20),
            reader.GetFieldValue<DateTimeOffset>(21),
            reader.GetFieldValue<DateTimeOffset>(22));
}
