using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Infrastructure.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace Hive.Server.IntegrationTests;

/// <summary>
/// Seeds deployment jobs straight into the repository. Admin-created deployment jobs were removed from the
/// API; jobs now only come from Software Centre installs, but the agent lease/event pipeline they run
/// through is still tested with jobs seeded here.
/// </summary>
internal static class DeploymentTestJobs
{
    public static async Task<DeploymentJobDto> CreateAsync(
        HiveServerFactory factory,
        string siteId,
        Guid releaseId,
        IReadOnlyList<Guid> deviceIds,
        DeploymentPolicy policy = DeploymentPolicy.Mandatory)
    {
        var repository = factory.Services.GetRequiredService<IDeploymentRepository>();
        var nowUtc = factory.Clock.GetUtcNow();
        var job = new DeploymentJob(Guid.NewGuid(), siteId, releaseId, "Test product", "1.0.0", policy, "S-1-5-21-test", nowUtc);
        var targets = deviceIds
            .Select(deviceId => new DeploymentTarget(
                Guid.NewGuid(),
                job.Id,
                deviceId,
                DeploymentState.Pending,
                AttemptCount: 0,
                ActiveLeaseId: null,
                LeaseExpiresUtc: null,
                LastReasonCode: "deployment_queued",
                LastMessage: "Queued for agent synchronization.",
                DeferredUntilUtc: null,
                UpdatedUtc: nowUtc))
            .ToArray();
        await repository.CreateJobAsync(job, targets);
        return (await GetAsync(factory, job.Id))!;
    }

    public static async Task<DeploymentJobDto?> GetAsync(HiveServerFactory factory, Guid jobId)
    {
        var repository = factory.Services.GetRequiredService<IDeploymentRepository>();
        var found = await repository.GetJobWithTargetsAsync(jobId);
        if (found is null)
        {
            return null;
        }

        var job = found.Job;
        return new DeploymentJobDto(
            job.Id,
            job.SiteId,
            job.ReleaseId,
            job.ProductName,
            job.Version,
            job.Policy.ToString(),
            job.CreatedBySid,
            job.CreatedUtc,
            found.Targets
                .Select(t => new DeploymentTargetDto(
                    t.Id,
                    t.JobId,
                    t.DeviceId,
                    "unknown",
                    t.State.ToString(),
                    t.AttemptCount,
                    t.LastReasonCode,
                    t.LastMessage,
                    t.DeferredUntilUtc,
                    t.UpdatedUtc))
                .ToArray());
    }
}
