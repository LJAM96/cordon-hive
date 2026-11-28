using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Support;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public interface IAttachmentMalwareScanner
{
    Task<(bool ScannerAvailable, bool IsClean, string ScannerEngine, string? Detail)> ScanAsync(
        string fileName,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Fail-closed default malware scanner used when no AV/EDR scanning engine is configured.
/// </summary>
public sealed class UnavailableMalwareScanner : IAttachmentMalwareScanner
{
    public const string EngineName = "unavailable";

    public Task<(bool ScannerAvailable, bool IsClean, string ScannerEngine, string? Detail)> ScanAsync(
        string fileName,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<(bool, bool, string, string?)>((
            false,
            false,
            EngineName,
            "Attachment malware scanner is unavailable; uploads are blocked fail-closed."));
}

public sealed record StoredSupportAttachment(
    TicketAttachmentDto Metadata,
    byte[] PayloadBytes);

public enum SupportTicketMutationStatus
{
    Success,
    IdempotentReplay,
    NotFound,
    ConcurrencyConflict,
    IllegalTransition,
    ValidationFailed
}

public sealed record SupportTicketMutationResult(
    SupportTicketMutationStatus Status,
    SupportTicketDto? Ticket,
    string? ErrorDetail = null);

public interface ISupportRepository
{
    Task<SupportTicketMutationResult> CreateTicketAsync(
        CreateSupportTicketRequest request,
        string reporterUserSid,
        string reporterDisplayName,
        DiagnosticBundlePreviewDto? sanitizedBundle,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<SupportTicketDto?> GetTicketAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SupportTicketDto>> ListTicketsAsync(
        string? siteId = null,
        string? status = null,
        string? ticketType = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<TicketCommentDto?> AddCommentAsync(
        Guid ticketId,
        string authorUserSid,
        string authorDisplayName,
        string body,
        bool isInternalNote,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<SupportTicketMutationResult> TransitionWorkflowAsync(
        Guid ticketId,
        SupportTicketStatus targetStatus,
        string? assignedToUserSid,
        string? note,
        long expectedRowVersion,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<SupportTicketMutationResult> ApproveTicketAsync(
        Guid ticketId,
        bool approve,
        string? reason,
        long expectedRowVersion,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<SupportTicketMutationResult> FulfillEquipmentAsync(
        Guid ticketId,
        FulfillEquipmentRequest request,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<TicketAttachmentDto?> AddAttachmentAsync(
        Guid ticketId,
        string fileName,
        string contentType,
        byte[] payloadBytes,
        string sha256Hex,
        AttachmentQuarantineStatus quarantineStatus,
        string? scannerEngine,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<StoredSupportAttachment?> GetAttachmentContentAsync(
        Guid ticketId,
        Guid attachmentId,
        CancellationToken cancellationToken = default);
}

internal static class SupportRepositoryHelpers
{
    public static string FormatTicketNumber(long sequence) => $"TKT-{sequence:D6}";

    public static bool HasValidFulfilmentAssignee(FulfillEquipmentRequest request) =>
        !string.IsNullOrWhiteSpace(request.AssignedUserSid) || request.AssignedDeviceId.HasValue;

    public static SupportTicketMutationStatus MapFulfilmentPlanErrorStatus(EquipmentFulfilmentPlan plan)
    {
        if (plan.ValidationError is not null &&
            (plan.ValidationError.Contains("match", StringComparison.OrdinalIgnoreCase) ||
             plan.ValidationError.Contains("Duplicate", StringComparison.OrdinalIgnoreCase)))
        {
            return SupportTicketMutationStatus.ValidationFailed;
        }

        return SupportTicketMutationStatus.IllegalTransition;
    }
}

public sealed class InMemorySupportRepository : ISupportRepository
{
    private readonly InMemoryHiveStore _store;
    private readonly IAssetRepository _assetRepository;

    public InMemorySupportRepository(InMemoryHiveStore store, IAssetRepository assetRepository)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _assetRepository = assetRepository ?? throw new ArgumentNullException(nameof(assetRepository));
    }

    public Task<SupportTicketMutationResult> CreateTicketAsync(
        CreateSupportTicketRequest request,
        string reporterUserSid,
        string reporterDisplayName,
        DiagnosticBundlePreviewDto? sanitizedBundle,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var siteId = request.SiteId.Trim();
        var trimmedReporterSid = reporterUserSid.Trim();
        var trimmedDisplayName = string.IsNullOrWhiteSpace(reporterDisplayName) ? trimmedReporterSid : reporterDisplayName.Trim();
        var ticketType = Enum.Parse<SupportTicketType>(request.TicketType.Trim(), ignoreCase: true);
        var severity = Enum.Parse<SupportTicketSeverity>(request.Severity.Trim(), ignoreCase: true);
        var clientDraftId = RepositoryNormalization.NormalizeOptional(request.ClientDraftId);
        var requestedCategory = RepositoryNormalization.NormalizeOptional(request.RequestedAssetCategory);

        lock (_store.SyncRoot)
        {
            if (clientDraftId is not null)
            {
                var existing = _store.SupportTickets.Values.FirstOrDefault(t =>
                    string.Equals(t.SiteId, siteId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(t.ReporterUserSid, trimmedReporterSid, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(t.ClientDraftId, clientDraftId, StringComparison.Ordinal));

                if (existing is not null)
                {
                    return Task.FromResult(new SupportTicketMutationResult(
                        SupportTicketMutationStatus.IdempotentReplay,
                        HydrateTicketLocked(existing)));
                }
            }

            var seq = Interlocked.Increment(ref _store.SupportTicketSequence);
            var ticketId = Guid.NewGuid();
            var (initialStatus, initialApprovalState) = SupportTicketStateMachine.GetInitialWorkflowState(ticketType);

            var ticket = new SupportTicketDto(
                TicketId: ticketId,
                TicketNumber: SupportRepositoryHelpers.FormatTicketNumber(seq),
                SiteId: siteId,
                TicketType: ticketType.ToString(),
                Severity: severity.ToString(),
                Status: initialStatus.ToString(),
                ApprovalState: initialApprovalState.ToString(),
                Title: request.Title.Trim(),
                Description: request.Description.Trim(),
                ReporterUserSid: trimmedReporterSid,
                ReporterDisplayName: trimmedDisplayName,
                AssignedToUserSid: null,
                ApprovedByUserSid: null,
                ApprovedAtUtc: null,
                AssetId: request.AssetId,
                DeviceId: request.DeviceId,
                RequestedAssetCategory: requestedCategory,
                RequestedQuantity: request.RequestedQuantity,
                FulfilledQuantity: 0,
                DiagnosticBundle: sanitizedBundle,
                ResolutionSummary: null,
                ClientDraftId: clientDraftId,
                RowVersion: 1,
                CreatedAtUtc: nowUtc,
                UpdatedAtUtc: nowUtc,
                ResolvedAtUtc: null,
                Comments: Array.Empty<TicketCommentDto>(),
                Events: Array.Empty<TicketEventDto>(),
                Attachments: Array.Empty<TicketAttachmentDto>());

            _store.SupportTickets[ticketId] = ticket;
            _store.SupportTicketComments[ticketId] = new List<TicketCommentDto>();
            _store.SupportTicketAttachments[ticketId] = new List<StoredSupportAttachment>();
            _store.SupportTicketEvents[ticketId] = new List<TicketEventDto>
            {
                new(
                    Guid.NewGuid(),
                    ticketId,
                    trimmedReporterSid,
                    "TicketCreated",
                    null,
                    initialStatus.ToString(),
                    $"Created {ticketType} ticket.",
                    nowUtc)
            };

            return Task.FromResult(new SupportTicketMutationResult(
                SupportTicketMutationStatus.Success,
                HydrateTicketLocked(ticket)));
        }
    }

    public Task<SupportTicketDto?> GetTicketAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult(
                _store.SupportTickets.TryGetValue(ticketId, out var ticket)
                    ? HydrateTicketLocked(ticket)
                    : null);
        }
    }

    public Task<IReadOnlyList<SupportTicketDto>> ListTicketsAsync(
        string? siteId = null,
        string? status = null,
        string? ticketType = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<SupportTicketDto> query = _store.SupportTickets.Values;

            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmedSite = siteId.Trim();
                query = query.Where(t => string.Equals(t.SiteId, trimmedSite, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(t => allowedSiteIds.Contains(t.SiteId));
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                var trimmedStatus = status.Trim();
                query = query.Where(t => string.Equals(t.Status, trimmedStatus, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(ticketType))
            {
                var trimmedType = ticketType.Trim();
                query = query.Where(t => string.Equals(t.TicketType, trimmedType, StringComparison.OrdinalIgnoreCase));
            }

            IReadOnlyList<SupportTicketDto> results = query
                .OrderByDescending(t => t.CreatedAtUtc)
                .ThenBy(t => t.TicketNumber, StringComparer.Ordinal)
                .Select(HydrateTicketLocked)
                .ToArray();

            return Task.FromResult(results);
        }
    }

    public Task<TicketCommentDto?> AddCommentAsync(
        Guid ticketId,
        string authorUserSid,
        string authorDisplayName,
        string body,
        bool isInternalNote,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedAuthor = authorUserSid.Trim();
        var trimmedDisplay = string.IsNullOrWhiteSpace(authorDisplayName) ? trimmedAuthor : authorDisplayName.Trim();
        var trimmedBody = body.Trim();

        lock (_store.SyncRoot)
        {
            if (!_store.SupportTickets.TryGetValue(ticketId, out var existing))
            {
                return Task.FromResult<TicketCommentDto?>(null);
            }

            var comment = new TicketCommentDto(
                Guid.NewGuid(),
                ticketId,
                trimmedAuthor,
                trimmedDisplay,
                trimmedBody,
                isInternalNote,
                nowUtc);

            if (!_store.SupportTicketComments.TryGetValue(ticketId, out var comments))
            {
                comments = new List<TicketCommentDto>();
                _store.SupportTicketComments[ticketId] = comments;
            }

            comments.Add(comment);

            _store.SupportTickets[ticketId] = existing with
            {
                UpdatedAtUtc = nowUtc
            };

            AppendEventLocked(ticketId, new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                trimmedAuthor,
                isInternalNote ? "InternalNoteAdded" : "CommentAdded",
                existing.Status,
                existing.Status,
                isInternalNote ? "Internal support note added." : "Comment added.",
                nowUtc));

            return Task.FromResult<TicketCommentDto?>(comment);
        }
    }

    public Task<SupportTicketMutationResult> TransitionWorkflowAsync(
        Guid ticketId,
        SupportTicketStatus targetStatus,
        string? assignedToUserSid,
        string? note,
        long expectedRowVersion,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedNote = RepositoryNormalization.NormalizeOptional(note);

        lock (_store.SyncRoot)
        {
            if (!_store.SupportTickets.TryGetValue(ticketId, out var existing))
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.NotFound,
                    null,
                    $"Ticket '{ticketId:D}' was not found."));
            }

            if (existing.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.ConcurrencyConflict,
                    HydrateTicketLocked(existing),
                    "Ticket was modified by another request. Reload and retry with the current RowVersion."));
            }

            var currentStatus = Enum.Parse<SupportTicketStatus>(existing.Status, ignoreCase: true);
            var ticketType = Enum.Parse<SupportTicketType>(existing.TicketType, ignoreCase: true);
            var approvalState = Enum.Parse<TicketApprovalState>(existing.ApprovalState, ignoreCase: true);

            if (!SupportTicketStateMachine.CanTransition(currentStatus, targetStatus, ticketType, approvalState))
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.IllegalTransition,
                    HydrateTicketLocked(existing),
                    $"Illegal support ticket transition from {currentStatus} to {targetStatus} (approval state: {approvalState})."));
            }

            var nextApprovalState = targetStatus == SupportTicketStatus.Rejected && approvalState == TicketApprovalState.Pending
                ? TicketApprovalState.Rejected
                : approvalState;

            var nextAssignee = assignedToUserSid is not null
                ? RepositoryNormalization.NormalizeOptional(assignedToUserSid)
                : existing.AssignedToUserSid;

            var nextResolvedAt = targetStatus switch
            {
                SupportTicketStatus.Resolved => nowUtc,
                SupportTicketStatus.InProgress => (DateTimeOffset?)null,
                _ => existing.ResolvedAtUtc
            };

            var nextResolutionSummary = targetStatus == SupportTicketStatus.Resolved && trimmedNote is not null
                ? trimmedNote
                : existing.ResolutionSummary;

            var updated = existing with
            {
                Status = targetStatus.ToString(),
                ApprovalState = nextApprovalState.ToString(),
                AssignedToUserSid = nextAssignee,
                ResolutionSummary = nextResolutionSummary,
                ResolvedAtUtc = nextResolvedAt,
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.SupportTickets[ticketId] = updated;

            AppendEventLocked(ticketId, new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                "WorkflowTransitioned",
                existing.Status,
                updated.Status,
                trimmedNote,
                nowUtc));

            return Task.FromResult(new SupportTicketMutationResult(
                SupportTicketMutationStatus.Success,
                HydrateTicketLocked(updated)));
        }
    }

    public Task<SupportTicketMutationResult> ApproveTicketAsync(
        Guid ticketId,
        bool approve,
        string? reason,
        long expectedRowVersion,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = RepositoryNormalization.NormalizeOptional(reason);

        lock (_store.SyncRoot)
        {
            if (!_store.SupportTickets.TryGetValue(ticketId, out var existing))
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.NotFound,
                    null,
                    $"Ticket '{ticketId:D}' was not found."));
            }

            var ticketType = Enum.Parse<SupportTicketType>(existing.TicketType, ignoreCase: true);
            var approvalState = Enum.Parse<TicketApprovalState>(existing.ApprovalState, ignoreCase: true);

            if (!SupportTicketStateMachine.RequiresApproval(ticketType))
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.IllegalTransition,
                    HydrateTicketLocked(existing),
                    $"Ticket type '{ticketType}' does not require dual-control approval."));
            }

            if (approvalState != TicketApprovalState.Pending)
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.IllegalTransition,
                    HydrateTicketLocked(existing),
                    $"Ticket approval state is '{approvalState}', not Pending."));
            }

            if (existing.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(new SupportTicketMutationResult(
                    SupportTicketMutationStatus.ConcurrencyConflict,
                    HydrateTicketLocked(existing),
                    "Ticket was modified by another request. Reload and retry with the current RowVersion."));
            }

            var nextStatus = approve ? SupportTicketStatus.Approved : SupportTicketStatus.Rejected;
            var nextApproval = approve ? TicketApprovalState.Approved : TicketApprovalState.Rejected;

            var updated = existing with
            {
                Status = nextStatus.ToString(),
                ApprovalState = nextApproval.ToString(),
                ApprovedByUserSid = actorUserSid,
                ApprovedAtUtc = nowUtc,
                ResolutionSummary = !approve && trimmedReason is not null ? trimmedReason : existing.ResolutionSummary,
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.SupportTickets[ticketId] = updated;

            AppendEventLocked(ticketId, new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                approve ? "RequestApproved" : "RequestRejected",
                existing.Status,
                updated.Status,
                trimmedReason,
                nowUtc));

            return Task.FromResult(new SupportTicketMutationResult(
                SupportTicketMutationStatus.Success,
                HydrateTicketLocked(updated)));
        }
    }

    public async Task<SupportTicketMutationResult> FulfillEquipmentAsync(
        Guid ticketId,
        FulfillEquipmentRequest request,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!SupportRepositoryHelpers.HasValidFulfilmentAssignee(request))
        {
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.ValidationFailed,
                null,
                "Either AssignedUserSid or AssignedDeviceId must be provided to fulfill equipment.");
        }

        var trimmedReason = request.Reason.Trim();

        lock (_store.SyncRoot)
        {
            if (!_store.SupportTickets.TryGetValue(ticketId, out var existing))
            {
                return new SupportTicketMutationResult(
                    SupportTicketMutationStatus.NotFound,
                    null,
                    $"Ticket '{ticketId:D}' was not found.");
            }

            if (existing.RowVersion != request.ExpectedTicketRowVersion)
            {
                return new SupportTicketMutationResult(
                    SupportTicketMutationStatus.ConcurrencyConflict,
                    HydrateTicketLocked(existing),
                    "Ticket was modified by another request. Reload and retry with the current RowVersion.");
            }

            var ticketType = Enum.Parse<SupportTicketType>(existing.TicketType, ignoreCase: true);
            var currentStatus = Enum.Parse<SupportTicketStatus>(existing.Status, ignoreCase: true);
            var approvalState = Enum.Parse<TicketApprovalState>(existing.ApprovalState, ignoreCase: true);

            var plan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
                ticketType,
                currentStatus,
                approvalState,
                existing.RequestedQuantity,
                existing.FulfilledQuantity,
                request.AssetIds,
                request.ExpectedAssetRowVersions);

            if (!plan.IsValid)
            {
                return new SupportTicketMutationResult(
                    SupportRepositoryHelpers.MapFulfilmentPlanErrorStatus(plan),
                    HydrateTicketLocked(existing),
                    plan.ValidationError);
            }

            // Pre-validate every asset before mutating any asset so the batch is atomic.
            for (var i = 0; i < request.AssetIds.Count; i++)
            {
                var assetId = request.AssetIds[i];
                var expectedAssetVersion = request.ExpectedAssetRowVersions[i];

                if (!_store.Assets.TryGetValue(assetId, out var asset))
                {
                    return new SupportTicketMutationResult(
                        SupportTicketMutationStatus.NotFound,
                        HydrateTicketLocked(existing),
                        $"Asset '{assetId:D}' was not found.");
                }

                if (!string.Equals(asset.SiteId, existing.SiteId, StringComparison.OrdinalIgnoreCase))
                {
                    return new SupportTicketMutationResult(
                        SupportTicketMutationStatus.IllegalTransition,
                        HydrateTicketLocked(existing),
                        $"Asset '{assetId:D}' belongs to site '{asset.SiteId}', not ticket site '{existing.SiteId}'.");
                }

                if (asset.RowVersion != expectedAssetVersion)
                {
                    return new SupportTicketMutationResult(
                        SupportTicketMutationStatus.ConcurrencyConflict,
                        HydrateTicketLocked(existing),
                        $"Asset '{assetId:D}' was modified by another request (expected RowVersion {expectedAssetVersion}, actual {asset.RowVersion}).");
                }

                var assetStatus = Enum.Parse<AssetStatus>(asset.Status, ignoreCase: true);
                if (AssetRepositoryHelpers.ResolveTransferTargetStatus(assetStatus, hasAssignee: true) is null)
                {
                    return new SupportTicketMutationResult(
                        SupportTicketMutationStatus.IllegalTransition,
                        HydrateTicketLocked(existing),
                        $"Asset '{assetId:D}' in status '{assetStatus}' cannot be allocated for equipment fulfilment.");
                }
            }

            for (var i = 0; i < request.AssetIds.Count; i++)
            {
                var transferResult = _assetRepository.TransferAssetAsync(
                    request.AssetIds[i],
                    request.AssignedUserSid,
                    request.AssignedDeviceId,
                    request.NewLocationLabel,
                    trimmedReason,
                    request.ExpectedAssetRowVersions[i],
                    actorUserSid,
                    nowUtc,
                    cancellationToken).GetAwaiter().GetResult();

                if (transferResult.Status != AssetMutationStatus.Success)
                {
                    var status = transferResult.Status switch
                    {
                        AssetMutationStatus.NotFound => SupportTicketMutationStatus.NotFound,
                        AssetMutationStatus.ConcurrencyConflict => SupportTicketMutationStatus.ConcurrencyConflict,
                        _ => SupportTicketMutationStatus.IllegalTransition
                    };
                    return new SupportTicketMutationResult(status, HydrateTicketLocked(existing), transferResult.ErrorDetail);
                }
            }

            var updated = existing with
            {
                FulfilledQuantity = plan.NewFulfilledQuantity,
                Status = plan.ResultingTicketStatus.ToString(),
                RowVersion = existing.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.SupportTickets[ticketId] = updated;

            AppendEventLocked(ticketId, new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                "EquipmentFulfilled",
                existing.Status,
                updated.Status,
                $"Fulfilled {request.AssetIds.Count} asset(s) ({updated.FulfilledQuantity}/{updated.RequestedQuantity}): {trimmedReason}",
                nowUtc));

            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.Success,
                HydrateTicketLocked(updated));
        }
    }

    public Task<TicketAttachmentDto?> AddAttachmentAsync(
        Guid ticketId,
        string fileName,
        string contentType,
        byte[] payloadBytes,
        string sha256Hex,
        AttachmentQuarantineStatus quarantineStatus,
        string? scannerEngine,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.SupportTickets.TryGetValue(ticketId, out var existing))
            {
                return Task.FromResult<TicketAttachmentDto?>(null);
            }

            var attachment = new TicketAttachmentDto(
                Guid.NewGuid(),
                ticketId,
                fileName,
                contentType,
                payloadBytes.LongLength,
                sha256Hex,
                quarantineStatus.ToString(),
                scannerEngine,
                nowUtc);

            if (!_store.SupportTicketAttachments.TryGetValue(ticketId, out var list))
            {
                list = new List<StoredSupportAttachment>();
                _store.SupportTicketAttachments[ticketId] = list;
            }

            list.Add(new StoredSupportAttachment(attachment, payloadBytes.ToArray()));

            _store.SupportTickets[ticketId] = existing with
            {
                UpdatedAtUtc = nowUtc
            };

            AppendEventLocked(ticketId, new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                quarantineStatus == AttachmentQuarantineStatus.Clean ? "AttachmentUploaded" : "AttachmentQuarantined",
                existing.Status,
                existing.Status,
                $"Attachment '{fileName}' recorded with status '{quarantineStatus}'.",
                nowUtc));

            return Task.FromResult<TicketAttachmentDto?>(attachment);
        }
    }

    public Task<StoredSupportAttachment?> GetAttachmentContentAsync(
        Guid ticketId,
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.SupportTicketAttachments.TryGetValue(ticketId, out var list))
            {
                return Task.FromResult<StoredSupportAttachment?>(null);
            }

            var found = list.FirstOrDefault(a => a.Metadata.AttachmentId == attachmentId);
            return Task.FromResult(found);
        }
    }

    private void AppendEventLocked(Guid ticketId, TicketEventDto ev)
    {
        if (!_store.SupportTicketEvents.TryGetValue(ticketId, out var events))
        {
            events = new List<TicketEventDto>();
            _store.SupportTicketEvents[ticketId] = events;
        }

        events.Add(ev);
    }

    private SupportTicketDto HydrateTicketLocked(SupportTicketDto ticket)
    {
        var comments = _store.SupportTicketComments.TryGetValue(ticket.TicketId, out var commentList)
            ? commentList.OrderBy(c => c.CreatedAtUtc).ToArray()
            : Array.Empty<TicketCommentDto>();

        var events = _store.SupportTicketEvents.TryGetValue(ticket.TicketId, out var eventList)
            ? eventList.OrderBy(e => e.CreatedAtUtc).ToArray()
            : Array.Empty<TicketEventDto>();

        var attachments = _store.SupportTicketAttachments.TryGetValue(ticket.TicketId, out var attachmentList)
            ? attachmentList.Select(a => a.Metadata).OrderBy(a => a.UploadedAtUtc).ToArray()
            : Array.Empty<TicketAttachmentDto>();

        return ticket with
        {
            Comments = comments,
            Events = events,
            Attachments = attachments
        };
    }
}

public sealed class PostgresSupportRepository : ISupportRepository
{
    private const string TicketColumns = """
        ticket_id, ticket_number, site_id, ticket_type, severity, status, approval_state,
        title, description, reporter_user_sid, reporter_display_name, assigned_to_user_sid,
        approved_by_user_sid, approved_at_utc, asset_id, device_id, requested_asset_category,
        requested_quantity, fulfilled_quantity, diagnostic_bundle_json::text, resolution_summary,
        client_draft_id, row_version, created_at_utc, updated_at_utc, resolved_at_utc
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly IAssetRepository _assetRepository;

    public PostgresSupportRepository(NpgsqlDataSource dataSource, IAssetRepository assetRepository)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _assetRepository = assetRepository ?? throw new ArgumentNullException(nameof(assetRepository));
    }

    public async Task<SupportTicketMutationResult> CreateTicketAsync(
        CreateSupportTicketRequest request,
        string reporterUserSid,
        string reporterDisplayName,
        DiagnosticBundlePreviewDto? sanitizedBundle,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var siteId = request.SiteId.Trim();
        var trimmedReporterSid = reporterUserSid.Trim();
        var trimmedDisplayName = string.IsNullOrWhiteSpace(reporterDisplayName) ? trimmedReporterSid : reporterDisplayName.Trim();
        var ticketType = Enum.Parse<SupportTicketType>(request.TicketType.Trim(), ignoreCase: true);
        var severity = Enum.Parse<SupportTicketSeverity>(request.Severity.Trim(), ignoreCase: true);
        var clientDraftId = RepositoryNormalization.NormalizeOptional(request.ClientDraftId);
        var requestedCategory = RepositoryNormalization.NormalizeOptional(request.RequestedAssetCategory);
        var bundleJson = sanitizedBundle is null ? null : JsonSerializer.Serialize(sanitizedBundle);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        if (clientDraftId is not null)
        {
            var existingByDraft = await FindByClientDraftAsync(conn, null, siteId, trimmedReporterSid, clientDraftId, cancellationToken);
            if (existingByDraft is not null)
            {
                return new SupportTicketMutationResult(SupportTicketMutationStatus.IdempotentReplay, existingByDraft);
            }
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            long seq;
            await using (var seqCmd = conn.CreateCommand())
            {
                seqCmd.Transaction = tx;
                seqCmd.CommandText = "SELECT nextval('support_ticket_number_seq');";
                seq = (long)(await seqCmd.ExecuteScalarAsync(cancellationToken))!;
            }

            var ticketId = Guid.NewGuid();
            var ticketNumber = SupportRepositoryHelpers.FormatTicketNumber(seq);
            var (initialStatus, initialApprovalState) = SupportTicketStateMachine.GetInitialWorkflowState(ticketType);

            await using (var insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO support_tickets (
                        ticket_id, ticket_number, site_id, ticket_type, severity, status, approval_state,
                        title, description, reporter_user_sid, reporter_display_name, assigned_to_user_sid,
                        approved_by_user_sid, approved_at_utc, asset_id, device_id, requested_asset_category,
                        requested_quantity, fulfilled_quantity, diagnostic_bundle_json, resolution_summary,
                        client_draft_id, row_version, created_at_utc, updated_at_utc, resolved_at_utc
                    )
                    VALUES (
                        @ticket_id, @ticket_number, @site_id, @ticket_type, @severity, @status, @approval_state,
                        @title, @description, @reporter_user_sid, @reporter_display_name, NULL,
                        NULL, NULL, @asset_id, @device_id, @requested_asset_category,
                        @requested_quantity, 0, @diagnostic_bundle_json::jsonb, NULL,
                        @client_draft_id, 1, @created_at_utc, @updated_at_utc, NULL
                    );
                    """;
                insertCmd.Parameters.AddWithValue("ticket_id", ticketId);
                insertCmd.Parameters.AddWithValue("ticket_number", ticketNumber);
                insertCmd.Parameters.AddWithValue("site_id", siteId);
                insertCmd.Parameters.AddWithValue("ticket_type", ticketType.ToString());
                insertCmd.Parameters.AddWithValue("severity", severity.ToString());
                insertCmd.Parameters.AddWithValue("status", initialStatus.ToString());
                insertCmd.Parameters.AddWithValue("approval_state", initialApprovalState.ToString());
                insertCmd.Parameters.AddWithValue("title", request.Title.Trim());
                insertCmd.Parameters.AddWithValue("description", request.Description.Trim());
                insertCmd.Parameters.AddWithValue("reporter_user_sid", trimmedReporterSid);
                insertCmd.Parameters.AddWithValue("reporter_display_name", trimmedDisplayName);
                PostgresMapping.AddNullableParameter(insertCmd, "asset_id", request.AssetId);
                PostgresMapping.AddNullableParameter(insertCmd, "device_id", request.DeviceId);
                PostgresMapping.AddNullableParameter(insertCmd, "requested_asset_category", requestedCategory);
                insertCmd.Parameters.AddWithValue("requested_quantity", request.RequestedQuantity);
                PostgresMapping.AddNullableParameter(insertCmd, "diagnostic_bundle_json", bundleJson);
                PostgresMapping.AddNullableParameter(insertCmd, "client_draft_id", clientDraftId);
                insertCmd.Parameters.AddWithValue("created_at_utc", nowUtc);
                insertCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertEventAsync(
                conn,
                tx,
                new TicketEventDto(
                    Guid.NewGuid(),
                    ticketId,
                    trimmedReporterSid,
                    "TicketCreated",
                    null,
                    initialStatus.ToString(),
                    $"Created {ticketType} ticket.",
                    nowUtc),
                cancellationToken);

            var hydrated = await LoadTicketAsync(conn, tx, ticketId, cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return new SupportTicketMutationResult(SupportTicketMutationStatus.Success, hydrated);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && clientDraftId is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            var existingByDraft = await FindByClientDraftAsync(conn, null, siteId, trimmedReporterSid, clientDraftId, cancellationToken);
            if (existingByDraft is not null)
            {
                return new SupportTicketMutationResult(SupportTicketMutationStatus.IdempotentReplay, existingByDraft);
            }

            throw;
        }
    }

    public async Task<SupportTicketDto?> GetTicketAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await LoadTicketAsync(conn, null, ticketId, cancellationToken);
    }

    public async Task<IReadOnlyList<SupportTicketDto>> ListTicketsAsync(
        string? siteId = null,
        string? status = null,
        string? ticketType = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder($"SELECT {TicketColumns} FROM support_tickets WHERE 1=1");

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

        if (!string.IsNullOrWhiteSpace(status))
        {
            sql.Append(" AND lower(status) = lower(@status)");
            cmd.Parameters.AddWithValue("status", status.Trim());
        }

        if (!string.IsNullOrWhiteSpace(ticketType))
        {
            sql.Append(" AND lower(ticket_type) = lower(@ticket_type)");
            cmd.Parameters.AddWithValue("ticket_type", ticketType.Trim());
        }

        sql.Append(" ORDER BY created_at_utc DESC, ticket_number ASC;");
        cmd.CommandText = sql.ToString();

        var baseTickets = new List<SupportTicketDto>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                baseTickets.Add(ReadTicketRow(reader));
            }
        }

        var hydrated = new List<SupportTicketDto>(baseTickets.Count);
        foreach (var ticket in baseTickets)
        {
            hydrated.Add(await HydrateChildrenAsync(conn, null, ticket, cancellationToken));
        }

        return hydrated;
    }

    public async Task<TicketCommentDto?> AddCommentAsync(
        Guid ticketId,
        string authorUserSid,
        string authorDisplayName,
        string body,
        bool isInternalNote,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedAuthor = authorUserSid.Trim();
        var trimmedDisplay = string.IsNullOrWhiteSpace(authorDisplayName) ? trimmedAuthor : authorDisplayName.Trim();
        var trimmedBody = body.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadTicketForUpdateAsync(conn, tx, ticketId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return null;
        }

        var comment = new TicketCommentDto(
            Guid.NewGuid(),
            ticketId,
            trimmedAuthor,
            trimmedDisplay,
            trimmedBody,
            isInternalNote,
            nowUtc);

        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO support_ticket_comments (
                    comment_id, ticket_id, author_user_sid, author_display_name, body, is_internal_note, created_at_utc
                )
                VALUES (
                    @comment_id, @ticket_id, @author_user_sid, @author_display_name, @body, @is_internal_note, @created_at_utc
                );
                """;
            insertCmd.Parameters.AddWithValue("comment_id", comment.CommentId);
            insertCmd.Parameters.AddWithValue("ticket_id", ticketId);
            insertCmd.Parameters.AddWithValue("author_user_sid", comment.AuthorUserSid);
            insertCmd.Parameters.AddWithValue("author_display_name", comment.AuthorDisplayName);
            insertCmd.Parameters.AddWithValue("body", comment.Body);
            insertCmd.Parameters.AddWithValue("is_internal_note", comment.IsInternalNote);
            insertCmd.Parameters.AddWithValue("created_at_utc", comment.CreatedAtUtc);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var touchCmd = conn.CreateCommand())
        {
            touchCmd.Transaction = tx;
            touchCmd.CommandText = "UPDATE support_tickets SET updated_at_utc = @updated_at_utc WHERE ticket_id = @ticket_id;";
            touchCmd.Parameters.AddWithValue("ticket_id", ticketId);
            touchCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await touchCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                trimmedAuthor,
                isInternalNote ? "InternalNoteAdded" : "CommentAdded",
                existing.Status,
                existing.Status,
                isInternalNote ? "Internal support note added." : "Comment added.",
                nowUtc),
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        return comment;
    }

    public async Task<SupportTicketMutationResult> TransitionWorkflowAsync(
        Guid ticketId,
        SupportTicketStatus targetStatus,
        string? assignedToUserSid,
        string? note,
        long expectedRowVersion,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedNote = RepositoryNormalization.NormalizeOptional(note);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadTicketForUpdateAsync(conn, tx, ticketId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(SupportTicketMutationStatus.NotFound, null, $"Ticket '{ticketId:D}' was not found.");
        }

        if (existing.RowVersion != expectedRowVersion)
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.ConcurrencyConflict,
                hydrated,
                "Ticket was modified by another request. Reload and retry with the current RowVersion.");
        }

        var currentStatus = Enum.Parse<SupportTicketStatus>(existing.Status, ignoreCase: true);
        var ticketType = Enum.Parse<SupportTicketType>(existing.TicketType, ignoreCase: true);
        var approvalState = Enum.Parse<TicketApprovalState>(existing.ApprovalState, ignoreCase: true);

        if (!SupportTicketStateMachine.CanTransition(currentStatus, targetStatus, ticketType, approvalState))
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.IllegalTransition,
                hydrated,
                $"Illegal support ticket transition from {currentStatus} to {targetStatus} (approval state: {approvalState}).");
        }

        var nextApprovalState = targetStatus == SupportTicketStatus.Rejected && approvalState == TicketApprovalState.Pending
            ? TicketApprovalState.Rejected
            : approvalState;

        var nextAssignee = assignedToUserSid is not null
            ? RepositoryNormalization.NormalizeOptional(assignedToUserSid)
            : existing.AssignedToUserSid;

        var nextResolvedAt = targetStatus switch
        {
            SupportTicketStatus.Resolved => nowUtc,
            SupportTicketStatus.InProgress => (DateTimeOffset?)null,
            _ => existing.ResolvedAtUtc
        };

        var nextResolutionSummary = targetStatus == SupportTicketStatus.Resolved && trimmedNote is not null
            ? trimmedNote
            : existing.ResolutionSummary;

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE support_tickets
                SET status = @status,
                    approval_state = @approval_state,
                    assigned_to_user_sid = @assigned_to_user_sid,
                    resolution_summary = @resolution_summary,
                    resolved_at_utc = @resolved_at_utc,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE ticket_id = @ticket_id;
                """;
            updateCmd.Parameters.AddWithValue("ticket_id", ticketId);
            updateCmd.Parameters.AddWithValue("status", targetStatus.ToString());
            updateCmd.Parameters.AddWithValue("approval_state", nextApprovalState.ToString());
            PostgresMapping.AddNullableParameter(updateCmd, "assigned_to_user_sid", nextAssignee);
            PostgresMapping.AddNullableParameter(updateCmd, "resolution_summary", nextResolutionSummary);
            PostgresMapping.AddNullableParameter(updateCmd, "resolved_at_utc", nextResolvedAt);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                "WorkflowTransitioned",
                existing.Status,
                targetStatus.ToString(),
                trimmedNote,
                nowUtc),
            cancellationToken);

        var updated = await LoadTicketAsync(conn, tx, ticketId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new SupportTicketMutationResult(SupportTicketMutationStatus.Success, updated);
    }

    public async Task<SupportTicketMutationResult> ApproveTicketAsync(
        Guid ticketId,
        bool approve,
        string? reason,
        long expectedRowVersion,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = RepositoryNormalization.NormalizeOptional(reason);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadTicketForUpdateAsync(conn, tx, ticketId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(SupportTicketMutationStatus.NotFound, null, $"Ticket '{ticketId:D}' was not found.");
        }

        var ticketType = Enum.Parse<SupportTicketType>(existing.TicketType, ignoreCase: true);
        var approvalState = Enum.Parse<TicketApprovalState>(existing.ApprovalState, ignoreCase: true);

        if (!SupportTicketStateMachine.RequiresApproval(ticketType))
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.IllegalTransition,
                hydrated,
                $"Ticket type '{ticketType}' does not require dual-control approval.");
        }

        if (approvalState != TicketApprovalState.Pending)
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.IllegalTransition,
                hydrated,
                $"Ticket approval state is '{approvalState}', not Pending.");
        }

        if (existing.RowVersion != expectedRowVersion)
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.ConcurrencyConflict,
                hydrated,
                "Ticket was modified by another request. Reload and retry with the current RowVersion.");
        }

        var nextStatus = approve ? SupportTicketStatus.Approved : SupportTicketStatus.Rejected;
        var nextApproval = approve ? TicketApprovalState.Approved : TicketApprovalState.Rejected;
        var nextResolutionSummary = !approve && trimmedReason is not null ? trimmedReason : existing.ResolutionSummary;

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE support_tickets
                SET status = @status,
                    approval_state = @approval_state,
                    approved_by_user_sid = @approved_by_user_sid,
                    approved_at_utc = @approved_at_utc,
                    resolution_summary = @resolution_summary,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE ticket_id = @ticket_id;
                """;
            updateCmd.Parameters.AddWithValue("ticket_id", ticketId);
            updateCmd.Parameters.AddWithValue("status", nextStatus.ToString());
            updateCmd.Parameters.AddWithValue("approval_state", nextApproval.ToString());
            updateCmd.Parameters.AddWithValue("approved_by_user_sid", actorUserSid);
            updateCmd.Parameters.AddWithValue("approved_at_utc", nowUtc);
            PostgresMapping.AddNullableParameter(updateCmd, "resolution_summary", nextResolutionSummary);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                approve ? "RequestApproved" : "RequestRejected",
                existing.Status,
                nextStatus.ToString(),
                trimmedReason,
                nowUtc),
            cancellationToken);

        var updated = await LoadTicketAsync(conn, tx, ticketId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new SupportTicketMutationResult(SupportTicketMutationStatus.Success, updated);
    }

    public async Task<SupportTicketMutationResult> FulfillEquipmentAsync(
        Guid ticketId,
        FulfillEquipmentRequest request,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!SupportRepositoryHelpers.HasValidFulfilmentAssignee(request))
        {
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.ValidationFailed,
                null,
                "Either AssignedUserSid or AssignedDeviceId must be provided to fulfill equipment.");
        }

        var trimmedReason = request.Reason.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadTicketForUpdateAsync(conn, tx, ticketId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(SupportTicketMutationStatus.NotFound, null, $"Ticket '{ticketId:D}' was not found.");
        }

        if (existing.RowVersion != request.ExpectedTicketRowVersion)
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportTicketMutationStatus.ConcurrencyConflict,
                hydrated,
                "Ticket was modified by another request. Reload and retry with the current RowVersion.");
        }

        var ticketType = Enum.Parse<SupportTicketType>(existing.TicketType, ignoreCase: true);
        var currentStatus = Enum.Parse<SupportTicketStatus>(existing.Status, ignoreCase: true);
        var approvalState = Enum.Parse<TicketApprovalState>(existing.ApprovalState, ignoreCase: true);

        var plan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            ticketType,
            currentStatus,
            approvalState,
            existing.RequestedQuantity,
            existing.FulfilledQuantity,
            request.AssetIds,
            request.ExpectedAssetRowVersions);

        if (!plan.IsValid)
        {
            var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new SupportTicketMutationResult(
                SupportRepositoryHelpers.MapFulfilmentPlanErrorStatus(plan),
                hydrated,
                plan.ValidationError);
        }

        for (var i = 0; i < request.AssetIds.Count; i++)
        {
            var assetId = request.AssetIds[i];
            var expectedAssetVersion = request.ExpectedAssetRowVersions[i];

            var assetSite = await GetAssetSiteForUpdateAsync(conn, tx, assetId, cancellationToken);
            if (assetSite is null)
            {
                var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
                await tx.RollbackAsync(cancellationToken);
                return new SupportTicketMutationResult(
                    SupportTicketMutationStatus.NotFound,
                    hydrated,
                    $"Asset '{assetId:D}' was not found.");
            }

            if (!string.Equals(assetSite, existing.SiteId, StringComparison.OrdinalIgnoreCase))
            {
                var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
                await tx.RollbackAsync(cancellationToken);
                return new SupportTicketMutationResult(
                    SupportTicketMutationStatus.IllegalTransition,
                    hydrated,
                    $"Asset '{assetId:D}' belongs to site '{assetSite}', not ticket site '{existing.SiteId}'.");
            }

            var transferResult = _assetRepository is PostgresAssetRepository
                ? await PostgresAssetRepository.TransferAssetInTransactionAsync(
                    conn,
                    tx,
                    assetId,
                    request.AssignedUserSid,
                    request.AssignedDeviceId,
                    request.NewLocationLabel,
                    trimmedReason,
                    expectedAssetVersion,
                    actorUserSid,
                    nowUtc,
                    cancellationToken)
                : await _assetRepository.TransferAssetAsync(
                    assetId,
                    request.AssignedUserSid,
                    request.AssignedDeviceId,
                    request.NewLocationLabel,
                    trimmedReason,
                    expectedAssetVersion,
                    actorUserSid,
                    nowUtc,
                    cancellationToken);

            if (transferResult.Status != AssetMutationStatus.Success)
            {
                var hydrated = await HydrateChildrenAsync(conn, tx, existing, cancellationToken);
                await tx.RollbackAsync(cancellationToken);
                var status = transferResult.Status switch
                {
                    AssetMutationStatus.NotFound => SupportTicketMutationStatus.NotFound,
                    AssetMutationStatus.ConcurrencyConflict => SupportTicketMutationStatus.ConcurrencyConflict,
                    _ => SupportTicketMutationStatus.IllegalTransition
                };
                return new SupportTicketMutationResult(status, hydrated, transferResult.ErrorDetail);
            }
        }

        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE support_tickets
                SET status = @status,
                    fulfilled_quantity = @fulfilled_quantity,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE ticket_id = @ticket_id;
                """;
            updateCmd.Parameters.AddWithValue("ticket_id", ticketId);
            updateCmd.Parameters.AddWithValue("status", plan.ResultingTicketStatus.ToString());
            updateCmd.Parameters.AddWithValue("fulfilled_quantity", plan.NewFulfilledQuantity);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                "EquipmentFulfilled",
                existing.Status,
                plan.ResultingTicketStatus.ToString(),
                $"Fulfilled {request.AssetIds.Count} asset(s) ({plan.NewFulfilledQuantity}/{existing.RequestedQuantity}): {trimmedReason}",
                nowUtc),
            cancellationToken);

        var updated = await LoadTicketAsync(conn, tx, ticketId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new SupportTicketMutationResult(SupportTicketMutationStatus.Success, updated);
    }

    public async Task<TicketAttachmentDto?> AddAttachmentAsync(
        Guid ticketId,
        string fileName,
        string contentType,
        byte[] payloadBytes,
        string sha256Hex,
        AttachmentQuarantineStatus quarantineStatus,
        string? scannerEngine,
        string actorUserSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var existing = await LoadTicketForUpdateAsync(conn, tx, ticketId, cancellationToken);
        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return null;
        }

        var attachment = new TicketAttachmentDto(
            Guid.NewGuid(),
            ticketId,
            fileName,
            contentType,
            payloadBytes.LongLength,
            sha256Hex,
            quarantineStatus.ToString(),
            scannerEngine,
            nowUtc);

        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO support_ticket_attachments (
                    attachment_id, ticket_id, file_name, content_type, byte_length,
                    sha256_hex, quarantine_status, scanner_engine, payload_bytes, uploaded_at_utc
                )
                VALUES (
                    @attachment_id, @ticket_id, @file_name, @content_type, @byte_length,
                    @sha256_hex, @quarantine_status, @scanner_engine, @payload_bytes, @uploaded_at_utc
                );
                """;
            insertCmd.Parameters.AddWithValue("attachment_id", attachment.AttachmentId);
            insertCmd.Parameters.AddWithValue("ticket_id", ticketId);
            insertCmd.Parameters.AddWithValue("file_name", attachment.FileName);
            insertCmd.Parameters.AddWithValue("content_type", attachment.ContentType);
            insertCmd.Parameters.AddWithValue("byte_length", attachment.ByteLength);
            insertCmd.Parameters.AddWithValue("sha256_hex", attachment.Sha256Hex);
            insertCmd.Parameters.AddWithValue("quarantine_status", attachment.QuarantineStatus);
            PostgresMapping.AddNullableParameter(insertCmd, "scanner_engine", attachment.ScannerEngine);
            insertCmd.Parameters.AddWithValue("payload_bytes", payloadBytes);
            insertCmd.Parameters.AddWithValue("uploaded_at_utc", attachment.UploadedAtUtc);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var touchCmd = conn.CreateCommand())
        {
            touchCmd.Transaction = tx;
            touchCmd.CommandText = "UPDATE support_tickets SET updated_at_utc = @updated_at_utc WHERE ticket_id = @ticket_id;";
            touchCmd.Parameters.AddWithValue("ticket_id", ticketId);
            touchCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await touchCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertEventAsync(
            conn,
            tx,
            new TicketEventDto(
                Guid.NewGuid(),
                ticketId,
                actorUserSid,
                quarantineStatus == AttachmentQuarantineStatus.Clean ? "AttachmentUploaded" : "AttachmentQuarantined",
                existing.Status,
                existing.Status,
                $"Attachment '{fileName}' recorded with status '{quarantineStatus}'.",
                nowUtc),
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        return attachment;
    }

    public async Task<StoredSupportAttachment?> GetAttachmentContentAsync(
        Guid ticketId,
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT attachment_id, ticket_id, file_name, content_type, byte_length,
                   sha256_hex, quarantine_status, scanner_engine, uploaded_at_utc, payload_bytes
            FROM support_ticket_attachments
            WHERE ticket_id = @ticket_id
              AND attachment_id = @attachment_id;
            """;
        cmd.Parameters.AddWithValue("ticket_id", ticketId);
        cmd.Parameters.AddWithValue("attachment_id", attachmentId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var metadata = new TicketAttachmentDto(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetFieldValue<DateTimeOffset>(8));

        var payload = reader.GetFieldValue<byte[]>(9);
        return new StoredSupportAttachment(metadata, payload);
    }

    private static async Task<string?> GetAssetSiteForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid assetId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT site_id FROM assets WHERE asset_id = @asset_id FOR UPDATE;";
        cmd.Parameters.AddWithValue("asset_id", assetId);
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
        return scalar as string;
    }

    private static async Task<SupportTicketDto?> FindByClientDraftAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string siteId,
        string reporterUserSid,
        string clientDraftId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT {TicketColumns}
            FROM support_tickets
            WHERE site_id = @site_id
              AND reporter_user_sid = @reporter_user_sid
              AND client_draft_id = @client_draft_id;
            """;
        cmd.Parameters.AddWithValue("site_id", siteId);
        cmd.Parameters.AddWithValue("reporter_user_sid", reporterUserSid);
        cmd.Parameters.AddWithValue("client_draft_id", clientDraftId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var ticket = ReadTicketRow(reader);
        await reader.CloseAsync();
        return await HydrateChildrenAsync(conn, tx, ticket, cancellationToken);
    }

    private static async Task<SupportTicketDto?> LoadTicketForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {TicketColumns} FROM support_tickets WHERE ticket_id = @ticket_id FOR UPDATE;";
        cmd.Parameters.AddWithValue("ticket_id", ticketId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTicketRow(reader) : null;
    }

    private static async Task<SupportTicketDto?> LoadTicketAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        SupportTicketDto? ticket;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT {TicketColumns} FROM support_tickets WHERE ticket_id = @ticket_id;";
            cmd.Parameters.AddWithValue("ticket_id", ticketId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            ticket = ReadTicketRow(reader);
        }

        return await HydrateChildrenAsync(conn, tx, ticket, cancellationToken);
    }

    private static async Task<SupportTicketDto> HydrateChildrenAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        SupportTicketDto ticket,
        CancellationToken cancellationToken)
    {
        var comments = new List<TicketCommentDto>();
        await using (var commentCmd = conn.CreateCommand())
        {
            commentCmd.Transaction = tx;
            commentCmd.CommandText = """
                SELECT comment_id, ticket_id, author_user_sid, author_display_name,
                       body, is_internal_note, created_at_utc
                FROM support_ticket_comments
                WHERE ticket_id = @ticket_id
                ORDER BY created_at_utc ASC;
                """;
            commentCmd.Parameters.AddWithValue("ticket_id", ticket.TicketId);

            await using var reader = await commentCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                comments.Add(new TicketCommentDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetBoolean(5),
                    reader.GetFieldValue<DateTimeOffset>(6)));
            }
        }

        var events = new List<TicketEventDto>();
        await using (var eventCmd = conn.CreateCommand())
        {
            eventCmd.Transaction = tx;
            eventCmd.CommandText = """
                SELECT event_id, ticket_id, actor_user_sid, event_type,
                       from_status, to_status, detail, created_at_utc
                FROM support_ticket_events
                WHERE ticket_id = @ticket_id
                ORDER BY created_at_utc ASC;
                """;
            eventCmd.Parameters.AddWithValue("ticket_id", ticket.TicketId);

            await using var reader = await eventCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new TicketEventDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetFieldValue<DateTimeOffset>(7)));
            }
        }

        var attachments = new List<TicketAttachmentDto>();
        await using (var attachCmd = conn.CreateCommand())
        {
            attachCmd.Transaction = tx;
            attachCmd.CommandText = """
                SELECT attachment_id, ticket_id, file_name, content_type, byte_length,
                       sha256_hex, quarantine_status, scanner_engine, uploaded_at_utc
                FROM support_ticket_attachments
                WHERE ticket_id = @ticket_id
                ORDER BY uploaded_at_utc ASC;
                """;
            attachCmd.Parameters.AddWithValue("ticket_id", ticket.TicketId);

            await using var reader = await attachCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                attachments.Add(new TicketAttachmentDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }

        return ticket with
        {
            Comments = comments,
            Events = events,
            Attachments = attachments
        };
    }

    private static async Task InsertEventAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        TicketEventDto ev,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO support_ticket_events (
                event_id, ticket_id, actor_user_sid, event_type, from_status, to_status, detail, created_at_utc
            )
            VALUES (
                @event_id, @ticket_id, @actor_user_sid, @event_type, @from_status, @to_status, @detail, @created_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("event_id", ev.EventId);
        cmd.Parameters.AddWithValue("ticket_id", ev.TicketId);
        cmd.Parameters.AddWithValue("actor_user_sid", ev.ActorUserSid);
        cmd.Parameters.AddWithValue("event_type", ev.EventType);
        PostgresMapping.AddNullableParameter(cmd, "from_status", ev.FromStatus);
        PostgresMapping.AddNullableParameter(cmd, "to_status", ev.ToStatus);
        PostgresMapping.AddNullableParameter(cmd, "detail", ev.Detail);
        cmd.Parameters.AddWithValue("created_at_utc", ev.CreatedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SupportTicketDto ReadTicketRow(NpgsqlDataReader reader)
    {
        DiagnosticBundlePreviewDto? bundle = null;
        if (!reader.IsDBNull(19))
        {
            var json = reader.GetString(19);
            bundle = JsonSerializer.Deserialize<DiagnosticBundlePreviewDto>(json);
        }

        return new SupportTicketDto(
            TicketId: reader.GetGuid(0),
            TicketNumber: reader.GetString(1),
            SiteId: reader.GetString(2),
            TicketType: reader.GetString(3),
            Severity: reader.GetString(4),
            Status: reader.GetString(5),
            ApprovalState: reader.GetString(6),
            Title: reader.GetString(7),
            Description: reader.GetString(8),
            ReporterUserSid: reader.GetString(9),
            ReporterDisplayName: reader.GetString(10),
            AssignedToUserSid: reader.IsDBNull(11) ? null : reader.GetString(11),
            ApprovedByUserSid: reader.IsDBNull(12) ? null : reader.GetString(12),
            ApprovedAtUtc: reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            AssetId: reader.IsDBNull(14) ? null : reader.GetGuid(14),
            DeviceId: reader.IsDBNull(15) ? null : reader.GetGuid(15),
            RequestedAssetCategory: reader.IsDBNull(16) ? null : reader.GetString(16),
            RequestedQuantity: reader.GetInt32(17),
            FulfilledQuantity: reader.GetInt32(18),
            DiagnosticBundle: bundle,
            ResolutionSummary: reader.IsDBNull(20) ? null : reader.GetString(20),
            ClientDraftId: reader.IsDBNull(21) ? null : reader.GetString(21),
            RowVersion: reader.GetInt64(22),
            CreatedAtUtc: reader.GetFieldValue<DateTimeOffset>(23),
            UpdatedAtUtc: reader.GetFieldValue<DateTimeOffset>(24),
            ResolvedAtUtc: reader.IsDBNull(25) ? null : reader.GetFieldValue<DateTimeOffset>(25),
            Comments: Array.Empty<TicketCommentDto>(),
            Events: Array.Empty<TicketEventDto>(),
            Attachments: Array.Empty<TicketAttachmentDto>());
    }
}
