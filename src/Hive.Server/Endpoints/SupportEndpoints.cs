using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Identity;
using Hive.Domain.Support;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;

namespace Hive.Server.Endpoints;

public static class SupportEndpoints
{
    private const int MaxTitleLength = 256;
    private const int MaxDescriptionLength = 4000;
    private const int MaxCommentLength = 4000;
    private const int MaxNoteLength = 1000;
    private const int MaxReasonLength = 512;

    public static RouteGroupBuilder MapSupportEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/support/tickets", CreateTicket)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/support/tickets", ListTickets)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/support/tickets/{ticketId:guid}", GetTicketById)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/support/tickets/{ticketId:guid}/comments", AddComment)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/support/tickets/{ticketId:guid}/workflow", TransitionWorkflow)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/support/tickets/{ticketId:guid}/approve", ApproveTicket)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/support/tickets/{ticketId:guid}/fulfill-equipment", FulfillEquipment)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/support/tickets/{ticketId:guid}/attachments", UploadAttachment)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/support/tickets/{ticketId:guid}/attachments/{attachmentId:guid}/content", DownloadAttachmentContent)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> CreateTicket(
        CreateSupportTicketRequest? request,
        HttpContext context,
        ISupportRepository supportRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.SiteId) ||
            string.IsNullOrWhiteSpace(request.TicketType) ||
            string.IsNullOrWhiteSpace(request.Severity) ||
            string.IsNullOrWhiteSpace(request.Title) ||
            string.IsNullOrWhiteSpace(request.Description))
        {
            return HiveApiEndpoints.ValidationProblem(
                "SiteId, TicketType, Severity, Title, and Description are required.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0 || !actor.CanAccessSite(siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to submit support tickets in this site.");
        }

        if (!TryParseEnum<SupportTicketType>(request.TicketType, out var ticketType))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported TicketType '{request.TicketType}'.");
        }

        if (!TryParseEnum<SupportTicketSeverity>(request.Severity, out _))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported Severity '{request.Severity}'.");
        }

        if (request.Title.Trim().Length > MaxTitleLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Title cannot exceed {MaxTitleLength} characters.");
        }

        if (request.Description.Trim().Length > MaxDescriptionLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Description cannot exceed {MaxDescriptionLength} characters.");
        }

        if (request.RequestedQuantity < 0)
        {
            return HiveApiEndpoints.ValidationProblem("RequestedQuantity cannot be negative.");
        }

        var sanitizedBundle = request.DiagnosticBundle is null
            ? null
            : DiagnosticBundleSanitizer.Sanitize(request.DiagnosticBundle);

        // Policy invariant: fault reports never auto-retire or mutate linked assets.
        _ = SupportPolicyEvaluator.ShouldAutoRetireAssetOnFaultReport(ticketType);

        var nowUtc = timeProvider.GetUtcNow();
        var result = await supportRepository.CreateTicketAsync(
            request,
            actor.UserSid,
            actor.DisplayName,
            sanitizedBundle,
            nowUtc,
            cancellationToken);

        var ticket = result.Ticket!;
        if (result.Status == SupportTicketMutationStatus.IdempotentReplay)
        {
            return Results.Ok(ticket);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SupportTicketCreated",
                "SupportTicket",
                ticket.TicketId.ToString("D"),
                "Success",
                ticket.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    ticketNumber = ticket.TicketNumber,
                    ticketType = ticket.TicketType,
                    severity = ticket.Severity,
                    status = ticket.Status,
                    assetId = ticket.AssetId,
                    deviceId = ticket.DeviceId
                })),
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/support/tickets/{ticket.TicketId:D}", ticket);
    }

    private static async Task<IResult> ListTickets(
        string? siteId,
        string? status,
        string? ticketType,
        Guid? deviceId,
        HttpContext context,
        ISupportRepository supportRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view support tickets.");
        }

        var normalizedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (normalizedSite is not null && !actor.CanAccessSite(normalizedSite))
        {
            return HiveApiEndpoints.ForbiddenProblem($"Caller is not authorized to access site '{normalizedSite}'.");
        }

        var tickets = await supportRepository.ListTicketsAsync(
            normalizedSite,
            status,
            ticketType,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        var visible = tickets
            .Where(t => !deviceId.HasValue || t.DeviceId == deviceId.Value)
            .Where(t => ScopeAuthorizationService.CanViewTicket(actor, t.SiteId, t.ReporterUserSid))
            .Select(t => RedactInternalCommentsIfUnauthorized(actor, t))
            .ToArray();

        return Results.Ok(visible);
    }

    private static async Task<IResult> GetTicketById(
        Guid ticketId,
        HttpContext context,
        ISupportRepository supportRepository,
        CancellationToken cancellationToken)
    {
        var ticket = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewTicket(actor, ticket.SiteId, ticket.ReporterUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this support ticket.");
        }

        return Results.Ok(RedactInternalCommentsIfUnauthorized(actor, ticket));
    }

    private static async Task<IResult> AddComment(
        Guid ticketId,
        AddTicketCommentRequest? request,
        HttpContext context,
        ISupportRepository supportRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var ticket = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewTicket(actor, ticket.SiteId, ticket.ReporterUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to access this support ticket.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Body))
        {
            return HiveApiEndpoints.ValidationProblem("Comment body is required.");
        }

        if (request.Body.Trim().Length > MaxCommentLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Comment body cannot exceed {MaxCommentLength} characters.");
        }

        var canManageQueue = ScopeAuthorizationService.CanManageSupportQueue(actor, ticket.SiteId);
        if (request.IsInternalNote && !canManageQueue)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to post internal support notes.");
        }

        var isReporter = string.Equals(actor.UserSid, ticket.ReporterUserSid, StringComparison.OrdinalIgnoreCase);
        if (!canManageQueue && !isReporter)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to comment on this support ticket.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var comment = await supportRepository.AddCommentAsync(
            ticketId,
            actor.UserSid,
            actor.DisplayName,
            request.Body,
            request.IsInternalNote,
            nowUtc,
            cancellationToken);

        if (comment is null)
        {
            return TicketNotFound(ticketId);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SupportTicketCommentAdded",
                "SupportTicket",
                ticketId.ToString("D"),
                "Success",
                ticket.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    commentId = comment.CommentId,
                    isInternalNote = comment.IsInternalNote
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/comments/{comment.CommentId:D}",
            comment);
    }

    private static async Task<IResult> TransitionWorkflow(
        Guid ticketId,
        UpdateTicketWorkflowRequest? request,
        HttpContext context,
        ISupportRepository supportRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (existing is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSupportQueue(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage the support queue for this site.");
        }

        if (request is null || !TryParseEnum<SupportTicketStatus>(request.TargetStatus, out var targetStatus))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported TargetStatus '{request?.TargetStatus}'.");
        }

        if (!string.IsNullOrWhiteSpace(request.Note) && request.Note.Trim().Length > MaxNoteLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Note cannot exceed {MaxNoteLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await supportRepository.TransitionWorkflowAsync(
            ticketId,
            targetStatus,
            request.AssignedToUserSid,
            request.Note,
            request.ExpectedRowVersion,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == SupportTicketMutationStatus.NotFound || result.Ticket is null)
        {
            return TicketNotFound(ticketId);
        }

        if (result.Status == SupportTicketMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "RowVersion conflict", result.ErrorDetail);
        }

        if (result.Status == SupportTicketMutationStatus.IllegalTransition)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Illegal support ticket transition", result.ErrorDetail);
        }

        var updated = result.Ticket;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SupportTicketWorkflowTransitioned",
                "SupportTicket",
                updated.TicketId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    previousStatus = existing.Status,
                    newStatus = updated.Status,
                    assignedToUserSid = updated.AssignedToUserSid,
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> ApproveTicket(
        Guid ticketId,
        ApproveTicketRequest? request,
        HttpContext context,
        ISupportRepository supportRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (existing is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveSupportRequest(actor, existing.SiteId, existing.ReporterUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem(
                "Caller is not authorized to approve this support request. Dual-control prohibits self-approval.");
        }

        if (request is null)
        {
            return HiveApiEndpoints.ValidationProblem("Approval payload is required.");
        }

        if (!string.IsNullOrWhiteSpace(request.Reason) && request.Reason.Trim().Length > MaxNoteLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxNoteLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await supportRepository.ApproveTicketAsync(
            ticketId,
            request.Approve,
            request.Reason,
            request.ExpectedRowVersion,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == SupportTicketMutationStatus.NotFound || result.Ticket is null)
        {
            return TicketNotFound(ticketId);
        }

        if (result.Status == SupportTicketMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "RowVersion conflict", result.ErrorDetail);
        }

        if (result.Status == SupportTicketMutationStatus.IllegalTransition)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Illegal approval state", result.ErrorDetail);
        }

        var updated = result.Ticket;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                request.Approve ? "SupportTicketApproved" : "SupportTicketRejected",
                "SupportTicket",
                updated.TicketId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    approve = request.Approve,
                    status = updated.Status,
                    approvalState = updated.ApprovalState,
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> FulfillEquipment(
        Guid ticketId,
        FulfillEquipmentRequest? request,
        HttpContext context,
        ISupportRepository supportRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (existing is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSupportQueue(actor, existing.SiteId) ||
            !ScopeAuthorizationService.CanManageAssets(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to fulfill equipment requests in this site.");
        }

        if (request is null ||
            request.AssetIds is null ||
            request.ExpectedAssetRowVersions is null ||
            string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("AssetIds, ExpectedAssetRowVersions, and Reason are required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await supportRepository.FulfillEquipmentAsync(
            ticketId,
            request,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == SupportTicketMutationStatus.NotFound)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Resource not found", result.ErrorDetail);
        }

        if (result.Status == SupportTicketMutationStatus.ValidationFailed)
        {
            return HiveApiEndpoints.ValidationProblem(result.ErrorDetail ?? "Equipment fulfilment request is invalid.");
        }

        if (result.Status == SupportTicketMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "RowVersion conflict", result.ErrorDetail);
        }

        if (result.Status == SupportTicketMutationStatus.IllegalTransition || result.Ticket is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Illegal equipment fulfilment state", result.ErrorDetail);
        }

        var updated = result.Ticket;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SupportEquipmentFulfilled",
                "SupportTicket",
                updated.TicketId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    assetIds = request.AssetIds,
                    fulfilledQuantity = updated.FulfilledQuantity,
                    requestedQuantity = updated.RequestedQuantity,
                    status = updated.Status,
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> UploadAttachment(
        Guid ticketId,
        HttpContext context,
        ISupportRepository supportRepository,
        IAttachmentMalwareScanner malwareScanner,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var ticket = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        var canManageQueue = ScopeAuthorizationService.CanManageSupportQueue(actor, ticket.SiteId);
        var isReporter = !actor.IsDevice &&
                         actor.CanAccessSite(ticket.SiteId) &&
                         string.Equals(actor.UserSid, ticket.ReporterUserSid, StringComparison.OrdinalIgnoreCase);

        if (!canManageQueue && !isReporter)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to upload attachments to this ticket.");
        }

        if (!context.Request.HasFormContentType)
        {
            return HiveApiEndpoints.ValidationProblem("Attachment upload must use multipart/form-data.");
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null)
        {
            return HiveApiEndpoints.ValidationProblem("No attachment file was provided in the multipart form.");
        }

        if (file.Length > TicketAttachmentValidator.MaxAttachmentBytes)
        {
            return HiveApiEndpoints.ValidationProblem(
                $"Attachment size must be between 1 byte and {TicketAttachmentValidator.MaxAttachmentBytes} bytes.");
        }

        byte[] payloadBytes;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[16 * 1024];
            var totalRead = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > TicketAttachmentValidator.MaxAttachmentBytes)
                {
                    return HiveApiEndpoints.ValidationProblem(
                        $"Attachment size must be between 1 byte and {TicketAttachmentValidator.MaxAttachmentBytes} bytes.");
                }

                ms.Write(buffer, 0, read);
            }

            payloadBytes = ms.ToArray();
        }

        var validation = TicketAttachmentValidator.Validate(file.FileName, payloadBytes);
        if (!validation.IsAllowed)
        {
            return HiveApiEndpoints.ValidationProblem(validation.RejectionReason ?? "Attachment failed security validation.");
        }

        var (scannerAvailable, isClean, scannerEngine, scanDetail) = await malwareScanner.ScanAsync(
            validation.SanitizedFileName,
            payloadBytes,
            cancellationToken);

        var nowUtc = timeProvider.GetUtcNow();
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        if (!scannerAvailable)
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    actor.UserSid,
                    "SupportAttachmentScanUnavailable",
                    "SupportTicket",
                    ticketId.ToString("D"),
                    "Blocked",
                    ticket.SiteId,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        fileName = validation.SanitizedFileName,
                        sha256Hex = validation.Sha256Hex,
                        scannerEngine
                    })),
                cancellationToken);

            return HiveApiEndpoints.Problem(
                StatusCodes.Status503ServiceUnavailable,
                "Attachment malware scanner unavailable",
                scanDetail ?? "Attachment malware scanner is unavailable; uploads are blocked fail-closed.");
        }

        var quarantineStatus = isClean
            ? AttachmentQuarantineStatus.Clean
            : AttachmentQuarantineStatus.Quarantined;

        var attachment = await supportRepository.AddAttachmentAsync(
            ticketId,
            validation.SanitizedFileName,
            validation.NormalizedContentType,
            payloadBytes,
            validation.Sha256Hex,
            quarantineStatus,
            scannerEngine,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (attachment is null)
        {
            return TicketNotFound(ticketId);
        }

        if (!isClean)
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    actor.UserSid,
                    "SupportAttachmentQuarantined",
                    "SupportTicketAttachment",
                    attachment.AttachmentId.ToString("D"),
                    "Quarantined",
                    ticket.SiteId,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        ticketId,
                        fileName = attachment.FileName,
                        sha256Hex = attachment.Sha256Hex,
                        scannerEngine = attachment.ScannerEngine,
                        detail = scanDetail
                    })),
                cancellationToken);

            return HiveApiEndpoints.Problem(
                StatusCodes.Status422UnprocessableEntity,
                "Attachment quarantined",
                scanDetail ?? "Attachment failed malware scanning and has been quarantined.");
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SupportAttachmentUploaded",
                "SupportTicketAttachment",
                attachment.AttachmentId.ToString("D"),
                "Success",
                ticket.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    ticketId,
                    fileName = attachment.FileName,
                    sha256Hex = attachment.Sha256Hex,
                    scannerEngine = attachment.ScannerEngine
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/attachments/{attachment.AttachmentId:D}",
            attachment);
    }

    private static async Task<IResult> DownloadAttachmentContent(
        Guid ticketId,
        Guid attachmentId,
        HttpContext context,
        ISupportRepository supportRepository,
        CancellationToken cancellationToken)
    {
        var ticket = await supportRepository.GetTicketAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketNotFound(ticketId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewTicket(actor, ticket.SiteId, ticket.ReporterUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view attachments on this support ticket.");
        }

        var stored = await supportRepository.GetAttachmentContentAsync(ticketId, attachmentId, cancellationToken);
        if (stored is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Attachment not found",
                $"Attachment '{attachmentId:D}' was not found on ticket '{ticketId:D}'.");
        }

        if (!string.Equals(stored.Metadata.QuarantineStatus, nameof(AttachmentQuarantineStatus.Clean), StringComparison.Ordinal))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Attachment blocked",
                $"Attachment '{stored.Metadata.FileName}' has status '{stored.Metadata.QuarantineStatus}' and cannot be downloaded.");
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(
            stored.PayloadBytes,
            contentType: stored.Metadata.ContentType,
            fileDownloadName: stored.Metadata.FileName);
    }

    private static SupportTicketDto RedactInternalCommentsIfUnauthorized(ActorIdentity actor, SupportTicketDto ticket)
    {
        if (ScopeAuthorizationService.CanManageSupportQueue(actor, ticket.SiteId))
        {
            return ticket;
        }

        var publicComments = ticket.Comments
            .Where(c => !c.IsInternalNote)
            .ToArray();

        return ticket with { Comments = publicComments };
    }

    private static bool TryParseEnum<TEnum>(string? value, out TEnum parsed) where TEnum : struct, Enum
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (int.TryParse(trimmed, out _))
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);
    }

    private static IResult TicketNotFound(Guid ticketId) =>
        HiveApiEndpoints.Problem(
            StatusCodes.Status404NotFound,
            "Support ticket not found",
            $"Support ticket '{ticketId:D}' was not found.");
}
