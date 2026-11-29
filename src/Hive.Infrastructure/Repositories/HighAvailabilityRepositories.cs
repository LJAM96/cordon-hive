using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Resilience;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public sealed record ClusterFencingStateRecord(
    string PrimaryNodeId,
    string ClusterState,
    long FencingEpoch,
    bool DeploymentsPaused,
    string? DeploymentsPauseReason,
    DateTimeOffset? DeploymentsPausedAtUtc,
    string? DeploymentsPausedBySid,
    bool PeerCacheKillSwitch,
    string? PeerCacheKillReason,
    DateTimeOffset? PeerCacheKillUpdatedUtc,
    DateTimeOffset? LastFailoverUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record StoredReplicationHealthSnapshot(
    ReplicationHealthDto Health,
    DateTimeOffset? LastIndependentBackupUtc,
    DateTimeOffset? LastPitrCheckpointUtc);

public interface IHighAvailabilityRepository
{
    Task<ClusterFencingStateRecord> GetFencingStateAsync(
        string defaultPrimaryNodeId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task SaveControlFlagsAsync(
        string defaultPrimaryNodeId,
        bool? deploymentsPaused,
        string? deploymentsPauseReason,
        DateTimeOffset? deploymentsPausedAtUtc,
        string? deploymentsPausedBySid,
        bool? peerCacheKillSwitch,
        string? peerCacheKillReason,
        DateTimeOffset? peerCacheKillUpdatedUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<(bool Promoted, ClusterFencingStateRecord State)> TryPromotePrimaryAsync(
        string defaultPrimaryNodeId,
        string targetPrimaryNodeId,
        long expectedFencingEpoch,
        DateTimeOffset promotedAtUtc,
        CancellationToken cancellationToken = default);

    Task SetClusterStateAsync(
        string defaultPrimaryNodeId,
        string clusterState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> TryAcquireOrRenewWorkerLeaseAsync(
        string leaseName,
        string holderInstanceId,
        long expectedFencingEpoch,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task ReleaseWorkerLeaseAsync(
        string leaseName,
        string holderInstanceId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkerLeaseDto>> ListActiveWorkerLeasesAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task UpsertReplicationHealthAsync(
        ReplicationHealthDto snapshot,
        DateTimeOffset? lastIndependentBackupUtc,
        DateTimeOffset? lastPitrCheckpointUtc,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredReplicationHealthSnapshot>> ListReplicationHealthAsync(
        CancellationToken cancellationToken = default);

    Task RecordDrillAsync(
        RpoRtoDrillRecordDto drill,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RpoRtoDrillRecordDto>> ListDrillsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default);
}

public sealed class InMemoryHighAvailabilityRepository : IHighAvailabilityRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryHighAvailabilityRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<ClusterFencingStateRecord> GetFencingStateAsync(
        string defaultPrimaryNodeId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult(EnsureStateLocked(defaultPrimaryNodeId, nowUtc));
        }
    }

    public Task SaveControlFlagsAsync(
        string defaultPrimaryNodeId,
        bool? deploymentsPaused,
        string? deploymentsPauseReason,
        DateTimeOffset? deploymentsPausedAtUtc,
        string? deploymentsPausedBySid,
        bool? peerCacheKillSwitch,
        string? peerCacheKillReason,
        DateTimeOffset? peerCacheKillUpdatedUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var current = EnsureStateLocked(defaultPrimaryNodeId, updatedAtUtc);
            var updated = current with
            {
                DeploymentsPaused = deploymentsPaused ?? current.DeploymentsPaused,
                DeploymentsPauseReason = deploymentsPaused.HasValue ? deploymentsPauseReason : current.DeploymentsPauseReason,
                DeploymentsPausedAtUtc = deploymentsPaused.HasValue ? deploymentsPausedAtUtc : current.DeploymentsPausedAtUtc,
                DeploymentsPausedBySid = deploymentsPaused.HasValue ? deploymentsPausedBySid : current.DeploymentsPausedBySid,
                PeerCacheKillSwitch = peerCacheKillSwitch ?? current.PeerCacheKillSwitch,
                PeerCacheKillReason = peerCacheKillSwitch.HasValue ? peerCacheKillReason : current.PeerCacheKillReason,
                PeerCacheKillUpdatedUtc = peerCacheKillSwitch.HasValue ? peerCacheKillUpdatedUtc : current.PeerCacheKillUpdatedUtc,
                UpdatedAtUtc = updatedAtUtc
            };
            _store.ClusterFencingState = updated;
            return Task.CompletedTask;
        }
    }

    public Task<(bool Promoted, ClusterFencingStateRecord State)> TryPromotePrimaryAsync(
        string defaultPrimaryNodeId,
        string targetPrimaryNodeId,
        long expectedFencingEpoch,
        DateTimeOffset promotedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var current = EnsureStateLocked(defaultPrimaryNodeId, promotedAtUtc);
            if (current.FencingEpoch != expectedFencingEpoch)
            {
                return Task.FromResult((false, current));
            }

            var updated = current with
            {
                PrimaryNodeId = targetPrimaryNodeId.Trim(),
                ClusterState = nameof(ClusterHaState.RecoveredPrimary),
                FencingEpoch = current.FencingEpoch + 1,
                LastFailoverUtc = promotedAtUtc,
                UpdatedAtUtc = promotedAtUtc
            };
            _store.ClusterFencingState = updated;

            // Invalidate any stale worker leases from prior epoch so workers re-acquire cleanly under the new epoch.
            foreach (var key in _store.WorkerLeases.Keys.ToArray())
            {
                if (_store.WorkerLeases[key].FencingEpoch < updated.FencingEpoch)
                {
                    _store.WorkerLeases.Remove(key);
                }
            }

            return Task.FromResult((true, updated));
        }
    }

    public Task SetClusterStateAsync(
        string defaultPrimaryNodeId,
        string clusterState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var current = EnsureStateLocked(defaultPrimaryNodeId, updatedAtUtc);
            _store.ClusterFencingState = current with
            {
                ClusterState = clusterState,
                UpdatedAtUtc = updatedAtUtc
            };
            return Task.CompletedTask;
        }
    }

    public Task<bool> TryAcquireOrRenewWorkerLeaseAsync(
        string leaseName,
        string holderInstanceId,
        long expectedFencingEpoch,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(holderInstanceId);

        var normalizedLease = leaseName.Trim();
        var normalizedHolder = holderInstanceId.Trim();
        var expiresAt = nowUtc + leaseDuration;

        lock (_store.SyncRoot)
        {
            var state = EnsureStateLocked(normalizedHolder, nowUtc);
            if (expectedFencingEpoch != state.FencingEpoch)
            {
                return Task.FromResult(false);
            }

            if (_store.WorkerLeases.TryGetValue(normalizedLease, out var existing))
            {
                var isExpired = existing.ExpiresAtUtc <= nowUtc;
                var isSameHolderSameEpoch = string.Equals(existing.HolderInstanceId, normalizedHolder, StringComparison.Ordinal) &&
                                            existing.FencingEpoch == expectedFencingEpoch;

                if (!isExpired && !isSameHolderSameEpoch && existing.FencingEpoch >= expectedFencingEpoch)
                {
                    return Task.FromResult(false);
                }

                var acquiredAt = isSameHolderSameEpoch && !isExpired ? existing.AcquiredAtUtc : nowUtc;
                _store.WorkerLeases[normalizedLease] = new WorkerLeaseDto(
                    normalizedLease,
                    normalizedHolder,
                    expectedFencingEpoch,
                    acquiredAt,
                    expiresAt);
                return Task.FromResult(true);
            }

            _store.WorkerLeases[normalizedLease] = new WorkerLeaseDto(
                normalizedLease,
                normalizedHolder,
                expectedFencingEpoch,
                nowUtc,
                expiresAt);
            return Task.FromResult(true);
        }
    }

    public Task ReleaseWorkerLeaseAsync(
        string leaseName,
        string holderInstanceId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (_store.WorkerLeases.TryGetValue(leaseName.Trim(), out var existing) &&
                string.Equals(existing.HolderInstanceId, holderInstanceId.Trim(), StringComparison.Ordinal))
            {
                _store.WorkerLeases.Remove(leaseName.Trim());
            }

            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<WorkerLeaseDto>> ListActiveWorkerLeasesAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<WorkerLeaseDto> active = _store.WorkerLeases.Values
                .Where(l => l.ExpiresAtUtc > nowUtc)
                .OrderBy(l => l.LeaseName, StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult(active);
        }
    }

    public Task UpsertReplicationHealthAsync(
        ReplicationHealthDto snapshot,
        DateTimeOffset? lastIndependentBackupUtc,
        DateTimeOffset? lastPitrCheckpointUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_store.SyncRoot)
        {
            _store.ReplicationHealthSnapshots[snapshot.StandbyNodeId] = new StoredReplicationHealthSnapshot(
                snapshot,
                lastIndependentBackupUtc,
                lastPitrCheckpointUtc);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<StoredReplicationHealthSnapshot>> ListReplicationHealthAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<StoredReplicationHealthSnapshot> list = _store.ReplicationHealthSnapshots.Values
                .OrderByDescending(x => x.Health.ReportedAtUtc)
                .ToArray();
            return Task.FromResult(list);
        }
    }

    public Task RecordDrillAsync(RpoRtoDrillRecordDto drill, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(drill);
        lock (_store.SyncRoot)
        {
            _store.HaDrills.Add(drill);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<RpoRtoDrillRecordDto>> ListDrillsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        lock (_store.SyncRoot)
        {
            IReadOnlyList<RpoRtoDrillRecordDto> list = _store.HaDrills
                .OrderByDescending(d => d.RecordedAtUtc)
                .Take(safeLimit)
                .ToArray();
            return Task.FromResult(list);
        }
    }

    private ClusterFencingStateRecord EnsureStateLocked(string defaultPrimaryNodeId, DateTimeOffset nowUtc)
    {
        if (_store.ClusterFencingState is null)
        {
            _store.ClusterFencingState = new ClusterFencingStateRecord(
                PrimaryNodeId: string.IsNullOrWhiteSpace(defaultPrimaryNodeId) ? "primary-node" : defaultPrimaryNodeId.Trim(),
                ClusterState: nameof(ClusterHaState.HealthyPrimary),
                FencingEpoch: 1,
                DeploymentsPaused: false,
                DeploymentsPauseReason: null,
                DeploymentsPausedAtUtc: null,
                DeploymentsPausedBySid: null,
                PeerCacheKillSwitch: false,
                PeerCacheKillReason: null,
                PeerCacheKillUpdatedUtc: null,
                LastFailoverUtc: null,
                UpdatedAtUtc: nowUtc);
        }

        return _store.ClusterFencingState;
    }
}

public sealed class PostgresHighAvailabilityRepository : IHighAvailabilityRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly NpgsqlDataSource _dataSource;

    public PostgresHighAvailabilityRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<ClusterFencingStateRecord> GetFencingStateAsync(
        string defaultPrimaryNodeId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await EnsureSeededAsync(conn, defaultPrimaryNodeId, nowUtc, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT primary_node_id, cluster_state, fencing_epoch,
                   deployments_paused, deployments_pause_reason, deployments_paused_at_utc, deployments_paused_by_sid,
                   peer_cache_kill_switch, peer_cache_kill_reason, peer_cache_kill_updated_utc,
                   last_failover_utc, updated_at_utc
            FROM cluster_fencing_state
            WHERE id = 1;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadFencingState(reader);
    }

    public async Task SaveControlFlagsAsync(
        string defaultPrimaryNodeId,
        bool? deploymentsPaused,
        string? deploymentsPauseReason,
        DateTimeOffset? deploymentsPausedAtUtc,
        string? deploymentsPausedBySid,
        bool? peerCacheKillSwitch,
        string? peerCacheKillReason,
        DateTimeOffset? peerCacheKillUpdatedUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await EnsureSeededAsync(conn, defaultPrimaryNodeId, updatedAtUtc, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE cluster_fencing_state
            SET deployments_paused = COALESCE(@deployments_paused, deployments_paused),
                deployments_pause_reason = CASE WHEN @deployments_paused IS NULL THEN deployments_pause_reason ELSE @deployments_pause_reason END,
                deployments_paused_at_utc = CASE WHEN @deployments_paused IS NULL THEN deployments_paused_at_utc ELSE @deployments_paused_at_utc END,
                deployments_paused_by_sid = CASE WHEN @deployments_paused IS NULL THEN deployments_paused_by_sid ELSE @deployments_paused_by_sid END,
                peer_cache_kill_switch = COALESCE(@peer_cache_kill_switch, peer_cache_kill_switch),
                peer_cache_kill_reason = CASE WHEN @peer_cache_kill_switch IS NULL THEN peer_cache_kill_reason ELSE @peer_cache_kill_reason END,
                peer_cache_kill_updated_utc = CASE WHEN @peer_cache_kill_switch IS NULL THEN peer_cache_kill_updated_utc ELSE @peer_cache_kill_updated_utc END,
                updated_at_utc = @updated_at_utc
            WHERE id = 1;
            """;
        cmd.Parameters.AddWithValue("deployments_paused", (object?)deploymentsPaused ?? DBNull.Value);
        cmd.Parameters.AddWithValue("deployments_pause_reason", (object?)deploymentsPauseReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("deployments_paused_at_utc", (object?)deploymentsPausedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("deployments_paused_by_sid", (object?)deploymentsPausedBySid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("peer_cache_kill_switch", (object?)peerCacheKillSwitch ?? DBNull.Value);
        cmd.Parameters.AddWithValue("peer_cache_kill_reason", (object?)peerCacheKillReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("peer_cache_kill_updated_utc", (object?)peerCacheKillUpdatedUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at_utc", updatedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(bool Promoted, ClusterFencingStateRecord State)> TryPromotePrimaryAsync(
        string defaultPrimaryNodeId,
        string targetPrimaryNodeId,
        long expectedFencingEpoch,
        DateTimeOffset promotedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await EnsureSeededAsync(conn, defaultPrimaryNodeId, promotedAtUtc, cancellationToken, tx);

        ClusterFencingStateRecord? promotedState = null;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE cluster_fencing_state
                SET primary_node_id = @target_primary_node_id,
                    cluster_state = @cluster_state,
                    fencing_epoch = fencing_epoch + 1,
                    last_failover_utc = @promoted_at_utc,
                    updated_at_utc = @promoted_at_utc
                WHERE id = 1 AND fencing_epoch = @expected_epoch
                RETURNING primary_node_id, cluster_state, fencing_epoch,
                          deployments_paused, deployments_pause_reason, deployments_paused_at_utc, deployments_paused_by_sid,
                          peer_cache_kill_switch, peer_cache_kill_reason, peer_cache_kill_updated_utc,
                          last_failover_utc, updated_at_utc;
                """;
            updateCmd.Parameters.AddWithValue("target_primary_node_id", targetPrimaryNodeId.Trim());
            updateCmd.Parameters.AddWithValue("cluster_state", nameof(ClusterHaState.RecoveredPrimary));
            updateCmd.Parameters.AddWithValue("promoted_at_utc", promotedAtUtc);
            updateCmd.Parameters.AddWithValue("expected_epoch", expectedFencingEpoch);

            await using var reader = await updateCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                promotedState = ReadFencingState(reader);
            }
        }

        if (promotedState is null)
        {
            await tx.RollbackAsync(cancellationToken);
            var current = await GetFencingStateAsync(defaultPrimaryNodeId, promotedAtUtc, cancellationToken);
            return (false, current);
        }

        await using (var clearLeases = conn.CreateCommand())
        {
            clearLeases.Transaction = tx;
            clearLeases.CommandText = "DELETE FROM worker_leases WHERE fencing_epoch < @new_epoch;";
            clearLeases.Parameters.AddWithValue("new_epoch", promotedState.FencingEpoch);
            await clearLeases.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return (true, promotedState);
    }

    public async Task SetClusterStateAsync(
        string defaultPrimaryNodeId,
        string clusterState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await EnsureSeededAsync(conn, defaultPrimaryNodeId, updatedAtUtc, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE cluster_fencing_state
            SET cluster_state = @cluster_state, updated_at_utc = @updated_at_utc
            WHERE id = 1;
            """;
        cmd.Parameters.AddWithValue("cluster_state", clusterState);
        cmd.Parameters.AddWithValue("updated_at_utc", updatedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryAcquireOrRenewWorkerLeaseAsync(
        string leaseName,
        string holderInstanceId,
        long expectedFencingEpoch,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO worker_leases (lease_name, holder_instance_id, fencing_epoch, acquired_at_utc, expires_at_utc)
            SELECT @lease_name, @holder_instance_id, @expected_epoch, @now_utc, @expires_at_utc
            WHERE EXISTS (
                SELECT 1 FROM cluster_fencing_state WHERE id = 1 AND fencing_epoch = @expected_epoch
            )
            ON CONFLICT (lease_name) DO UPDATE SET
                holder_instance_id = excluded.holder_instance_id,
                fencing_epoch = excluded.fencing_epoch,
                acquired_at_utc = CASE
                    WHEN worker_leases.holder_instance_id = excluded.holder_instance_id
                         AND worker_leases.fencing_epoch = excluded.fencing_epoch
                         AND worker_leases.expires_at_utc > @now_utc
                    THEN worker_leases.acquired_at_utc
                    ELSE excluded.acquired_at_utc
                END,
                expires_at_utc = excluded.expires_at_utc
            WHERE worker_leases.expires_at_utc <= @now_utc
               OR (worker_leases.holder_instance_id = excluded.holder_instance_id AND worker_leases.fencing_epoch = excluded.fencing_epoch)
               OR worker_leases.fencing_epoch < excluded.fencing_epoch;
            """;
        cmd.Parameters.AddWithValue("lease_name", leaseName.Trim());
        cmd.Parameters.AddWithValue("holder_instance_id", holderInstanceId.Trim());
        cmd.Parameters.AddWithValue("expected_epoch", expectedFencingEpoch);
        cmd.Parameters.AddWithValue("now_utc", nowUtc);
        cmd.Parameters.AddWithValue("expires_at_utc", nowUtc + leaseDuration);

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return rows > 0;
    }

    public async Task ReleaseWorkerLeaseAsync(
        string leaseName,
        string holderInstanceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM worker_leases WHERE lease_name = @lease_name AND holder_instance_id = @holder_instance_id;";
        cmd.Parameters.AddWithValue("lease_name", leaseName.Trim());
        cmd.Parameters.AddWithValue("holder_instance_id", holderInstanceId.Trim());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkerLeaseDto>> ListActiveWorkerLeasesAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT lease_name, holder_instance_id, fencing_epoch, acquired_at_utc, expires_at_utc
            FROM worker_leases
            WHERE expires_at_utc > @now_utc
            ORDER BY lease_name ASC;
            """;
        cmd.Parameters.AddWithValue("now_utc", nowUtc);

        var list = new List<WorkerLeaseDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new WorkerLeaseDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetFieldValue<DateTimeOffset>(4)));
        }

        return list;
    }

    public async Task UpsertReplicationHealthAsync(
        ReplicationHealthDto snapshot,
        DateTimeOffset? lastIndependentBackupUtc,
        DateTimeOffset? lastPitrCheckpointUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO replication_health_snapshots (
                standby_node_id, replication_mode, standby_lag_seconds, standby_lag_bytes,
                wal_retained_bytes, slot_active, last_independent_backup_utc, last_pitr_checkpoint_utc,
                artifact_consistent, escrow_key_consistent, alerts_json, reported_at_utc
            )
            VALUES (
                @standby_node_id, @replication_mode, @standby_lag_seconds, @standby_lag_bytes,
                @wal_retained_bytes, @slot_active, @last_independent_backup_utc, @last_pitr_checkpoint_utc,
                @artifact_consistent, @escrow_key_consistent, @alerts_json::jsonb, @reported_at_utc
            )
            ON CONFLICT (standby_node_id) DO UPDATE SET
                replication_mode = excluded.replication_mode,
                standby_lag_seconds = excluded.standby_lag_seconds,
                standby_lag_bytes = excluded.standby_lag_bytes,
                wal_retained_bytes = excluded.wal_retained_bytes,
                slot_active = excluded.slot_active,
                last_independent_backup_utc = excluded.last_independent_backup_utc,
                last_pitr_checkpoint_utc = excluded.last_pitr_checkpoint_utc,
                artifact_consistent = excluded.artifact_consistent,
                escrow_key_consistent = excluded.escrow_key_consistent,
                alerts_json = excluded.alerts_json,
                reported_at_utc = excluded.reported_at_utc;
            """;
        cmd.Parameters.AddWithValue("standby_node_id", snapshot.StandbyNodeId);
        cmd.Parameters.AddWithValue("replication_mode", snapshot.ReplicationMode);
        cmd.Parameters.AddWithValue("standby_lag_seconds", snapshot.StandbyLagSeconds);
        cmd.Parameters.AddWithValue("standby_lag_bytes", snapshot.StandbyLagBytes);
        cmd.Parameters.AddWithValue("wal_retained_bytes", snapshot.WalRetainedBytes);
        cmd.Parameters.AddWithValue("slot_active", snapshot.SlotActive);
        cmd.Parameters.AddWithValue("last_independent_backup_utc", (object?)lastIndependentBackupUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("last_pitr_checkpoint_utc", (object?)lastPitrCheckpointUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("artifact_consistent", snapshot.ArtifactConsistent);
        cmd.Parameters.AddWithValue("escrow_key_consistent", snapshot.EscrowKeyConsistent);
        cmd.Parameters.AddWithValue("alerts_json", JsonSerializer.Serialize(snapshot.Alerts, JsonOptions));
        cmd.Parameters.AddWithValue("reported_at_utc", snapshot.ReportedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredReplicationHealthSnapshot>> ListReplicationHealthAsync(
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT standby_node_id, replication_mode, standby_lag_seconds, standby_lag_bytes,
                   wal_retained_bytes, slot_active, last_independent_backup_utc, last_pitr_checkpoint_utc,
                   artifact_consistent, escrow_key_consistent, alerts_json, reported_at_utc
            FROM replication_health_snapshots
            ORDER BY reported_at_utc DESC;
            """;

        var list = new List<StoredReplicationHealthSnapshot>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var alerts = JsonSerializer.Deserialize<string[]>(reader.GetString(10), JsonOptions) ?? [];
            var lagSec = reader.GetDouble(2);
            var lagBytes = reader.GetInt64(3);
            var walBytes = reader.GetInt64(4);
            var slot = reader.GetBoolean(5);
            var backupUtc = reader.IsDBNull(6) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(6);
            var pitrUtc = reader.IsDBNull(7) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(7);
            var artifactOk = reader.GetBoolean(8);
            var escrowOk = reader.GetBoolean(9);
            var dto = new ReplicationHealthDto(
                reader.GetString(0),
                reader.GetString(1),
                lagSec,
                lagBytes,
                walBytes,
                slot,
                !alerts.Contains("standby_replication_lag_exceeded"),
                !alerts.Contains("wal_retention_bound_exceeded"),
                !alerts.Contains("independent_backup_stale_or_missing"),
                artifactOk,
                escrowOk,
                alerts,
                reader.GetFieldValue<DateTimeOffset>(11));

            list.Add(new StoredReplicationHealthSnapshot(dto, backupUtc, pitrUtc));
        }

        return list;
    }

    public async Task RecordDrillAsync(RpoRtoDrillRecordDto drill, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ha_failover_drills (
                drill_id, drill_type, measured_rpo_seconds, measured_rto_seconds,
                target_rpo_seconds, target_rto_seconds, meets_rpo, meets_rto,
                artifact_verified, escrow_key_version_verified, no_duplicate_privileged_effects,
                conducted_by_sid, notes, recorded_at_utc
            )
            VALUES (
                @drill_id, @drill_type, @measured_rpo_seconds, @measured_rto_seconds,
                @target_rpo_seconds, @target_rto_seconds, @meets_rpo, @meets_rto,
                @artifact_verified, @escrow_key_version_verified, @no_duplicate_privileged_effects,
                @conducted_by_sid, @notes, @recorded_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("drill_id", drill.DrillId);
        cmd.Parameters.AddWithValue("drill_type", drill.DrillType);
        cmd.Parameters.AddWithValue("measured_rpo_seconds", drill.MeasuredRpoSeconds);
        cmd.Parameters.AddWithValue("measured_rto_seconds", drill.MeasuredRtoSeconds);
        cmd.Parameters.AddWithValue("target_rpo_seconds", drill.TargetRpoSeconds);
        cmd.Parameters.AddWithValue("target_rto_seconds", drill.TargetRtoSeconds);
        cmd.Parameters.AddWithValue("meets_rpo", drill.MeetsRpo);
        cmd.Parameters.AddWithValue("meets_rto", drill.MeetsRto);
        cmd.Parameters.AddWithValue("artifact_verified", drill.ArtifactVerified);
        cmd.Parameters.AddWithValue("escrow_key_version_verified", drill.EscrowKeyVersionVerified);
        cmd.Parameters.AddWithValue("no_duplicate_privileged_effects", drill.NoDuplicatePrivilegedEffects);
        cmd.Parameters.AddWithValue("conducted_by_sid", drill.ConductedBySid);
        cmd.Parameters.AddWithValue("notes", drill.Notes);
        cmd.Parameters.AddWithValue("recorded_at_utc", drill.RecordedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RpoRtoDrillRecordDto>> ListDrillsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT drill_id, drill_type, measured_rpo_seconds, measured_rto_seconds,
                   target_rpo_seconds, target_rto_seconds, meets_rpo, meets_rto,
                   artifact_verified, escrow_key_version_verified, no_duplicate_privileged_effects,
                   conducted_by_sid, notes, recorded_at_utc
            FROM ha_failover_drills
            ORDER BY recorded_at_utc DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("limit", safeLimit);

        var list = new List<RpoRtoDrillRecordDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new RpoRtoDrillRecordDto(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetDouble(2),
                reader.GetDouble(3),
                reader.GetDouble(4),
                reader.GetDouble(5),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                reader.GetBoolean(8),
                reader.GetBoolean(9),
                reader.GetBoolean(10),
                reader.GetString(11),
                reader.GetString(12),
                reader.GetFieldValue<DateTimeOffset>(13)));
        }

        return list;
    }

    private static async Task EnsureSeededAsync(
        NpgsqlConnection conn,
        string defaultPrimaryNodeId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cluster_fencing_state (
                id, primary_node_id, cluster_state, fencing_epoch,
                deployments_paused, peer_cache_kill_switch, updated_at_utc
            )
            VALUES (1, @primary_node_id, @cluster_state, 1, FALSE, FALSE, @now_utc)
            ON CONFLICT (id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("primary_node_id", string.IsNullOrWhiteSpace(defaultPrimaryNodeId) ? "primary-node" : defaultPrimaryNodeId.Trim());
        cmd.Parameters.AddWithValue("cluster_state", nameof(ClusterHaState.HealthyPrimary));
        cmd.Parameters.AddWithValue("now_utc", nowUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ClusterFencingStateRecord ReadFencingState(NpgsqlDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetBoolean(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetFieldValue<DateTimeOffset>(11));
}
