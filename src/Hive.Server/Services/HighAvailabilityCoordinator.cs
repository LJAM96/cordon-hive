using Hive.Domain.Resilience;
using Hive.Infrastructure.Repositories;
using Microsoft.Extensions.Options;

namespace Hive.Server.Services;

public sealed class HighAvailabilityOptions
{
    public const string SectionName = "HighAvailability";

    /// <summary>
    /// Optional E13 Server High Availability is opt-in and disabled by default (ADR21).
    /// </summary>
    public bool Enabled { get; set; } = false;

    public string InstanceId { get; set; } = $"{Environment.MachineName}-{Guid.NewGuid():N}"[..Math.Min(32, Environment.MachineName.Length + 9)];

    public string NodeRole { get; set; } = nameof(ClusterNodeRole.Primary);

    public string PrimaryNodeId { get; set; } = Environment.MachineName;

    public double MaxLagSeconds { get; set; } = 30.0;

    public long MaxLagBytes { get; set; } = 64L * 1024L * 1024L;

    public long MaxWalRetainedBytes { get; set; } = 4L * 1024L * 1024L * 1024L;

    public double RpoTargetHours { get; set; } = 24.0;

    public double RtoTargetHours { get; set; } = 4.0;

    public int WorkerLeaseDurationSeconds { get; set; } = 30;

    public string? ArtifactManifestSha256 { get; set; }

    public ClusterNodeRole ParsedNodeRole =>
        Enum.TryParse<ClusterNodeRole>(NodeRole, ignoreCase: true, out var role)
            ? role
            : ClusterNodeRole.Fenced;

    public HaPolicyThresholds ToThresholds() =>
        new(
            MaxLagSeconds: MaxLagSeconds > 0 ? MaxLagSeconds : 30.0,
            MaxLagBytes: MaxLagBytes > 0 ? MaxLagBytes : 64L * 1024L * 1024L,
            MaxWalRetainedBytes: MaxWalRetainedBytes > 0 ? MaxWalRetainedBytes : 4L * 1024L * 1024L * 1024L,
            RpoTargetHours: RpoTargetHours > 0 ? RpoTargetHours : 24.0,
            RtoTargetHours: RtoTargetHours > 0 ? RtoTargetHours : 4.0,
            WorkerLeaseDurationSeconds: Math.Clamp(WorkerLeaseDurationSeconds, 5, 300));
}

public interface IDistributedWorkerLeaseCoordinator
{
    string InstanceId { get; }

    Task<bool> TryAcquireLeaseAsync(string leaseName, CancellationToken cancellationToken = default);

    Task ReleaseLeaseAsync(string leaseName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Coordinates DB-backed background worker leases and persisted emergency-stop / kill-switch
/// flags across redundant API instances so failover or multi-replica deployments never produce
/// duplicate outbox dispatches, retention prunes, or stale control state (ADR21, V41).
/// </summary>
public sealed class DistributedWorkerLeaseCoordinator : IDistributedWorkerLeaseCoordinator
{
    private readonly IHighAvailabilityRepository _haRepository;
    private readonly HighAvailabilityOptions _options;
    private readonly TimeProvider _timeProvider;

    public DistributedWorkerLeaseCoordinator(
        IHighAvailabilityRepository haRepository,
        IOptions<HighAvailabilityOptions> options,
        TimeProvider timeProvider)
    {
        _haRepository = haRepository ?? throw new ArgumentNullException(nameof(haRepository));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public string InstanceId => string.IsNullOrWhiteSpace(_options.InstanceId)
        ? Environment.MachineName
        : _options.InstanceId.Trim();

    public async Task<bool> TryAcquireLeaseAsync(string leaseName, CancellationToken cancellationToken = default)
    {
        var role = _options.ParsedNodeRole;
        if (role != ClusterNodeRole.Primary)
        {
            return false;
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var state = await _haRepository.GetFencingStateAsync(_options.PrimaryNodeId, nowUtc, cancellationToken)
            .ConfigureAwait(false);

        if (string.Equals(state.ClusterState, nameof(ClusterHaState.FencedUnavailable), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var duration = TimeSpan.FromSeconds(Math.Clamp(_options.WorkerLeaseDurationSeconds, 5, 300));
        return await _haRepository.TryAcquireOrRenewWorkerLeaseAsync(
            leaseName,
            InstanceId,
            state.FencingEpoch,
            duration,
            nowUtc,
            cancellationToken).ConfigureAwait(false);
    }

    public Task ReleaseLeaseAsync(string leaseName, CancellationToken cancellationToken = default) =>
        _haRepository.ReleaseWorkerLeaseAsync(leaseName, InstanceId, cancellationToken);

    public async Task SyncControlStateFromStoreAsync(
        DeploymentControlState deploymentControlState,
        PeerCacheControlState peerCacheControlState,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deploymentControlState);
        ArgumentNullException.ThrowIfNull(peerCacheControlState);

        var nowUtc = _timeProvider.GetUtcNow();
        var state = await _haRepository.GetFencingStateAsync(_options.PrimaryNodeId, nowUtc, cancellationToken)
            .ConfigureAwait(false);

        if (state.DeploymentsPaused)
        {
            deploymentControlState.Update(
                true,
                state.DeploymentsPauseReason,
                state.DeploymentsPausedBySid ?? "cluster-sync",
                state.DeploymentsPausedAtUtc ?? nowUtc);
        }

        if (state.PeerCacheKillSwitch)
        {
            peerCacheControlState.Update(
                true,
                state.PeerCacheKillReason,
                "cluster-sync",
                state.PeerCacheKillUpdatedUtc ?? nowUtc);
        }
    }
}
