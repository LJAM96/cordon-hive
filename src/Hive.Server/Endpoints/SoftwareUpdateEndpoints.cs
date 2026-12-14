using System.Text.Json;
using System.Text.RegularExpressions;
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

namespace Hive.Server.Endpoints;

/// <summary>
/// Publishing tool updates (one step for Administrators; submit-for-approval for everyone else) and letting the
/// user of a lab PC see and start the updates approved for it.
/// </summary>
public static partial class SoftwareUpdateEndpoints
{
    private const int MaxVersionLength = 128;
    private const int MaxNotesLength = 256;
    private const int MaxSideFiles = 64;
    private const int ManifestValidDays = 90;

    [GeneratedRegex(@"^[A-Za-z0-9 _.()+\-]{1,124}\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProgramNameRegex();

    public static RouteGroupBuilder MapSoftwareUpdateEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/software/products/{id:guid}/publish", PublishUpdate)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software/releases/{id:guid}/release", ReleaseUpdate)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software/products/{id:guid}/rollback", RollBack)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/software/updates", ListAvailableUpdates)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software/updates/start", StartUpdate)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> PublishUpdate(
        Guid id,
        PublishSoftwareUpdateRequest request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        IDeploymentRepository deploymentRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        SoftwareReleasePublisher publisher,
        SoftwareUpdateRolloutService rolloutService,
        IAuditRepository auditRepository,
        SoftwareLibraryService library,
        IUserAccountRepository userAccountRepository,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanSubmitSoftwareUpdate(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("You can't put forward tool updates.");
        }

        var product = await softwareRepository.GetProductByIdAsync(id, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Software product not found", $"Software product '{id}' was not found.");
        }

        var version = request.Version?.Trim() ?? string.Empty;
        if (version.Length is 0 or > MaxVersionLength)
        {
            return HiveApiEndpoints.ValidationProblem("Enter the version number of the update.");
        }

        var existingReleases = await softwareRepository.ListReleasesAsync(product.ProductId, cancellationToken);
        if (existingReleases.Any(r => r.ApprovalState != ReleaseApprovalState.Withdrawn &&
                                      string.Equals(r.VersionRaw, version, StringComparison.OrdinalIgnoreCase)))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Version already published",
                $"{product.Name} {version} has already been published. Withdraw it first to publish it again.");
        }

        if (!SoftwareInstallerFamilies.TryNormalize(request.InstallerFamily, out var family))
        {
            return HiveApiEndpoints.ValidationProblem(
                $"InstallerFamily must be one of: {string.Join(", ", SoftwareInstallerFamilies.All)}.");
        }

        PortableInstallSpec? portable = null;
        if (family == SoftwareInstallerFamilies.Portable)
        {
            if (request.Portable is not { } p)
            {
                return HiveApiEndpoints.ValidationProblem("A portable tool needs an install folder, the program to start and a shortcut name.");
            }

            if (PortableInstallSpec.Validate(p.InstallDir, p.LaunchExe, p.ShortcutName) is { } portableProblem)
            {
                return HiveApiEndpoints.ValidationProblem(portableProblem);
            }

            if (!string.IsNullOrWhiteSpace(request.SilentArgs) || request.AdditionalPackageIds is { Count: > 0 })
            {
                return HiveApiEndpoints.ValidationProblem("A portable tool is a single .zip of the folder, with no installer arguments.");
            }

            portable = PortableInstallSpec.Normalize(p.InstallDir, p.LaunchExe, p.ShortcutName);
        }

        var silentArgs = string.IsNullOrWhiteSpace(request.SilentArgs)
            ? SoftwareInstallerFamilies.DefaultSilentArgs(family)
            : string.Join(' ', request.SilentArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!SoftwareInstallerFamilies.AreSafeArguments(silentArgs))
        {
            return HiveApiEndpoints.ValidationProblem(
                "Installer arguments may only contain letters, digits and / - _ = . : + , (no paths or quotes).");
        }

        var main = await deploymentRepository.GetPackageByIdAsync(request.MainPackageId, cancellationToken);
        if (main is null)
        {
            return HiveApiEndpoints.ValidationProblem("The installer has not been uploaded.");
        }

        var expectedExtension = family switch
        {
            SoftwareInstallerFamilies.Msi => ".msi",
            SoftwareInstallerFamilies.Portable => ".zip",
            _ => ".exe"
        };
        if (!main.FileName.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.ValidationProblem(
                $"A {family} installer must be a {expectedExtension} file; '{main.FileName}' is not.");
        }

        var sideIds = (request.AdditionalPackageIds ?? Array.Empty<Guid>())
            .Where(p => p != Guid.Empty && p != main.Id)
            .Distinct()
            .ToArray();
        if (sideIds.Length > MaxSideFiles)
        {
            return HiveApiEndpoints.ValidationProblem($"An update can include at most {MaxSideFiles} side files.");
        }

        var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { main.FileName };
        foreach (var sideId in sideIds)
        {
            var side = await deploymentRepository.GetPackageByIdAsync(sideId, cancellationToken);
            if (side is null)
            {
                return HiveApiEndpoints.ValidationProblem($"Side file '{sideId}' has not been uploaded.");
            }

            if (!fileNames.Add(side.FileName))
            {
                return HiveApiEndpoints.ValidationProblem($"Two files are both called '{side.FileName}'.");
            }
        }

        var protectedProcesses = new List<string>();
        foreach (var raw in request.ProtectedProcesses ?? Array.Empty<string>())
        {
            var name = raw?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                continue;
            }

            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name += ".exe";
            }

            if (!ProgramNameRegex().IsMatch(name))
            {
                return HiveApiEndpoints.ValidationProblem($"'{raw}' is not a program file name (for example Tool.exe).");
            }

            if (!protectedProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                protectedProcesses.Add(name);
            }
        }

        // A portable tool can't be replaced while its program is open.
        if (portable is not null && !protectedProcesses.Contains(portable.LaunchExe, StringComparer.OrdinalIgnoreCase))
        {
            protectedProcesses.Insert(0, portable.LaunchExe);
        }

        SoftwareUpdatePolicy? policy = null;
        if (!string.IsNullOrWhiteSpace(request.UpdatePolicy))
        {
            if (!SoftwareUpdatePolicies.TryParse(request.UpdatePolicy, out var parsed))
            {
                return HiveApiEndpoints.ValidationProblem("UpdatePolicy must be NotifyOnly or ForceUpdate.");
            }

            policy = parsed;
        }

        // The policy changes how the tool updates on every PC straight away, so only the catalogue's admins set it.
        if (policy is not null && !ScopeAuthorizationService.CanManageSoftwareCatalogue(actor))
        {
            policy = null;
        }

        var nowUtc = timeProvider.GetUtcNow();
        var notes = string.IsNullOrWhiteSpace(request.Notes) ? $"Published from {main.FileName}" : request.Notes.Trim();
        var release = new SoftwareRelease(
            Guid.NewGuid(),
            product.ProductId,
            version,
            product.VersionScheme,
            ReleaseApprovalState.Draft,
            notes.Length <= MaxNotesLength ? notes : notes[..MaxNotesLength],
            main.Sha256.ToLowerInvariant(),
            null,
            actor.UserSid,
            null,
            nowUtc,
            null,
            null,
            null);
        await softwareRepository.CreateReleaseAsync(release, cancellationToken);
        await policyRepository.UpsertInstallOptionsAsync(
            new SoftwareReleaseInstallOptions(release.ReleaseId, family, silentArgs, sideIds, protectedProcesses, nowUtc, portable),
            cancellationToken);
        if (policy is SoftwareUpdatePolicy chosen)
        {
            await policyRepository.UpsertPolicyAsync(
                new SoftwareUpdatePolicySetting(product.ProductId, chosen, actor.UserSid, nowUtc), cancellationToken);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SoftwareUpdateSubmitted",
                "SoftwareRelease",
                release.ReleaseId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    productId = product.ProductId,
                    product = product.Name,
                    version,
                    installer = main.FileName,
                    family,
                    silentArgs,
                    sideFiles = sideIds.Length,
                    protectedProcesses,
                    policy = policy?.ToString()
                })),
            cancellationToken);

        if (!ScopeAuthorizationService.CanApproveSoftwareRelease(actor, release.CreatedBySid))
        {
            // Waiting for approval: its installer files go to the tool's "pending" folder until it is released, and
            // the people who can approve it are told.
            await library.OrganizeAsync(product.ProductId, cancellationToken);
            var approvers = (await userAccountRepository.ListAsync(cancellationToken))
                .Where(u => u.IsActive &&
                            u.Roles.Overlaps([HiveRole.Administrator, HiveRole.SoftwareApprover]) &&
                            !string.Equals(u.SubjectId, actor.UserSid, StringComparison.OrdinalIgnoreCase))
                .Select(u => $"user:{u.SubjectId}")
                .ToArray();
            try
            {
                await rolloutService.NotifyApproversAsync(
                    product, release, string.IsNullOrWhiteSpace(actor.DisplayName) ? "Someone" : actor.DisplayName.Trim(),
                    approvers, actor.UserSid, nowUtc, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggerFactory.CreateLogger("SoftwareSubmissions").LogWarning(ex, "Couldn't notify approvers of {Product} {Version}.", product.Name, version);
            }

            return Results.Ok(new PublishSoftwareUpdateResponse(
                SoftwareEndpoints.ToReleaseDto(release),
                Released: false,
                QueuedDeviceCount: 0,
                NotifiedDeviceCount: 0,
                $"{product.Name} {version} was submitted. An administrator must approve it before it reaches lab PCs."));
        }

        return await ReleaseAsync(
            release, product, actor, context, softwareRepository, publisher, rolloutService, auditRepository,
            loggerFactory, timeProvider, cancellationToken);
    }

    /// <summary>Approves (if still a draft), signs and rolls out an update someone else submitted.</summary>
    private static async Task<IResult> ReleaseUpdate(
        Guid id,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        SoftwareReleasePublisher publisher,
        SoftwareUpdateRolloutService rolloutService,
        IAuditRepository auditRepository,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var release = await softwareRepository.GetReleaseByIdAsync(id, cancellationToken);
        if (release is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Software release not found", $"Software release '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveSoftwareRelease(actor, release.CreatedBySid))
        {
            return HiveApiEndpoints.ForbiddenProblem(
                "Only an Administrator, or a Software Approver who didn't submit it, can release this update.");
        }

        if (release.ApprovalState == ReleaseApprovalState.Withdrawn)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Release withdrawn", "Withdrawn releases cannot be released.");
        }

        var product = await softwareRepository.GetProductByIdAsync(release.ProductId, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Software product not found", $"Software product '{release.ProductId}' was not found.");
        }

        return await ReleaseAsync(
            release, product, actor, context, softwareRepository, publisher, rolloutService, auditRepository,
            loggerFactory, timeProvider, cancellationToken);
    }

    private static async Task<IResult> RollBack(
        Guid id,
        RollbackSoftwareRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        IDeploymentRepository deploymentRepository,
        SoftwareReleasePublisher publisher,
        SoftwareUpdateRolloutService rolloutService,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareApprover))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only an Administrator or Software Approver can roll a tool back.");
        }

        if (request is null || request.ReleaseId == Guid.Empty || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Choose the version to roll back to and say why.");
        }

        var reason = request.Reason.Trim();
        if (reason.Length > 500)
        {
            return HiveApiEndpoints.ValidationProblem("Keep the reason under 500 characters.");
        }

        var product = await softwareRepository.GetProductByIdAsync(id, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Software product not found", $"Software product '{id}' was not found.");
        }

        var releases = await softwareRepository.ListReleasesAsync(product.ProductId, cancellationToken);
        var current = SoftwareUpdateRolloutService.CurrentApprovedOf(releases);
        var target = releases.FirstOrDefault(r => r.ReleaseId == request.ReleaseId);
        if (target is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Version not found", $"{product.Name} has no version with id '{request.ReleaseId}'.");
        }

        if (current is null || target.ReleaseId == current.ReleaseId)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Nothing to roll back", $"{target.VersionRaw} is already the current version of {product.Name}.");
        }

        if (target.ApprovalState == ReleaseApprovalState.Draft ||
            SoftwareVersionComparer.Compare(target.VersionRaw, current.VersionRaw, product.VersionScheme) != VersionComparisonOutcome.Older)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Not an earlier version",
                $"You can only roll back to an earlier released version than {current.VersionRaw}.");
        }

        if (await deploymentRepository.GetSignedManifestAsync(target.ReleaseId, cancellationToken) is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "No installer for that version",
                $"{product.Name} {target.VersionRaw} has no installer package in Hive, so PCs can't be rolled back to it.");
        }

        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        // Re-sign so the older manifest is fresh (signatures expire after ManifestValidDays).
        await publisher.SignAsync(
            target, product, null, rebootAllowed: false, ManifestValidDays, actor.UserSid, correlationId, cancellationToken);

        var result = await rolloutService.RollBackAsync(product, current, target, reason, actor.UserSid, correlationId, cancellationToken);
        if (result is not { } done)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Release state conflict", "The versions changed at the same time; try again.");
        }

        return Results.Ok(new RollbackSoftwareResponse(
            SoftwareEndpoints.ToReleaseDto(done.Reinstated),
            SoftwareEndpoints.ToReleaseDto(done.Withdrawn),
            done.Rollout.Queued,
            $"{product.Name} is rolled back to {target.VersionRaw}. {done.Rollout.Queued} lab PC(s) with {current.VersionRaw} will be returned to {target.VersionRaw} once {product.Name} is closed there."));
    }

    private static async Task<IResult> ReleaseAsync(
        SoftwareRelease release,
        SoftwareProduct product,
        ActorIdentity actor,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        SoftwareReleasePublisher publisher,
        SoftwareUpdateRolloutService rolloutService,
        IAuditRepository auditRepository,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);
        var nowUtc = timeProvider.GetUtcNow();
        if (release.ApprovalState == ReleaseApprovalState.Draft)
        {
            var approved = await softwareRepository.ApproveReleaseAsync(release.ReleaseId, actor.UserSid, nowUtc, cancellationToken);
            if (approved is null)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict, "Release state conflict", "The release changed at the same time; try again.");
            }

            release = approved;
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    actor.UserSid,
                    "SoftwareReleaseApproved",
                    "SoftwareRelease",
                    release.ReleaseId.ToString("D"),
                    "Success",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        productId = release.ProductId,
                        versionRaw = release.VersionRaw,
                        selfApproved = string.Equals(release.CreatedBySid, actor.UserSid, StringComparison.OrdinalIgnoreCase)
                    })),
                cancellationToken);
        }

        await publisher.SignAsync(
            release, product, null, rebootAllowed: false, ManifestValidDays, actor.UserSid, correlationId, cancellationToken);

        var rollout = await SoftwareEndpoints.ApplyUpdatePoliciesSafelyAsync(
            () => rolloutService.ApplyForProductAsync(product.ProductId, actor.UserSid, correlationId, cancellationToken),
            loggerFactory);

        var policy = await rolloutService.GetPolicyAsync(product.ProductId, cancellationToken);
        var outcome = policy == SoftwareUpdatePolicy.ForceUpdate
            ? $"{rollout.Queued} lab PC(s) will update automatically once {product.Name} is closed."
            : $"Users of {rollout.Notified} lab PC(s) with an older version were notified.";
        return Results.Ok(new PublishSoftwareUpdateResponse(
            SoftwareEndpoints.ToReleaseDto(release),
            Released: true,
            rollout.Queued,
            rollout.Notified,
            $"{product.Name} {release.VersionRaw} is released. {outcome}"));
    }

    private static async Task<IResult> ListAvailableUpdates(
        Guid deviceId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IDeploymentRepository deploymentRepository,
        SoftwareUpdateRolloutService rolloutService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{deviceId}' was not found.");
        }

        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("You can only see updates for your own workstation.");
        }

        var inventory = await softwareRepository.GetDeviceInventoryAsync(device.DeviceId, cancellationToken);
        var exemptions = await softwareRepository.ListExemptionsAsync(deviceId: device.DeviceId, cancellationToken: cancellationToken);
        var active = await deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();

        var results = new List<AvailableSoftwareUpdateDto>();
        foreach (var product in await softwareRepository.ListProductsAsync(cancellationToken))
        {
            var dto = await DescribeAsync(
                product, device, inventory, exemptions, active, deploymentRepository, rolloutService, nowUtc, cancellationToken);
            if (dto is not null)
            {
                results.Add(dto);
            }
        }

        return Results.Ok(results.OrderBy(r => r.ProductName, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static async Task<IResult> StartUpdate(
        StartSoftwareUpdateRequest request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IDeploymentRepository deploymentRepository,
        SoftwareUpdateRolloutService rolloutService,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var device = await deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", "The workstation was not found or is not active.");
        }

        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("You can only update tools on your own workstation.");
        }

        var release = await softwareRepository.GetReleaseByIdAsync(request.ReleaseId, cancellationToken);
        var product = release is null ? null : await softwareRepository.GetProductByIdAsync(release.ProductId, cancellationToken);
        if (release is null || product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Update not found", "That update was not found.");
        }

        var current = await rolloutService.GetCurrentReleaseAsync(product.ProductId, cancellationToken);
        if (current?.ReleaseId != release.ReleaseId)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict, "Not the current version", $"{product.Name} {release.VersionRaw} is no longer the approved version.");
        }

        var envelope = await deploymentRepository.GetSignedManifestAsync(release.ReleaseId, cancellationToken);
        if (!SoftwareUpdateRolloutService.IsInstallable(envelope))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict, "Update not ready", $"{product.Name} {release.VersionRaw} has no signed installer yet.");
        }

        var inventory = await softwareRepository.GetDeviceInventoryAsync(device.DeviceId, cancellationToken);
        var exemptions = await softwareRepository.ListExemptionsAsync(deviceId: device.DeviceId, cancellationToken: cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();
        var active = await deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, cancellationToken);
        if (!active.Any(a => a.Job.ReleaseId == release.ReleaseId))
        {
            if (inventory is null ||
                !SoftwareUpdatePolicies.NeedsUpdate(
                    device.DeviceId, product, release, inventory.Items, inventory.IsComplete, exemptions, nowUtc))
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict, "Already up to date", $"This PC doesn't need the {product.Name} update.");
            }

            var target = await rolloutService.StartForDeviceAsync(
                device, product, release, actor.UserSid, actor.DisplayName, cancellationToken);
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    actor.UserSid,
                    "SoftwareUpdateStartedByUser",
                    "DeploymentTarget",
                    target.Id.ToString("D"),
                    "Success",
                    null,
                    CorrelationIdMiddleware.GetCorrelationId(context),
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        deviceId = device.DeviceId,
                        hostname = device.Hostname,
                        productId = product.ProductId,
                        product = product.Name,
                        version = release.VersionRaw
                    })),
                cancellationToken);
            active = await deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, cancellationToken);
        }

        var dto = await DescribeAsync(
            product, device, inventory, exemptions, active, deploymentRepository, rolloutService, nowUtc, cancellationToken);
        return dto is null
            ? HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Update not available", "The update is no longer available.")
            : Results.Ok(dto);
    }

    /// <summary>The product's approved update for the device, or null if it has none (or it is up to date).</summary>
    private static async Task<AvailableSoftwareUpdateDto?> DescribeAsync(
        SoftwareProduct product,
        Device device,
        DeviceInventoryRecord? inventory,
        IReadOnlyList<SoftwareExemption> exemptions,
        IReadOnlyList<ActiveDeviceDeployment> active,
        IDeploymentRepository deploymentRepository,
        SoftwareUpdateRolloutService rolloutService,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var release = await rolloutService.GetCurrentReleaseAsync(product.ProductId, cancellationToken);
        if (release is null)
        {
            return null;
        }

        var activeTarget = active.FirstOrDefault(a => a.Job.ReleaseId == release.ReleaseId)?.Target;
        var needsUpdate = inventory is not null &&
                          SoftwareUpdatePolicies.NeedsUpdate(
                              device.DeviceId, product, release, inventory.Items, inventory.IsComplete, exemptions, nowUtc);
        if (activeTarget is null &&
            (!needsUpdate ||
             !SoftwareUpdateRolloutService.IsInstallable(
                 await deploymentRepository.GetSignedManifestAsync(release.ReleaseId, cancellationToken))))
        {
            return null;
        }

        var installed = inventory?.Items
            .Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product))
            .Select(i => i.ObservedVersionRaw)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var policy = await rolloutService.GetPolicyAsync(product.ProductId, cancellationToken);
        return new AvailableSoftwareUpdateDto(
            product.ProductId,
            product.Name,
            installed is { Length: > 0 } ? string.Join(", ", installed) : null,
            release.ReleaseId,
            release.VersionRaw,
            policy.ToString(),
            activeTarget?.State.ToString() ?? "Available",
            activeTarget?.LastMessage,
            activeTarget?.Id,
            activeTarget?.DeferredUntilUtc);
    }
}
