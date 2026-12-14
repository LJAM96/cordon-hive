using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Deployments;
using Hive.Domain.Devices;
using Hive.Domain.Software;
using Hive.Infrastructure.Repositories;
using Hive.Notifications;
using Hive.Server.Endpoints;

namespace Hive.Server.Services;

public sealed record SoftwareUpdateRolloutResult(int Queued, int Notified)
{
    public static SoftwareUpdateRolloutResult None { get; } = new(0, 0);
}

/// <summary>
/// Applies each tool's update policy when a newer release is approved and signed: PCs running an older version are
/// either queued for an automatic install (<see cref="SoftwareUpdatePolicy.ForceUpdate"/>) or their users are told
/// to update from Software Centre (<see cref="SoftwareUpdatePolicy.NotifyOnly"/>). Each PC is handled at most once
/// per release, so a failed forced install is left for an administrator rather than retried in a loop.
/// </summary>
public sealed class SoftwareUpdateRolloutService
{
    private readonly ISoftwareRepository _softwareRepository;
    private readonly ISoftwareUpdatePolicyRepository _policyRepository;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IDeploymentRepository _deploymentRepository;
    private readonly INotificationRepository _notificationRepository;
    private readonly IOutboxRepository _outboxRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SoftwareUpdateRolloutService> _logger;
    private readonly SoftwareLibraryService? _library;

    public SoftwareUpdateRolloutService(
        ISoftwareRepository softwareRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        IDeviceRepository deviceRepository,
        IDeploymentRepository deploymentRepository,
        INotificationRepository notificationRepository,
        IOutboxRepository outboxRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        ILogger<SoftwareUpdateRolloutService> logger,
        SoftwareLibraryService? library = null)
    {
        _library = library;
        _softwareRepository = softwareRepository;
        _policyRepository = policyRepository;
        _deviceRepository = deviceRepository;
        _deploymentRepository = deploymentRepository;
        _notificationRepository = notificationRepository;
        _outboxRepository = outboxRepository;
        _auditRepository = auditRepository;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<SoftwareUpdatePolicy> GetPolicyAsync(Guid productId, CancellationToken ct = default) =>
        (await _policyRepository.GetPolicyAsync(productId, ct))?.Policy ?? SoftwareUpdatePolicies.Default;

    /// <summary>Applies the product's policy for its current approved release across every active PC.</summary>
    public async Task<SoftwareUpdateRolloutResult> ApplyForProductAsync(
        Guid productId,
        string actorSid,
        string correlationId,
        CancellationToken ct = default)
    {
        var product = await _softwareRepository.GetProductByIdAsync(productId, ct);
        if (product is null)
        {
            return SoftwareUpdateRolloutResult.None;
        }

        // A release was published, approved, withdrawn or rolled back: file its packages as current or archived.
        if (_library is not null)
        {
            await _library.OrganizeAsync(productId, ct);
        }

        var release = await GetCurrentApprovedReleaseAsync(productId, ct);
        if (release is null)
        {
            return SoftwareUpdateRolloutResult.None;
        }

        var devices = await _deviceRepository.ListAsync(allSites: true, cancellationToken: ct);
        return await ApplyAsync(product, release, devices, actorSid, correlationId, ct);
    }

    /// <summary>Applies every tool's policy to one PC (after it reports fresh inventory).</summary>
    public async Task<SoftwareUpdateRolloutResult> ApplyForDeviceAsync(
        Guid deviceId,
        string correlationId,
        CancellationToken ct = default)
    {
        var device = await _deviceRepository.GetByIdAsync(deviceId, ct);
        if (device is null)
        {
            return SoftwareUpdateRolloutResult.None;
        }

        var products = await _softwareRepository.ListProductsAsync(ct);
        var releases = await _softwareRepository.ListReleasesAsync(cancellationToken: ct);
        var queued = 0;
        var notified = 0;
        foreach (var product in products)
        {
            var release = CurrentApproved(releases.Where(r => r.ProductId == product.ProductId));
            if (release is null)
            {
                continue;
            }

            var result = await ApplyAsync(product, release, [device], "system", correlationId, ct);
            queued += result.Queued;
            notified += result.Notified;
        }

        return new SoftwareUpdateRolloutResult(queued, notified);
    }

    private async Task<SoftwareUpdateRolloutResult> ApplyAsync(
        SoftwareProduct product,
        SoftwareRelease release,
        IReadOnlyList<Device> devices,
        string actorSid,
        string correlationId,
        CancellationToken ct)
    {
        var policy = await GetPolicyAsync(product.ProductId, ct);
        var envelope = await _deploymentRepository.GetSignedManifestAsync(release.ReleaseId, ct);
        var installable = envelope is not null && HasInstallablePackage(envelope.Manifest);
        if (policy == SoftwareUpdatePolicy.ForceUpdate && !installable)
        {
            // Nothing the agent could install yet; signing the release re-runs the rollout.
            return SoftwareUpdateRolloutResult.None;
        }

        // Versions an administrator rolled back from: PCs still on one get the approved (older) release put back.
        var withdrawn = (await _softwareRepository.ListReleasesAsync(product.ProductId, ct))
            .Where(r => r.ApprovalState == ReleaseApprovalState.Withdrawn)
            .ToArray();

        var nowUtc = _timeProvider.GetUtcNow();
        var exemptions = await _softwareRepository.ListExemptionsAsync(cancellationToken: ct);
        var queuedDevices = new List<Guid>();
        var notifyDevices = new List<Device>();

        foreach (var device in devices.Where(d => d.EnrollmentState == EnrollmentState.Active))
        {
            var inventory = await _softwareRepository.GetDeviceInventoryAsync(device.DeviceId, ct);
            if (inventory is null)
            {
                continue;
            }

            var rollback = installable &&
                           withdrawn.Length > 0 &&
                           SoftwareUpdatePolicies.NeedsRollback(
                               device.DeviceId, product, release, withdrawn, inventory.Items, inventory.IsComplete, exemptions, nowUtc);
            if (!rollback &&
                !SoftwareUpdatePolicies.NeedsUpdate(
                    device.DeviceId, product, release, inventory.Items, inventory.IsComplete, exemptions, nowUtc))
            {
                // Updated (by Hive or by hand) or no longer applies: "available" and "updating" notices go away.
                if (inventory.IsComplete)
                {
                    await ClearOutstandingAsync(product.ProductId, device.DeviceId, nowUtc, ct);
                }

                continue;
            }

            var active = await _deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, ct);
            if (active.Any(a => a.Job.ReleaseId == release.ReleaseId))
            {
                // Already on its way (e.g. requested from Software Centre).
                continue;
            }

            // A rollback is an administrator's fix for a bad version: it is always applied (still waiting for the
            // tool to be closed), whatever the tool's update policy.
            var queue = rollback || policy == SoftwareUpdatePolicy.ForceUpdate;
            var action = queue ? SoftwareUpdateActions.Queued : SoftwareUpdateActions.Notified;
            if (!await _policyRepository.TryRecordActionAsync(release.ReleaseId, device.DeviceId, action, nowUtc, ct))
            {
                continue;
            }

            if (rollback)
            {
                await QueueInstallAsync(
                    device, product, release, actorSid, "rollback",
                    $"{product.Name} is being rolled back to {release.VersionRaw}.", nowUtc, ct, DeploymentPolicy.Rollback);
                queuedDevices.Add(device.DeviceId);
            }
            else if (policy == SoftwareUpdatePolicy.ForceUpdate)
            {
                await QueueInstallAsync(
                    device, product, release, actorSid, "force_update_policy",
                    $"{product.Name} is set to update automatically.", nowUtc, ct);
                queuedDevices.Add(device.DeviceId);
            }
            else
            {
                notifyDevices.Add(device);
            }
        }

        if (notifyDevices.Count > 0)
        {
            await NotifyAsync(product, release, notifyDevices, actorSid, nowUtc, ct);
        }

        if (queuedDevices.Count > 0 || notifyDevices.Count > 0)
        {
            _logger.LogInformation(
                "Update policy {Policy} for {Product} {Version}: {Queued} PC(s) queued, {Notified} PC(s) notified.",
                policy, product.Name, release.VersionRaw, queuedDevices.Count, notifyDevices.Count);

            await _auditRepository.AppendAsync(
                AuditEvent.Create(
                    actorSid == "system" ? "System" : "User",
                    actorSid,
                    "SoftwareUpdatePolicyApplied",
                    "SoftwareRelease",
                    release.ReleaseId.ToString("D"),
                    "Success",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        productId = product.ProductId,
                        product = product.Name,
                        version = release.VersionRaw,
                        policy = policy.ToString(),
                        queuedDeviceIds = queuedDevices,
                        notifiedDeviceIds = notifyDevices.Select(d => d.DeviceId).ToArray()
                    })),
                ct);
        }

        return new SoftwareUpdateRolloutResult(queuedDevices.Count, notifyDevices.Count);
    }

    /// <summary>
    /// Rolls a tool back from <paramref name="current"/> to the earlier <paramref name="target"/>: withdraws the current
    /// release (archived, kept), makes the target the approved one again, stops installs of the withdrawn version that
    /// haven't started, and queues the older version for every PC that has the withdrawn one.
    /// </summary>
    public async Task<(SoftwareRelease Reinstated, SoftwareRelease Withdrawn, SoftwareUpdateRolloutResult Rollout)?> RollBackAsync(
        SoftwareProduct product,
        SoftwareRelease current,
        SoftwareRelease target,
        string reason,
        string actorSid,
        string correlationId,
        CancellationToken ct = default)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        var withdrawn = await _softwareRepository.WithdrawReleaseAsync(
            current.ReleaseId, $"Rolled back to {target.VersionRaw}: {reason}", nowUtc, ct);
        if (withdrawn is null)
        {
            return null;
        }

        var reinstated = await _softwareRepository.ReinstateReleaseAsync(target.ReleaseId, actorSid, nowUtc, ct);
        if (reinstated is null)
        {
            return null;
        }

        // Its rollout ran before (when it was first released); let it run again for the PCs that moved past it.
        await _policyRepository.ClearActionsAsync(target.ReleaseId, ct);

        var cancelledJobs = 0;
        foreach (var job in await _deploymentRepository.ListJobsAsync(allSites: true, cancellationToken: ct))
        {
            if (job.Job.ReleaseId == current.ReleaseId &&
                job.Targets.Any(t => t.State is DeploymentState.Pending or DeploymentState.Downloading
                    or DeploymentState.Staged or DeploymentState.Deferred))
            {
                await _deploymentRepository.CancelJobTargetsAsync(job.Job.Id, nowUtc, ct);
                cancelledJobs++;
            }
        }

        await _auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actorSid,
                "SoftwareRolledBack",
                "SoftwareProduct",
                product.ProductId.ToString("D"),
                "Success",
                null,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    product = product.Name,
                    fromReleaseId = current.ReleaseId,
                    fromVersion = current.VersionRaw,
                    toReleaseId = target.ReleaseId,
                    toVersion = target.VersionRaw,
                    reason,
                    cancelledJobs
                })),
            ct);

        var rollout = await ApplyForProductAsync(product.ProductId, actorSid, correlationId, ct);
        return (reinstated, withdrawn, rollout);
    }

    /// <summary>
    /// The PC's user chose "Update now": queue the approved release for that PC only. The agent still waits for the
    /// tool's programs to be closed before it installs.
    /// </summary>
    public async Task<DeploymentTarget> StartForDeviceAsync(
        Device device,
        SoftwareProduct product,
        SoftwareRelease release,
        string actorSid,
        string? actorDisplayName,
        CancellationToken ct = default)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        var who = string.IsNullOrWhiteSpace(actorDisplayName) ? "The user" : actorDisplayName.Trim();
        var target = await QueueInstallAsync(
            device, product, release, actorSid, "user_started",
            $"{who} started the update from Software Centre.", nowUtc, ct);
        await _policyRepository.SetActionAsync(release.ReleaseId, device.DeviceId, SoftwareUpdateActions.StartedByUser, nowUtc, ct);
        return target;
    }

    /// <summary>
    /// An action chosen in Software Centre for one PC: install or update (normal install), a clean reinstall, or
    /// uninstall. The agent still waits for the tool's programs to be closed.
    /// </summary>
    public async Task<DeploymentTarget> QueueSoftwareCentreActionAsync(
        Device device,
        SoftwareProduct product,
        SoftwareRelease release,
        DeploymentPolicy policy,
        string actorSid,
        string? actorDisplayName,
        CancellationToken ct = default)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        var who = string.IsNullOrWhiteSpace(actorDisplayName) ? "The user" : actorDisplayName.Trim();
        var (reason, message) = policy switch
        {
            DeploymentPolicy.Uninstall => ("user_uninstall", $"{who} chose to uninstall {product.Name} from Software Centre."),
            DeploymentPolicy.Reinstall => ("user_reinstall", $"{who} chose to reinstall {product.Name} from Software Centre."),
            _ => ("user_started", $"{who} started installing {product.Name} {release.VersionRaw} from Software Centre.")
        };
        var target = await QueueInstallAsync(device, product, release, actorSid, reason, message, nowUtc, ct, policy);
        if (policy != DeploymentPolicy.Uninstall)
        {
            await _policyRepository.SetActionAsync(release.ReleaseId, device.DeviceId, SoftwareUpdateActions.StartedByUser, nowUtc, ct);
        }

        return target;
    }

    /// <summary>The release compliance targets for a product: its most recently approved release.</summary>
    public async Task<SoftwareRelease?> GetCurrentReleaseAsync(Guid productId, CancellationToken ct = default) =>
        await GetCurrentApprovedReleaseAsync(productId, ct);

    /// <summary>True when the release's signed manifest points at a real package the agent can install.</summary>
    public static bool IsInstallable(SignedManifestEnvelope? envelope) =>
        envelope is not null && HasInstallablePackage(envelope.Manifest);

    private async Task<DeploymentTarget> QueueInstallAsync(
        Device device,
        SoftwareProduct product,
        SoftwareRelease release,
        string actorSid,
        string reasonCode,
        string message,
        DateTimeOffset nowUtc,
        CancellationToken ct,
        DeploymentPolicy deploymentPolicy = DeploymentPolicy.Mandatory)
    {
        var jobId = Guid.NewGuid();
        var job = new DeploymentJob(
            jobId,
            device.SiteId,
            release.ReleaseId,
            product.Name,
            release.VersionRaw,
            deploymentPolicy,
            actorSid,
            nowUtc);
        var target = new DeploymentTarget(
            Guid.NewGuid(),
            jobId,
            device.DeviceId,
            DeploymentState.Pending,
            AttemptCount: 0,
            ActiveLeaseId: null,
            LeaseExpiresUtc: null,
            LastReasonCode: reasonCode,
            LastMessage: message,
            DeferredUntilUtc: null,
            nowUtc);
        await _deploymentRepository.CreateJobAsync(job, [target], ct);
        return target;
    }

    /// <summary>
    /// Tells the PC's user what an automatic install is doing. Each status replaces the product's previous
    /// notification on that PC: waiting for the tool to close and installing show a spinner, done shows a green tick.
    /// The wait is announced once, not on every re-check.
    /// </summary>
    public async Task NotifyInstallProgressAsync(
        Guid deviceId,
        Guid productId,
        string productName,
        string version,
        DeploymentState state,
        string reasonCode,
        DeploymentState? previousState,
        string? previousReasonCode,
        DateTimeOffset nowUtc,
        CancellationToken ct = default,
        DeploymentPolicy policy = DeploymentPolicy.Mandatory)
    {
        (SoftwareUpdateNotificationStatus Status, string Title, string Body, NotificationPriority Priority)? message = state switch
        {
            // The agent re-checks every few minutes (reported as Staged/"retrying" then Deferred again).
            DeploymentState.Deferred when reasonCode == "protected_workload_active" &&
                                          previousReasonCode != "retrying" &&
                                          !(previousState == DeploymentState.Deferred && previousReasonCode == reasonCode) =>
                (SoftwareUpdateNotificationStatus.InProgress,
                 $"{productName} update waiting for you to close it",
                 $"{productName} {version} is ready to install. It will install automatically once {productName} is closed; save your work and close it when convenient.",
                 NotificationPriority.Normal),
            DeploymentState.Installing when previousState != DeploymentState.Installing =>
                (SoftwareUpdateNotificationStatus.InProgress,
                 $"{productName} is updating: don't open it",
                 $"Cordon Hive is installing {productName} {version} in the background. Please don't start {productName} until you're told the update has finished.",
                 NotificationPriority.High),
            DeploymentState.Verified =>
                (SoftwareUpdateNotificationStatus.Completed,
                 $"{productName} {version} is ready",
                 $"{productName} has been updated to {version}. You can use it again.",
                 NotificationPriority.Normal),
            DeploymentState.PendingReboot =>
                (SoftwareUpdateNotificationStatus.RestartRequired,
                 $"{productName} {version} needs a restart",
                 $"{productName} {version} is installed and finishes the next time this PC restarts. No restart will be forced.",
                 NotificationPriority.Normal),
            DeploymentState.Failed =>
                (SoftwareUpdateNotificationStatus.Failed,
                 $"{productName} update didn't complete",
                 $"Installing {productName} {version} didn't complete. The version you had is still in place; the lab admins can see what went wrong in Hive.",
                 NotificationPriority.Normal),
            _ => null
        };
        if (message is not { } m)
        {
            return;
        }

        if (policy == DeploymentPolicy.Rollback)
        {
            (m.Title, m.Body) = m.Status switch
            {
                SoftwareUpdateNotificationStatus.InProgress when state == DeploymentState.Deferred =>
                    ($"{productName} rollback waiting for you to close it",
                     $"{productName} is being returned to {version} because of a problem with the newer version. This happens automatically once {productName} is closed; save your work and close it when convenient."),
                SoftwareUpdateNotificationStatus.InProgress =>
                    ($"{productName} is being rolled back: don't open it",
                     $"Cordon Hive is replacing {productName} with version {version}. Please don't start {productName} until you're told it has finished."),
                SoftwareUpdateNotificationStatus.Completed =>
                    ($"{productName} rolled back to {version}",
                     $"{productName} is back on version {version}. You can use it again."),
                SoftwareUpdateNotificationStatus.RestartRequired =>
                    ($"{productName} {version} needs a restart",
                     $"{productName} has been rolled back to {version} and finishes the next time this PC restarts."),
                SoftwareUpdateNotificationStatus.Failed =>
                    ($"{productName} rollback didn't complete",
                     $"Returning {productName} to {version} didn't complete, and {productName} may need reinstalling. The lab admins can see what went wrong in Hive."),
                _ => (m.Title, m.Body)
            };
        }

        else if (policy == DeploymentPolicy.Reinstall)
        {
            (m.Title, m.Body) = m.Status switch
            {
                SoftwareUpdateNotificationStatus.InProgress when state == DeploymentState.Deferred =>
                    ($"{productName} reinstall waiting for you to close it",
                     $"{productName} {version} will be reinstalled once {productName} is closed; save your work and close it when convenient."),
                SoftwareUpdateNotificationStatus.InProgress =>
                    ($"{productName} is being reinstalled: don't open it",
                     $"Cordon Hive is removing and reinstalling {productName} {version}. Please don't start {productName} until you're told it has finished."),
                SoftwareUpdateNotificationStatus.Completed =>
                    ($"{productName} {version} reinstalled",
                     $"{productName} has been reinstalled. You can use it again."),
                SoftwareUpdateNotificationStatus.RestartRequired =>
                    ($"{productName} {version} needs a restart",
                     $"{productName} has been reinstalled and finishes the next time this PC restarts."),
                SoftwareUpdateNotificationStatus.Failed =>
                    ($"{productName} reinstall didn't complete",
                     $"Reinstalling {productName} didn't complete, and it may need installing again from Software Centre. The lab admins can see what went wrong in Hive."),
                _ => (m.Title, m.Body)
            };
        }
        else if (policy == DeploymentPolicy.Uninstall)
        {
            (m.Title, m.Body) = m.Status switch
            {
                SoftwareUpdateNotificationStatus.InProgress when state == DeploymentState.Deferred =>
                    ($"{productName} removal waiting for you to close it",
                     $"{productName} will be uninstalled once it is closed; save your work and close it when convenient."),
                SoftwareUpdateNotificationStatus.InProgress =>
                    ($"{productName} is being uninstalled: don't open it",
                     $"Cordon Hive is removing {productName} from this PC."),
                SoftwareUpdateNotificationStatus.Completed =>
                    ($"{productName} uninstalled",
                     $"{productName} has been removed from this PC. You can install it again from Software Centre."),
                SoftwareUpdateNotificationStatus.RestartRequired =>
                    ($"{productName} removal needs a restart",
                     $"{productName} has been uninstalled; Windows finishes removing it the next time this PC restarts."),
                SoftwareUpdateNotificationStatus.Failed =>
                    ($"{productName} couldn't be uninstalled",
                     $"Removing {productName} didn't complete; it is still installed. The lab admins can see what went wrong in Hive."),
                _ => (m.Title, m.Body)
            };
        }

        await PublishStatusAsync(productId, m.Status, m.Title, m.Body, m.Priority, [deviceId], "system", nowUtc, ct);
    }

    /// <summary>Withdraws a product's "update available" and "updating" notices from a PC that no longer needs them.</summary>
    private async Task ClearOutstandingAsync(Guid productId, Guid deviceId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var key = $"device:{deviceId:D}";
        var changed = await _notificationRepository.SupersedeForRecipientAsync(
            [
                SoftwareUpdateNotificationSource.Format(productId, SoftwareUpdateNotificationStatus.Available),
                SoftwareUpdateNotificationSource.Format(productId, SoftwareUpdateNotificationStatus.InProgress)
            ],
            key,
            nowUtc,
            ct);
        foreach (var id in changed)
        {
            await NotificationEndpoints.EnqueueNotificationChangedAsync(_outboxRepository, id, 1, [key], nowUtc, ct);
        }
    }

    /// <summary>Tells the administrators that someone put forward a new version of a tool and it is waiting for them.</summary>
    public async Task NotifyApproversAsync(
        SoftwareProduct product,
        SoftwareRelease release,
        string submittedBy,
        IReadOnlyList<string> approverKeys,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        if (approverKeys.Count == 0)
        {
            return;
        }

        var entity = new NotificationEntity(
            Guid.NewGuid(),
            $"software-submission:{release.ReleaseId:D}",
            NotificationType.RequiredAction,
            NotificationPriority.Normal,
            $"{product.Name} {release.VersionRaw} is waiting for approval",
            $"{submittedBy} put forward {product.Name} {release.VersionRaw}. Open Software Centre, select {product.Name} and choose Manage > Approve Pending Version to release it to the lab, or Withdraw to turn it down.",
            NotificationTargetType.User,
            actorSid,
            nowUtc,
            DueAtUtc: null,
            Revision: 1);
        await _notificationRepository.CreateWithRecipientsAsync(entity, approverKeys, ct);
        await NotificationEndpoints.EnqueueNotificationChangedAsync(
            _outboxRepository, entity.NotificationId, entity.Revision, approverKeys, nowUtc, ct);
    }

    /// <summary>Replaces whatever the PCs were last told about this product with one new notification.</summary>
    private async Task PublishStatusAsync(
        Guid productId,
        SoftwareUpdateNotificationStatus status,
        string title,
        string body,
        NotificationPriority priority,
        IReadOnlyList<Guid> deviceIds,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        var keys = deviceIds.Select(id => $"device:{id:D}").ToArray();
        var sources = SoftwareUpdateNotificationSource.AllFor(productId);
        foreach (var key in keys)
        {
            foreach (var id in await _notificationRepository.SupersedeForRecipientAsync(sources, key, nowUtc, ct))
            {
                await NotificationEndpoints.EnqueueNotificationChangedAsync(_outboxRepository, id, 1, [key], nowUtc, ct);
            }
        }

        var entity = new NotificationEntity(
            Guid.NewGuid(),
            SoftwareUpdateNotificationSource.Format(productId, status),
            NotificationType.SoftwareUpdate,
            priority,
            title,
            body,
            NotificationTargetType.Device,
            actorSid,
            nowUtc,
            DueAtUtc: null,
            Revision: 1);
        await _notificationRepository.CreateWithRecipientsAsync(entity, keys, ct);
        await NotificationEndpoints.EnqueueNotificationChangedAsync(
            _outboxRepository, entity.NotificationId, entity.Revision, keys, nowUtc, ct);
    }

    private Task NotifyAsync(
        SoftwareProduct product,
        SoftwareRelease release,
        IReadOnlyList<Device> devices,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken ct) =>
        // Device recipients reach whoever the PC is assigned to.
        PublishStatusAsync(
            product.ProductId,
            SoftwareUpdateNotificationStatus.Available,
            $"{product.Name} {release.VersionRaw} is available",
            $"A newer version of {product.Name} has been approved for the lab. Open Software Centre and choose Update; close {product.Name} first.",
            NotificationPriority.Normal,
            devices.Select(d => d.DeviceId).ToArray(),
            actorSid,
            nowUtc,
            ct);

    private async Task<SoftwareRelease?> GetCurrentApprovedReleaseAsync(Guid productId, CancellationToken ct) =>
        CurrentApproved(await _softwareRepository.ListReleasesAsync(productId, ct));

    /// <summary>The release compliance treats as the target: the most recently approved one.</summary>
    public static SoftwareRelease? CurrentApprovedOf(IEnumerable<SoftwareRelease> releases) => CurrentApproved(releases);

    private static SoftwareRelease? CurrentApproved(IEnumerable<SoftwareRelease> releases) =>
        releases
            .Where(r => r.ApprovalState == ReleaseApprovalState.Approved)
            .OrderByDescending(r => r.ApprovedAtUtc ?? r.CreatedAtUtc)
            .ThenByDescending(r => r.CreatedAtUtc)
            .FirstOrDefault();

    private static bool HasInstallablePackage(SignedReleaseManifest manifest) =>
        manifest.PackageSizeBytes > 0 &&
        !manifest.PackageSha256.All(c => c == '0') &&
        !manifest.DownloadRelativeUrl.Contains(Guid.Empty.ToString("D"), StringComparison.OrdinalIgnoreCase);
}
