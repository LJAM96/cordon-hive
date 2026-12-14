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

namespace Hive.Server.Endpoints;

/// <summary>
/// Software Centre: the approved tools, where each stands on a PC, and the four things a user can do with one
/// (Install, Update, Reinstall, Uninstall). Administrators also see where a tool stands on every PC.
/// </summary>
public static class SoftwareCatalogueEndpoints
{
    public static class States
    {
        public const string NotInstalled = "NotInstalled";
        public const string UpdateAvailable = "UpdateAvailable";
        public const string UpToDate = "UpToDate";
        public const string Newer = "Newer";
        public const string PendingRestart = "PendingRestart";
        public const string Unknown = "Unknown";
    }

    public static RouteGroupBuilder MapSoftwareCatalogueEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/software/catalogue", GetCatalogue)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);
        api.MapPost("/software/catalogue/actions", StartAction)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);
        api.MapGet("/software/products/{id:guid}/machines", ListMachines)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);
        return api;
    }

    private static async Task<IResult> GetCatalogue(
        Guid? deviceId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        SoftwareUpdateRolloutService rolloutService,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("You don't have access to Software Centre.");
        }

        Device? device = null;
        if (deviceId is Guid id)
        {
            device = await deviceRepository.GetByIdAsync(id, cancellationToken);
            if (device is null)
            {
                return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
            }

            if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
            {
                return HiveApiEndpoints.ForbiddenProblem("You can only see software for your own workstation.");
            }
        }

        var inventory = device is null ? null : await softwareRepository.GetDeviceInventoryAsync(device.DeviceId, cancellationToken);
        var active = device is null
            ? []
            : await deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, cancellationToken);
        var history = device is null ? [] : await DeviceHistoryAsync(deploymentRepository, device.DeviceId, cancellationToken);
        var catalogMeta = (await centreRepository.ListCatalogMetadataAsync(cancellationToken)).ToDictionary(m => m.ProductId);
        var releaseMeta = (await centreRepository.ListReleaseMetadataAsync(cancellationToken)).ToDictionary(m => m.ReleaseId);

        var items = new List<SoftwareCatalogueItemDto>();
        foreach (var product in await softwareRepository.ListProductsAsync(cancellationToken))
        {
            var releases = await softwareRepository.ListReleasesAsync(product.ProductId, cancellationToken);
            var release = SoftwareUpdateRolloutService.CurrentApprovedOf(releases);
            if (release is null)
            {
                continue;
            }

            var releaseIds = releases.Select(r => r.ReleaseId).ToHashSet();
            var (state, installed) = Describe(device, product, release, inventory);
            var running = active.FirstOrDefault(a => releaseIds.Contains(a.Job.ReleaseId));
            (DeploymentJob Job, DeploymentTarget Target)? last = history.Any(h => releaseIds.Contains(h.Job.ReleaseId))
                ? history.First(h => releaseIds.Contains(h.Job.ReleaseId))
                : null;
            catalogMeta.TryGetValue(product.ProductId, out var meta);
            releaseMeta.TryGetValue(release.ReleaseId, out var relMeta);

            items.Add(new SoftwareCatalogueItemDto(
                product.ProductId,
                product.Name,
                product.Publisher,
                meta?.Description,
                release.ReleaseId,
                release.VersionRaw,
                release.ApprovedAtUtc ?? release.CreatedAtUtc,
                ReleaseNotes(release, relMeta),
                SoftwareUpdateRolloutService.IsInstallable(
                    await deploymentRepository.GetSignedManifestAsync(release.ReleaseId, cancellationToken)),
                (await rolloutService.GetPolicyAsync(product.ProductId, cancellationToken)).ToString(),
                installed,
                state,
                running is null ? null : ActionName(running.Job.Policy, installed),
                running?.Target.State.ToString(),
                running?.Target.LastMessage,
                running is null ? last?.Target.UpdatedUtc : null,
                running is null && last is { } done ? LastResult(done) : null));
        }

        return Results.Ok(new SoftwareCatalogueDto(
            device?.DeviceId,
            device?.Hostname,
            ScopeAuthorizationService.CanManageSoftwareCatalogue(actor),
            items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToArray()));
    }

    private static async Task<IResult> StartAction(
        SoftwareCatalogueActionRequest request,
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
            return HiveApiEndpoints.ForbiddenProblem("You can only change software on your own workstation.");
        }

        var product = await softwareRepository.GetProductByIdAsync(request.ProductId, cancellationToken);
        var releases = product is null ? [] : await softwareRepository.ListReleasesAsync(product.ProductId, cancellationToken);
        var release = SoftwareUpdateRolloutService.CurrentApprovedOf(releases);
        if (product is null || release is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Tool not found", "That tool isn't in the approved catalogue.");
        }

        var action = request.Action?.Trim() ?? string.Empty;
        var policy = action.ToLowerInvariant() switch
        {
            "install" or "update" => DeploymentPolicy.Mandatory,
            "reinstall" => DeploymentPolicy.Reinstall,
            "uninstall" => DeploymentPolicy.Uninstall,
            _ => (DeploymentPolicy?)null
        };
        if (policy is not DeploymentPolicy chosen)
        {
            return HiveApiEndpoints.ValidationProblem("Action must be Install, Update, Reinstall or Uninstall.");
        }

        var releaseIds = releases.Select(r => r.ReleaseId).ToHashSet();
        var active = await deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, cancellationToken);
        if (active.FirstOrDefault(a => releaseIds.Contains(a.Job.ReleaseId)) is { } running)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Already in progress",
                $"{ActionName(running.Job.Policy, null)} of {product.Name} is already in progress on {device.Hostname}.");
        }

        var inventory = await softwareRepository.GetDeviceInventoryAsync(device.DeviceId, cancellationToken);
        var (state, installed) = Describe(device, product, release, inventory);
        var isInstalled = state is States.UpToDate or States.UpdateAvailable or States.Newer or States.PendingRestart;
        var allowed = action.ToLowerInvariant() switch
        {
            "install" => state == States.NotInstalled,
            "update" => state == States.UpdateAvailable,
            _ => isInstalled
        };
        if (!allowed)
        {
            var why = state switch
            {
                States.Unknown => $"{device.Hostname} hasn't reported its installed software yet; try again in a few minutes.",
                States.NotInstalled => $"{product.Name} isn't installed on {device.Hostname}.",
                States.UpToDate => $"{product.Name} {installed} is already the approved version.",
                _ => $"{product.Name} is {installed} on {device.Hostname}; {action} doesn't apply."
            };
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, $"Can't {action.ToLowerInvariant()}", why);
        }

        var envelope = await deploymentRepository.GetSignedManifestAsync(release.ReleaseId, cancellationToken);
        if (chosen == DeploymentPolicy.Uninstall ? envelope is null : !SoftwareUpdateRolloutService.IsInstallable(envelope))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict, "Not ready", $"{product.Name} {release.VersionRaw} has no signed installer in Hive yet.");
        }

        var target = await rolloutService.QueueSoftwareCentreActionAsync(
            device, product, release, chosen, actor.UserSid, actor.DisplayName, cancellationToken);
        var name = ActionName(chosen, installed);
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "SoftwareCentreActionStarted",
                "DeploymentTarget",
                target.Id.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                timeProvider.GetUtcNow(),
                JsonSerializer.Serialize(new
                {
                    action = name,
                    deviceId = device.DeviceId,
                    hostname = device.Hostname,
                    productId = product.ProductId,
                    product = product.Name,
                    installedVersion = installed,
                    version = release.VersionRaw
                })),
            cancellationToken);

        var message = chosen switch
        {
            DeploymentPolicy.Uninstall => $"{product.Name} will be removed in the background. Close {product.Name} so it can finish.",
            DeploymentPolicy.Reinstall => $"{product.Name} {release.VersionRaw} will be removed and installed again in the background. Close {product.Name} so it can finish.",
            _ => $"{product.Name} {release.VersionRaw} will download and install in the background. Close {product.Name} so it can finish; you can keep working meanwhile."
        };
        return Results.Ok(new SoftwareCatalogueActionResponse(target.Id, name, message));
    }

    private static async Task<IResult> ListMachines(
        Guid id,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IDeploymentRepository deploymentRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewAllWorkstations(actor) && !ScopeAuthorizationService.CanManageSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only administrators can see every PC.");
        }

        var product = await softwareRepository.GetProductByIdAsync(id, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Tool not found", "That tool was not found.");
        }

        var releases = await softwareRepository.ListReleasesAsync(product.ProductId, cancellationToken);
        var release = SoftwareUpdateRolloutService.CurrentApprovedOf(releases);
        var releaseIds = releases.Select(r => r.ReleaseId).ToHashSet();
        var jobs = (await deploymentRepository.ListJobsAsync(allSites: true, cancellationToken: cancellationToken))
            .Where(j => releaseIds.Contains(j.Job.ReleaseId))
            .ToArray();

        var devices = await deviceRepository.ListAsync(
            allowedSiteIds: actor.AllowedSiteIds, allSites: actor.AllSitesAccess, cancellationToken: cancellationToken);
        var rows = new List<SoftwareProductMachineDto>();
        foreach (var device in devices.Where(d => d.EnrollmentState == EnrollmentState.Active))
        {
            var inventory = await softwareRepository.GetDeviceInventoryAsync(device.DeviceId, cancellationToken);
            var (state, installed) = release is null ? (States.Unknown, null) : Describe(device, product, release, inventory);
            var targets = jobs
                .SelectMany(j => j.Targets.Where(t => t.DeviceId == device.DeviceId).Select(t => (j.Job, Target: t)))
                .OrderByDescending(x => x.Target.UpdatedUtc)
                .ToArray();
            var running = targets.FirstOrDefault(x => !IsFinished(x.Target.State));
            // When Hive last put the tool on this PC (cleared by a later uninstall).
            var lastDone = targets.FirstOrDefault(x => x.Target.State is DeploymentState.Verified or DeploymentState.PendingReboot);
            var installedAt = lastDone.Job is not null && lastDone.Job.Policy != DeploymentPolicy.Uninstall && installed is not null
                ? lastDone.Target.UpdatedUtc
                : (DateTimeOffset?)null;

            rows.Add(new SoftwareProductMachineDto(
                device.DeviceId,
                device.Hostname,
                installed,
                state,
                installedAt,
                inventory?.CapturedAtUtc,
                running.Job is null ? null : ActionName(running.Job.Policy, installed),
                running.Job is null ? null : running.Target.State.ToString()));
        }

        return Results.Ok(rows.OrderBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <summary>Where the approved release stands on the PC, and the installed version(s) Hive saw.</summary>
    internal static (string State, string? Installed) Describe(
        Device? device,
        SoftwareProduct product,
        SoftwareRelease release,
        DeviceInventoryRecord? inventory)
    {
        if (device is null || inventory is null)
        {
            return (States.Unknown, null);
        }

        var matching = inventory.Items.Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product)).ToArray();
        var installed = matching
            .Select(i => i.ObservedVersionRaw)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var evaluation = SoftwareComplianceEvaluator.Evaluate(
            device.DeviceId, product, release, matching, inventory.IsComplete, [], DateTimeOffset.UtcNow);
        var state = evaluation.Status switch
        {
            ComplianceStatus.Compliant => States.UpToDate,
            ComplianceStatus.UpdateRequired => States.UpdateAvailable,
            ComplianceStatus.AheadUnapproved => States.Newer,
            ComplianceStatus.NotInstalled => States.NotInstalled,
            ComplianceStatus.PendingReboot => States.PendingRestart,
            _ => matching.Length == 0 && inventory.IsComplete ? States.NotInstalled : States.Unknown
        };
        return (state, installed.Length > 0 ? string.Join(", ", installed) : null);
    }

    private static string ActionName(DeploymentPolicy policy, string? installed) => policy switch
    {
        DeploymentPolicy.Uninstall => "Uninstall",
        DeploymentPolicy.Reinstall => "Reinstall",
        DeploymentPolicy.Rollback => "Rollback",
        _ => installed is null ? "Install" : "Update"
    };

    private static string LastResult((DeploymentJob Job, DeploymentTarget Target) last)
    {
        var name = last.Job.Policy switch
        {
            DeploymentPolicy.Uninstall => "Uninstall",
            DeploymentPolicy.Reinstall => "Reinstall",
            DeploymentPolicy.Rollback => "Rollback",
            _ => "Install"
        };
        return last.Target.State switch
        {
            DeploymentState.Failed => $"{name} failed: {last.Target.LastMessage ?? last.Target.LastReasonCode}",
            DeploymentState.Cancelled => $"{name} cancelled",
            _ => $"{name} finished"
        };
    }

    private static bool IsFinished(DeploymentState state) =>
        state is DeploymentState.Verified or DeploymentState.Failed or DeploymentState.Cancelled;

    /// <summary>This PC's finished Hive actions, newest first (for "last result").</summary>
    private static async Task<IReadOnlyList<(DeploymentJob Job, DeploymentTarget Target)>> DeviceHistoryAsync(
        IDeploymentRepository deploymentRepository,
        Guid deviceId,
        CancellationToken ct) =>
        (await deploymentRepository.ListJobsAsync(allSites: true, cancellationToken: ct))
        .SelectMany(j => j.Targets.Where(t => t.DeviceId == deviceId && IsFinished(t.State)).Select(t => (j.Job, Target: t)))
        .OrderByDescending(x => x.Target.UpdatedUtc)
        .ToArray();

    /// <summary>Release notes written for the release, else the note given when it was published.</summary>
    private static string? ReleaseNotes(SoftwareRelease release, SoftwareReleaseMetadata? metadata)
    {
        if (!string.IsNullOrWhiteSpace(metadata?.ReleaseNotesPlain))
        {
            return metadata.ReleaseNotesPlain.Trim();
        }

        var note = release.ValidationReference?.Trim();
        return string.IsNullOrEmpty(note) || note.StartsWith("Published from ", StringComparison.Ordinal) ? null : note;
    }
}
