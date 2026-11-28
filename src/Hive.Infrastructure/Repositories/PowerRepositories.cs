using System.Text;
using Hive.Contracts;
using Hive.Domain.Power;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public sealed record WakeRequestRecord(
    WakeRequestDto Request,
    string? IdempotencyKey);

public sealed record WakeAttemptRecord(
    Guid AttemptId,
    Guid WakeRequestId,
    Guid PermitId,
    Guid RelayDeviceId,
    string Outcome,
    string? Message,
    DateTimeOffset ReportedAtUtc);

public sealed record WakePermitCandidate(
    WakeRequestDto Request,
    WakeCapabilityDto TargetCapability);

public enum CreateWakeRequestStatus
{
    Created,
    IdempotentReplay,
    RateLimited
}

public sealed record CreateWakeRequestResult(
    CreateWakeRequestStatus Status,
    WakeRequestDto? Request,
    string? ErrorDetail = null);

public enum CancelWakeRequestStatus
{
    Success,
    NotFound,
    IllegalState
}

public sealed record CancelWakeRequestResult(
    CancelWakeRequestStatus Status,
    WakeRequestDto? Request,
    string? ErrorDetail = null);

public enum RecordWakeAttemptStatus
{
    Success,
    NotFound,
    WrongRelay,
    IllegalTransition
}

public sealed record RecordWakeAttemptResult(
    RecordWakeAttemptStatus Status,
    WakeRequestDto? Request,
    string? ErrorDetail = null);

public interface IPowerRepository
{
    Task<WakeCapabilityDto> UpsertCapabilityAsync(
        Guid deviceId,
        string siteId,
        string interfaceName,
        string normalizedMacAddress,
        string subnetCidr,
        string broadcastAddress,
        string sleepCapability,
        string hibernateCapability,
        string shutdownCapability,
        bool isWiredEthernet,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<WakeCapabilityDto> ApproveCapabilityAsync(
        Guid deviceId,
        string siteId,
        string approvedMacAddress,
        string approvedSubnetCidr,
        string approvedBroadcastAddress,
        bool isApprovedRelay,
        string? relayZoneTag,
        string approvedBySid,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<WakeCapabilityDto?> GetCapabilityAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WakeCapabilityDto>> ListCapabilitiesBySiteAsync(
        string siteId,
        CancellationToken cancellationToken = default);

    Task<CreateWakeRequestResult> CreateWakeRequestAsync(
        WakeRequestDto request,
        string? idempotencyKey,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<WakeRequestDto?> GetWakeRequestAsync(
        Guid wakeRequestId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WakeRequestDto>> ListWakeRequestsAsync(
        string? siteId = null,
        Guid? targetDeviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<CancelWakeRequestResult> CancelWakeRequestAsync(
        Guid wakeRequestId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WakePermitCandidate>> ListActivePermitsForRelayAsync(
        Guid relayDeviceId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<RecordWakeAttemptResult> RecordWakeAttemptAsync(
        Guid wakeRequestId,
        Guid relayDeviceId,
        Guid permitId,
        string outcome,
        string? message,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WakeRequestDto>> ConfirmAwaitingWakeForDeviceAsync(
        Guid deviceId,
        DateTimeOffset confirmedAtUtc,
        CancellationToken cancellationToken = default);
}

internal static class PowerRepositoryRules
{
    public const int MaxRequestsPerTargetInWindow = 5;
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(15);

    public static bool ShouldPreserveApproval(
        WakeCapabilityDto existing,
        string normalizedMacAddress,
        string subnetCidr,
        string broadcastAddress,
        bool isWiredEthernet) =>
        existing.IsApproved &&
        string.Equals(existing.MacAddress, normalizedMacAddress, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(existing.SubnetCidr, subnetCidr, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(existing.BroadcastAddress, broadcastAddress, StringComparison.OrdinalIgnoreCase) &&
        existing.IsWiredEthernet == isWiredEthernet;

    public static bool IsExpirableState(WakeRequestState state) =>
        state is WakeRequestState.Queued or WakeRequestState.Sent or WakeRequestState.AwaitingHeartbeat;
}

public sealed class InMemoryPowerRepository : IPowerRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryPowerRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<WakeCapabilityDto> UpsertCapabilityAsync(
        Guid deviceId,
        string siteId,
        string interfaceName,
        string normalizedMacAddress,
        string subnetCidr,
        string broadcastAddress,
        string sleepCapability,
        string hibernateCapability,
        string shutdownCapability,
        bool isWiredEthernet,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedSubnet = subnetCidr.Trim();
        var trimmedBroadcast = broadcastAddress.Trim();

        lock (_store.SyncRoot)
        {
            var preserve = _store.WakeCapabilities.TryGetValue(deviceId, out var existing) &&
                           PowerRepositoryRules.ShouldPreserveApproval(
                               existing,
                               normalizedMacAddress,
                               trimmedSubnet,
                               trimmedBroadcast,
                               isWiredEthernet);

            var updated = new WakeCapabilityDto(
                deviceId,
                siteId,
                interfaceName.Trim(),
                normalizedMacAddress,
                trimmedSubnet,
                trimmedBroadcast,
                sleepCapability.Trim(),
                hibernateCapability.Trim(),
                shutdownCapability.Trim(),
                isWiredEthernet,
                IsApproved: preserve,
                IsApprovedRelay: preserve && existing!.IsApprovedRelay,
                RelayZoneTag: preserve ? existing!.RelayZoneTag : null,
                ApprovedBySid: preserve ? existing!.ApprovedBySid : null,
                UpdatedAtUtc: updatedAtUtc);

            _store.WakeCapabilities[deviceId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<WakeCapabilityDto> ApproveCapabilityAsync(
        Guid deviceId,
        string siteId,
        string approvedMacAddress,
        string approvedSubnetCidr,
        string approvedBroadcastAddress,
        bool isApprovedRelay,
        string? relayZoneTag,
        string approvedBySid,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var normalizedZone = RepositoryNormalization.NormalizeOptional(relayZoneTag);
        var trimmedSubnet = approvedSubnetCidr.Trim();
        var trimmedBroadcast = approvedBroadcastAddress.Trim();

        lock (_store.SyncRoot)
        {
            _store.WakeCapabilities.TryGetValue(deviceId, out var existing);

            var updated = new WakeCapabilityDto(
                deviceId,
                siteId,
                existing?.InterfaceName ?? "Unknown",
                approvedMacAddress,
                trimmedSubnet,
                trimmedBroadcast,
                existing?.SleepCapability ?? "Unknown",
                existing?.HibernateCapability ?? "Unknown",
                existing?.ShutdownCapability ?? "Unknown",
                existing?.IsWiredEthernet ?? false,
                IsApproved: true,
                IsApprovedRelay: isApprovedRelay,
                RelayZoneTag: normalizedZone,
                ApprovedBySid: approvedBySid,
                UpdatedAtUtc: updatedAtUtc);

            _store.WakeCapabilities[deviceId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<WakeCapabilityDto?> GetCapabilityAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.WakeCapabilities.TryGetValue(deviceId, out var cap);
            return Task.FromResult(cap);
        }
    }

    public Task<IReadOnlyList<WakeCapabilityDto>> ListCapabilitiesBySiteAsync(
        string siteId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<WakeCapabilityDto> items = _store.WakeCapabilities.Values
                .Where(c => string.Equals(c.SiteId, siteId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c.DeviceId)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<CreateWakeRequestResult> CreateWakeRequestAsync(
        WakeRequestDto request,
        string? idempotencyKey,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalizedKey = RepositoryNormalization.NormalizeOptional(idempotencyKey);
        var windowStart = utcNow - PowerRepositoryRules.RateLimitWindow;

        lock (_store.SyncRoot)
        {
            if (normalizedKey is not null)
            {
                var replay = _store.WakeRequests.Values.FirstOrDefault(r =>
                    r.Request.TargetDeviceId == request.TargetDeviceId &&
                    string.Equals(r.Request.SiteId, request.SiteId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.IdempotencyKey, normalizedKey, StringComparison.Ordinal));

                if (replay is not null)
                {
                    return Task.FromResult(new CreateWakeRequestResult(
                        CreateWakeRequestStatus.IdempotentReplay,
                        replay.Request));
                }
            }

            var recentCount = _store.WakeRequests.Values.Count(r =>
                r.Request.TargetDeviceId == request.TargetDeviceId &&
                r.Request.CreatedAtUtc >= windowStart);

            if (recentCount >= PowerRepositoryRules.MaxRequestsPerTargetInWindow)
            {
                return Task.FromResult(new CreateWakeRequestResult(
                    CreateWakeRequestStatus.RateLimited,
                    null,
                    $"Target workstation '{request.TargetDeviceId:D}' exceeded the limit of {PowerRepositoryRules.MaxRequestsPerTargetInWindow} wake requests per 15 minutes."));
            }

            _store.WakeRequests[request.WakeRequestId] = new WakeRequestRecord(request, normalizedKey);
            return Task.FromResult(new CreateWakeRequestResult(CreateWakeRequestStatus.Created, request));
        }
    }

    public Task<WakeRequestDto?> GetWakeRequestAsync(
        Guid wakeRequestId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult(_store.WakeRequests.TryGetValue(wakeRequestId, out var record)
                ? record.Request
                : null);
        }
    }

    public Task<IReadOnlyList<WakeRequestDto>> ListWakeRequestsAsync(
        string? siteId = null,
        Guid? targetDeviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<WakeRequestDto> query = _store.WakeRequests.Values.Select(static r => r.Request);

            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmedSite = siteId.Trim();
                query = query.Where(r => string.Equals(r.SiteId, trimmedSite, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(r => allowedSiteIds.Contains(r.SiteId));
            }

            if (targetDeviceId.HasValue)
            {
                query = query.Where(r => r.TargetDeviceId == targetDeviceId.Value);
            }

            IReadOnlyList<WakeRequestDto> result = query
                .OrderByDescending(r => r.CreatedAtUtc)
                .ThenBy(r => r.WakeRequestId)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<CancelWakeRequestResult> CancelWakeRequestAsync(
        Guid wakeRequestId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.WakeRequests.TryGetValue(wakeRequestId, out var existing))
            {
                return Task.FromResult(new CancelWakeRequestResult(
                    CancelWakeRequestStatus.NotFound,
                    null,
                    $"Wake request '{wakeRequestId:D}' was not found."));
            }

            var currentState = Enum.Parse<WakeRequestState>(existing.Request.State, ignoreCase: true);
            if (currentState is not (WakeRequestState.Requested or WakeRequestState.Queued) ||
                !WakeRequestStateMachine.CanTransition(currentState, WakeRequestState.Cancelled))
            {
                return Task.FromResult(new CancelWakeRequestResult(
                    CancelWakeRequestStatus.IllegalState,
                    existing.Request,
                    $"Wake request '{wakeRequestId:D}' is in state '{existing.Request.State}' and cannot be cancelled."));
            }

            var updated = existing.Request with
            {
                State = nameof(WakeRequestState.Cancelled),
                LastMessage = "Cancelled by operator."
            };
            _store.WakeRequests[wakeRequestId] = existing with { Request = updated };
            return Task.FromResult(new CancelWakeRequestResult(CancelWakeRequestStatus.Success, updated));
        }
    }

    public Task<IReadOnlyList<WakePermitCandidate>> ListActivePermitsForRelayAsync(
        Guid relayDeviceId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            foreach (var key in _store.WakeRequests.Keys.ToArray())
            {
                var entry = _store.WakeRequests[key];
                var req = entry.Request;
                if (req.AssignedRelayDeviceId != relayDeviceId)
                {
                    continue;
                }

                var state = Enum.Parse<WakeRequestState>(req.State, ignoreCase: true);
                if (PowerRepositoryRules.IsExpirableState(state) && req.ExpiresAtUtc <= utcNow)
                {
                    var timedOut = req with
                    {
                        State = nameof(WakeRequestState.Timeout),
                        LastMessage = "Wake request expired before completion."
                    };
                    _store.WakeRequests[key] = entry with { Request = timedOut };
                }
            }

            var results = new List<WakePermitCandidate>();
            foreach (var entry in _store.WakeRequests.Values
                         .Where(e => e.Request.AssignedRelayDeviceId == relayDeviceId &&
                                     string.Equals(e.Request.State, nameof(WakeRequestState.Queued), StringComparison.OrdinalIgnoreCase) &&
                                     e.Request.ExpiresAtUtc > utcNow &&
                                     (!e.Request.ScheduledForUtc.HasValue || e.Request.ScheduledForUtc.Value <= utcNow))
                         .OrderBy(e => e.Request.CreatedAtUtc)
                         .ThenBy(e => e.Request.WakeRequestId))
            {
                if (_store.WakeCapabilities.TryGetValue(entry.Request.TargetDeviceId, out var targetCap) &&
                    targetCap.IsApproved)
                {
                    results.Add(new WakePermitCandidate(entry.Request, targetCap));
                }
            }

            return Task.FromResult<IReadOnlyList<WakePermitCandidate>>(results);
        }
    }

    public Task<RecordWakeAttemptResult> RecordWakeAttemptAsync(
        Guid wakeRequestId,
        Guid relayDeviceId,
        Guid permitId,
        string outcome,
        string? message,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        var targetState = string.Equals(outcome, "Sent", StringComparison.OrdinalIgnoreCase)
            ? WakeRequestState.AwaitingHeartbeat
            : WakeRequestState.Failed;
        var normalizedOutcome = string.Equals(outcome, "Sent", StringComparison.OrdinalIgnoreCase)
            ? "Sent"
            : "Failed";
        var normalizedMessage = RepositoryNormalization.NormalizeOptional(message);

        lock (_store.SyncRoot)
        {
            if (!_store.WakeRequests.TryGetValue(wakeRequestId, out var existing))
            {
                return Task.FromResult(new RecordWakeAttemptResult(
                    RecordWakeAttemptStatus.NotFound,
                    null,
                    $"Wake request '{wakeRequestId:D}' was not found."));
            }

            if (existing.Request.AssignedRelayDeviceId != relayDeviceId)
            {
                return Task.FromResult(new RecordWakeAttemptResult(
                    RecordWakeAttemptStatus.WrongRelay,
                    existing.Request,
                    $"Wake request '{wakeRequestId:D}' is not assigned to relay device '{relayDeviceId:D}'."));
            }

            var currentState = Enum.Parse<WakeRequestState>(existing.Request.State, ignoreCase: true);
            if (!WakeRequestStateMachine.CanTransition(currentState, targetState))
            {
                return Task.FromResult(new RecordWakeAttemptResult(
                    RecordWakeAttemptStatus.IllegalTransition,
                    existing.Request,
                    $"Cannot transition wake request '{wakeRequestId:D}' from '{currentState}' to '{targetState}'."));
            }

            var updated = existing.Request with
            {
                State = targetState.ToString(),
                SentAtUtc = targetState == WakeRequestState.AwaitingHeartbeat
                    ? utcNow
                    : existing.Request.SentAtUtc,
                LastMessage = normalizedMessage ?? existing.Request.LastMessage
            };

            _store.WakeRequests[wakeRequestId] = existing with { Request = updated };
            _store.WakeAttempts.Add(new WakeAttemptRecord(
                Guid.NewGuid(),
                wakeRequestId,
                permitId,
                relayDeviceId,
                normalizedOutcome,
                normalizedMessage,
                utcNow));

            return Task.FromResult(new RecordWakeAttemptResult(RecordWakeAttemptStatus.Success, updated));
        }
    }

    public Task<IReadOnlyList<WakeRequestDto>> ConfirmAwaitingWakeForDeviceAsync(
        Guid deviceId,
        DateTimeOffset confirmedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var confirmed = new List<WakeRequestDto>();
            foreach (var key in _store.WakeRequests.Keys.ToArray())
            {
                var entry = _store.WakeRequests[key];
                var req = entry.Request;
                if (req.TargetDeviceId != deviceId)
                {
                    continue;
                }

                var currentState = Enum.Parse<WakeRequestState>(req.State, ignoreCase: true);
                if (currentState is not (WakeRequestState.Sent or WakeRequestState.AwaitingHeartbeat))
                {
                    continue;
                }

                if (!WakeRequestStateMachine.CanTransition(currentState, WakeRequestState.Confirmed))
                {
                    continue;
                }

                var updated = req with
                {
                    State = nameof(WakeRequestState.Confirmed),
                    ConfirmedAtUtc = confirmedAtUtc,
                    LastMessage = "Wake confirmed by authenticated device heartbeat."
                };

                _store.WakeRequests[key] = entry with { Request = updated };
                confirmed.Add(updated);
            }

            return Task.FromResult<IReadOnlyList<WakeRequestDto>>(confirmed);
        }
    }
}

public sealed class PostgresPowerRepository : IPowerRepository
{
    private const string CapabilityColumns = """
        device_id, site_id, interface_name, mac_address, subnet_cidr, broadcast_address,
        sleep_capability, hibernate_capability, shutdown_capability, is_wired_ethernet,
        is_approved, is_approved_relay, relay_zone_tag, approved_by_sid, updated_at_utc
        """;

    private const string RequestColumns = """
        wake_request_id, target_device_id, target_hostname, site_id, state, reason,
        requested_by_sid, assigned_relay_device_id, created_at_utc, scheduled_for_utc,
        expires_at_utc, sent_at_utc, confirmed_at_utc, follow_up_rdp_requested, last_message
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresPowerRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<WakeCapabilityDto> UpsertCapabilityAsync(
        Guid deviceId,
        string siteId,
        string interfaceName,
        string normalizedMacAddress,
        string subnetCidr,
        string broadcastAddress,
        string sleepCapability,
        string hibernateCapability,
        string shutdownCapability,
        bool isWiredEthernet,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedSubnet = subnetCidr.Trim();
        var trimmedBroadcast = broadcastAddress.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        WakeCapabilityDto? existing = null;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT {CapabilityColumns} FROM wake_capabilities WHERE device_id = @device_id FOR UPDATE;";
            selectCmd.Parameters.AddWithValue("device_id", deviceId);
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = ReadCapability(reader);
            }
        }

        var preserve = existing is not null &&
                       PowerRepositoryRules.ShouldPreserveApproval(
                           existing,
                           normalizedMacAddress,
                           trimmedSubnet,
                           trimmedBroadcast,
                           isWiredEthernet);

        WakeCapabilityDto saved;
        await using (var upsertCmd = conn.CreateCommand())
        {
            upsertCmd.Transaction = tx;
            upsertCmd.CommandText = $"""
                INSERT INTO wake_capabilities (
                    device_id, site_id, interface_name, mac_address, subnet_cidr, broadcast_address,
                    sleep_capability, hibernate_capability, shutdown_capability, is_wired_ethernet,
                    is_approved, is_approved_relay, relay_zone_tag, approved_by_sid, updated_at_utc
                )
                VALUES (
                    @device_id, @site_id, @interface_name, @mac_address, @subnet_cidr, @broadcast_address,
                    @sleep_capability, @hibernate_capability, @shutdown_capability, @is_wired_ethernet,
                    @is_approved, @is_approved_relay, @relay_zone_tag, @approved_by_sid, @updated_at_utc
                )
                ON CONFLICT (device_id) DO UPDATE SET
                    site_id = EXCLUDED.site_id,
                    interface_name = EXCLUDED.interface_name,
                    mac_address = EXCLUDED.mac_address,
                    subnet_cidr = EXCLUDED.subnet_cidr,
                    broadcast_address = EXCLUDED.broadcast_address,
                    sleep_capability = EXCLUDED.sleep_capability,
                    hibernate_capability = EXCLUDED.hibernate_capability,
                    shutdown_capability = EXCLUDED.shutdown_capability,
                    is_wired_ethernet = EXCLUDED.is_wired_ethernet,
                    is_approved = EXCLUDED.is_approved,
                    is_approved_relay = EXCLUDED.is_approved_relay,
                    relay_zone_tag = EXCLUDED.relay_zone_tag,
                    approved_by_sid = EXCLUDED.approved_by_sid,
                    updated_at_utc = EXCLUDED.updated_at_utc
                RETURNING {CapabilityColumns};
                """;
            upsertCmd.Parameters.AddWithValue("device_id", deviceId);
            upsertCmd.Parameters.AddWithValue("site_id", siteId);
            upsertCmd.Parameters.AddWithValue("interface_name", interfaceName.Trim());
            upsertCmd.Parameters.AddWithValue("mac_address", normalizedMacAddress);
            upsertCmd.Parameters.AddWithValue("subnet_cidr", trimmedSubnet);
            upsertCmd.Parameters.AddWithValue("broadcast_address", trimmedBroadcast);
            upsertCmd.Parameters.AddWithValue("sleep_capability", sleepCapability.Trim());
            upsertCmd.Parameters.AddWithValue("hibernate_capability", hibernateCapability.Trim());
            upsertCmd.Parameters.AddWithValue("shutdown_capability", shutdownCapability.Trim());
            upsertCmd.Parameters.AddWithValue("is_wired_ethernet", isWiredEthernet);
            upsertCmd.Parameters.AddWithValue("is_approved", preserve);
            upsertCmd.Parameters.AddWithValue("is_approved_relay", preserve && existing!.IsApprovedRelay);
            PostgresMapping.AddNullableParameter(upsertCmd, "relay_zone_tag", preserve ? existing!.RelayZoneTag : null);
            PostgresMapping.AddNullableParameter(upsertCmd, "approved_by_sid", preserve ? existing!.ApprovedBySid : null);
            upsertCmd.Parameters.AddWithValue("updated_at_utc", updatedAtUtc);

            await using var reader = await upsertCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            saved = ReadCapability(reader);
        }

        await tx.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<WakeCapabilityDto> ApproveCapabilityAsync(
        Guid deviceId,
        string siteId,
        string approvedMacAddress,
        string approvedSubnetCidr,
        string approvedBroadcastAddress,
        bool isApprovedRelay,
        string? relayZoneTag,
        string approvedBySid,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var normalizedZone = RepositoryNormalization.NormalizeOptional(relayZoneTag);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO wake_capabilities (
                device_id, site_id, interface_name, mac_address, subnet_cidr, broadcast_address,
                sleep_capability, hibernate_capability, shutdown_capability, is_wired_ethernet,
                is_approved, is_approved_relay, relay_zone_tag, approved_by_sid, updated_at_utc
            )
            VALUES (
                @device_id, @site_id, 'Unknown', @mac_address, @subnet_cidr, @broadcast_address,
                'Unknown', 'Unknown', 'Unknown', FALSE,
                TRUE, @is_approved_relay, @relay_zone_tag, @approved_by_sid, @updated_at_utc
            )
            ON CONFLICT (device_id) DO UPDATE SET
                site_id = EXCLUDED.site_id,
                mac_address = EXCLUDED.mac_address,
                subnet_cidr = EXCLUDED.subnet_cidr,
                broadcast_address = EXCLUDED.broadcast_address,
                is_approved = TRUE,
                is_approved_relay = EXCLUDED.is_approved_relay,
                relay_zone_tag = EXCLUDED.relay_zone_tag,
                approved_by_sid = EXCLUDED.approved_by_sid,
                updated_at_utc = EXCLUDED.updated_at_utc
            RETURNING {CapabilityColumns};
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("site_id", siteId);
        cmd.Parameters.AddWithValue("mac_address", approvedMacAddress);
        cmd.Parameters.AddWithValue("subnet_cidr", approvedSubnetCidr.Trim());
        cmd.Parameters.AddWithValue("broadcast_address", approvedBroadcastAddress.Trim());
        cmd.Parameters.AddWithValue("is_approved_relay", isApprovedRelay);
        PostgresMapping.AddNullableParameter(cmd, "relay_zone_tag", normalizedZone);
        cmd.Parameters.AddWithValue("approved_by_sid", approvedBySid);
        cmd.Parameters.AddWithValue("updated_at_utc", updatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadCapability(reader);
    }

    public async Task<WakeCapabilityDto?> GetCapabilityAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {CapabilityColumns} FROM wake_capabilities WHERE device_id = @device_id;";
        cmd.Parameters.AddWithValue("device_id", deviceId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCapability(reader) : null;
    }

    public async Task<IReadOnlyList<WakeCapabilityDto>> ListCapabilitiesBySiteAsync(
        string siteId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {CapabilityColumns}
            FROM wake_capabilities
            WHERE lower(site_id) = lower(@site_id)
            ORDER BY device_id ASC;
            """;
        cmd.Parameters.AddWithValue("site_id", siteId);

        var items = new List<WakeCapabilityDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadCapability(reader));
        }

        return items;
    }

    public async Task<CreateWakeRequestResult> CreateWakeRequestAsync(
        WakeRequestDto request,
        string? idempotencyKey,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalizedKey = RepositoryNormalization.NormalizeOptional(idempotencyKey);
        var windowStart = utcNow - PowerRepositoryRules.RateLimitWindow;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        // Lock target device row to serialize sliding-window rate checks per target workstation.
        await using (var lockCmd = conn.CreateCommand())
        {
            lockCmd.Transaction = tx;
            lockCmd.CommandText = "SELECT device_id FROM devices WHERE device_id = @device_id FOR UPDATE;";
            lockCmd.Parameters.AddWithValue("device_id", request.TargetDeviceId);
            await lockCmd.ExecuteScalarAsync(cancellationToken);
        }

        if (normalizedKey is not null)
        {
            await using var replayCmd = conn.CreateCommand();
            replayCmd.Transaction = tx;
            replayCmd.CommandText = $"""
                SELECT {RequestColumns}
                FROM wake_requests
                WHERE site_id = @site_id
                  AND target_device_id = @target_device_id
                  AND idempotency_key = @idempotency_key
                LIMIT 1;
                """;
            replayCmd.Parameters.AddWithValue("site_id", request.SiteId);
            replayCmd.Parameters.AddWithValue("target_device_id", request.TargetDeviceId);
            replayCmd.Parameters.AddWithValue("idempotency_key", normalizedKey);

            await using var reader = await replayCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var existing = ReadRequest(reader);
                await reader.DisposeAsync();
                await tx.CommitAsync(cancellationToken);
                return new CreateWakeRequestResult(CreateWakeRequestStatus.IdempotentReplay, existing);
            }
        }

        long recentCount;
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = """
                SELECT COUNT(*)
                FROM wake_requests
                WHERE target_device_id = @target_device_id
                  AND created_at_utc >= @window_start;
                """;
            countCmd.Parameters.AddWithValue("target_device_id", request.TargetDeviceId);
            countCmd.Parameters.AddWithValue("window_start", windowStart);
            recentCount = (long)(await countCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }

        if (recentCount >= PowerRepositoryRules.MaxRequestsPerTargetInWindow)
        {
            await tx.RollbackAsync(cancellationToken);
            return new CreateWakeRequestResult(
                CreateWakeRequestStatus.RateLimited,
                null,
                $"Target workstation '{request.TargetDeviceId:D}' exceeded the limit of {PowerRepositoryRules.MaxRequestsPerTargetInWindow} wake requests per 15 minutes.");
        }

        WakeRequestDto created;
        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = $"""
                INSERT INTO wake_requests (
                    wake_request_id, target_device_id, target_hostname, site_id, state, reason,
                    requested_by_sid, assigned_relay_device_id, idempotency_key, created_at_utc,
                    scheduled_for_utc, expires_at_utc, sent_at_utc, confirmed_at_utc,
                    follow_up_rdp_requested, last_message
                )
                VALUES (
                    @wake_request_id, @target_device_id, @target_hostname, @site_id, @state, @reason,
                    @requested_by_sid, @assigned_relay_device_id, @idempotency_key, @created_at_utc,
                    @scheduled_for_utc, @expires_at_utc, @sent_at_utc, @confirmed_at_utc,
                    @follow_up_rdp_requested, @last_message
                )
                RETURNING {RequestColumns};
                """;
            insertCmd.Parameters.AddWithValue("wake_request_id", request.WakeRequestId);
            insertCmd.Parameters.AddWithValue("target_device_id", request.TargetDeviceId);
            insertCmd.Parameters.AddWithValue("target_hostname", request.TargetHostname);
            insertCmd.Parameters.AddWithValue("site_id", request.SiteId);
            insertCmd.Parameters.AddWithValue("state", request.State);
            insertCmd.Parameters.AddWithValue("reason", request.Reason);
            insertCmd.Parameters.AddWithValue("requested_by_sid", request.RequestedBySid);
            PostgresMapping.AddNullableParameter(insertCmd, "assigned_relay_device_id", request.AssignedRelayDeviceId);
            PostgresMapping.AddNullableParameter(insertCmd, "idempotency_key", normalizedKey);
            insertCmd.Parameters.AddWithValue("created_at_utc", request.CreatedAtUtc);
            PostgresMapping.AddNullableParameter(insertCmd, "scheduled_for_utc", request.ScheduledForUtc);
            insertCmd.Parameters.AddWithValue("expires_at_utc", request.ExpiresAtUtc);
            PostgresMapping.AddNullableParameter(insertCmd, "sent_at_utc", request.SentAtUtc);
            PostgresMapping.AddNullableParameter(insertCmd, "confirmed_at_utc", request.ConfirmedAtUtc);
            insertCmd.Parameters.AddWithValue("follow_up_rdp_requested", request.FollowUpRdpRequested);
            PostgresMapping.AddNullableParameter(insertCmd, "last_message", request.LastMessage);

            await using var reader = await insertCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            created = ReadRequest(reader);
        }

        await tx.CommitAsync(cancellationToken);
        return new CreateWakeRequestResult(CreateWakeRequestStatus.Created, created);
    }

    public async Task<WakeRequestDto?> GetWakeRequestAsync(
        Guid wakeRequestId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {RequestColumns} FROM wake_requests WHERE wake_request_id = @wake_request_id;";
        cmd.Parameters.AddWithValue("wake_request_id", wakeRequestId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRequest(reader) : null;
    }

    public async Task<IReadOnlyList<WakeRequestDto>> ListWakeRequestsAsync(
        string? siteId = null,
        Guid? targetDeviceId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder($"SELECT {RequestColumns} FROM wake_requests WHERE 1=1");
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

        if (targetDeviceId.HasValue)
        {
            sql.Append(" AND target_device_id = @target_device_id");
            cmd.Parameters.AddWithValue("target_device_id", targetDeviceId.Value);
        }

        sql.Append(" ORDER BY created_at_utc DESC, wake_request_id ASC;");
        cmd.CommandText = sql.ToString();

        var items = new List<WakeRequestDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadRequest(reader));
        }

        return items;
    }

    public async Task<CancelWakeRequestResult> CancelWakeRequestAsync(
        Guid wakeRequestId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        WakeRequestDto? existing = null;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT {RequestColumns} FROM wake_requests WHERE wake_request_id = @wake_request_id FOR UPDATE;";
            selectCmd.Parameters.AddWithValue("wake_request_id", wakeRequestId);
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = ReadRequest(reader);
            }
        }

        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new CancelWakeRequestResult(
                CancelWakeRequestStatus.NotFound,
                null,
                $"Wake request '{wakeRequestId:D}' was not found.");
        }

        var currentState = Enum.Parse<WakeRequestState>(existing.State, ignoreCase: true);
        if (currentState is not (WakeRequestState.Requested or WakeRequestState.Queued) ||
            !WakeRequestStateMachine.CanTransition(currentState, WakeRequestState.Cancelled))
        {
            await tx.RollbackAsync(cancellationToken);
            return new CancelWakeRequestResult(
                CancelWakeRequestStatus.IllegalState,
                existing,
                $"Wake request '{wakeRequestId:D}' is in state '{existing.State}' and cannot be cancelled.");
        }

        WakeRequestDto updated;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = $"""
                UPDATE wake_requests
                SET state = @state,
                    last_message = @last_message
                WHERE wake_request_id = @wake_request_id
                RETURNING {RequestColumns};
                """;
            updateCmd.Parameters.AddWithValue("state", nameof(WakeRequestState.Cancelled));
            updateCmd.Parameters.AddWithValue("last_message", "Cancelled by operator.");
            updateCmd.Parameters.AddWithValue("wake_request_id", wakeRequestId);

            await using var reader = await updateCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            updated = ReadRequest(reader);
        }

        await tx.CommitAsync(cancellationToken);
        return new CancelWakeRequestResult(CancelWakeRequestStatus.Success, updated);
    }

    public async Task<IReadOnlyList<WakePermitCandidate>> ListActivePermitsForRelayAsync(
        Guid relayDeviceId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var timeoutCmd = conn.CreateCommand())
        {
            timeoutCmd.Transaction = tx;
            timeoutCmd.CommandText = """
                UPDATE wake_requests
                SET state = @timeout_state,
                    last_message = @timeout_message
                WHERE assigned_relay_device_id = @relay_device_id
                  AND state IN ('Queued', 'Sent', 'AwaitingHeartbeat')
                  AND expires_at_utc <= @utc_now;
                """;
            timeoutCmd.Parameters.AddWithValue("timeout_state", nameof(WakeRequestState.Timeout));
            timeoutCmd.Parameters.AddWithValue("timeout_message", "Wake request expired before completion.");
            timeoutCmd.Parameters.AddWithValue("relay_device_id", relayDeviceId);
            timeoutCmd.Parameters.AddWithValue("utc_now", utcNow);
            await timeoutCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var candidates = new List<WakePermitCandidate>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = """
                SELECT
                    r.wake_request_id, r.target_device_id, r.target_hostname, r.site_id, r.state, r.reason,
                    r.requested_by_sid, r.assigned_relay_device_id, r.created_at_utc, r.scheduled_for_utc,
                    r.expires_at_utc, r.sent_at_utc, r.confirmed_at_utc, r.follow_up_rdp_requested, r.last_message,
                    c.device_id, c.site_id, c.interface_name, c.mac_address, c.subnet_cidr, c.broadcast_address,
                    c.sleep_capability, c.hibernate_capability, c.shutdown_capability, c.is_wired_ethernet,
                    c.is_approved, c.is_approved_relay, c.relay_zone_tag, c.approved_by_sid, c.updated_at_utc
                FROM wake_requests r
                INNER JOIN wake_capabilities c ON c.device_id = r.target_device_id
                WHERE r.assigned_relay_device_id = @relay_device_id
                  AND r.state = 'Queued'
                  AND r.expires_at_utc > @utc_now
                  AND (r.scheduled_for_utc IS NULL OR r.scheduled_for_utc <= @utc_now)
                  AND c.is_approved = TRUE
                ORDER BY r.created_at_utc ASC, r.wake_request_id ASC;
                """;
            selectCmd.Parameters.AddWithValue("relay_device_id", relayDeviceId);
            selectCmd.Parameters.AddWithValue("utc_now", utcNow);

            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var req = ReadRequest(reader, offset: 0);
                var cap = ReadCapability(reader, offset: 15);
                candidates.Add(new WakePermitCandidate(req, cap));
            }
        }

        await tx.CommitAsync(cancellationToken);
        return candidates;
    }

    public async Task<RecordWakeAttemptResult> RecordWakeAttemptAsync(
        Guid wakeRequestId,
        Guid relayDeviceId,
        Guid permitId,
        string outcome,
        string? message,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        var targetState = string.Equals(outcome, "Sent", StringComparison.OrdinalIgnoreCase)
            ? WakeRequestState.AwaitingHeartbeat
            : WakeRequestState.Failed;
        var normalizedOutcome = string.Equals(outcome, "Sent", StringComparison.OrdinalIgnoreCase)
            ? "Sent"
            : "Failed";
        var normalizedMessage = RepositoryNormalization.NormalizeOptional(message);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        WakeRequestDto? existing = null;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT {RequestColumns} FROM wake_requests WHERE wake_request_id = @wake_request_id FOR UPDATE;";
            selectCmd.Parameters.AddWithValue("wake_request_id", wakeRequestId);
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = ReadRequest(reader);
            }
        }

        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new RecordWakeAttemptResult(
                RecordWakeAttemptStatus.NotFound,
                null,
                $"Wake request '{wakeRequestId:D}' was not found.");
        }

        if (existing.AssignedRelayDeviceId != relayDeviceId)
        {
            await tx.RollbackAsync(cancellationToken);
            return new RecordWakeAttemptResult(
                RecordWakeAttemptStatus.WrongRelay,
                existing,
                $"Wake request '{wakeRequestId:D}' is not assigned to relay device '{relayDeviceId:D}'.");
        }

        var currentState = Enum.Parse<WakeRequestState>(existing.State, ignoreCase: true);
        if (!WakeRequestStateMachine.CanTransition(currentState, targetState))
        {
            await tx.RollbackAsync(cancellationToken);
            return new RecordWakeAttemptResult(
                RecordWakeAttemptStatus.IllegalTransition,
                existing,
                $"Cannot transition wake request '{wakeRequestId:D}' from '{currentState}' to '{targetState}'.");
        }

        WakeRequestDto updated;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = $"""
                UPDATE wake_requests
                SET state = @state,
                    sent_at_utc = COALESCE(@sent_at_utc, sent_at_utc),
                    last_message = COALESCE(@last_message, last_message)
                WHERE wake_request_id = @wake_request_id
                RETURNING {RequestColumns};
                """;
            updateCmd.Parameters.AddWithValue("state", targetState.ToString());
            PostgresMapping.AddNullableParameter(
                updateCmd,
                "sent_at_utc",
                targetState == WakeRequestState.AwaitingHeartbeat ? utcNow : null);
            PostgresMapping.AddNullableParameter(updateCmd, "last_message", normalizedMessage);
            updateCmd.Parameters.AddWithValue("wake_request_id", wakeRequestId);

            await using var reader = await updateCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            updated = ReadRequest(reader);
        }

        await using (var attemptCmd = conn.CreateCommand())
        {
            attemptCmd.Transaction = tx;
            attemptCmd.CommandText = """
                INSERT INTO wake_attempts (
                    attempt_id, wake_request_id, permit_id, relay_device_id, outcome, message, reported_at_utc
                )
                VALUES (
                    @attempt_id, @wake_request_id, @permit_id, @relay_device_id, @outcome, @message, @reported_at_utc
                );
                """;
            attemptCmd.Parameters.AddWithValue("attempt_id", Guid.NewGuid());
            attemptCmd.Parameters.AddWithValue("wake_request_id", wakeRequestId);
            attemptCmd.Parameters.AddWithValue("permit_id", permitId);
            attemptCmd.Parameters.AddWithValue("relay_device_id", relayDeviceId);
            attemptCmd.Parameters.AddWithValue("outcome", normalizedOutcome);
            PostgresMapping.AddNullableParameter(attemptCmd, "message", normalizedMessage);
            attemptCmd.Parameters.AddWithValue("reported_at_utc", utcNow);
            await attemptCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return new RecordWakeAttemptResult(RecordWakeAttemptStatus.Success, updated);
    }

    public async Task<IReadOnlyList<WakeRequestDto>> ConfirmAwaitingWakeForDeviceAsync(
        Guid deviceId,
        DateTimeOffset confirmedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE wake_requests
            SET state = @confirmed_state,
                confirmed_at_utc = @confirmed_at_utc,
                last_message = @last_message
            WHERE target_device_id = @device_id
              AND state IN ('Sent', 'AwaitingHeartbeat')
            RETURNING {RequestColumns};
            """;
        cmd.Parameters.AddWithValue("confirmed_state", nameof(WakeRequestState.Confirmed));
        cmd.Parameters.AddWithValue("confirmed_at_utc", confirmedAtUtc);
        cmd.Parameters.AddWithValue("last_message", "Wake confirmed by authenticated device heartbeat.");
        cmd.Parameters.AddWithValue("device_id", deviceId);

        var confirmed = new List<WakeRequestDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            confirmed.Add(ReadRequest(reader));
        }

        return confirmed;
    }

    private static WakeCapabilityDto ReadCapability(NpgsqlDataReader reader, int offset = 0) =>
        new(
            reader.GetGuid(offset + 0),
            reader.GetString(offset + 1),
            reader.GetString(offset + 2),
            reader.GetString(offset + 3),
            reader.GetString(offset + 4),
            reader.GetString(offset + 5),
            reader.GetString(offset + 6),
            reader.GetString(offset + 7),
            reader.GetString(offset + 8),
            reader.GetBoolean(offset + 9),
            reader.GetBoolean(offset + 10),
            reader.GetBoolean(offset + 11),
            reader.IsDBNull(offset + 12) ? null : reader.GetString(offset + 12),
            reader.IsDBNull(offset + 13) ? null : reader.GetString(offset + 13),
            reader.GetFieldValue<DateTimeOffset>(offset + 14));

    private static WakeRequestDto ReadRequest(NpgsqlDataReader reader, int offset = 0) =>
        new(
            reader.GetGuid(offset + 0),
            reader.GetGuid(offset + 1),
            reader.GetString(offset + 2),
            reader.GetString(offset + 3),
            reader.GetString(offset + 4),
            reader.GetString(offset + 5),
            reader.GetString(offset + 6),
            reader.IsDBNull(offset + 7) ? null : reader.GetGuid(offset + 7),
            reader.GetFieldValue<DateTimeOffset>(offset + 8),
            reader.IsDBNull(offset + 9) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 9),
            reader.GetFieldValue<DateTimeOffset>(offset + 10),
            reader.IsDBNull(offset + 11) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 11),
            reader.IsDBNull(offset + 12) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 12),
            reader.GetBoolean(offset + 13),
            reader.IsDBNull(offset + 14) ? null : reader.GetString(offset + 14));
}
