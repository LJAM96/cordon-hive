using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Lifecycle;
using Npgsql;
using NpgsqlTypes;

namespace Hive.Infrastructure.Repositories;

public sealed record ComponentReleaseRecord(
    Guid ReleaseId,
    string Component,
    string Version,
    string Architecture,
    long MonotonicSequence,
    int MinOsBuild,
    string MinServerProtocolVersion,
    string MaxServerProtocolVersion,
    int MinIpcVersion,
    Guid PackageId,
    string PackageSha256,
    long PackageSizeBytes,
    string InstallProfile,
    string? ExpectedAuthenticodeThumbprint,
    IReadOnlyList<string> Dependencies,
    string? RecoveryReference,
    int ValidDays,
    ComponentReleaseApprovalState ApprovalState,
    string CreatedBySid,
    string? ApprovedBySid,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ApprovedAtUtc,
    SignedComponentManifestEnvelopeDto? SignedEnvelope,
    bool IsRevoked,
    string? RevocationReason,
    string? RevokedBySid,
    DateTimeOffset? RevokedAtUtc)
{
    public ComponentReleaseDto ToDto() =>
        new(
            ReleaseId,
            Component,
            Version,
            Architecture,
            MonotonicSequence,
            ApprovalState.ToString(),
            CreatedBySid,
            ApprovedBySid,
            CreatedAtUtc,
            ApprovedAtUtc,
            SignedEnvelope,
            IsRevoked,
            RevocationReason);
}

public sealed record ComponentUpdateEventRecord(
    Guid EventId,
    Guid AttemptId,
    Guid DeviceId,
    ComponentUpdateState State,
    string ReasonCode,
    string? ObservedVersion,
    bool LocalSafetyStatePreserved,
    string? Message,
    DateTimeOffset OccurredAtUtc);

public sealed record CreateComponentReleaseResult(
    bool Success,
    ComponentReleaseRecord? Release,
    string? ErrorReason = null);

public sealed record RevokeComponentReleaseResult(
    ComponentReleaseRecord Release,
    int CancelledAttemptsCount);

public sealed record CreateUpdateRingResult(
    bool Success,
    UpdateRingDto? Ring,
    string? ErrorReason = null);

public sealed record CreateRolloutResult(
    bool Success,
    IReadOnlyList<ComponentUpdateAttemptDto> Attempts,
    string? ErrorReason = null);

public enum RecordComponentUpdateEventStatus
{
    Success,
    NotFound,
    WrongDevice,
    IllegalTransition
}

public sealed record RecordComponentUpdateEventResult(
    RecordComponentUpdateEventStatus Status,
    ComponentUpdateAttemptDto? Attempt,
    UpdateRingDto? Ring,
    bool RingAutoPaused = false,
    string? ErrorDetail = null);

public interface IComponentLifecycleRepository
{
    Task<CreateComponentReleaseResult> CreateReleaseAsync(
        ComponentReleaseRecord release,
        CancellationToken cancellationToken = default);

    Task<ComponentReleaseRecord?> GetReleaseByIdAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ComponentReleaseRecord>> ListReleasesAsync(
        string? component = null,
        CancellationToken cancellationToken = default);

    Task<ComponentReleaseRecord?> ApproveAndSignReleaseAsync(
        Guid releaseId,
        string approvedBySid,
        DateTimeOffset approvedAtUtc,
        SignedComponentManifestEnvelopeDto signedEnvelope,
        CancellationToken cancellationToken = default);

    Task<RevokeComponentReleaseResult?> RevokeReleaseAsync(
        Guid releaseId,
        string revokedBySid,
        string reason,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<CreateUpdateRingResult> CreateRingAsync(
        UpdateRingDto ring,
        CancellationToken cancellationToken = default);

    Task<UpdateRingDto?> GetRingByIdAsync(
        Guid ringId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UpdateRingDto>> ListRingsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<UpdateRingDto?> SetRingPausedAsync(
        Guid ringId,
        bool isPaused,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<UpdateRingDto?> RecordRingFailureAsync(
        Guid ringId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<long> GetLatestVerifiedSequenceAsync(
        Guid deviceId,
        string component,
        CancellationToken cancellationToken = default);

    Task<CreateRolloutResult> CreateRolloutAttemptsAsync(
        IReadOnlyList<ComponentUpdateAttemptDto> attempts,
        IReadOnlyList<ComponentRollbackPermitDto> permits,
        CancellationToken cancellationToken = default);

    Task<ComponentUpdateAttemptDto?> GetAttemptByIdAsync(
        Guid attemptId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ComponentUpdateAttemptDto>> ListAttemptsAsync(
        Guid? releaseId = null,
        Guid? ringId = null,
        Guid? deviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentPendingComponentUpdateDto>> ListPendingForDeviceAsync(
        Guid deviceId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<RecordComponentUpdateEventResult> RecordUpdateEventAsync(
        Guid attemptId,
        Guid deviceId,
        ComponentUpdateState nextState,
        string reasonCode,
        string? observedVersion,
        bool localSafetyStatePreserved,
        string? message,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);
}

internal static class ComponentLifecycleHelpers
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool IsRevocableAttemptState(string state) =>
        string.Equals(state, nameof(ComponentUpdateState.Pending), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.Downloading), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.Staged), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.Deferred), StringComparison.OrdinalIgnoreCase);

    public static bool IsActiveAttemptState(string state) =>
        IsRevocableAttemptState(state) ||
        string.Equals(state, nameof(ComponentUpdateState.Installing), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.Verifying), StringComparison.OrdinalIgnoreCase);

    public static bool IsTerminalAttemptState(string state) =>
        string.Equals(state, nameof(ComponentUpdateState.Verified), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.RolledBack), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.Failed), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state, nameof(ComponentUpdateState.Cancelled), StringComparison.OrdinalIgnoreCase);

    public static bool IsFailureRingEvent(ComponentUpdateState state) =>
        state is ComponentUpdateState.Failed or ComponentUpdateState.RolledBack;
}

public sealed class InMemoryComponentLifecycleRepository : IComponentLifecycleRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryComponentLifecycleRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<CreateComponentReleaseResult> CreateReleaseAsync(
        ComponentReleaseRecord release,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);

        lock (_store.SyncRoot)
        {
            var duplicate = _store.ComponentReleases.Values.Any(r =>
                string.Equals(r.Component, release.Component, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Architecture, release.Architecture, StringComparison.OrdinalIgnoreCase) &&
                r.MonotonicSequence == release.MonotonicSequence);

            if (duplicate)
            {
                return Task.FromResult(new CreateComponentReleaseResult(
                    false,
                    null,
                    $"A release for component '{release.Component}' ({release.Architecture}) with monotonic sequence {release.MonotonicSequence} already exists."));
            }

            var stored = release with { Dependencies = release.Dependencies.ToArray() };
            _store.ComponentReleases[stored.ReleaseId] = stored;
            return Task.FromResult(new CreateComponentReleaseResult(true, stored));
        }
    }

    public Task<ComponentReleaseRecord?> GetReleaseByIdAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.ComponentReleases.TryGetValue(releaseId, out var release);
            return Task.FromResult(release);
        }
    }

    public Task<IReadOnlyList<ComponentReleaseRecord>> ListReleasesAsync(
        string? component = null,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<ComponentReleaseRecord> query = _store.ComponentReleases.Values;
            if (!string.IsNullOrWhiteSpace(component))
            {
                var trimmed = component.Trim();
                query = query.Where(r => string.Equals(r.Component, trimmed, StringComparison.OrdinalIgnoreCase));
            }

            IReadOnlyList<ComponentReleaseRecord> result = query
                .OrderByDescending(r => r.CreatedAtUtc)
                .ThenByDescending(r => r.MonotonicSequence)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task<ComponentReleaseRecord?> ApproveAndSignReleaseAsync(
        Guid releaseId,
        string approvedBySid,
        DateTimeOffset approvedAtUtc,
        SignedComponentManifestEnvelopeDto signedEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signedEnvelope);

        lock (_store.SyncRoot)
        {
            if (!_store.ComponentReleases.TryGetValue(releaseId, out var existing))
            {
                return Task.FromResult<ComponentReleaseRecord?>(null);
            }

            if (existing.IsRevoked || existing.ApprovalState != ComponentReleaseApprovalState.Draft)
            {
                return Task.FromResult<ComponentReleaseRecord?>(null);
            }

            var updated = existing with
            {
                ApprovalState = ComponentReleaseApprovalState.Approved,
                ApprovedBySid = approvedBySid,
                ApprovedAtUtc = approvedAtUtc,
                SignedEnvelope = signedEnvelope
            };

            _store.ComponentReleases[releaseId] = updated;
            return Task.FromResult<ComponentReleaseRecord?>(updated);
        }
    }

    public Task<RevokeComponentReleaseResult?> RevokeReleaseAsync(
        Guid releaseId,
        string revokedBySid,
        string reason,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.ComponentReleases.TryGetValue(releaseId, out var existing))
            {
                return Task.FromResult<RevokeComponentReleaseResult?>(null);
            }

            var updatedRelease = existing with
            {
                ApprovalState = ComponentReleaseApprovalState.Revoked,
                IsRevoked = true,
                RevocationReason = reason,
                RevokedBySid = revokedBySid,
                RevokedAtUtc = utcNow
            };
            _store.ComponentReleases[releaseId] = updatedRelease;

            var cancelledCount = 0;
            var attemptIds = _store.ComponentUpdateAttempts.Values
                .Where(a => a.ReleaseId == releaseId && ComponentLifecycleHelpers.IsRevocableAttemptState(a.State))
                .Select(a => a.AttemptId)
                .ToArray();

            foreach (var attemptId in attemptIds)
            {
                var attempt = _store.ComponentUpdateAttempts[attemptId];
                _store.ComponentUpdateAttempts[attemptId] = attempt with
                {
                    State = nameof(ComponentUpdateState.Cancelled),
                    LastReasonCode = "release_revoked",
                    UpdatedAtUtc = utcNow
                };
                cancelledCount++;
            }

            return Task.FromResult<RevokeComponentReleaseResult?>(
                new RevokeComponentReleaseResult(updatedRelease, cancelledCount));
        }
    }

    public Task<CreateUpdateRingResult> CreateRingAsync(
        UpdateRingDto ring,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ring);

        lock (_store.SyncRoot)
        {
            var duplicate = _store.UpdateRings.Values.Any(r =>
                string.Equals(r.SiteId, ring.SiteId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Name, ring.Name, StringComparison.OrdinalIgnoreCase));

            if (duplicate)
            {
                return Task.FromResult(new CreateUpdateRingResult(
                    false,
                    null,
                    $"Update ring '{ring.Name}' already exists in site '{ring.SiteId}'."));
            }

            _store.UpdateRings[ring.RingId] = ring;
            return Task.FromResult(new CreateUpdateRingResult(true, ring));
        }
    }

    public Task<UpdateRingDto?> GetRingByIdAsync(
        Guid ringId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.UpdateRings.TryGetValue(ringId, out var ring);
            return Task.FromResult(ring);
        }
    }

    public Task<IReadOnlyList<UpdateRingDto>> ListRingsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<UpdateRingDto> query = _store.UpdateRings.Values;

            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmed = siteId.Trim();
                query = query.Where(r => string.Equals(r.SiteId, trimmed, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(r => allowedSiteIds.Contains(r.SiteId));
            }

            IReadOnlyList<UpdateRingDto> result = query
                .OrderBy(r => r.SiteId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task<UpdateRingDto?> SetRingPausedAsync(
        Guid ringId,
        bool isPaused,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.UpdateRings.TryGetValue(ringId, out var existing))
            {
                return Task.FromResult<UpdateRingDto?>(null);
            }

            var updated = existing with
            {
                IsPaused = isPaused,
                FailureCount = isPaused ? existing.FailureCount : 0,
                UpdatedAtUtc = utcNow
            };
            _store.UpdateRings[ringId] = updated;
            return Task.FromResult<UpdateRingDto?>(updated);
        }
    }

    public Task<UpdateRingDto?> RecordRingFailureAsync(
        Guid ringId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.UpdateRings.TryGetValue(ringId, out var existing))
            {
                return Task.FromResult<UpdateRingDto?>(null);
            }

            var newCount = existing.FailureCount + 1;
            var shouldPause = existing.IsPaused ||
                              ComponentLifecyclePolicyEvaluator.ShouldPauseRingOnFailure(newCount, existing.FailurePauseThreshold);

            var updated = existing with
            {
                FailureCount = newCount,
                IsPaused = shouldPause,
                UpdatedAtUtc = utcNow
            };
            _store.UpdateRings[ringId] = updated;
            return Task.FromResult<UpdateRingDto?>(updated);
        }
    }

    public Task<long> GetLatestVerifiedSequenceAsync(
        Guid deviceId,
        string component,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var latest = _store.ComponentUpdateAttempts.Values
                .Where(a => a.DeviceId == deviceId &&
                            string.Equals(a.Component, component, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(a.State, nameof(ComponentUpdateState.Verified), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.UpdatedAtUtc)
                .Select(a => (long?)a.MonotonicSequence)
                .FirstOrDefault();

            return Task.FromResult(latest ?? 0L);
        }
    }

    public Task<CreateRolloutResult> CreateRolloutAttemptsAsync(
        IReadOnlyList<ComponentUpdateAttemptDto> attempts,
        IReadOnlyList<ComponentRollbackPermitDto> permits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempts);
        ArgumentNullException.ThrowIfNull(permits);

        lock (_store.SyncRoot)
        {
            foreach (var attempt in attempts)
            {
                var duplicateActive = _store.ComponentUpdateAttempts.Values.Any(existing =>
                    existing.DeviceId == attempt.DeviceId &&
                    existing.ReleaseId == attempt.ReleaseId &&
                    ComponentLifecycleHelpers.IsActiveAttemptState(existing.State));

                if (duplicateActive)
                {
                    return Task.FromResult(new CreateRolloutResult(
                        false,
                        Array.Empty<ComponentUpdateAttemptDto>(),
                        $"Device '{attempt.DeviceId}' already has an active rollout attempt for release '{attempt.ReleaseId}'."));
                }
            }

            foreach (var permit in permits)
            {
                _store.ComponentRollbackPermits[permit.PermitId] = permit;
            }

            foreach (var attempt in attempts)
            {
                _store.ComponentUpdateAttempts[attempt.AttemptId] = attempt;
            }

            return Task.FromResult(new CreateRolloutResult(true, attempts.ToArray()));
        }
    }

    public Task<ComponentUpdateAttemptDto?> GetAttemptByIdAsync(
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.ComponentUpdateAttempts.TryGetValue(attemptId, out var attempt);
            return Task.FromResult(attempt);
        }
    }

    public Task<IReadOnlyList<ComponentUpdateAttemptDto>> ListAttemptsAsync(
        Guid? releaseId = null,
        Guid? ringId = null,
        Guid? deviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<ComponentUpdateAttemptDto> query = _store.ComponentUpdateAttempts.Values;

            if (releaseId.HasValue)
            {
                query = query.Where(a => a.ReleaseId == releaseId.Value);
            }

            if (ringId.HasValue)
            {
                query = query.Where(a => a.RingId == ringId.Value);
            }

            if (deviceId.HasValue)
            {
                query = query.Where(a => a.DeviceId == deviceId.Value);
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(a =>
                    _store.UpdateRings.TryGetValue(a.RingId, out var ring) &&
                    allowedSiteIds.Contains(ring.SiteId));
            }

            IReadOnlyList<ComponentUpdateAttemptDto> result = query
                .OrderByDescending(a => a.UpdatedAtUtc)
                .ThenBy(a => a.AttemptId)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<AgentPendingComponentUpdateDto>> ListPendingForDeviceAsync(
        Guid deviceId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var pending = new List<AgentPendingComponentUpdateDto>();
            var activeAttempts = _store.ComponentUpdateAttempts.Values
                .Where(a => a.DeviceId == deviceId && ComponentLifecycleHelpers.IsActiveAttemptState(a.State))
                .OrderBy(a => a.UpdatedAtUtc)
                .ThenBy(a => a.AttemptId);

            foreach (var attempt in activeAttempts)
            {
                if (!_store.ComponentReleases.TryGetValue(attempt.ReleaseId, out var release) ||
                    release.IsRevoked ||
                    release.ApprovalState != ComponentReleaseApprovalState.Approved ||
                    release.SignedEnvelope is null)
                {
                    continue;
                }

                ComponentRollbackPermitDto? permit = null;
                if (attempt.RollbackPermitId is Guid permitId &&
                    _store.ComponentRollbackPermits.TryGetValue(permitId, out var linkedPermit) &&
                    linkedPermit.ExpiresAtUtc > utcNow)
                {
                    permit = linkedPermit;
                }
                else
                {
                    permit = _store.ComponentRollbackPermits.Values
                        .Where(p => p.TargetDeviceId == deviceId &&
                                    p.TargetReleaseId == attempt.ReleaseId &&
                                    p.ExpiresAtUtc > utcNow)
                        .OrderByDescending(p => p.ExpiresAtUtc)
                        .FirstOrDefault();
                }

                pending.Add(new AgentPendingComponentUpdateDto(
                    attempt.AttemptId,
                    attempt.ReleaseId,
                    attempt.RingId,
                    attempt.Component,
                    attempt.Version,
                    attempt.MonotonicSequence,
                    attempt.State,
                    release.SignedEnvelope,
                    permit));
            }

            return Task.FromResult<IReadOnlyList<AgentPendingComponentUpdateDto>>(pending);
        }
    }

    public Task<RecordComponentUpdateEventResult> RecordUpdateEventAsync(
        Guid attemptId,
        Guid deviceId,
        ComponentUpdateState nextState,
        string reasonCode,
        string? observedVersion,
        bool localSafetyStatePreserved,
        string? message,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.ComponentUpdateAttempts.TryGetValue(attemptId, out var existing))
            {
                return Task.FromResult(new RecordComponentUpdateEventResult(
                    RecordComponentUpdateEventStatus.NotFound,
                    null,
                    null,
                    false,
                    $"Component update attempt '{attemptId}' was not found."));
            }

            if (existing.DeviceId != deviceId)
            {
                return Task.FromResult(new RecordComponentUpdateEventResult(
                    RecordComponentUpdateEventStatus.WrongDevice,
                    null,
                    null,
                    false,
                    "Component update attempt belongs to another device."));
            }

            if (ComponentLifecycleHelpers.IsTerminalAttemptState(existing.State))
            {
                return Task.FromResult(new RecordComponentUpdateEventResult(
                    RecordComponentUpdateEventStatus.IllegalTransition,
                    existing,
                    null,
                    false,
                    $"Attempt '{attemptId}' is already in terminal state '{existing.State}'."));
            }

            var updatedAttempt = existing with
            {
                State = nextState.ToString(),
                LastReasonCode = reasonCode,
                UpdatedAtUtc = utcNow
            };
            _store.ComponentUpdateAttempts[attemptId] = updatedAttempt;

            _store.ComponentUpdateEvents.Add(new ComponentUpdateEventRecord(
                Guid.NewGuid(),
                attemptId,
                deviceId,
                nextState,
                reasonCode,
                observedVersion,
                localSafetyStatePreserved,
                message,
                utcNow));

            UpdateRingDto? updatedRing = null;
            var ringAutoPaused = false;
            if (ComponentLifecycleHelpers.IsFailureRingEvent(nextState) &&
                _store.UpdateRings.TryGetValue(existing.RingId, out var ring))
            {
                var wasPaused = ring.IsPaused;
                var newCount = ring.FailureCount + 1;
                var shouldPause = wasPaused ||
                                  ComponentLifecyclePolicyEvaluator.ShouldPauseRingOnFailure(newCount, ring.FailurePauseThreshold);
                updatedRing = ring with
                {
                    FailureCount = newCount,
                    IsPaused = shouldPause,
                    UpdatedAtUtc = utcNow
                };
                _store.UpdateRings[ring.RingId] = updatedRing;
                ringAutoPaused = !wasPaused && shouldPause;
            }

            return Task.FromResult(new RecordComponentUpdateEventResult(
                RecordComponentUpdateEventStatus.Success,
                updatedAttempt,
                updatedRing,
                ringAutoPaused));
        }
    }
}

public sealed class PostgresComponentLifecycleRepository : IComponentLifecycleRepository
{
    private const string ReleaseColumns = """
        release_id, component, version, architecture, monotonic_sequence,
        min_os_build, min_server_protocol_version, max_server_protocol_version, min_ipc_version,
        package_id, package_sha256, package_size_bytes, install_profile,
        expected_authenticode_thumbprint, dependencies_json, recovery_reference, valid_days,
        approval_state, created_by_sid, approved_by_sid, created_at_utc, approved_at_utc,
        signed_envelope_json, is_revoked, revocation_reason, revoked_by_sid, revoked_at_utc
        """;

    private const string RingColumns = """
        ring_id, name, site_id, stage, max_concurrent_devices, failure_pause_threshold,
        is_paused, failure_count, created_at_utc, updated_at_utc
        """;

    private const string AttemptColumns = """
        attempt_id, release_id, ring_id, device_id, component, version,
        monotonic_sequence, state, last_reason_code, rollback_permit_id, updated_at_utc
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresComponentLifecycleRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<CreateComponentReleaseResult> CreateReleaseAsync(
        ComponentReleaseRecord release,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);

        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO component_releases (
                    release_id, component, version, architecture, monotonic_sequence,
                    min_os_build, min_server_protocol_version, max_server_protocol_version, min_ipc_version,
                    package_id, package_sha256, package_size_bytes, install_profile,
                    expected_authenticode_thumbprint, dependencies_json, recovery_reference, valid_days,
                    approval_state, created_by_sid, approved_by_sid, created_at_utc, approved_at_utc,
                    signed_envelope_json, is_revoked, revocation_reason, revoked_by_sid, revoked_at_utc
                )
                VALUES (
                    @release_id, @component, @version, @architecture, @monotonic_sequence,
                    @min_os_build, @min_server_protocol_version, @max_server_protocol_version, @min_ipc_version,
                    @package_id, @package_sha256, @package_size_bytes, @install_profile,
                    @expected_authenticode_thumbprint, @dependencies_json, @recovery_reference, @valid_days,
                    @approval_state, @created_by_sid, @approved_by_sid, @created_at_utc, @approved_at_utc,
                    @signed_envelope_json, @is_revoked, @revocation_reason, @revoked_by_sid, @revoked_at_utc
                );
                """;
            cmd.Parameters.AddWithValue("release_id", release.ReleaseId);
            cmd.Parameters.AddWithValue("component", release.Component);
            cmd.Parameters.AddWithValue("version", release.Version);
            cmd.Parameters.AddWithValue("architecture", release.Architecture);
            cmd.Parameters.AddWithValue("monotonic_sequence", release.MonotonicSequence);
            cmd.Parameters.AddWithValue("min_os_build", release.MinOsBuild);
            cmd.Parameters.AddWithValue("min_server_protocol_version", release.MinServerProtocolVersion);
            cmd.Parameters.AddWithValue("max_server_protocol_version", release.MaxServerProtocolVersion);
            cmd.Parameters.AddWithValue("min_ipc_version", release.MinIpcVersion);
            cmd.Parameters.AddWithValue("package_id", release.PackageId);
            cmd.Parameters.AddWithValue("package_sha256", release.PackageSha256);
            cmd.Parameters.AddWithValue("package_size_bytes", release.PackageSizeBytes);
            cmd.Parameters.AddWithValue("install_profile", release.InstallProfile);
            PostgresMapping.AddNullableParameter(cmd, "expected_authenticode_thumbprint", release.ExpectedAuthenticodeThumbprint);
            cmd.Parameters.Add(new NpgsqlParameter("dependencies_json", NpgsqlDbType.Jsonb)
            {
                Value = JsonSerializer.Serialize(release.Dependencies, ComponentLifecycleHelpers.JsonOptions)
            });
            PostgresMapping.AddNullableParameter(cmd, "recovery_reference", release.RecoveryReference);
            cmd.Parameters.AddWithValue("valid_days", release.ValidDays);
            cmd.Parameters.AddWithValue("approval_state", release.ApprovalState.ToString());
            cmd.Parameters.AddWithValue("created_by_sid", release.CreatedBySid);
            PostgresMapping.AddNullableParameter(cmd, "approved_by_sid", release.ApprovedBySid);
            cmd.Parameters.AddWithValue("created_at_utc", release.CreatedAtUtc);
            PostgresMapping.AddNullableParameter(cmd, "approved_at_utc", release.ApprovedAtUtc);
            cmd.Parameters.Add(new NpgsqlParameter("signed_envelope_json", NpgsqlDbType.Jsonb)
            {
                Value = release.SignedEnvelope is null
                    ? DBNull.Value
                    : JsonSerializer.Serialize(release.SignedEnvelope, ComponentLifecycleHelpers.JsonOptions)
            });
            cmd.Parameters.AddWithValue("is_revoked", release.IsRevoked);
            PostgresMapping.AddNullableParameter(cmd, "revocation_reason", release.RevocationReason);
            PostgresMapping.AddNullableParameter(cmd, "revoked_by_sid", release.RevokedBySid);
            PostgresMapping.AddNullableParameter(cmd, "revoked_at_utc", release.RevokedAtUtc);

            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return new CreateComponentReleaseResult(true, release);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new CreateComponentReleaseResult(
                false,
                null,
                $"A release for component '{release.Component}' ({release.Architecture}) with monotonic sequence {release.MonotonicSequence} already exists.");
        }
    }

    public async Task<ComponentReleaseRecord?> GetReleaseByIdAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ReleaseColumns} FROM component_releases WHERE release_id = @release_id;";
        cmd.Parameters.AddWithValue("release_id", releaseId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRelease(reader) : null;
    }

    public async Task<IReadOnlyList<ComponentReleaseRecord>> ListReleasesAsync(
        string? component = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder($"SELECT {ReleaseColumns} FROM component_releases WHERE 1=1");
        if (!string.IsNullOrWhiteSpace(component))
        {
            sql.Append(" AND lower(component) = lower(@component)");
            cmd.Parameters.AddWithValue("component", component.Trim());
        }

        sql.Append(" ORDER BY created_at_utc DESC, monotonic_sequence DESC;");
        cmd.CommandText = sql.ToString();

        var results = new List<ComponentReleaseRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadRelease(reader));
        }

        return results;
    }

    public async Task<ComponentReleaseRecord?> ApproveAndSignReleaseAsync(
        Guid releaseId,
        string approvedBySid,
        DateTimeOffset approvedAtUtc,
        SignedComponentManifestEnvelopeDto signedEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signedEnvelope);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE component_releases
            SET approval_state = @approved_state,
                approved_by_sid = @approved_by_sid,
                approved_at_utc = @approved_at_utc,
                signed_envelope_json = @signed_envelope_json
            WHERE release_id = @release_id
              AND is_revoked = FALSE
              AND approval_state = @draft_state
            RETURNING {ReleaseColumns};
            """;
        cmd.Parameters.AddWithValue("approved_state", ComponentReleaseApprovalState.Approved.ToString());
        cmd.Parameters.AddWithValue("approved_by_sid", approvedBySid);
        cmd.Parameters.AddWithValue("approved_at_utc", approvedAtUtc);
        cmd.Parameters.Add(new NpgsqlParameter("signed_envelope_json", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(signedEnvelope, ComponentLifecycleHelpers.JsonOptions)
        });
        cmd.Parameters.AddWithValue("release_id", releaseId);
        cmd.Parameters.AddWithValue("draft_state", ComponentReleaseApprovalState.Draft.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRelease(reader) : null;
    }

    public async Task<RevokeComponentReleaseResult?> RevokeReleaseAsync(
        Guid releaseId,
        string revokedBySid,
        string reason,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        ComponentReleaseRecord? updatedRelease;
        await using (var releaseCmd = conn.CreateCommand())
        {
            releaseCmd.Transaction = tx;
            releaseCmd.CommandText = $"""
                UPDATE component_releases
                SET approval_state = @revoked_state,
                    is_revoked = TRUE,
                    revocation_reason = @reason,
                    revoked_by_sid = @revoked_by_sid,
                    revoked_at_utc = @utc_now
                WHERE release_id = @release_id
                RETURNING {ReleaseColumns};
                """;
            releaseCmd.Parameters.AddWithValue("revoked_state", ComponentReleaseApprovalState.Revoked.ToString());
            releaseCmd.Parameters.AddWithValue("reason", reason);
            releaseCmd.Parameters.AddWithValue("revoked_by_sid", revokedBySid);
            releaseCmd.Parameters.AddWithValue("utc_now", utcNow);
            releaseCmd.Parameters.AddWithValue("release_id", releaseId);

            await using var reader = await releaseCmd.ExecuteReaderAsync(cancellationToken);
            updatedRelease = await reader.ReadAsync(cancellationToken) ? ReadRelease(reader) : null;
        }

        if (updatedRelease is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return null;
        }

        int cancelledCount;
        await using (var cancelCmd = conn.CreateCommand())
        {
            cancelCmd.Transaction = tx;
            cancelCmd.CommandText = """
                UPDATE component_update_attempts
                SET state = @cancelled_state,
                    last_reason_code = 'release_revoked',
                    updated_at_utc = @utc_now
                WHERE release_id = @release_id
                  AND state IN ('Pending', 'Downloading', 'Staged', 'Deferred');
                """;
            cancelCmd.Parameters.AddWithValue("cancelled_state", nameof(ComponentUpdateState.Cancelled));
            cancelCmd.Parameters.AddWithValue("utc_now", utcNow);
            cancelCmd.Parameters.AddWithValue("release_id", releaseId);
            cancelledCount = await cancelCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return new RevokeComponentReleaseResult(updatedRelease, cancelledCount);
    }

    public async Task<CreateUpdateRingResult> CreateRingAsync(
        UpdateRingDto ring,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ring);

        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO update_rings (
                    ring_id, name, site_id, stage, max_concurrent_devices, failure_pause_threshold,
                    is_paused, failure_count, created_at_utc, updated_at_utc
                )
                VALUES (
                    @ring_id, @name, @site_id, @stage, @max_concurrent_devices, @failure_pause_threshold,
                    @is_paused, @failure_count, @created_at_utc, @updated_at_utc
                );
                """;
            cmd.Parameters.AddWithValue("ring_id", ring.RingId);
            cmd.Parameters.AddWithValue("name", ring.Name);
            cmd.Parameters.AddWithValue("site_id", ring.SiteId);
            cmd.Parameters.AddWithValue("stage", ring.Stage);
            cmd.Parameters.AddWithValue("max_concurrent_devices", ring.MaxConcurrentDevices);
            cmd.Parameters.AddWithValue("failure_pause_threshold", ring.FailurePauseThreshold);
            cmd.Parameters.AddWithValue("is_paused", ring.IsPaused);
            cmd.Parameters.AddWithValue("failure_count", ring.FailureCount);
            cmd.Parameters.AddWithValue("created_at_utc", ring.CreatedAtUtc);
            cmd.Parameters.AddWithValue("updated_at_utc", ring.UpdatedAtUtc);

            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return new CreateUpdateRingResult(true, ring);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new CreateUpdateRingResult(
                false,
                null,
                $"Update ring '{ring.Name}' already exists in site '{ring.SiteId}'.");
        }
    }

    public async Task<UpdateRingDto?> GetRingByIdAsync(
        Guid ringId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {RingColumns} FROM update_rings WHERE ring_id = @ring_id;";
        cmd.Parameters.AddWithValue("ring_id", ringId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRing(reader) : null;
    }

    public async Task<IReadOnlyList<UpdateRingDto>> ListRingsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder($"SELECT {RingColumns} FROM update_rings WHERE 1=1");
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            sql.Append(" AND lower(site_id) = lower(@site_id)");
            cmd.Parameters.AddWithValue("site_id", siteId.Trim());
        }

        if (!allSites && allowedSiteIds is not null)
        {
            sql.Append(" AND site_id = ANY(@allowed_sites)");
            cmd.Parameters.AddWithValue("allowed_sites", allowedSiteIds.ToArray());
        }

        sql.Append(" ORDER BY site_id ASC, name ASC;");
        cmd.CommandText = sql.ToString();

        var rings = new List<UpdateRingDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rings.Add(ReadRing(reader));
        }

        return rings;
    }

    public async Task<UpdateRingDto?> SetRingPausedAsync(
        Guid ringId,
        bool isPaused,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE update_rings
            SET is_paused = @is_paused,
                failure_count = CASE WHEN @is_paused THEN failure_count ELSE 0 END,
                updated_at_utc = @utc_now
            WHERE ring_id = @ring_id
            RETURNING {RingColumns};
            """;
        cmd.Parameters.AddWithValue("is_paused", isPaused);
        cmd.Parameters.AddWithValue("utc_now", utcNow);
        cmd.Parameters.AddWithValue("ring_id", ringId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRing(reader) : null;
    }

    public async Task<UpdateRingDto?> RecordRingFailureAsync(
        Guid ringId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var updated = await IncrementRingFailureCoreAsync(conn, tx, ringId, utcNow, cancellationToken);
        if (updated is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return null;
        }

        await tx.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<long> GetLatestVerifiedSequenceAsync(
        Guid deviceId,
        string component,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT monotonic_sequence
            FROM component_update_attempts
            WHERE device_id = @device_id
              AND lower(component) = lower(@component)
              AND state = @verified_state
            ORDER BY updated_at_utc DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("component", component);
        cmd.Parameters.AddWithValue("verified_state", nameof(ComponentUpdateState.Verified));

        var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
        return scalar is long seq ? seq : 0L;
    }

    public async Task<CreateRolloutResult> CreateRolloutAttemptsAsync(
        IReadOnlyList<ComponentUpdateAttemptDto> attempts,
        IReadOnlyList<ComponentRollbackPermitDto> permits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempts);
        ArgumentNullException.ThrowIfNull(permits);

        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            foreach (var permit in permits)
            {
                await using var permitCmd = conn.CreateCommand();
                permitCmd.Transaction = tx;
                permitCmd.CommandText = """
                    INSERT INTO component_rollback_permits (
                        permit_id, target_device_id, target_release_id, component,
                        from_sequence, to_sequence, reason, approved_by_sid,
                        issued_at_utc, expires_at_utc
                    )
                    VALUES (
                        @permit_id, @target_device_id, @target_release_id, @component,
                        @from_sequence, @to_sequence, @reason, @approved_by_sid,
                        @issued_at_utc, @expires_at_utc
                    );
                    """;
                permitCmd.Parameters.AddWithValue("permit_id", permit.PermitId);
                permitCmd.Parameters.AddWithValue("target_device_id", permit.TargetDeviceId);
                permitCmd.Parameters.AddWithValue("target_release_id", permit.TargetReleaseId);
                permitCmd.Parameters.AddWithValue("component", permit.Component);
                permitCmd.Parameters.AddWithValue("from_sequence", permit.FromSequence);
                permitCmd.Parameters.AddWithValue("to_sequence", permit.ToSequence);
                permitCmd.Parameters.AddWithValue("reason", permit.Reason);
                permitCmd.Parameters.AddWithValue("approved_by_sid", permit.ApprovedBySid);
                permitCmd.Parameters.AddWithValue("issued_at_utc", permit.IssuedAtUtc);
                permitCmd.Parameters.AddWithValue("expires_at_utc", permit.ExpiresAtUtc);
                await permitCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var attempt in attempts)
            {
                await using var attemptCmd = conn.CreateCommand();
                attemptCmd.Transaction = tx;
                attemptCmd.CommandText = """
                    INSERT INTO component_update_attempts (
                        attempt_id, release_id, ring_id, device_id, component, version,
                        monotonic_sequence, state, last_reason_code, rollback_permit_id,
                        created_at_utc, updated_at_utc
                    )
                    VALUES (
                        @attempt_id, @release_id, @ring_id, @device_id, @component, @version,
                        @monotonic_sequence, @state, @last_reason_code, @rollback_permit_id,
                        @created_at_utc, @updated_at_utc
                    );
                    """;
                attemptCmd.Parameters.AddWithValue("attempt_id", attempt.AttemptId);
                attemptCmd.Parameters.AddWithValue("release_id", attempt.ReleaseId);
                attemptCmd.Parameters.AddWithValue("ring_id", attempt.RingId);
                attemptCmd.Parameters.AddWithValue("device_id", attempt.DeviceId);
                attemptCmd.Parameters.AddWithValue("component", attempt.Component);
                attemptCmd.Parameters.AddWithValue("version", attempt.Version);
                attemptCmd.Parameters.AddWithValue("monotonic_sequence", attempt.MonotonicSequence);
                attemptCmd.Parameters.AddWithValue("state", attempt.State);
                PostgresMapping.AddNullableParameter(attemptCmd, "last_reason_code", attempt.LastReasonCode);
                PostgresMapping.AddNullableParameter(attemptCmd, "rollback_permit_id", attempt.RollbackPermitId);
                attemptCmd.Parameters.AddWithValue("created_at_utc", attempt.UpdatedAtUtc);
                attemptCmd.Parameters.AddWithValue("updated_at_utc", attempt.UpdatedAtUtc);
                await attemptCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return new CreateRolloutResult(true, attempts.ToArray());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new CreateRolloutResult(
                false,
                Array.Empty<ComponentUpdateAttemptDto>(),
                "One or more target devices already have an active rollout attempt for this release.");
        }
    }

    public async Task<ComponentUpdateAttemptDto?> GetAttemptByIdAsync(
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {AttemptColumns} FROM component_update_attempts WHERE attempt_id = @attempt_id;";
        cmd.Parameters.AddWithValue("attempt_id", attemptId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAttempt(reader) : null;
    }

    public async Task<IReadOnlyList<ComponentUpdateAttemptDto>> ListAttemptsAsync(
        Guid? releaseId = null,
        Guid? ringId = null,
        Guid? deviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder("""
            SELECT a.attempt_id, a.release_id, a.ring_id, a.device_id, a.component, a.version,
                   a.monotonic_sequence, a.state, a.last_reason_code, a.rollback_permit_id, a.updated_at_utc
            FROM component_update_attempts a
            INNER JOIN update_rings r ON r.ring_id = a.ring_id
            WHERE 1=1
            """);

        if (releaseId.HasValue)
        {
            sql.Append(" AND a.release_id = @release_id");
            cmd.Parameters.AddWithValue("release_id", releaseId.Value);
        }

        if (ringId.HasValue)
        {
            sql.Append(" AND a.ring_id = @ring_id");
            cmd.Parameters.AddWithValue("ring_id", ringId.Value);
        }

        if (deviceId.HasValue)
        {
            sql.Append(" AND a.device_id = @device_id");
            cmd.Parameters.AddWithValue("device_id", deviceId.Value);
        }

        if (!allSites && allowedSiteIds is not null)
        {
            sql.Append(" AND r.site_id = ANY(@allowed_sites)");
            cmd.Parameters.AddWithValue("allowed_sites", allowedSiteIds.ToArray());
        }

        sql.Append(" ORDER BY a.updated_at_utc DESC, a.attempt_id ASC;");
        cmd.CommandText = sql.ToString();

        var attempts = new List<ComponentUpdateAttemptDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            attempts.Add(ReadAttempt(reader));
        }

        return attempts;
    }

    public async Task<IReadOnlyList<AgentPendingComponentUpdateDto>> ListPendingForDeviceAsync(
        Guid deviceId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.attempt_id, a.release_id, a.ring_id, a.component, a.version,
                   a.monotonic_sequence, a.state, r.signed_envelope_json,
                   p.permit_id, p.target_device_id, p.target_release_id, p.component,
                   p.from_sequence, p.to_sequence, p.reason, p.approved_by_sid,
                   p.issued_at_utc, p.expires_at_utc
            FROM component_update_attempts a
            INNER JOIN component_releases r ON r.release_id = a.release_id
            LEFT JOIN LATERAL (
                SELECT permit_id, target_device_id, target_release_id, component,
                       from_sequence, to_sequence, reason, approved_by_sid,
                       issued_at_utc, expires_at_utc
                FROM component_rollback_permits
                WHERE (permit_id = a.rollback_permit_id OR
                       (target_device_id = a.device_id AND target_release_id = a.release_id))
                  AND expires_at_utc > @utc_now
                ORDER BY (permit_id = a.rollback_permit_id) DESC, expires_at_utc DESC
                LIMIT 1
            ) p ON TRUE
            WHERE a.device_id = @device_id
              AND a.state IN ('Pending', 'Downloading', 'Staged', 'Deferred', 'Installing', 'Verifying')
              AND r.approval_state = @approved_state
              AND r.is_revoked = FALSE
              AND r.signed_envelope_json IS NOT NULL
            ORDER BY a.updated_at_utc ASC, a.attempt_id ASC;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("utc_now", utcNow);
        cmd.Parameters.AddWithValue("approved_state", ComponentReleaseApprovalState.Approved.ToString());

        var results = new List<AgentPendingComponentUpdateDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var envelopeJson = reader.GetString(7);
            var envelope = JsonSerializer.Deserialize<SignedComponentManifestEnvelopeDto>(
                envelopeJson,
                ComponentLifecycleHelpers.JsonOptions);
            if (envelope is null)
            {
                continue;
            }

            ComponentRollbackPermitDto? permit = null;
            if (!reader.IsDBNull(8))
            {
                permit = new ComponentRollbackPermitDto(
                    reader.GetGuid(8),
                    reader.GetGuid(9),
                    reader.GetGuid(10),
                    reader.GetString(11),
                    reader.GetInt64(12),
                    reader.GetInt64(13),
                    reader.GetString(14),
                    reader.GetString(15),
                    reader.GetFieldValue<DateTimeOffset>(16),
                    reader.GetFieldValue<DateTimeOffset>(17));
            }

            results.Add(new AgentPendingComponentUpdateDto(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                reader.GetString(6),
                envelope,
                permit));
        }

        return results;
    }

    public async Task<RecordComponentUpdateEventResult> RecordUpdateEventAsync(
        Guid attemptId,
        Guid deviceId,
        ComponentUpdateState nextState,
        string reasonCode,
        string? observedVersion,
        bool localSafetyStatePreserved,
        string? message,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        ComponentUpdateAttemptDto? existing = null;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"""
                SELECT {AttemptColumns}
                FROM component_update_attempts
                WHERE attempt_id = @attempt_id
                FOR UPDATE;
                """;
            selectCmd.Parameters.AddWithValue("attempt_id", attemptId);

            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = ReadAttempt(reader);
            }
        }

        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new RecordComponentUpdateEventResult(
                RecordComponentUpdateEventStatus.NotFound,
                null,
                null,
                false,
                $"Component update attempt '{attemptId}' was not found.");
        }

        if (existing.DeviceId != deviceId)
        {
            await tx.RollbackAsync(cancellationToken);
            return new RecordComponentUpdateEventResult(
                RecordComponentUpdateEventStatus.WrongDevice,
                null,
                null,
                false,
                "Component update attempt belongs to another device.");
        }

        if (ComponentLifecycleHelpers.IsTerminalAttemptState(existing.State))
        {
            await tx.RollbackAsync(cancellationToken);
            return new RecordComponentUpdateEventResult(
                RecordComponentUpdateEventStatus.IllegalTransition,
                existing,
                null,
                false,
                $"Attempt '{attemptId}' is already in terminal state '{existing.State}'.");
        }

        ComponentUpdateAttemptDto updatedAttempt;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = $"""
                UPDATE component_update_attempts
                SET state = @state,
                    last_reason_code = @last_reason_code,
                    updated_at_utc = @updated_at_utc
                WHERE attempt_id = @attempt_id
                RETURNING {AttemptColumns};
                """;
            updateCmd.Parameters.AddWithValue("state", nextState.ToString());
            updateCmd.Parameters.AddWithValue("last_reason_code", reasonCode);
            updateCmd.Parameters.AddWithValue("updated_at_utc", utcNow);
            updateCmd.Parameters.AddWithValue("attempt_id", attemptId);

            await using var reader = await updateCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            updatedAttempt = ReadAttempt(reader);
        }

        await using (var eventCmd = conn.CreateCommand())
        {
            eventCmd.Transaction = tx;
            eventCmd.CommandText = """
                INSERT INTO component_update_events (
                    event_id, attempt_id, device_id, state, reason_code,
                    observed_version, local_safety_state_preserved, message, occurred_at_utc
                )
                VALUES (
                    @event_id, @attempt_id, @device_id, @state, @reason_code,
                    @observed_version, @local_safety_state_preserved, @message, @occurred_at_utc
                );
                """;
            eventCmd.Parameters.AddWithValue("event_id", Guid.NewGuid());
            eventCmd.Parameters.AddWithValue("attempt_id", attemptId);
            eventCmd.Parameters.AddWithValue("device_id", deviceId);
            eventCmd.Parameters.AddWithValue("state", nextState.ToString());
            eventCmd.Parameters.AddWithValue("reason_code", reasonCode);
            PostgresMapping.AddNullableParameter(eventCmd, "observed_version", observedVersion);
            eventCmd.Parameters.AddWithValue("local_safety_state_preserved", localSafetyStatePreserved);
            PostgresMapping.AddNullableParameter(eventCmd, "message", message);
            eventCmd.Parameters.AddWithValue("occurred_at_utc", utcNow);
            await eventCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        UpdateRingDto? updatedRing = null;
        var ringAutoPaused = false;
        if (ComponentLifecycleHelpers.IsFailureRingEvent(nextState))
        {
            var priorRing = await SelectRingForUpdateAsync(conn, tx, existing.RingId, cancellationToken);
            if (priorRing is not null)
            {
                var newCount = priorRing.FailureCount + 1;
                var shouldPause = priorRing.IsPaused ||
                                  ComponentLifecyclePolicyEvaluator.ShouldPauseRingOnFailure(newCount, priorRing.FailurePauseThreshold);
                updatedRing = await UpdateRingFailureCoreAsync(conn, tx, priorRing.RingId, newCount, shouldPause, utcNow, cancellationToken);
                ringAutoPaused = !priorRing.IsPaused && shouldPause;
            }
        }

        await tx.CommitAsync(cancellationToken);
        return new RecordComponentUpdateEventResult(
            RecordComponentUpdateEventStatus.Success,
            updatedAttempt,
            updatedRing,
            ringAutoPaused);
    }

    private static async Task<UpdateRingDto?> IncrementRingFailureCoreAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid ringId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        var existing = await SelectRingForUpdateAsync(conn, tx, ringId, cancellationToken);
        if (existing is null)
        {
            return null;
        }

        var newCount = existing.FailureCount + 1;
        var shouldPause = existing.IsPaused ||
                          ComponentLifecyclePolicyEvaluator.ShouldPauseRingOnFailure(newCount, existing.FailurePauseThreshold);
        return await UpdateRingFailureCoreAsync(conn, tx, ringId, newCount, shouldPause, utcNow, cancellationToken);
    }

    private static async Task<UpdateRingDto?> SelectRingForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid ringId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {RingColumns} FROM update_rings WHERE ring_id = @ring_id FOR UPDATE;";
        cmd.Parameters.AddWithValue("ring_id", ringId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRing(reader) : null;
    }

    private static async Task<UpdateRingDto> UpdateRingFailureCoreAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid ringId,
        int failureCount,
        bool isPaused,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            UPDATE update_rings
            SET failure_count = @failure_count,
                is_paused = @is_paused,
                updated_at_utc = @utc_now
            WHERE ring_id = @ring_id
            RETURNING {RingColumns};
            """;
        cmd.Parameters.AddWithValue("failure_count", failureCount);
        cmd.Parameters.AddWithValue("is_paused", isPaused);
        cmd.Parameters.AddWithValue("utc_now", utcNow);
        cmd.Parameters.AddWithValue("ring_id", ringId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadRing(reader);
    }

    private static ComponentReleaseRecord ReadRelease(NpgsqlDataReader reader)
    {
        var depsJson = reader.GetString(14);
        var dependencies = JsonSerializer.Deserialize<string[]>(depsJson, ComponentLifecycleHelpers.JsonOptions)
            ?? Array.Empty<string>();
        var envelope = reader.IsDBNull(22)
            ? null
            : JsonSerializer.Deserialize<SignedComponentManifestEnvelopeDto>(
                reader.GetString(22),
                ComponentLifecycleHelpers.JsonOptions);

        return new ComponentReleaseRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetInt32(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt32(8),
            reader.GetGuid(9),
            reader.GetString(10),
            reader.GetInt64(11),
            reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            dependencies,
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetInt32(16),
            Enum.Parse<ComponentReleaseApprovalState>(reader.GetString(17), ignoreCase: true),
            reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19),
            reader.GetFieldValue<DateTimeOffset>(20),
            reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21),
            envelope,
            reader.GetBoolean(23),
            reader.IsDBNull(24) ? null : reader.GetString(24),
            reader.IsDBNull(25) ? null : reader.GetString(25),
            reader.IsDBNull(26) ? null : reader.GetFieldValue<DateTimeOffset>(26));
    }

    private static UpdateRingDto ReadRing(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetBoolean(6),
            reader.GetInt32(7),
            reader.GetFieldValue<DateTimeOffset>(8),
            reader.GetFieldValue<DateTimeOffset>(9));

    private static ComponentUpdateAttemptDto ReadAttempt(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6),
            reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.GetFieldValue<DateTimeOffset>(10));
}
