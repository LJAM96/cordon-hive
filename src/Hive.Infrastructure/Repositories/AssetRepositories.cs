using System.Text;
using Hive.Contracts;
using Hive.Domain.Assets;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public enum AssetMutationStatus
{
    Success,
    NotFound,
    DuplicateAssetNumber,
    ConcurrencyConflict,
    IllegalTransition
}

public sealed record AssetMutationResult(
    AssetMutationStatus Status,
    AssetDetailDto? Asset,
    string? ErrorDetail = null);

public interface IAssetRepository
{
    Task<AssetMutationResult> CreateAssetAsync(
        CreateAssetRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        AssetStatus initialStatus = AssetStatus.Draft,
        CancellationToken cancellationToken = default);

    Task<AssetDetailDto?> GetAssetDetailAsync(
        Guid assetId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AssetSummaryDto>> ListAssetsAsync(
        string? siteId = null,
        string? category = null,
        string? status = null,
        string? allocatedUserSid = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<AssetMutationResult> TransitionStatusAsync(
        Guid assetId,
        AssetStatus targetStatus,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        AssetCondition? updatedCondition = null,
        CancellationToken cancellationToken = default);

    Task<AssetMutationResult> TransferAssetAsync(
        Guid assetId,
        string? assignedUserSid,
        Guid? assignedDeviceId,
        string? newLocationLabel,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<AssetMutationResult> VerifyAssetAsync(
        Guid assetId,
        AssetCondition condition,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        DateTimeOffset? nextVerificationDueUtc = null,
        CancellationToken cancellationToken = default);

    Task<AssetMutationResult> RevokeQrLabelAsync(
        Guid assetId,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);
}

internal static class AssetRepositoryHelpers
{
    public static AssetSummaryDto ToSummary(AssetDetailDto detail) =>
        new(
            detail.AssetId,
            detail.AssetNumber,
            detail.Category,
            detail.SiteId,
            detail.Status,
            detail.Condition,
            detail.Manufacturer,
            detail.Model,
            detail.SerialNumber,
            detail.SerialProvenance,
            detail.LocationLabel,
            detail.LinkedDeviceId,
            detail.AllocatedUserSid,
            detail.QrLabelRevoked,
            detail.RowVersion,
            detail.UpdatedAtUtc);

    public static AssetStatus? ResolveTransferTargetStatus(AssetStatus currentStatus, bool hasAssignee)
    {
        if (hasAssignee)
        {
            return currentStatus switch
            {
                AssetStatus.Available => AssetStatus.Allocated,
                AssetStatus.Allocated => AssetStatus.Allocated,
                _ => null
            };
        }

        return currentStatus == AssetStatus.Allocated
            ? AssetStatus.Available
            : currentStatus;
    }
}

public sealed class InMemoryAssetRepository : IAssetRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryAssetRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<AssetMutationResult> CreateAssetAsync(
        CreateAssetRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        AssetStatus initialStatus = AssetStatus.Draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var assetNumber = request.AssetNumber.Trim();
        var siteId = request.SiteId.Trim();
        var category = Enum.Parse<AssetCategory>(request.Category.Trim(), ignoreCase: true).ToString();
        var condition = Enum.Parse<AssetCondition>(request.Condition.Trim(), ignoreCase: true).ToString();
        var provenance = Enum.Parse<AssetSerialProvenance>(request.SerialProvenance.Trim(), ignoreCase: true).ToString();
        var status = initialStatus == AssetStatus.Available
            ? nameof(AssetStatus.Available)
            : nameof(AssetStatus.Draft);
        var locationLabel = RepositoryNormalization.NormalizeOptional(request.LocationLabel);

        lock (_store.SyncRoot)
        {
            if (_store.Assets.Values.Any(a =>
                    string.Equals(a.AssetNumber, assetNumber, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.DuplicateAssetNumber,
                    null,
                    $"Asset number '{assetNumber}' is already registered."));
            }

            var assetId = Guid.NewGuid();
            var createdEvent = new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetCreated",
                null,
                status,
                null,
                locationLabel,
                actorSid,
                "Asset registered.",
                nowUtc);

            var events = new List<AssetEventDto> { createdEvent };
            var assignments = new List<AssetAssignmentDto>();

            var detail = new AssetDetailDto(
                assetId,
                assetNumber,
                category,
                siteId,
                status,
                condition,
                RepositoryNormalization.NormalizeOptional(request.Manufacturer),
                RepositoryNormalization.NormalizeOptional(request.Model),
                RepositoryNormalization.NormalizeOptional(request.SerialNumber),
                provenance,
                RepositoryNormalization.NormalizeOptional(request.FirmwareVersion),
                locationLabel,
                request.LinkedDeviceId,
                null,
                request.AcquiredAtUtc,
                request.WarrantyExpiresAtUtc,
                null,
                request.NextVerificationDueUtc,
                QrLabelRevoked: false,
                RowVersion: 1,
                RepositoryNormalization.NormalizeOptional(request.Notes),
                nowUtc,
                nowUtc,
                Array.Empty<AssetAssignmentDto>(),
                Array.Empty<AssetEventDto>());

            _store.Assets[assetId] = detail;
            _store.AssetAssignments[assetId] = assignments;
            _store.AssetEvents[assetId] = events;

            return Task.FromResult(new AssetMutationResult(
                AssetMutationStatus.Success,
                HydrateDetailLocked(detail)));
        }
    }

    public Task<AssetDetailDto?> GetAssetDetailAsync(
        Guid assetId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.Assets.TryGetValue(assetId, out var detail))
            {
                return Task.FromResult<AssetDetailDto?>(null);
            }

            return Task.FromResult<AssetDetailDto?>(HydrateDetailLocked(detail));
        }
    }

    public Task<IReadOnlyList<AssetSummaryDto>> ListAssetsAsync(
        string? siteId = null,
        string? category = null,
        string? status = null,
        string? allocatedUserSid = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<AssetDetailDto> query = _store.Assets.Values;

            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmedSite = siteId.Trim();
                query = query.Where(a => string.Equals(a.SiteId, trimmedSite, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(a => allowedSiteIds.Contains(a.SiteId));
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                var trimmedCategory = category.Trim();
                query = query.Where(a => string.Equals(a.Category, trimmedCategory, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                var trimmedStatus = status.Trim();
                query = query.Where(a => string.Equals(a.Status, trimmedStatus, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(allocatedUserSid))
            {
                var trimmedUser = allocatedUserSid.Trim();
                query = query.Where(a =>
                    !string.IsNullOrWhiteSpace(a.AllocatedUserSid) &&
                    string.Equals(a.AllocatedUserSid, trimmedUser, StringComparison.OrdinalIgnoreCase));
            }

            IReadOnlyList<AssetSummaryDto> results = query
                .OrderBy(a => a.SiteId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.AssetNumber, StringComparer.OrdinalIgnoreCase)
                .Select(AssetRepositoryHelpers.ToSummary)
                .ToArray();

            return Task.FromResult(results);
        }
    }

    public Task<AssetMutationResult> TransitionStatusAsync(
        Guid assetId,
        AssetStatus targetStatus,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        AssetCondition? updatedCondition = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason.Trim();

        lock (_store.SyncRoot)
        {
            if (!_store.Assets.TryGetValue(assetId, out var existing))
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.NotFound,
                    null,
                    $"Asset '{assetId:D}' was not found."));
            }

            if (existing.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.ConcurrencyConflict,
                    HydrateDetailLocked(existing),
                    "Asset was modified by another request. Reload and retry with the current RowVersion."));
            }

            var currentStatus = Enum.Parse<AssetStatus>(existing.Status, ignoreCase: true);
            if (!AssetLifecycleStateMachine.CanTransition(currentStatus, targetStatus))
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.IllegalTransition,
                    HydrateDetailLocked(existing),
                    $"Illegal asset lifecycle transition from {currentStatus} to {targetStatus}."));
            }

            var updated = existing with
            {
                Status = targetStatus.ToString(),
                Condition = updatedCondition?.ToString() ?? existing.Condition,
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.Assets[assetId] = updated;
            AppendEventLocked(assetId, new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetStatusChanged",
                existing.Status,
                updated.Status,
                existing.LocationLabel,
                updated.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc));

            return Task.FromResult(new AssetMutationResult(
                AssetMutationStatus.Success,
                HydrateDetailLocked(updated)));
        }
    }

    public Task<AssetMutationResult> TransferAssetAsync(
        Guid assetId,
        string? assignedUserSid,
        Guid? assignedDeviceId,
        string? newLocationLabel,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = RepositoryNormalization.NormalizeOptional(assignedUserSid);
        var normalizedLocation = RepositoryNormalization.NormalizeOptional(newLocationLabel);
        var trimmedReason = reason.Trim();
        var hasAssignee = normalizedUser is not null || assignedDeviceId.HasValue;

        lock (_store.SyncRoot)
        {
            if (!_store.Assets.TryGetValue(assetId, out var existing))
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.NotFound,
                    null,
                    $"Asset '{assetId:D}' was not found."));
            }

            if (existing.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.ConcurrencyConflict,
                    HydrateDetailLocked(existing),
                    "Asset was modified by another request. Reload and retry with the current RowVersion."));
            }

            var currentStatus = Enum.Parse<AssetStatus>(existing.Status, ignoreCase: true);
            var targetStatus = AssetRepositoryHelpers.ResolveTransferTargetStatus(currentStatus, hasAssignee);
            if (targetStatus is null)
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.IllegalTransition,
                    HydrateDetailLocked(existing),
                    $"Asset in status '{currentStatus}' cannot be transferred or allocated."));
            }

            if (!_store.AssetAssignments.TryGetValue(assetId, out var assignments))
            {
                assignments = new List<AssetAssignmentDto>();
                _store.AssetAssignments[assetId] = assignments;
            }

            for (var i = 0; i < assignments.Count; i++)
            {
                if (assignments[i].ValidToUtc is null)
                {
                    assignments[i] = assignments[i] with { ValidToUtc = nowUtc };
                }
            }

            if (hasAssignee)
            {
                assignments.Add(new AssetAssignmentDto(
                    Guid.NewGuid(),
                    assetId,
                    normalizedUser,
                    assignedDeviceId,
                    normalizedLocation,
                    actorSid,
                    trimmedReason,
                    nowUtc,
                    null));
            }

            var updated = existing with
            {
                Status = targetStatus.Value.ToString(),
                AllocatedUserSid = normalizedUser,
                LinkedDeviceId = assignedDeviceId,
                LocationLabel = normalizedLocation,
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.Assets[assetId] = updated;
            AppendEventLocked(assetId, new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetTransferred",
                existing.Status,
                updated.Status,
                existing.LocationLabel,
                updated.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc));

            return Task.FromResult(new AssetMutationResult(
                AssetMutationStatus.Success,
                HydrateDetailLocked(updated)));
        }
    }

    public Task<AssetMutationResult> VerifyAssetAsync(
        Guid assetId,
        AssetCondition condition,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        DateTimeOffset? nextVerificationDueUtc = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason.Trim();

        lock (_store.SyncRoot)
        {
            if (!_store.Assets.TryGetValue(assetId, out var existing))
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.NotFound,
                    null,
                    $"Asset '{assetId:D}' was not found."));
            }

            if (existing.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.ConcurrencyConflict,
                    HydrateDetailLocked(existing),
                    "Asset was modified by another request. Reload and retry with the current RowVersion."));
            }

            var updated = existing with
            {
                Condition = condition.ToString(),
                LastVerifiedAtUtc = nowUtc,
                NextVerificationDueUtc = nextVerificationDueUtc ?? existing.NextVerificationDueUtc,
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.Assets[assetId] = updated;
            AppendEventLocked(assetId, new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetVerified",
                existing.Status,
                updated.Status,
                existing.LocationLabel,
                updated.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc));

            return Task.FromResult(new AssetMutationResult(
                AssetMutationStatus.Success,
                HydrateDetailLocked(updated)));
        }
    }

    public Task<AssetMutationResult> RevokeQrLabelAsync(
        Guid assetId,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason.Trim();

        lock (_store.SyncRoot)
        {
            if (!_store.Assets.TryGetValue(assetId, out var existing))
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.NotFound,
                    null,
                    $"Asset '{assetId:D}' was not found."));
            }

            if (existing.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(new AssetMutationResult(
                    AssetMutationStatus.ConcurrencyConflict,
                    HydrateDetailLocked(existing),
                    "Asset was modified by another request. Reload and retry with the current RowVersion."));
            }

            var updated = existing with
            {
                QrLabelRevoked = true,
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.Assets[assetId] = updated;
            AppendEventLocked(assetId, new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetQrRevoked",
                existing.Status,
                updated.Status,
                existing.LocationLabel,
                updated.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc));

            return Task.FromResult(new AssetMutationResult(
                AssetMutationStatus.Success,
                HydrateDetailLocked(updated)));
        }
    }

    private void AppendEventLocked(Guid assetId, AssetEventDto assetEvent)
    {
        if (!_store.AssetEvents.TryGetValue(assetId, out var events))
        {
            events = new List<AssetEventDto>();
            _store.AssetEvents[assetId] = events;
        }

        events.Add(assetEvent);
    }

    private AssetDetailDto HydrateDetailLocked(AssetDetailDto asset)
    {
        var assignments = _store.AssetAssignments.TryGetValue(asset.AssetId, out var assignmentList)
            ? assignmentList.OrderByDescending(a => a.ValidFromUtc).ToArray()
            : Array.Empty<AssetAssignmentDto>();

        var events = _store.AssetEvents.TryGetValue(asset.AssetId, out var eventList)
            ? eventList.OrderByDescending(e => e.OccurredAtUtc).ToArray()
            : Array.Empty<AssetEventDto>();

        return asset with
        {
            AssignmentHistory = assignments,
            Events = events
        };
    }
}

public sealed class PostgresAssetRepository : IAssetRepository
{
    private const string AssetColumns = """
        asset_id, asset_number, category, site_id, status, condition,
        manufacturer, model, serial_number, serial_provenance, firmware_version,
        location_label, linked_device_id, allocated_user_sid, acquired_at_utc,
        warranty_expires_at_utc, last_verified_at_utc, next_verification_due_utc,
        qr_label_revoked, row_version, notes, created_at_utc, updated_at_utc
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresAssetRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<AssetMutationResult> CreateAssetAsync(
        CreateAssetRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        AssetStatus initialStatus = AssetStatus.Draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var assetId = Guid.NewGuid();
        var assetNumber = request.AssetNumber.Trim();
        var siteId = request.SiteId.Trim();
        var category = Enum.Parse<AssetCategory>(request.Category.Trim(), ignoreCase: true).ToString();
        var condition = Enum.Parse<AssetCondition>(request.Condition.Trim(), ignoreCase: true).ToString();
        var provenance = Enum.Parse<AssetSerialProvenance>(request.SerialProvenance.Trim(), ignoreCase: true).ToString();
        var status = initialStatus == AssetStatus.Available
            ? nameof(AssetStatus.Available)
            : nameof(AssetStatus.Draft);
        var manufacturer = RepositoryNormalization.NormalizeOptional(request.Manufacturer);
        var model = RepositoryNormalization.NormalizeOptional(request.Model);
        var serialNumber = RepositoryNormalization.NormalizeOptional(request.SerialNumber);
        var firmwareVersion = RepositoryNormalization.NormalizeOptional(request.FirmwareVersion);
        var locationLabel = RepositoryNormalization.NormalizeOptional(request.LocationLabel);
        var notes = RepositoryNormalization.NormalizeOptional(request.Notes);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            await using (var insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO assets (
                        asset_id, asset_number, category, site_id, status, condition,
                        manufacturer, model, serial_number, serial_provenance, firmware_version,
                        location_label, linked_device_id, allocated_user_sid, acquired_at_utc,
                        warranty_expires_at_utc, last_verified_at_utc, next_verification_due_utc,
                        qr_label_revoked, row_version, notes, created_at_utc, updated_at_utc
                    )
                    VALUES (
                        @asset_id, @asset_number, @category, @site_id, @status, @condition,
                        @manufacturer, @model, @serial_number, @serial_provenance, @firmware_version,
                        @location_label, @linked_device_id, NULL, @acquired_at_utc,
                        @warranty_expires_at_utc, NULL, @next_verification_due_utc,
                        FALSE, 1, @notes, @created_at_utc, @updated_at_utc
                    );
                    """;
                insertCmd.Parameters.AddWithValue("asset_id", assetId);
                insertCmd.Parameters.AddWithValue("asset_number", assetNumber);
                insertCmd.Parameters.AddWithValue("category", category);
                insertCmd.Parameters.AddWithValue("site_id", siteId);
                insertCmd.Parameters.AddWithValue("status", status);
                insertCmd.Parameters.AddWithValue("condition", condition);
                PostgresMapping.AddNullableParameter(insertCmd, "manufacturer", manufacturer);
                PostgresMapping.AddNullableParameter(insertCmd, "model", model);
                PostgresMapping.AddNullableParameter(insertCmd, "serial_number", serialNumber);
                insertCmd.Parameters.AddWithValue("serial_provenance", provenance);
                PostgresMapping.AddNullableParameter(insertCmd, "firmware_version", firmwareVersion);
                PostgresMapping.AddNullableParameter(insertCmd, "location_label", locationLabel);
                PostgresMapping.AddNullableParameter(insertCmd, "linked_device_id", request.LinkedDeviceId);
                PostgresMapping.AddNullableParameter(insertCmd, "acquired_at_utc", request.AcquiredAtUtc);
                PostgresMapping.AddNullableParameter(insertCmd, "warranty_expires_at_utc", request.WarrantyExpiresAtUtc);
                PostgresMapping.AddNullableParameter(insertCmd, "next_verification_due_utc", request.NextVerificationDueUtc);
                PostgresMapping.AddNullableParameter(insertCmd, "notes", notes);
                insertCmd.Parameters.AddWithValue("created_at_utc", nowUtc);
                insertCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertEventAsync(
                conn,
                tx,
                new AssetEventDto(
                    Guid.NewGuid(),
                    assetId,
                    "AssetCreated",
                    null,
                    status,
                    null,
                    locationLabel,
                    actorSid,
                    "Asset registered.",
                    nowUtc),
                cancellationToken);

            var detail = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return new AssetMutationResult(AssetMutationStatus.Success, detail);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.DuplicateAssetNumber,
                null,
                $"Asset number '{assetNumber}' is already registered.");
        }
    }

    public async Task<AssetDetailDto?> GetAssetDetailAsync(
        Guid assetId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await LoadDetailAsync(conn, null, assetId, cancellationToken);
    }

    public async Task<IReadOnlyList<AssetSummaryDto>> ListAssetsAsync(
        string? siteId = null,
        string? category = null,
        string? status = null,
        string? allocatedUserSid = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder($"""
            SELECT asset_id, asset_number, category, site_id, status, condition,
                   manufacturer, model, serial_number, serial_provenance, location_label,
                   linked_device_id, allocated_user_sid, qr_label_revoked, row_version, updated_at_utc
            FROM assets
            WHERE 1=1
            """);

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

        if (!string.IsNullOrWhiteSpace(category))
        {
            sql.Append(" AND lower(category) = lower(@category)");
            cmd.Parameters.AddWithValue("category", category.Trim());
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            sql.Append(" AND lower(status) = lower(@status)");
            cmd.Parameters.AddWithValue("status", status.Trim());
        }

        if (!string.IsNullOrWhiteSpace(allocatedUserSid))
        {
            sql.Append(" AND allocated_user_sid IS NOT NULL AND lower(allocated_user_sid) = lower(@allocated_user_sid)");
            cmd.Parameters.AddWithValue("allocated_user_sid", allocatedUserSid.Trim());
        }

        sql.Append(" ORDER BY lower(site_id) ASC, lower(asset_number) ASC;");
        cmd.CommandText = sql.ToString();

        var items = new List<AssetSummaryDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new AssetSummaryDto(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetGuid(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetBoolean(13),
                reader.GetInt64(14),
                reader.GetFieldValue<DateTimeOffset>(15)));
        }

        return items;
    }

    public async Task<AssetMutationResult> TransitionStatusAsync(
        Guid assetId,
        AssetStatus targetStatus,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        AssetCondition? updatedCondition = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadAssetForUpdateAsync(conn, tx, assetId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(AssetMutationStatus.NotFound, null, $"Asset '{assetId:D}' was not found.");
        }

        if (existing.RowVersion != expectedRowVersion)
        {
            var hydrated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.ConcurrencyConflict,
                hydrated,
                "Asset was modified by another request. Reload and retry with the current RowVersion.");
        }

        var currentStatus = Enum.Parse<AssetStatus>(existing.Status, ignoreCase: true);
        if (!AssetLifecycleStateMachine.CanTransition(currentStatus, targetStatus))
        {
            var hydrated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.IllegalTransition,
                hydrated,
                $"Illegal asset lifecycle transition from {currentStatus} to {targetStatus}.");
        }

        var nextCondition = updatedCondition?.ToString() ?? existing.Condition;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE assets
                SET status = @status,
                    condition = @condition,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE asset_id = @asset_id;
                """;
            updateCmd.Parameters.AddWithValue("asset_id", assetId);
            updateCmd.Parameters.AddWithValue("status", targetStatus.ToString());
            updateCmd.Parameters.AddWithValue("condition", nextCondition);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetStatusChanged",
                existing.Status,
                targetStatus.ToString(),
                existing.LocationLabel,
                existing.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc),
            cancellationToken);

        var updated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new AssetMutationResult(AssetMutationStatus.Success, updated);
    }

    public async Task<AssetMutationResult> TransferAssetAsync(
        Guid assetId,
        string? assignedUserSid,
        Guid? assignedDeviceId,
        string? newLocationLabel,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var result = await TransferAssetInTransactionAsync(
            conn,
            tx,
            assetId,
            assignedUserSid,
            assignedDeviceId,
            newLocationLabel,
            reason,
            expectedRowVersion,
            actorSid,
            nowUtc,
            cancellationToken);

        if (result.Status == AssetMutationStatus.Success)
        {
            await tx.CommitAsync(cancellationToken);
        }
        else
        {
            await tx.RollbackAsync(cancellationToken);
        }

        return result;
    }

    internal static async Task<AssetMutationResult> TransferAssetInTransactionAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid assetId,
        string? assignedUserSid,
        Guid? assignedDeviceId,
        string? newLocationLabel,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = RepositoryNormalization.NormalizeOptional(assignedUserSid);
        var normalizedLocation = RepositoryNormalization.NormalizeOptional(newLocationLabel);
        var trimmedReason = reason.Trim();
        var hasAssignee = normalizedUser is not null || assignedDeviceId.HasValue;

        var existing = await LoadAssetForUpdateAsync(conn, tx, assetId, cancellationToken);
        if (existing is null)
        {
            return new AssetMutationResult(AssetMutationStatus.NotFound, null, $"Asset '{assetId:D}' was not found.");
        }

        if (existing.RowVersion != expectedRowVersion)
        {
            var hydrated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.ConcurrencyConflict,
                hydrated,
                "Asset was modified by another request. Reload and retry with the current RowVersion.");
        }

        var currentStatus = Enum.Parse<AssetStatus>(existing.Status, ignoreCase: true);
        var targetStatus = AssetRepositoryHelpers.ResolveTransferTargetStatus(currentStatus, hasAssignee);
        if (targetStatus is null)
        {
            var hydrated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.IllegalTransition,
                hydrated,
                $"Asset in status '{currentStatus}' cannot be transferred or allocated.");
        }

        await using (var closeCmd = conn.CreateCommand())
        {
            closeCmd.Transaction = tx;
            closeCmd.CommandText = """
                UPDATE asset_assignments
                SET valid_to_utc = @valid_to_utc
                WHERE asset_id = @asset_id
                  AND valid_to_utc IS NULL;
                """;
            closeCmd.Parameters.AddWithValue("asset_id", assetId);
            closeCmd.Parameters.AddWithValue("valid_to_utc", nowUtc);
            await closeCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (hasAssignee)
        {
            await using var assignCmd = conn.CreateCommand();
            assignCmd.Transaction = tx;
            assignCmd.CommandText = """
                INSERT INTO asset_assignments (
                    assignment_id, asset_id, assigned_user_sid, assigned_device_id,
                    location_label, assigned_by_sid, reason, valid_from_utc, valid_to_utc
                )
                VALUES (
                    @assignment_id, @asset_id, @assigned_user_sid, @assigned_device_id,
                    @location_label, @assigned_by_sid, @reason, @valid_from_utc, NULL
                );
                """;
            assignCmd.Parameters.AddWithValue("assignment_id", Guid.NewGuid());
            assignCmd.Parameters.AddWithValue("asset_id", assetId);
            PostgresMapping.AddNullableParameter(assignCmd, "assigned_user_sid", normalizedUser);
            PostgresMapping.AddNullableParameter(assignCmd, "assigned_device_id", assignedDeviceId);
            PostgresMapping.AddNullableParameter(assignCmd, "location_label", normalizedLocation);
            assignCmd.Parameters.AddWithValue("assigned_by_sid", actorSid);
            assignCmd.Parameters.AddWithValue("reason", trimmedReason);
            assignCmd.Parameters.AddWithValue("valid_from_utc", nowUtc);
            await assignCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE assets
                SET status = @status,
                    allocated_user_sid = @allocated_user_sid,
                    linked_device_id = @linked_device_id,
                    location_label = @location_label,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE asset_id = @asset_id;
                """;
            updateCmd.Parameters.AddWithValue("asset_id", assetId);
            updateCmd.Parameters.AddWithValue("status", targetStatus.Value.ToString());
            PostgresMapping.AddNullableParameter(updateCmd, "allocated_user_sid", normalizedUser);
            PostgresMapping.AddNullableParameter(updateCmd, "linked_device_id", assignedDeviceId);
            PostgresMapping.AddNullableParameter(updateCmd, "location_label", normalizedLocation);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetTransferred",
                existing.Status,
                targetStatus.Value.ToString(),
                existing.LocationLabel,
                normalizedLocation,
                actorSid,
                trimmedReason,
                nowUtc),
            cancellationToken);

        var updated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
        return new AssetMutationResult(AssetMutationStatus.Success, updated);
    }

    public async Task<AssetMutationResult> VerifyAssetAsync(
        Guid assetId,
        AssetCondition condition,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        DateTimeOffset? nextVerificationDueUtc = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadAssetForUpdateAsync(conn, tx, assetId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(AssetMutationStatus.NotFound, null, $"Asset '{assetId:D}' was not found.");
        }

        if (existing.RowVersion != expectedRowVersion)
        {
            var hydrated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.ConcurrencyConflict,
                hydrated,
                "Asset was modified by another request. Reload and retry with the current RowVersion.");
        }

        var nextDue = nextVerificationDueUtc ?? existing.NextVerificationDueUtc;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE assets
                SET condition = @condition,
                    last_verified_at_utc = @last_verified_at_utc,
                    next_verification_due_utc = @next_verification_due_utc,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE asset_id = @asset_id;
                """;
            updateCmd.Parameters.AddWithValue("asset_id", assetId);
            updateCmd.Parameters.AddWithValue("condition", condition.ToString());
            updateCmd.Parameters.AddWithValue("last_verified_at_utc", nowUtc);
            PostgresMapping.AddNullableParameter(updateCmd, "next_verification_due_utc", nextDue);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetVerified",
                existing.Status,
                existing.Status,
                existing.LocationLabel,
                existing.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc),
            cancellationToken);

        var updated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new AssetMutationResult(AssetMutationStatus.Success, updated);
    }

    public async Task<AssetMutationResult> RevokeQrLabelAsync(
        Guid assetId,
        string reason,
        long expectedRowVersion,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadAssetForUpdateAsync(conn, tx, assetId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(AssetMutationStatus.NotFound, null, $"Asset '{assetId:D}' was not found.");
        }

        if (existing.RowVersion != expectedRowVersion)
        {
            var hydrated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new AssetMutationResult(
                AssetMutationStatus.ConcurrencyConflict,
                hydrated,
                "Asset was modified by another request. Reload and retry with the current RowVersion.");
        }

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE assets
                SET qr_label_revoked = TRUE,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE asset_id = @asset_id;
                """;
            updateCmd.Parameters.AddWithValue("asset_id", assetId);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new AssetEventDto(
                Guid.NewGuid(),
                assetId,
                "AssetQrRevoked",
                existing.Status,
                existing.Status,
                existing.LocationLabel,
                existing.LocationLabel,
                actorSid,
                trimmedReason,
                nowUtc),
            cancellationToken);

        var updated = await LoadDetailAsync(conn, tx, assetId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new AssetMutationResult(AssetMutationStatus.Success, updated);
    }

    private static async Task<AssetDetailDto?> LoadAssetForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid assetId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {AssetColumns} FROM assets WHERE asset_id = @asset_id FOR UPDATE;";
        cmd.Parameters.AddWithValue("asset_id", assetId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAsset(reader) : null;
    }

    private static async Task<AssetDetailDto?> LoadDetailAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid assetId,
        CancellationToken cancellationToken)
    {
        AssetDetailDto? asset;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT {AssetColumns} FROM assets WHERE asset_id = @asset_id;";
            cmd.Parameters.AddWithValue("asset_id", assetId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            asset = ReadAsset(reader);
        }

        var assignments = new List<AssetAssignmentDto>();
        await using (var assignCmd = conn.CreateCommand())
        {
            assignCmd.Transaction = tx;
            assignCmd.CommandText = """
                SELECT assignment_id, asset_id, assigned_user_sid, assigned_device_id,
                       location_label, assigned_by_sid, reason, valid_from_utc, valid_to_utc
                FROM asset_assignments
                WHERE asset_id = @asset_id
                ORDER BY valid_from_utc DESC;
                """;
            assignCmd.Parameters.AddWithValue("asset_id", assetId);

            await using var reader = await assignCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                assignments.Add(new AssetAssignmentDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetFieldValue<DateTimeOffset>(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }

        var events = new List<AssetEventDto>();
        await using (var eventCmd = conn.CreateCommand())
        {
            eventCmd.Transaction = tx;
            eventCmd.CommandText = """
                SELECT event_id, asset_id, event_type, previous_status, new_status,
                       previous_location, new_location, actor_sid, reason, occurred_at_utc
                FROM asset_events
                WHERE asset_id = @asset_id
                ORDER BY occurred_at_utc DESC;
                """;
            eventCmd.Parameters.AddWithValue("asset_id", assetId);

            await using var reader = await eventCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new AssetEventDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetFieldValue<DateTimeOffset>(9)));
            }
        }

        return asset with
        {
            AssignmentHistory = assignments,
            Events = events
        };
    }

    private static async Task InsertEventAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        AssetEventDto ev,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO asset_events (
                event_id, asset_id, event_type, previous_status, new_status,
                previous_location, new_location, actor_sid, reason, occurred_at_utc
            )
            VALUES (
                @event_id, @asset_id, @event_type, @previous_status, @new_status,
                @previous_location, @new_location, @actor_sid, @reason, @occurred_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("event_id", ev.EventId);
        cmd.Parameters.AddWithValue("asset_id", ev.AssetId);
        cmd.Parameters.AddWithValue("event_type", ev.EventType);
        PostgresMapping.AddNullableParameter(cmd, "previous_status", ev.PreviousStatus);
        PostgresMapping.AddNullableParameter(cmd, "new_status", ev.NewStatus);
        PostgresMapping.AddNullableParameter(cmd, "previous_location", ev.PreviousLocation);
        PostgresMapping.AddNullableParameter(cmd, "new_location", ev.NewLocation);
        cmd.Parameters.AddWithValue("actor_sid", ev.ActorSid);
        cmd.Parameters.AddWithValue("reason", ev.Reason);
        cmd.Parameters.AddWithValue("occurred_at_utc", ev.OccurredAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static AssetDetailDto ReadAsset(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetGuid(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
            reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
            reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
            reader.GetBoolean(18),
            reader.GetInt64(19),
            reader.IsDBNull(20) ? null : reader.GetString(20),
            reader.GetFieldValue<DateTimeOffset>(21),
            reader.GetFieldValue<DateTimeOffset>(22),
            Array.Empty<AssetAssignmentDto>(),
            Array.Empty<AssetEventDto>());
}
