using System.Text.Json;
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
    /// <summary>Notification source the app recognises as "open Software Centre".</summary>
    public const string NotificationSourceId = "software-centre";

    private readonly ISoftwareRepository _softwareRepository;
    private readonly ISoftwareUpdatePolicyRepository _policyRepository;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IDeploymentRepository _deploymentRepository;
    private readonly INotificationRepository _notificationRepository;
    private readonly IOutboxRepository _outboxRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SoftwareUpdateRolloutService> _logger;

    public SoftwareUpdateRolloutService(
        ISoftwareRepository softwareRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        IDeviceRepository deviceRepository,
        IDeploymentRepository deploymentRepository,
        INotificationRepository notificationRepository,
        IOutboxRepository outboxRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        ILogger<SoftwareUpdateRolloutService> logger)
    {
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
        SignedManifestEnvelope? envelope = null;
        if (policy == SoftwareUpdatePolicy.ForceUpdate)
        {
            envelope = await _deploymentRepository.GetSignedManifestAsync(release.ReleaseId, ct);
            if (envelope is null || !HasInstallablePackage(envelope.Manifest))
            {
                // Nothing the agent could install yet; signing the release re-runs the rollout.
                return SoftwareUpdateRolloutResult.None;
            }
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var exemptions = await _softwareRepository.ListExemptionsAsync(cancellationToken: ct);
        var queuedDevices = new List<Guid>();
        var notifyDevices = new List<Device>();

        foreach (var device in devices.Where(d => d.EnrollmentState == EnrollmentState.Active))
        {
            var inventory = await _softwareRepository.GetDeviceInventoryAsync(device.DeviceId, ct);
            if (inventory is null ||
                !SoftwareUpdatePolicies.NeedsUpdate(
                    device.DeviceId, product, release, inventory.Items, inventory.IsComplete, exemptions, nowUtc))
            {
                continue;
            }

            var active = await _deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, ct);
            if (active.Any(a => a.Job.ReleaseId == release.ReleaseId))
            {
                // Already on its way (e.g. requested from Software Centre).
                continue;
            }

            var action = policy == SoftwareUpdatePolicy.ForceUpdate ? SoftwareUpdateActions.Queued : SoftwareUpdateActions.Notified;
            if (!await _policyRepository.TryRecordActionAsync(release.ReleaseId, device.DeviceId, action, nowUtc, ct))
            {
                continue;
            }

            if (policy == SoftwareUpdatePolicy.ForceUpdate)
            {
                await QueueInstallAsync(device, product, release, actorSid, nowUtc, ct);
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

    private async Task QueueInstallAsync(
        Device device,
        SoftwareProduct product,
        SoftwareRelease release,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        var jobId = Guid.NewGuid();
        var job = new DeploymentJob(
            jobId,
            device.SiteId,
            release.ReleaseId,
            product.Name,
            release.VersionRaw,
            DeploymentPolicy.Mandatory,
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
            LastReasonCode: "force_update_policy",
            LastMessage: $"{product.Name} is set to update automatically.",
            DeferredUntilUtc: null,
            nowUtc);
        await _deploymentRepository.CreateJobAsync(job, [target], ct);
    }

    private async Task NotifyAsync(
        SoftwareProduct product,
        SoftwareRelease release,
        IReadOnlyList<Device> devices,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        // Device recipients reach whoever the PC is assigned to.
        var keys = devices.Select(d => $"device:{d.DeviceId:D}").ToArray();
        var entity = new NotificationEntity(
            Guid.NewGuid(),
            NotificationSourceId,
            NotificationType.SoftwareUpdate,
            NotificationPriority.Normal,
            $"{product.Name} {release.VersionRaw} is available",
            $"A newer version of {product.Name} has been approved for the lab. Open Software Centre to install it.",
            NotificationTargetType.Device,
            actorSid,
            nowUtc,
            DueAtUtc: null,
            Revision: 1);
        await _notificationRepository.CreateWithRecipientsAsync(entity, keys, ct);
        await NotificationEndpoints.EnqueueNotificationChangedAsync(
            _outboxRepository, entity.NotificationId, entity.Revision, keys, nowUtc, ct);
    }

    private async Task<SoftwareRelease?> GetCurrentApprovedReleaseAsync(Guid productId, CancellationToken ct) =>
        CurrentApproved(await _softwareRepository.ListReleasesAsync(productId, ct));

    /// <summary>The release compliance treats as the target: the most recently approved one.</summary>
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
