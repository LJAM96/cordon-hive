using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Deployments;
using Hive.Domain.Devices;
using Hive.Domain.Identity;
using Hive.Domain.Software;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Hive.Server.Endpoints;

public static class DeploymentEndpoints
{
    private const int MaxFileNameLength = 256;
    private const int MaxReasonLength = 128;
    private const int MaxMessageLength = 1024;
    private static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromMinutes(15);

    public static RouteGroupBuilder MapDeploymentEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/packages", UploadPackage)
            .RequireAuthorization(HiveAuthPolicies.UserOnly)
            .DisableAntiforgery();

        // Large installers (several GB each) are streamed straight to disk instead of going through a form upload.
        api.MapPut("/packages/stream", StreamPackage)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/packages/{packageId:guid}/content", DownloadPackageContent)
            .RequireAuthorization(HiveAuthPolicies.UserOrDevice);

        api.MapPost("/software/releases/{releaseId:guid}/sign", SignRelease)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/agent/sync", GetAgentSync)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/deployments/{targetId:guid}/lease", AcquireDeploymentLease)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/deployments/{targetId:guid}/events", RecordDeploymentEvent)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        return api;
    }

    private static async Task<IResult> UploadPackage(
        HttpContext context,
        IPackageArtifactStore artifactStore,
        IDeploymentRepository deploymentRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to upload software packages.");
        }

        if (!context.Request.HasFormContentType)
        {
            return HiveApiEndpoints.ValidationProblem("Multipart form-data payload with 'file' is required.");
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var file = form.Files.GetFile("file") ?? (form.Files.Count == 1 ? form.Files[0] : null);
        if (file is null || file.Length <= 0)
        {
            return HiveApiEndpoints.ValidationProblem("A non-empty package 'file' is required.");
        }

        var rawName = Path.GetFileName(file.FileName);
        var fileName = string.IsNullOrWhiteSpace(rawName)
            ? "package.bin"
            : rawName.Length <= MaxFileNameLength ? rawName : rawName[..MaxFileNameLength];

        StoredPackageContent stored;
        await using (var uploadStream = file.OpenReadStream())
        {
            stored = await artifactStore.StoreAsync(uploadStream, fileName, cancellationToken);
        }

        if (stored.SizeBytes <= 0)
        {
            return HiveApiEndpoints.ValidationProblem("Uploaded package file must not be empty.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var artifact = new PackageArtifact(
            Guid.NewGuid(),
            fileName,
            stored.Sha256,
            stored.SizeBytes,
            stored.StoragePath,
            actor.UserSid,
            nowUtc);

        await deploymentRepository.CreatePackageAsync(artifact, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "PackageUploaded",
                "Package",
                artifact.Id.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    fileName = artifact.FileName,
                    sha256 = artifact.Sha256,
                    sizeBytes = artifact.SizeBytes
                })),
            cancellationToken);

        var contentType = string.IsNullOrWhiteSpace(file.ContentType)
            ? "application/octet-stream"
            : file.ContentType;

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/packages/{artifact.Id:D}",
            new PackageUploadResponse(
                artifact.Id,
                artifact.FileName,
                artifact.Sha256,
                artifact.SizeBytes,
                contentType,
                artifact.UploadedUtc));
    }

    /// <summary>
    /// Stores the raw request body as a package. The SHA-256 is computed while writing; if an identical package is
    /// already stored it is reused, so re-publishing the same installer doesn't keep a second copy.
    /// </summary>
    private static async Task<IResult> StreamPackage(
        string? fileName,
        HttpContext context,
        IPackageArtifactStore artifactStore,
        IDeploymentRepository deploymentRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        // Anyone may upload the installer for a version they put forward; it only reaches PCs once approved.
        if (!ScopeAuthorizationService.CanSubmitSoftwareUpdate(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to upload software packages.");
        }

        var rawName = Path.GetFileName(fileName ?? string.Empty).Trim();
        if (rawName.Length == 0 || rawName.Length > MaxFileNameLength || rawName is "." or ".." ||
            rawName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return HiveApiEndpoints.ValidationProblem("A plain 'fileName' query value is required.");
        }

        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = null;
        }

        var stored = await artifactStore.StoreAsync(context.Request.Body, rawName, cancellationToken);
        if (stored.SizeBytes <= 0)
        {
            return HiveApiEndpoints.ValidationProblem("Uploaded package file must not be empty.");
        }

        if (context.Request.ContentLength is long declared && declared != stored.SizeBytes)
        {
            artifactStore.DeleteIfExists(stored.StoragePath);
            return HiveApiEndpoints.ValidationProblem(
                $"Upload was incomplete: received {stored.SizeBytes} of {declared} bytes.");
        }

        var existing = await deploymentRepository.GetPackageBySha256Async(stored.Sha256, cancellationToken);
        if (existing is not null && string.Equals(existing.FileName, rawName, StringComparison.Ordinal))
        {
            artifactStore.DeleteIfExists(stored.StoragePath);
            return Results.Ok(new StreamedPackageResponse(existing.Id, existing.FileName, existing.Sha256, existing.SizeBytes, true));
        }

        var nowUtc = timeProvider.GetUtcNow();
        var artifact = new PackageArtifact(
            Guid.NewGuid(), rawName, stored.Sha256, stored.SizeBytes, stored.StoragePath, actor.UserSid, nowUtc);
        await deploymentRepository.CreatePackageAsync(artifact, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "PackageUploaded",
                "Package",
                artifact.Id.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new { fileName = artifact.FileName, sha256 = artifact.Sha256, sizeBytes = artifact.SizeBytes })),
            cancellationToken);

        return Results.Ok(new StreamedPackageResponse(artifact.Id, artifact.FileName, artifact.Sha256, artifact.SizeBytes, false));
    }

    private static async Task<IResult> DownloadPackageContent(
        Guid packageId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPackageArtifactStore artifactStore,
        IDeploymentRepository deploymentRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice)
        {
            if (actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
            {
                return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
            }

            var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
            if (device is null || device.EnrollmentState != EnrollmentState.Active)
            {
                return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
            }
        }
        else if (!ScopeAuthorizationService.CanViewSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to download software packages.");
        }

        var package = await deploymentRepository.GetPackageByIdAsync(packageId, cancellationToken);
        if (package is null || !artifactStore.Exists(package.StoragePath))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Package not found",
                $"Package '{packageId}' was not found.");
        }

        var etag = $"\"{package.Sha256}\"";

        if (context.Request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var ifNoneMatchValues) &&
            EntityTagMatches(ifNoneMatchValues, package.Sha256))
        {
            context.Response.Headers.ETag = etag;
            context.Response.Headers.AcceptRanges = "bytes";
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (context.Request.Headers.TryGetValue(HeaderNames.Range, out var rangeValues) &&
            !string.IsNullOrWhiteSpace(rangeValues.ToString()))
        {
            if (!TryParseSingleByteRange(rangeValues.ToString(), package.SizeBytes, out var start, out var end))
            {
                context.Response.Headers.AcceptRanges = "bytes";
                context.Response.Headers.ETag = etag;
                context.Response.Headers.ContentRange = $"bytes */{package.SizeBytes}";
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }

            var length = end - start + 1;
            var rangeStream = artifactStore.OpenReadRange(package.StoragePath, start, length);
            return new PackageContentResult(
                rangeStream,
                StatusCodes.Status206PartialContent,
                length,
                etag,
                $"bytes {start}-{end}/{package.SizeBytes}");
        }

        var fullStream = artifactStore.OpenRead(package.StoragePath);
        return new PackageContentResult(
            fullStream,
            StatusCodes.Status200OK,
            package.SizeBytes,
            etag,
            null);
    }

    private static async Task<IResult> SignRelease(
        Guid releaseId,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        SoftwareReleasePublisher publisher,
        SoftwareUpdateRolloutService rolloutService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanSignSoftwareRelease(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to sign software releases.");
        }

        SignReleaseRequest signRequest = new();
        if (context.Request.ContentLength != 0 && context.Request.HasJsonContentType())
        {
            try
            {
                signRequest = await context.Request.ReadFromJsonAsync<SignReleaseRequest>(cancellationToken)
                    ?? new SignReleaseRequest();
            }
            catch (JsonException)
            {
                return HiveApiEndpoints.ValidationProblem("Invalid JSON payload for release signing request.");
            }
        }

        if (signRequest.ValidDays is < 1 or > 3650)
        {
            return HiveApiEndpoints.ValidationProblem("ValidDays must be between 1 and 3650.");
        }

        var release = await softwareRepository.GetReleaseByIdAsync(releaseId, cancellationToken);
        if (release is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Software release not found",
                $"Software release '{releaseId}' was not found.");
        }

        if (release.ApprovalState == ReleaseApprovalState.Withdrawn)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Release withdrawn",
                "Withdrawn software releases cannot be signed.");
        }

        var product = await softwareRepository.GetProductByIdAsync(release.ProductId, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Software product not found",
                $"Software product '{release.ProductId}' was not found.");
        }

        var envelope = await publisher.SignAsync(
            release,
            product,
            signRequest.ProtectedProcesses,
            signRequest.RebootAllowed,
            signRequest.ValidDays,
            actor.UserSid,
            CorrelationIdMiddleware.GetCorrelationId(context),
            cancellationToken);

        await SoftwareEndpoints.ApplyUpdatePoliciesSafelyAsync(
            () => rolloutService.ApplyForProductAsync(
                product.ProductId, actor.UserSid, CorrelationIdMiddleware.GetCorrelationId(context), cancellationToken),
            loggerFactory);

        return Results.Ok(ToEnvelopeDto(envelope));
    }

    private static async Task<IResult> GetAgentSync(
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeploymentRepository deploymentRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        SoftwareUpdateRolloutService rolloutService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        var active = await deploymentRepository.ListActiveDeploymentsForDeviceAsync(deviceId, cancellationToken);
        var items = active
            .Select(item => new AgentPendingDeploymentDto(
                item.Target.Id,
                item.Job.Id,
                item.Job.ReleaseId,
                item.Job.Policy.ToString(),
                item.Target.State.ToString(),
                ToEnvelopeDto(item.Envelope)))
            .ToArray();

        var detections = await BuildPortableDetectionsAsync(softwareRepository, policyRepository, rolloutService, cancellationToken);
        return Results.Ok(new AgentSyncResponse(timeProvider.GetUtcNow(), items, detections));
    }

    /// <summary>One rule per tool whose current release is a portable folder.</summary>
    internal static async Task<IReadOnlyList<PortableDetectionRuleDto>> BuildPortableDetectionsAsync(
        ISoftwareRepository softwareRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        SoftwareUpdateRolloutService rolloutService,
        CancellationToken ct)
    {
        var rules = new List<PortableDetectionRuleDto>();
        foreach (var product in await softwareRepository.ListProductsAsync(ct))
        {
            if (await rolloutService.GetCurrentReleaseAsync(product.ProductId, ct) is not { } release ||
                await policyRepository.GetInstallOptionsAsync(release.ReleaseId, ct) is not { Portable: { } portable } options)
            {
                continue;
            }

            var exeNames = new[] { portable.LaunchExe }
                .Concat(options.ProtectedProcesses)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var displayName = string.IsNullOrWhiteSpace(product.MatchPattern) ? product.Name : product.MatchPattern.Trim();
            rules.Add(new PortableDetectionRuleDto(displayName, exeNames, $@"{portable.InstallDir}\{portable.LaunchExe}"));
        }

        return rules;
    }

    private static async Task<IResult> AcquireDeploymentLease(
        Guid targetId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeploymentRepository deploymentRepository,
        DeploymentControlState controlState,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        var target = await deploymentRepository.GetTargetByIdAsync(targetId, cancellationToken);
        if (target is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Deployment target not found",
                $"Deployment target '{targetId}' was not found.");
        }

        if (target.DeviceId != deviceId)
        {
            return HiveApiEndpoints.ForbiddenProblem("Deployment target belongs to another device.");
        }

        var control = controlState.GetSnapshot();
        if (control.DeploymentsPaused)
        {
            var reasonDetail = string.IsNullOrWhiteSpace(control.PauseReason)
                ? "Deployments are paused due to an active emergency stop."
                : $"Deployments are paused due to an active emergency stop ({control.PauseReason}).";
            return Results.Ok(new DeploymentLeaseResponse(
                false,
                targetId,
                null,
                null,
                "deployments_paused_emergency_stop",
                reasonDetail));
        }

        IReadOnlyCollection<string>? protectedProcesses = null;
        var jobWithTargets = await deploymentRepository.GetJobWithTargetsAsync(target.JobId, cancellationToken);
        if (jobWithTargets is not null)
        {
            var envelope = await deploymentRepository.GetSignedManifestAsync(jobWithTargets.Job.ReleaseId, cancellationToken);
            protectedProcesses = envelope?.Manifest.ProtectedProcesses;
        }

        var result = await deploymentRepository.TryAcquireLeaseAsync(
            targetId,
            deviceId,
            timeProvider.GetUtcNow(),
            DefaultLeaseDuration,
            protectedProcesses,
            cancellationToken);

        return result.Status switch
        {
            LeaseAcquisitionStatus.NotFound => HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Deployment target not found",
                $"Deployment target '{targetId}' was not found."),
            LeaseAcquisitionStatus.WrongDevice => HiveApiEndpoints.ForbiddenProblem(
                "Deployment target belongs to another device."),
            _ => Results.Ok(result.Response)
        };
    }

    private static async Task<IResult> RecordDeploymentEvent(
        Guid targetId,
        DeploymentEventRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeploymentRepository deploymentRepository,
        IAuditRepository auditRepository,
        SoftwareUpdateRolloutService rolloutService,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        // What the install was doing before this event (for user notifications without repeats).
        var before = (await deploymentRepository.ListActiveDeploymentsForDeviceAsync(deviceId, cancellationToken))
            .FirstOrDefault(item => item.Target.Id == targetId);

        if (request is null ||
            !Enum.TryParse<DeploymentState>(request.State?.Trim(), ignoreCase: true, out var nextState) ||
            !Enum.IsDefined(nextState))
        {
            return HiveApiEndpoints.ValidationProblem("A valid DeploymentState is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ReasonCode))
        {
            return HiveApiEndpoints.ValidationProblem("ReasonCode is required.");
        }

        var reasonCode = BoundString(request.ReasonCode.Trim(), MaxReasonLength);
        var message = string.IsNullOrWhiteSpace(request.Message)
            ? null
            : BoundString(request.Message.Trim(), MaxMessageLength);

        var nowUtc = timeProvider.GetUtcNow();
        var result = await deploymentRepository.RecordTargetEventAsync(
            targetId,
            deviceId,
            nextState,
            reasonCode,
            message,
            request.LeaseId,
            request.ExitCode,
            request.DeferredUntilUtc,
            nowUtc,
            cancellationToken);

        if (result.Status == RecordDeploymentEventStatus.NotFound)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Deployment target not found",
                $"Deployment target '{targetId}' was not found.");
        }

        if (result.Status == RecordDeploymentEventStatus.WrongDevice)
        {
            return HiveApiEndpoints.ForbiddenProblem("Deployment target belongs to another device.");
        }

        if (result.Status == RecordDeploymentEventStatus.IllegalTransition)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Illegal deployment state transition",
                result.ErrorDetail);
        }

        if (result.Status == RecordDeploymentEventStatus.LeaseRequiredOrInvalid)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Deployment lease invalid or expired",
                result.ErrorDetail);
        }

        var updated = result.Target!;

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "Device",
                deviceId.ToString("D"),
                "DeploymentTargetEventRecorded",
                "DeploymentTarget",
                updated.Id.ToString("D"),
                "Success",
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    jobId = updated.JobId,
                    state = updated.State.ToString(),
                    attemptCount = updated.AttemptCount,
                    reasonCode = updated.LastReasonCode,
                    exitCode = request.ExitCode
                })),
            cancellationToken);

        if (before is not null)
        {
            try
            {
                await rolloutService.NotifyInstallProgressAsync(
                    deviceId,
                    before.Envelope.Manifest.ProductId,
                    before.Envelope.Manifest.ProductName,
                    before.Envelope.Manifest.Version,
                    updated.State,
                    reasonCode,
                    before.Target.State,
                    before.Target.LastReasonCode,
                    nowUtc,
                    cancellationToken,
                    policy: before.Job.Policy);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A notification problem must never fail the agent's report.
                loggerFactory.CreateLogger("DeploymentNotifications").LogWarning(ex, "Install progress notification failed for {TargetId}.", targetId);
            }
        }

        return Results.Ok(ToTargetDto(updated, device.Hostname));
    }

    private static bool EntityTagMatches(Microsoft.Extensions.Primitives.StringValues headerValues, string expectedSha256)
    {
        if (!EntityTagHeaderValue.TryParseList(headerValues, out var parsedTags))
        {
            return false;
        }

        foreach (var tag in parsedTags)
        {
            if (tag.Equals(EntityTagHeaderValue.Any))
            {
                return true;
            }

            var unquoted = tag.Tag.Value?.Trim('"');
            if (string.Equals(unquoted, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseSingleByteRange(string rawHeader, long totalLength, out long start, out long end)
    {
        start = 0;
        end = 0;

        if (totalLength <= 0 ||
            !RangeHeaderValue.TryParse(rawHeader, out var rangeHeader) ||
            !string.Equals(rangeHeader.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase) ||
            rangeHeader.Ranges.Count != 1)
        {
            return false;
        }

        var item = rangeHeader.Ranges.First();
        if (item.From.HasValue && item.To.HasValue)
        {
            start = item.From.Value;
            if (start < 0 || start > item.To.Value || start >= totalLength)
            {
                return false;
            }

            end = Math.Min(item.To.Value, totalLength - 1);
            return true;
        }

        if (item.From.HasValue)
        {
            start = item.From.Value;
            if (start < 0 || start >= totalLength)
            {
                return false;
            }

            end = totalLength - 1;
            return true;
        }

        if (item.To.HasValue)
        {
            var suffixLength = item.To.Value;
            if (suffixLength <= 0)
            {
                return false;
            }

            start = Math.Max(0, totalLength - suffixLength);
            end = totalLength - 1;
            return true;
        }

        return false;
    }

    private static string BoundString(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static SignedManifestEnvelopeDto ToEnvelopeDto(SignedManifestEnvelope envelope) =>
        new(
            new SignedReleaseManifestDto(
                envelope.Manifest.ReleaseId,
                envelope.Manifest.ProductId,
                envelope.Manifest.ProductName,
                envelope.Manifest.Version,
                envelope.Manifest.InstallerType,
                envelope.Manifest.PackageSha256,
                envelope.Manifest.PackageSizeBytes,
                envelope.Manifest.DownloadRelativeUrl,
                envelope.Manifest.SilentArgs,
                envelope.Manifest.VerificationType,
                envelope.Manifest.VerificationTarget,
                envelope.Manifest.ExpectedVersion,
                envelope.Manifest.ProtectedProcesses,
                envelope.Manifest.RebootAllowed,
                envelope.Manifest.InstallProfile,
                envelope.Manifest.IssuedUtc,
                envelope.Manifest.ExpiresUtc,
                envelope.Manifest.KeyId,
                envelope.Manifest.PackageFileName,
                envelope.Manifest.AdditionalFiles?
                    .Select(f => new SignedManifestFileDto(f.FileName, f.PackageSha256, f.PackageSizeBytes, f.DownloadRelativeUrl))
                    .ToArray(),
                envelope.Manifest.Portable is { } portable
                    ? new SignedPortableInstallDto(portable.InstallDir, portable.LaunchExe, portable.ShortcutName)
                    : null),
            envelope.ManifestCanonicalJson,
            envelope.SignatureBase64,
            envelope.Algorithm,
            envelope.PublicKeyPem);

    private static DeploymentTargetDto ToTargetDto(DeploymentTarget target, string hostname) =>
        new(
            target.Id,
            target.JobId,
            target.DeviceId,
            hostname,
            target.State.ToString(),
            target.AttemptCount,
            target.LastReasonCode,
            target.LastMessage,
            target.DeferredUntilUtc,
            target.UpdatedUtc);

    private sealed class PackageContentResult : IResult
    {
        private readonly Stream _stream;
        private readonly int _statusCode;
        private readonly long _contentLength;
        private readonly string _etag;
        private readonly string? _contentRange;

        public PackageContentResult(
            Stream stream,
            int statusCode,
            long contentLength,
            string etag,
            string? contentRange)
        {
            _stream = stream;
            _statusCode = statusCode;
            _contentLength = contentLength;
            _etag = etag;
            _contentRange = contentRange;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            await using (_stream)
            {
                httpContext.Response.StatusCode = _statusCode;
                httpContext.Response.Headers.AcceptRanges = "bytes";
                httpContext.Response.Headers.ETag = _etag;
                if (!string.IsNullOrEmpty(_contentRange))
                {
                    httpContext.Response.Headers.ContentRange = _contentRange;
                }

                httpContext.Response.ContentType = "application/octet-stream";
                httpContext.Response.ContentLength = _contentLength;

                if (!HttpMethods.IsHead(httpContext.Request.Method))
                {
                    await _stream.CopyToAsync(httpContext.Response.Body, httpContext.RequestAborted);
                }
            }
        }
    }
}
