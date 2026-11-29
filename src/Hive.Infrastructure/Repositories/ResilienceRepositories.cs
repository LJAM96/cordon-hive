using System.Text;
using Hive.Contracts;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public sealed record ResilientBatchIngestResult(
    int AcceptedCount,
    int DuplicateCount,
    IReadOnlyList<Guid> AcknowledgedEventIds);

public interface IResilienceRepository
{
    Task<ResilientBatchIngestResult> IngestEventsAsync(
        Guid deviceId,
        IReadOnlyList<ResilientEventEnvelopeDto> events,
        LocalQueueHealthDto? queueHealth,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, LocalQueueHealthDto>> ListDeviceQueueHealthAsync(
        CancellationToken cancellationToken = default);

    Task<long> GetDeduplicatedEventsTotalAsync(
        CancellationToken cancellationToken = default);
}

public interface IPeerCacheRepository
{
    Task<CacheHostDto> ApproveHostAsync(
        CacheHostDto host,
        CancellationToken cancellationToken = default);

    Task<CacheHostDto?> GetHostAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CacheHostDto>> ListHostsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<(CacheHostDto? Host, int RevokedGrantCount)> WithdrawHostAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<(CacheHostDto? Host, int RevokedGrantCount)> QuarantineHostAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<CacheAdvertisementDto> UpsertAdvertisementAsync(
        CacheAdvertisementDto advertisement,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CacheAdvertisementDto>> FindActiveAdvertisementsAsync(
        string siteId,
        Guid packageId,
        string packageSha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task CreateGrantAsync(
        PackageTransferGrantDto grant,
        CancellationToken cancellationToken = default);

    Task<(PackageTransferGrantDto? Grant, bool IsRevoked, string? RevokedReason)> GetGrantAsync(
        Guid grantId,
        CancellationToken cancellationToken = default);

    Task<bool> TryConsumeGrantNonceAsync(
        string nonce,
        CancellationToken cancellationToken = default);

    Task<int> RevokeAllActiveGrantsAsync(
        string reason,
        DateTimeOffset revokedAtUtc,
        CancellationToken cancellationToken = default);

    Task RecordTransferEventAsync(
        TransferEventDto transferEvent,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TransferEventDto>> ListTransferEventsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        int limit = 100,
        CancellationToken cancellationToken = default);

    Task<PeerCacheStatusDto> GetStatusAsync(
        bool enabled,
        bool killSwitchActive,
        string? killSwitchReason,
        DateTimeOffset? killSwitchUpdatedUtc,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);
}

public sealed class InMemoryResilienceRepository : IResilienceRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryResilienceRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<ResilientBatchIngestResult> IngestEventsAsync(
        Guid deviceId,
        IReadOnlyList<ResilientEventEnvelopeDto> events,
        LocalQueueHealthDto? queueHealth,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);

        var acknowledged = new List<Guid>(events.Count);
        var accepted = 0;
        var duplicates = 0;

        lock (_store.SyncRoot)
        {
            foreach (var ev in events)
            {
                var seqKey = $"{deviceId:D}:{ev.BootId:D}:{ev.SequenceNumber}";
                if (_store.ResilientIngestedEvents.ContainsKey(ev.EventId) ||
                    _store.ResilientEventSequenceKeys.Contains(seqKey))
                {
                    duplicates++;
                    _store.DeduplicatedEventsTotal++;
                    acknowledged.Add(ev.EventId);
                    continue;
                }

                var stored = ev with { ReceivedAtUtc = receivedAtUtc };
                _store.ResilientIngestedEvents[ev.EventId] = stored;
                _store.ResilientEventSequenceKeys.Add(seqKey);
                acknowledged.Add(ev.EventId);
                accepted++;
            }

            if (queueHealth is not null)
            {
                _store.DeviceResilienceStatuses[deviceId] = queueHealth;
            }
        }

        return Task.FromResult(new ResilientBatchIngestResult(accepted, duplicates, acknowledged));
    }

    public Task<IReadOnlyDictionary<Guid, LocalQueueHealthDto>> ListDeviceQueueHealthAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyDictionary<Guid, LocalQueueHealthDto> copy =
                new Dictionary<Guid, LocalQueueHealthDto>(_store.DeviceResilienceStatuses);
            return Task.FromResult(copy);
        }
    }

    public Task<long> GetDeduplicatedEventsTotalAsync(CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult(_store.DeduplicatedEventsTotal);
        }
    }
}

public sealed class PostgresResilienceRepository : IResilienceRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresResilienceRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<ResilientBatchIngestResult> IngestEventsAsync(
        Guid deviceId,
        IReadOnlyList<ResilientEventEnvelopeDto> events,
        LocalQueueHealthDto? queueHealth,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var acknowledged = new List<Guid>(events.Count);
        var accepted = 0;
        var duplicates = 0;

        foreach (var ev in events)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO resilient_ingested_events (
                    event_id, device_id, boot_id, sequence_number, item_type,
                    source, schema_version, is_critical, occurred_at_utc, received_at_utc, payload_json
                )
                VALUES (
                    @event_id, @device_id, @boot_id, @sequence_number, @item_type,
                    @source, @schema_version, @is_critical, @occurred_at_utc, @received_at_utc, @payload_json::jsonb
                )
                ON CONFLICT DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("event_id", ev.EventId);
            cmd.Parameters.AddWithValue("device_id", deviceId);
            cmd.Parameters.AddWithValue("boot_id", ev.BootId);
            cmd.Parameters.AddWithValue("sequence_number", ev.SequenceNumber);
            cmd.Parameters.AddWithValue("item_type", ev.ItemType);
            cmd.Parameters.AddWithValue("source", ev.Source);
            cmd.Parameters.AddWithValue("schema_version", ev.SchemaVersion);
            cmd.Parameters.AddWithValue("is_critical", ev.IsCritical);
            cmd.Parameters.AddWithValue("occurred_at_utc", ev.OccurredAtUtc);
            cmd.Parameters.AddWithValue("received_at_utc", receivedAtUtc);
            cmd.Parameters.AddWithValue("payload_json", ev.PayloadJson);

            var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
            if (rows > 0)
            {
                accepted++;
            }
            else
            {
                duplicates++;
            }

            acknowledged.Add(ev.EventId);
        }

        if (queueHealth is not null)
        {
            await using var healthCmd = conn.CreateCommand();
            healthCmd.Transaction = tx;
            healthCmd.CommandText = """
                INSERT INTO device_resilience_status (
                    device_id, total_pending_count, critical_pending_count, routine_pending_count,
                    total_pending_bytes, max_queue_bytes, dropped_routine_count, dropped_expired_count,
                    coalesced_count, critical_persistence_degraded, degraded_reason,
                    last_successful_sync_utc, oldest_pending_occurred_utc, captured_at_utc, updated_at_utc
                )
                VALUES (
                    @device_id, @total_pending_count, @critical_pending_count, @routine_pending_count,
                    @total_pending_bytes, @max_queue_bytes, @dropped_routine_count, @dropped_expired_count,
                    @coalesced_count, @critical_persistence_degraded, @degraded_reason,
                    @last_successful_sync_utc, @oldest_pending_occurred_utc, @captured_at_utc, @updated_at_utc
                )
                ON CONFLICT (device_id) DO UPDATE SET
                    total_pending_count = excluded.total_pending_count,
                    critical_pending_count = excluded.critical_pending_count,
                    routine_pending_count = excluded.routine_pending_count,
                    total_pending_bytes = excluded.total_pending_bytes,
                    max_queue_bytes = excluded.max_queue_bytes,
                    dropped_routine_count = excluded.dropped_routine_count,
                    dropped_expired_count = excluded.dropped_expired_count,
                    coalesced_count = excluded.coalesced_count,
                    critical_persistence_degraded = excluded.critical_persistence_degraded,
                    degraded_reason = excluded.degraded_reason,
                    last_successful_sync_utc = excluded.last_successful_sync_utc,
                    oldest_pending_occurred_utc = excluded.oldest_pending_occurred_utc,
                    captured_at_utc = excluded.captured_at_utc,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            healthCmd.Parameters.AddWithValue("device_id", deviceId);
            healthCmd.Parameters.AddWithValue("total_pending_count", queueHealth.TotalPendingCount);
            healthCmd.Parameters.AddWithValue("critical_pending_count", queueHealth.CriticalPendingCount);
            healthCmd.Parameters.AddWithValue("routine_pending_count", queueHealth.RoutinePendingCount);
            healthCmd.Parameters.AddWithValue("total_pending_bytes", queueHealth.TotalPendingBytes);
            healthCmd.Parameters.AddWithValue("max_queue_bytes", queueHealth.MaxQueueBytes);
            healthCmd.Parameters.AddWithValue("dropped_routine_count", queueHealth.DroppedRoutineCount);
            healthCmd.Parameters.AddWithValue("dropped_expired_count", queueHealth.DroppedExpiredCount);
            healthCmd.Parameters.AddWithValue("coalesced_count", queueHealth.CoalescedCount);
            healthCmd.Parameters.AddWithValue("critical_persistence_degraded", queueHealth.CriticalPersistenceDegraded);
            healthCmd.Parameters.AddWithValue("degraded_reason", (object?)queueHealth.DegradedReason ?? DBNull.Value);
            healthCmd.Parameters.AddWithValue("last_successful_sync_utc", (object?)queueHealth.LastSuccessfulSyncUtc ?? DBNull.Value);
            healthCmd.Parameters.AddWithValue("oldest_pending_occurred_utc", (object?)queueHealth.OldestPendingOccurredUtc ?? DBNull.Value);
            healthCmd.Parameters.AddWithValue("captured_at_utc", queueHealth.CapturedAtUtc);
            healthCmd.Parameters.AddWithValue("updated_at_utc", receivedAtUtc);
            await healthCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return new ResilientBatchIngestResult(accepted, duplicates, acknowledged);
    }

    public async Task<IReadOnlyDictionary<Guid, LocalQueueHealthDto>> ListDeviceQueueHealthAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT device_id, total_pending_count, critical_pending_count, routine_pending_count,
                   total_pending_bytes, max_queue_bytes, dropped_routine_count, dropped_expired_count,
                   coalesced_count, critical_persistence_degraded, degraded_reason,
                   last_successful_sync_utc, oldest_pending_occurred_utc, captured_at_utc
            FROM device_resilience_status;
            """;

        var map = new Dictionary<Guid, LocalQueueHealthDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var deviceId = reader.GetGuid(0);
            map[deviceId] = new LocalQueueHealthDto(
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetBoolean(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
                reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
                reader.GetFieldValue<DateTimeOffset>(13));
        }

        return map;
    }

    public Task<long> GetDeduplicatedEventsTotalAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0L);
}

public sealed class InMemoryPeerCacheRepository : IPeerCacheRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryPeerCacheRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<CacheHostDto> ApproveHostAsync(CacheHostDto host, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_store.SyncRoot)
        {
            _store.CacheHosts[host.DeviceId] = host;
            return Task.FromResult(host);
        }
    }

    public Task<CacheHostDto?> GetHostAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.CacheHosts.TryGetValue(deviceId, out var host);
            return Task.FromResult(host);
        }
    }

    public Task<IReadOnlyList<CacheHostDto>> ListHostsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<CacheHostDto> query = _store.CacheHosts.Values;
            if (!string.IsNullOrWhiteSpace(siteId))
            {
                query = query.Where(h => string.Equals(h.SiteId, siteId, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(h => allowedSiteIds.Contains(h.SiteId));
            }

            IReadOnlyList<CacheHostDto> result = query
                .OrderBy(h => h.SiteId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return Task.FromResult(result);
        }
    }

    public Task<(CacheHostDto? Host, int RevokedGrantCount)> WithdrawHostAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.CacheHosts.TryGetValue(deviceId, out var existing))
            {
                return Task.FromResult<(CacheHostDto?, int)>((null, 0));
            }

            var updated = existing with
            {
                Status = "Withdrawn",
                UpdatedAtUtc = updatedAtUtc
            };
            _store.CacheHosts[deviceId] = updated;

            foreach (var adId in _store.CacheAdvertisements.Where(kv => kv.Value.SourceDeviceId == deviceId).Select(kv => kv.Key).ToArray())
            {
                _store.CacheAdvertisements[adId] = _store.CacheAdvertisements[adId] with { IsActive = false };
            }

            var revoked = RevokeSourceGrantsLocked(deviceId, reason, updatedAtUtc);
            return Task.FromResult<(CacheHostDto?, int)>((updated, revoked));
        }
    }

    public Task<(CacheHostDto? Host, int RevokedGrantCount)> QuarantineHostAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.CacheHosts.TryGetValue(deviceId, out var existing))
            {
                return Task.FromResult<(CacheHostDto?, int)>((null, 0));
            }

            var updated = existing with
            {
                IsQuarantined = true,
                QuarantineReason = reason,
                QuarantinedAtUtc = updatedAtUtc,
                UpdatedAtUtc = updatedAtUtc
            };
            _store.CacheHosts[deviceId] = updated;

            foreach (var adId in _store.CacheAdvertisements.Where(kv => kv.Value.SourceDeviceId == deviceId).Select(kv => kv.Key).ToArray())
            {
                _store.CacheAdvertisements[adId] = _store.CacheAdvertisements[adId] with { IsActive = false };
            }

            var revoked = RevokeSourceGrantsLocked(deviceId, reason, updatedAtUtc);
            return Task.FromResult<(CacheHostDto?, int)>((updated, revoked));
        }
    }

    public Task<CacheAdvertisementDto> UpsertAdvertisementAsync(
        CacheAdvertisementDto advertisement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(advertisement);
        lock (_store.SyncRoot)
        {
            var existingId = _store.CacheAdvertisements.Values
                .Where(a => a.SourceDeviceId == advertisement.SourceDeviceId &&
                            string.Equals(a.PackageSha256, advertisement.PackageSha256, StringComparison.OrdinalIgnoreCase))
                .Select(a => (Guid?)a.AdvertisementId)
                .FirstOrDefault();

            var stored = existingId is Guid id
                ? advertisement with { AdvertisementId = id }
                : advertisement;

            _store.CacheAdvertisements[stored.AdvertisementId] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<IReadOnlyList<CacheAdvertisementDto>> FindActiveAdvertisementsAsync(
        string siteId,
        Guid packageId,
        string packageSha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<CacheAdvertisementDto> matches = _store.CacheAdvertisements.Values
                .Where(a => a.IsActive &&
                            a.ExpiresAtUtc > nowUtc &&
                            string.Equals(a.SiteId, siteId, StringComparison.OrdinalIgnoreCase) &&
                            a.PackageId == packageId &&
                            string.Equals(a.PackageSha256, packageSha256, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.AdvertisedAtUtc)
                .ToArray();
            return Task.FromResult(matches);
        }
    }

    public Task CreateGrantAsync(PackageTransferGrantDto grant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_store.SyncRoot)
        {
            _store.TransferGrants[grant.GrantId] = grant;
            return Task.CompletedTask;
        }
    }

    public Task<(PackageTransferGrantDto? Grant, bool IsRevoked, string? RevokedReason)> GetGrantAsync(
        Guid grantId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.TransferGrants.TryGetValue(grantId, out var grant);
            var isRevoked = _store.RevokedTransferGrants.TryGetValue(grantId, out var rev);
            return Task.FromResult((grant, isRevoked, isRevoked ? rev.Reason : null));
        }
    }

    public Task<bool> TryConsumeGrantNonceAsync(string nonce, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(nonce))
        {
            return Task.FromResult(false);
        }

        lock (_store.SyncRoot)
        {
            return Task.FromResult(_store.ConsumedGrantNonces.Add(nonce.Trim()));
        }
    }

    public Task<int> RevokeAllActiveGrantsAsync(
        string reason,
        DateTimeOffset revokedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var count = 0;
            foreach (var grant in _store.TransferGrants.Values)
            {
                if (grant.ExpiresAtUtc > revokedAtUtc &&
                    !_store.RevokedTransferGrants.ContainsKey(grant.GrantId))
                {
                    _store.RevokedTransferGrants[grant.GrantId] = (reason, revokedAtUtc);
                    count++;
                }
            }

            return Task.FromResult(count);
        }
    }

    public Task RecordTransferEventAsync(TransferEventDto transferEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transferEvent);
        lock (_store.SyncRoot)
        {
            _store.TransferEvents.Add(transferEvent);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<TransferEventDto>> ListTransferEventsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        lock (_store.SyncRoot)
        {
            IEnumerable<TransferEventDto> query = _store.TransferEvents;
            if (!string.IsNullOrWhiteSpace(siteId))
            {
                query = query.Where(e => string.Equals(e.SiteId, siteId, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(e => allowedSiteIds.Contains(e.SiteId));
            }

            IReadOnlyList<TransferEventDto> result = query
                .OrderByDescending(e => e.OccurredAtUtc)
                .Take(safeLimit)
                .ToArray();
            return Task.FromResult(result);
        }
    }

    public Task<PeerCacheStatusDto> GetStatusAsync(
        bool enabled,
        bool killSwitchActive,
        string? killSwitchReason,
        DateTimeOffset? killSwitchUpdatedUtc,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var hosts = _store.CacheHosts.Values.ToArray();
            var approvedCount = hosts.Length;
            var activeCount = hosts.Count(h => !h.IsQuarantined && string.Equals(h.Status, "Active", StringComparison.OrdinalIgnoreCase));
            var quarantinedCount = hosts.Count(h => h.IsQuarantined);
            var activeAds = _store.CacheAdvertisements.Values.Count(a => a.IsActive && a.ExpiresAtUtc > nowUtc);
            var activeGrants = _store.TransferGrants.Values.Count(g => g.ExpiresAtUtc > nowUtc && !_store.RevokedTransferGrants.ContainsKey(g.GrantId));
            var peerBytes = _store.TransferEvents.Where(e => !e.UsedCentralFallback && string.Equals(e.Outcome, "Completed", StringComparison.OrdinalIgnoreCase)).Sum(e => e.BytesTransferred);
            var centralFallbacks = _store.TransferEvents.LongCount(e => e.UsedCentralFallback);
            var corruptEvents = _store.TransferEvents.LongCount(e => string.Equals(e.Outcome, "CorruptHash", StringComparison.OrdinalIgnoreCase));

            return Task.FromResult(new PeerCacheStatusDto(
                enabled,
                killSwitchActive,
                killSwitchReason,
                killSwitchUpdatedUtc,
                approvedCount,
                activeCount,
                quarantinedCount,
                activeAds,
                activeGrants,
                peerBytes,
                centralFallbacks,
                corruptEvents));
        }
    }

    private int RevokeSourceGrantsLocked(Guid sourceDeviceId, string reason, DateTimeOffset revokedAtUtc)
    {
        var count = 0;
        foreach (var grant in _store.TransferGrants.Values.Where(g => g.SourceDeviceId == sourceDeviceId))
        {
            if (grant.ExpiresAtUtc > revokedAtUtc &&
                !_store.RevokedTransferGrants.ContainsKey(grant.GrantId))
            {
                _store.RevokedTransferGrants[grant.GrantId] = (reason, revokedAtUtc);
                count++;
            }
        }

        return count;
    }
}

public sealed class PostgresPeerCacheRepository : IPeerCacheRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresPeerCacheRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<CacheHostDto> ApproveHostAsync(CacheHostDto host, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO cache_hosts (
                device_id, hostname, site_id, security_zone, endpoint_uri, listen_interface,
                max_cache_bytes, max_bandwidth_mbps, redistribution_licence_ref,
                approved_by_user_sid, approved_at_utc, status, is_quarantined,
                quarantine_reason, quarantined_at_utc, updated_at_utc
            )
            VALUES (
                @device_id, @hostname, @site_id, @security_zone, @endpoint_uri, @listen_interface,
                @max_cache_bytes, @max_bandwidth_mbps, @redistribution_licence_ref,
                @approved_by_user_sid, @approved_at_utc, @status, @is_quarantined,
                @quarantine_reason, @quarantined_at_utc, @updated_at_utc
            )
            ON CONFLICT (device_id) DO UPDATE SET
                hostname = excluded.hostname,
                site_id = excluded.site_id,
                security_zone = excluded.security_zone,
                endpoint_uri = excluded.endpoint_uri,
                listen_interface = excluded.listen_interface,
                max_cache_bytes = excluded.max_cache_bytes,
                max_bandwidth_mbps = excluded.max_bandwidth_mbps,
                redistribution_licence_ref = excluded.redistribution_licence_ref,
                approved_by_user_sid = excluded.approved_by_user_sid,
                approved_at_utc = excluded.approved_at_utc,
                status = excluded.status,
                is_quarantined = FALSE,
                quarantine_reason = NULL,
                quarantined_at_utc = NULL,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("device_id", host.DeviceId);
        cmd.Parameters.AddWithValue("hostname", host.Hostname);
        cmd.Parameters.AddWithValue("site_id", host.SiteId);
        cmd.Parameters.AddWithValue("security_zone", host.SecurityZone);
        cmd.Parameters.AddWithValue("endpoint_uri", host.EndpointUri);
        cmd.Parameters.AddWithValue("listen_interface", host.ListenInterface);
        cmd.Parameters.AddWithValue("max_cache_bytes", host.MaxCacheBytes);
        cmd.Parameters.AddWithValue("max_bandwidth_mbps", host.MaxBandwidthMbps);
        cmd.Parameters.AddWithValue("redistribution_licence_ref", host.RedistributionLicenceRef);
        cmd.Parameters.AddWithValue("approved_by_user_sid", host.ApprovedByUserSid);
        cmd.Parameters.AddWithValue("approved_at_utc", host.ApprovedAtUtc);
        cmd.Parameters.AddWithValue("status", host.Status);
        cmd.Parameters.AddWithValue("is_quarantined", host.IsQuarantined);
        cmd.Parameters.AddWithValue("quarantine_reason", (object?)host.QuarantineReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("quarantined_at_utc", (object?)host.QuarantinedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at_utc", host.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return host;
    }

    public async Task<CacheHostDto?> GetHostAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT device_id, hostname, site_id, security_zone, endpoint_uri, listen_interface,
                   max_cache_bytes, max_bandwidth_mbps, redistribution_licence_ref,
                   approved_by_user_sid, approved_at_utc, status, is_quarantined,
                   quarantine_reason, quarantined_at_utc, updated_at_utc
            FROM cache_hosts
            WHERE device_id = @device_id;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadHost(reader) : null;
    }

    public async Task<IReadOnlyList<CacheHostDto>> ListHostsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT device_id, hostname, site_id, security_zone, endpoint_uri, listen_interface,
                   max_cache_bytes, max_bandwidth_mbps, redistribution_licence_ref,
                   approved_by_user_sid, approved_at_utc, status, is_quarantined,
                   quarantine_reason, quarantined_at_utc, updated_at_utc
            FROM cache_hosts
            WHERE 1 = 1
            """);

        if (!string.IsNullOrWhiteSpace(siteId))
        {
            sql.Append(" AND LOWER(site_id) = LOWER(@site_id)");
            cmd.Parameters.AddWithValue("site_id", siteId.Trim());
        }

        if (!allSites && allowedSiteIds is not null)
        {
            sql.Append(" AND site_id = ANY(@allowed_sites)");
            cmd.Parameters.AddWithValue("allowed_sites", allowedSiteIds.ToArray());
        }

        sql.Append(" ORDER BY site_id ASC, hostname ASC;");
        cmd.CommandText = sql.ToString();

        var list = new List<CacheHostDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadHost(reader));
        }

        return list;
    }

    public async Task<(CacheHostDto? Host, int RevokedGrantCount)> WithdrawHostAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE cache_hosts
                SET status = 'Withdrawn', updated_at_utc = @updated_at_utc
                WHERE device_id = @device_id;
                """;
            updateCmd.Parameters.AddWithValue("device_id", deviceId);
            updateCmd.Parameters.AddWithValue("updated_at_utc", updatedAtUtc);
            var affected = await updateCmd.ExecuteNonQueryAsync(cancellationToken);
            if (affected == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return (null, 0);
            }
        }

        await using (var adCmd = conn.CreateCommand())
        {
            adCmd.Transaction = tx;
            adCmd.CommandText = "UPDATE cache_advertisements SET is_active = FALSE WHERE source_device_id = @device_id;";
            adCmd.Parameters.AddWithValue("device_id", deviceId);
            await adCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        int revoked;
        await using (var grantCmd = conn.CreateCommand())
        {
            grantCmd.Transaction = tx;
            grantCmd.CommandText = """
                UPDATE transfer_grants
                SET is_revoked = TRUE, revoked_reason = @reason, revoked_at_utc = @revoked_at_utc
                WHERE source_device_id = @device_id AND is_revoked = FALSE AND expires_at_utc > @revoked_at_utc;
                """;
            grantCmd.Parameters.AddWithValue("device_id", deviceId);
            grantCmd.Parameters.AddWithValue("reason", reason);
            grantCmd.Parameters.AddWithValue("revoked_at_utc", updatedAtUtc);
            revoked = await grantCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        var host = await GetHostAsync(deviceId, cancellationToken);
        return (host, revoked);
    }

    public async Task<(CacheHostDto? Host, int RevokedGrantCount)> QuarantineHostAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE cache_hosts
                SET is_quarantined = TRUE,
                    quarantine_reason = @reason,
                    quarantined_at_utc = @updated_at_utc,
                    updated_at_utc = @updated_at_utc
                WHERE device_id = @device_id;
                """;
            updateCmd.Parameters.AddWithValue("device_id", deviceId);
            updateCmd.Parameters.AddWithValue("reason", reason);
            updateCmd.Parameters.AddWithValue("updated_at_utc", updatedAtUtc);
            var affected = await updateCmd.ExecuteNonQueryAsync(cancellationToken);
            if (affected == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return (null, 0);
            }
        }

        await using (var adCmd = conn.CreateCommand())
        {
            adCmd.Transaction = tx;
            adCmd.CommandText = "UPDATE cache_advertisements SET is_active = FALSE WHERE source_device_id = @device_id;";
            adCmd.Parameters.AddWithValue("device_id", deviceId);
            await adCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        int revoked;
        await using (var grantCmd = conn.CreateCommand())
        {
            grantCmd.Transaction = tx;
            grantCmd.CommandText = """
                UPDATE transfer_grants
                SET is_revoked = TRUE, revoked_reason = @reason, revoked_at_utc = @revoked_at_utc
                WHERE source_device_id = @device_id AND is_revoked = FALSE AND expires_at_utc > @revoked_at_utc;
                """;
            grantCmd.Parameters.AddWithValue("device_id", deviceId);
            grantCmd.Parameters.AddWithValue("reason", reason);
            grantCmd.Parameters.AddWithValue("revoked_at_utc", updatedAtUtc);
            revoked = await grantCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        var host = await GetHostAsync(deviceId, cancellationToken);
        return (host, revoked);
    }

    public async Task<CacheAdvertisementDto> UpsertAdvertisementAsync(
        CacheAdvertisementDto advertisement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(advertisement);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO cache_advertisements (
                advertisement_id, source_device_id, site_id, package_id, package_sha256,
                verified_bytes, chunk_size_bytes, advertised_at_utc, expires_at_utc, is_active
            )
            VALUES (
                @advertisement_id, @source_device_id, @site_id, @package_id, @package_sha256,
                @verified_bytes, @chunk_size_bytes, @advertised_at_utc, @expires_at_utc, @is_active
            )
            ON CONFLICT (source_device_id, package_sha256) DO UPDATE SET
                package_id = excluded.package_id,
                verified_bytes = excluded.verified_bytes,
                chunk_size_bytes = excluded.chunk_size_bytes,
                advertised_at_utc = excluded.advertised_at_utc,
                expires_at_utc = excluded.expires_at_utc,
                is_active = excluded.is_active
            RETURNING advertisement_id;
            """;
        cmd.Parameters.AddWithValue("advertisement_id", advertisement.AdvertisementId);
        cmd.Parameters.AddWithValue("source_device_id", advertisement.SourceDeviceId);
        cmd.Parameters.AddWithValue("site_id", advertisement.SiteId);
        cmd.Parameters.AddWithValue("package_id", advertisement.PackageId);
        cmd.Parameters.AddWithValue("package_sha256", advertisement.PackageSha256);
        cmd.Parameters.AddWithValue("verified_bytes", advertisement.VerifiedBytes);
        cmd.Parameters.AddWithValue("chunk_size_bytes", (object?)advertisement.ChunkSizeBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("advertised_at_utc", advertisement.AdvertisedAtUtc);
        cmd.Parameters.AddWithValue("expires_at_utc", advertisement.ExpiresAtUtc);
        cmd.Parameters.AddWithValue("is_active", advertisement.IsActive);

        var id = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        return advertisement with { AdvertisementId = id };
    }

    public async Task<IReadOnlyList<CacheAdvertisementDto>> FindActiveAdvertisementsAsync(
        string siteId,
        Guid packageId,
        string packageSha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT advertisement_id, source_device_id, site_id, package_id, package_sha256,
                   verified_bytes, chunk_size_bytes, advertised_at_utc, expires_at_utc, is_active
            FROM cache_advertisements
            WHERE is_active = TRUE
              AND expires_at_utc > @now_utc
              AND LOWER(site_id) = LOWER(@site_id)
              AND package_id = @package_id
              AND LOWER(package_sha256) = LOWER(@package_sha256)
            ORDER BY advertised_at_utc DESC;
            """;
        cmd.Parameters.AddWithValue("now_utc", nowUtc);
        cmd.Parameters.AddWithValue("site_id", siteId);
        cmd.Parameters.AddWithValue("package_id", packageId);
        cmd.Parameters.AddWithValue("package_sha256", packageSha256);

        var list = new List<CacheAdvertisementDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new CacheAdvertisementDto(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.GetFieldValue<DateTimeOffset>(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                reader.GetBoolean(9)));
        }

        return list;
    }

    public async Task CreateGrantAsync(PackageTransferGrantDto grant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO transfer_grants (
                grant_id, source_device_id, source_endpoint_uri, source_certificate_thumbprint,
                receiver_device_id, site_id, security_zone, package_id, package_sha256,
                max_bytes, nonce, policy_revision, issued_at_utc, expires_at_utc, signature_base64, key_id
            )
            VALUES (
                @grant_id, @source_device_id, @source_endpoint_uri, @source_certificate_thumbprint,
                @receiver_device_id, @site_id, @security_zone, @package_id, @package_sha256,
                @max_bytes, @nonce, @policy_revision, @issued_at_utc, @expires_at_utc, @signature_base64, @key_id
            );
            """;
        cmd.Parameters.AddWithValue("grant_id", grant.GrantId);
        cmd.Parameters.AddWithValue("source_device_id", grant.SourceDeviceId);
        cmd.Parameters.AddWithValue("source_endpoint_uri", grant.SourceEndpointUri);
        cmd.Parameters.AddWithValue("source_certificate_thumbprint", grant.SourceCertificateThumbprint);
        cmd.Parameters.AddWithValue("receiver_device_id", grant.ReceiverDeviceId);
        cmd.Parameters.AddWithValue("site_id", grant.SiteId);
        cmd.Parameters.AddWithValue("security_zone", grant.SecurityZone);
        cmd.Parameters.AddWithValue("package_id", grant.PackageId);
        cmd.Parameters.AddWithValue("package_sha256", grant.PackageSha256);
        cmd.Parameters.AddWithValue("max_bytes", grant.MaxBytes);
        cmd.Parameters.AddWithValue("nonce", grant.Nonce);
        cmd.Parameters.AddWithValue("policy_revision", grant.PolicyRevision);
        cmd.Parameters.AddWithValue("issued_at_utc", grant.IssuedAtUtc);
        cmd.Parameters.AddWithValue("expires_at_utc", grant.ExpiresAtUtc);
        cmd.Parameters.AddWithValue("signature_base64", grant.SignatureBase64);
        cmd.Parameters.AddWithValue("key_id", grant.KeyId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(PackageTransferGrantDto? Grant, bool IsRevoked, string? RevokedReason)> GetGrantAsync(
        Guid grantId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT grant_id, source_device_id, source_endpoint_uri, source_certificate_thumbprint,
                   receiver_device_id, site_id, security_zone, package_id, package_sha256,
                   max_bytes, nonce, policy_revision, issued_at_utc, expires_at_utc,
                   signature_base64, key_id, is_revoked, revoked_reason
            FROM transfer_grants
            WHERE grant_id = @grant_id;
            """;
        cmd.Parameters.AddWithValue("grant_id", grantId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (null, false, null);
        }

        var grant = new PackageTransferGrantDto(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetGuid(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetGuid(7),
            reader.GetString(8),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetInt64(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            reader.GetFieldValue<DateTimeOffset>(13),
            reader.GetString(14),
            reader.GetString(15));
        var isRevoked = reader.GetBoolean(16);
        var revokedReason = reader.IsDBNull(17) ? null : reader.GetString(17);
        return (grant, isRevoked, revokedReason);
    }

    public Task<bool> TryConsumeGrantNonceAsync(string nonce, CancellationToken cancellationToken = default) =>
        Task.FromResult(!string.IsNullOrWhiteSpace(nonce));

    public async Task<int> RevokeAllActiveGrantsAsync(
        string reason,
        DateTimeOffset revokedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE transfer_grants
            SET is_revoked = TRUE, revoked_reason = @reason, revoked_at_utc = @revoked_at_utc
            WHERE is_revoked = FALSE AND expires_at_utc > @revoked_at_utc;
            """;
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("revoked_at_utc", revokedAtUtc);
        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordTransferEventAsync(TransferEventDto transferEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transferEvent);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO transfer_events (
                event_id, grant_id, source_device_id, receiver_device_id, site_id,
                package_id, package_sha256, bytes_transferred, duration_ms,
                used_central_fallback, outcome, reason_code, correlation_id, occurred_at_utc
            )
            VALUES (
                @event_id, @grant_id, @source_device_id, @receiver_device_id, @site_id,
                @package_id, @package_sha256, @bytes_transferred, @duration_ms,
                @used_central_fallback, @outcome, @reason_code, @correlation_id, @occurred_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("event_id", transferEvent.EventId);
        cmd.Parameters.AddWithValue("grant_id", transferEvent.GrantId);
        cmd.Parameters.AddWithValue("source_device_id", transferEvent.SourceDeviceId);
        cmd.Parameters.AddWithValue("receiver_device_id", transferEvent.ReceiverDeviceId);
        cmd.Parameters.AddWithValue("site_id", transferEvent.SiteId);
        cmd.Parameters.AddWithValue("package_id", transferEvent.PackageId);
        cmd.Parameters.AddWithValue("package_sha256", transferEvent.PackageSha256);
        cmd.Parameters.AddWithValue("bytes_transferred", transferEvent.BytesTransferred);
        cmd.Parameters.AddWithValue("duration_ms", transferEvent.DurationMs);
        cmd.Parameters.AddWithValue("used_central_fallback", transferEvent.UsedCentralFallback);
        cmd.Parameters.AddWithValue("outcome", transferEvent.Outcome);
        cmd.Parameters.AddWithValue("reason_code", (object?)transferEvent.ReasonCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("correlation_id", transferEvent.CorrelationId);
        cmd.Parameters.AddWithValue("occurred_at_utc", transferEvent.OccurredAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TransferEventDto>> ListTransferEventsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT event_id, grant_id, source_device_id, receiver_device_id, site_id,
                   package_id, package_sha256, bytes_transferred, duration_ms,
                   used_central_fallback, outcome, reason_code, correlation_id, occurred_at_utc
            FROM transfer_events
            WHERE 1 = 1
            """);

        if (!string.IsNullOrWhiteSpace(siteId))
        {
            sql.Append(" AND LOWER(site_id) = LOWER(@site_id)");
            cmd.Parameters.AddWithValue("site_id", siteId.Trim());
        }

        if (!allSites && allowedSiteIds is not null)
        {
            sql.Append(" AND site_id = ANY(@allowed_sites)");
            cmd.Parameters.AddWithValue("allowed_sites", allowedSiteIds.ToArray());
        }

        sql.Append(" ORDER BY occurred_at_utc DESC LIMIT @limit;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("limit", safeLimit);

        var list = new List<TransferEventDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new TransferEventDto(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.GetGuid(5),
                reader.GetString(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetBoolean(9),
                reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetString(12),
                reader.GetFieldValue<DateTimeOffset>(13)));
        }

        return list;
    }

    public async Task<PeerCacheStatusDto> GetStatusAsync(
        bool enabled,
        bool killSwitchActive,
        string? killSwitchReason,
        DateTimeOffset? killSwitchUpdatedUtc,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM cache_hosts),
                (SELECT COUNT(*) FROM cache_hosts WHERE is_quarantined = FALSE AND status = 'Active'),
                (SELECT COUNT(*) FROM cache_hosts WHERE is_quarantined = TRUE),
                (SELECT COUNT(*) FROM cache_advertisements WHERE is_active = TRUE AND expires_at_utc > @now_utc),
                (SELECT COUNT(*) FROM transfer_grants WHERE is_revoked = FALSE AND expires_at_utc > @now_utc),
                (SELECT COALESCE(SUM(bytes_transferred), 0) FROM transfer_events WHERE used_central_fallback = FALSE AND outcome = 'Completed'),
                (SELECT COUNT(*) FROM transfer_events WHERE used_central_fallback = TRUE),
                (SELECT COUNT(*) FROM transfer_events WHERE outcome = 'CorruptHash');
            """;
        cmd.Parameters.AddWithValue("now_utc", nowUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new PeerCacheStatusDto(
            enabled,
            killSwitchActive,
            killSwitchReason,
            killSwitchUpdatedUtc,
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7));
    }

    private static CacheHostDto ReadHost(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6),
            reader.GetInt32(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetString(11),
            reader.GetBoolean(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            reader.GetFieldValue<DateTimeOffset>(15));
}
