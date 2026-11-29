using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Benchmarks;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;
using Microsoft.Extensions.Options;

namespace Hive.Server.Endpoints;

public static class BenchmarkEndpoints
{
    public static RouteGroupBuilder MapBenchmarkEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/benchmarks/profiles", ListProfiles)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/benchmarks/profiles", CreateSignedProfile)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/benchmarks/runs", ListRuns)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/benchmarks/runs", StartRun)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/benchmarks/runs/{runId:guid}/cancel", CancelRun)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/benchmarks/runs/{runId:guid}/results", RecordResults)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapGet("/benchmarks/compare", CompareRuns)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> ListProfiles(
        HttpContext context,
        IBenchmarkRepository benchmarkRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view benchmark profiles.");
        }

        var profiles = await benchmarkRepository.ListProfilesAsync(cancellationToken);
        return Results.Ok(profiles);
    }

    private static async Task<IResult> CreateSignedProfile(
        CreateBenchmarkProfileRequest? request,
        HttpContext context,
        IBenchmarkRepository benchmarkRepository,
        BenchmarkProfileSigningService signingService,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageBenchmarkProfiles(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to publish signed benchmark profiles.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.Name) ||
            string.IsNullOrWhiteSpace(request.ProfileVersion) ||
            string.IsNullOrWhiteSpace(request.ToolVersion) ||
            string.IsNullOrWhiteSpace(request.DatasetSha256) ||
            request.SyntheticDatasetBytes <= 0 ||
            request.RepeatCount is < 1 or > 20)
        {
            return HiveApiEndpoints.ValidationProblem("Valid Name, ProfileVersion, ToolVersion, DatasetSha256, positive SyntheticDatasetBytes, and RepeatCount (1..20) are required.");
        }

        if (!Enum.TryParse<BenchmarkWorkloadKind>(request.WorkloadKind?.Trim(), ignoreCase: true, out var workloadKind) ||
            !Enum.IsDefined(workloadKind))
        {
            return HiveApiEndpoints.ValidationProblem("WorkloadKind is invalid.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var profile = new BenchmarkProfileDto(
            Guid.NewGuid(),
            request.Name.Trim(),
            request.ProfileVersion.Trim(),
            workloadKind.ToString(),
            request.ToolVersion.Trim(),
            request.SyntheticDatasetBytes,
            request.DatasetSha256.Trim().ToLowerInvariant(),
            request.RepeatCount,
            request.MaxTempCelsius,
            request.MinFreeSpaceBytes,
            nowUtc,
            nowUtc.AddDays(Math.Clamp(request.ValidDays, 1, 3650)),
            signingService.KeyId);

        var signed = signingService.Sign(profile);
        await benchmarkRepository.SaveProfileAsync(signed, cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "BenchmarkProfilePublished",
            "BenchmarkProfile",
            profile.ProfileId.ToString("D"),
            "Success",
            null,
            nowUtc,
            new { profile.Name, profile.ProfileVersion, profile.WorkloadKind, profile.KeyId },
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/benchmarks/profiles/{profile.ProfileId:D}", signed);
    }

    private static async Task<IResult> ListRuns(
        string? siteId,
        Guid? deviceId,
        HttpContext context,
        IBenchmarkRepository benchmarkRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view benchmark runs.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller does not have access to the requested site.");
        }

        var runs = await benchmarkRepository.ListRunsAsync(siteId, deviceId, actor.AllowedSiteIds, actor.AllSitesAccess, cancellationToken);
        return Results.Ok(runs.Select(ToRunDto).ToArray());
    }

    private static async Task<IResult> StartRun(
        StartBenchmarkRunRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IBenchmarkRepository benchmarkRepository,
        IForensicOperationsRepository opsRepository,
        IDeploymentRepository deploymentRepository,
        BenchmarkProfileSigningService signingService,
        IOptions<BenchmarkOptions> optionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || request.DeviceId == Guid.Empty || request.ProfileId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("DeviceId, ProfileId, and ScratchRootPath are required.");
        }

        var device = await deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{request.DeviceId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRunBenchmarks(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to start benchmarks for this site.");
        }

        var options = optionsAccessor.Value;
        if (!options.Enabled)
        {
            return HiveApiEndpoints.ForbiddenProblem("benchmarks_disabled: Hardware benchmarking is disabled by policy.");
        }

        if (device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Device not active", "Target workstation is not Active.");
        }

        var envelope = await benchmarkRepository.GetProfileByIdAsync(request.ProfileId, cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();
        if (envelope is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Invalid benchmark profile", "Profile verification failed: benchmark_profile_missing.");
        }

        if (!BenchmarkProfileCrypto.Verify(envelope, out var sigReason, signingService.PublicKeyPem, nowUtc))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Invalid benchmark profile", $"Profile verification failed: {sigReason}.");
        }

        var (pathOk, pathCode, pathMsg) = BenchmarkScratchPathValidator.Validate(request.ScratchRootPath, options.AllowlistedScratchRoots);
        if (!pathOk)
        {
            return HiveApiEndpoints.ValidationProblem($"{pathCode}: {pathMsg}");
        }

        var activeOps = await opsRepository.ListOperationsAsync(
            deviceId: device.DeviceId,
            activeLockOnly: true,
            allSites: true,
            cancellationToken: cancellationToken);
        var activeDeployments = await deploymentRepository.ListActiveDeploymentsForDeviceAsync(device.DeviceId, cancellationToken);
        var hasActiveLease = activeDeployments.Any(d => d.Target.ActiveLeaseId.HasValue && d.Target.LeaseExpiresUtc > nowUtc);

        var safety = BenchmarkSafetyEvaluator.Evaluate(new BenchmarkSafetyInput(
            request.UserConsentConfirmed,
            device.ProtectedModeActive,
            activeOps.Any(o => o.ProtectionLockActive),
            hasActiveLease,
            envelope.Profile.MaxTempCelsius,
            envelope.Profile.MinFreeSpaceBytes,
            request.CurrentTempCelsius,
            request.AvailableFreeSpaceBytes));

        if (!safety.Allowed)
        {
            var statusCode = string.Equals(safety.ReasonCode, "benchmark_consent_required", StringComparison.Ordinal)
                ? StatusCodes.Status400BadRequest
                : StatusCodes.Status409Conflict;
            return HiveApiEndpoints.Problem(statusCode, "Benchmark safety guard blocked execution", $"{safety.ReasonCode}: {safety.Message}");
        }

        var run = await benchmarkRepository.CreateRunAsync(
            new BenchmarkRunRecord(
                Guid.NewGuid(),
                device.DeviceId,
                device.SiteId,
                envelope.Profile.ProfileId,
                envelope.Profile.ProfileVersion,
                envelope.Profile.WorkloadKind,
                envelope.Profile.DatasetSha256,
                request.ScratchRootPath.Trim(),
                BenchmarkRunStatus.Running,
                "benchmark_started",
                IsValidForComparison: false,
                ScratchCleaned: false,
                MedianValue: null,
                VarianceValue: null,
                Units: "MB/s",
                EnvironmentSummary: null,
                PowerPlan: null,
                PeakTempCelsius: request.CurrentTempCelsius,
                actor.UserSid,
                Array.Empty<BenchmarkSampleDto>(),
                nowUtc,
                CompletedAtUtc: null),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "BenchmarkRunStarted",
            "BenchmarkRun",
            run.RunId.ToString("D"),
            "Running",
            device.SiteId,
            nowUtc,
            new { run.DeviceId, run.ProfileId, run.ProfileVersion },
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/benchmarks/runs/{run.RunId:D}", ToRunDto(run));
    }

    private static async Task<IResult> CancelRun(
        Guid runId,
        HttpContext context,
        IBenchmarkRepository benchmarkRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var run = await benchmarkRepository.GetRunByIdAsync(runId, cancellationToken);
        if (run is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Benchmark run not found", $"Benchmark run '{runId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRunBenchmarks(actor, run.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to cancel benchmarks for this site.");
        }

        if (run.Status == BenchmarkRunStatus.CancelledProtectedWorkload)
        {
            return Results.Ok(ToRunDto(run));
        }

        if (run.Status != BenchmarkRunStatus.Running)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Benchmark run already terminal", $"Benchmark run '{runId}' is already in terminal state '{run.Status}'.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var (cancelled, current) = await benchmarkRepository.TryTransitionRunFromRunningAsync(
            run with
            {
                Status = BenchmarkRunStatus.CancelledProtectedWorkload,
                ReasonCode = "cancelled_by_operator_or_protection",
                IsValidForComparison = false,
                CompletedAtUtc = nowUtc
            },
            cancellationToken);

        if (cancelled is null)
        {
            return current?.Status == BenchmarkRunStatus.CancelledProtectedWorkload
                ? Results.Ok(ToRunDto(current))
                : HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Benchmark run already terminal", $"Benchmark run '{runId}' is already in terminal state '{current?.Status}'.");
        }

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "BenchmarkRunCancelled",
            "BenchmarkRun",
            runId.ToString("D"),
            cancelled.Status.ToString(),
            run.SiteId,
            nowUtc,
            new { run.DeviceId },
            cancellationToken);

        return Results.Ok(ToRunDto(cancelled));
    }

    private static async Task<IResult> RecordResults(
        Guid runId,
        RecordBenchmarkResultRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IBenchmarkRepository benchmarkRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var run = await benchmarkRepository.GetRunByIdAsync(runId, cancellationToken);
        if (run is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Benchmark run not found", $"Benchmark run '{runId}' was not found.");
        }

        if (run.DeviceId != deviceId)
        {
            return HiveApiEndpoints.ForbiddenProblem("Benchmark run belongs to another workstation.");
        }

        if (request is null ||
            !Enum.TryParse<BenchmarkRunStatus>(request.OutcomeStatus?.Trim(), ignoreCase: true, out var outcomeStatus) ||
            !Enum.IsDefined(outcomeStatus) ||
            outcomeStatus == BenchmarkRunStatus.Running)
        {
            return HiveApiEndpoints.ValidationProblem("Valid terminal OutcomeStatus is required.");
        }

        if (run.Status != BenchmarkRunStatus.Running)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Benchmark run already terminal",
                $"benchmark_run_already_terminal: Cannot record results for run in terminal state '{run.Status}'.");
        }

        var nowUtc = request.CompletedAtUtc ?? timeProvider.GetUtcNow();
        var samples = request.Samples ?? Array.Empty<BenchmarkSampleDto>();
        var (median, variance) = BenchmarkComparisonEvaluator.ComputeStats(samples);
        var isComparable = outcomeStatus == BenchmarkRunStatus.Completed && request.ScratchCleanedConfirmed && samples.Count > 0;

        var (updated, current) = await benchmarkRepository.TryTransitionRunFromRunningAsync(
            run with
            {
                Status = outcomeStatus,
                ReasonCode = string.IsNullOrWhiteSpace(request.ReasonCode) ? outcomeStatus.ToString() : request.ReasonCode.Trim(),
                IsValidForComparison = isComparable,
                ScratchCleaned = request.ScratchCleanedConfirmed,
                MedianValue = median,
                VarianceValue = variance,
                Units = samples.FirstOrDefault()?.Units ?? "MB/s",
                EnvironmentSummary = request.EnvironmentSummary,
                PowerPlan = request.PowerPlan,
                PeakTempCelsius = request.PeakTempCelsius,
                Samples = samples,
                CompletedAtUtc = nowUtc
            },
            cancellationToken);

        if (updated is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Benchmark run already terminal",
                $"benchmark_run_already_terminal: Cannot record results for run in terminal state '{current?.Status}'.");
        }

        return Results.Ok(ToRunDto(updated));
    }

    private static async Task<IResult> CompareRuns(
        Guid runIdA,
        Guid runIdB,
        HttpContext context,
        IBenchmarkRepository benchmarkRepository,
        CancellationToken cancellationToken)
    {
        var runA = await benchmarkRepository.GetRunByIdAsync(runIdA, cancellationToken);
        var runB = await benchmarkRepository.GetRunByIdAsync(runIdB, cancellationToken);
        if (runA is null || runB is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Benchmark run not found", "Both RunIdA and RunIdB must exist.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewBenchmarks(actor, runA.SiteId) ||
            !ScopeAuthorizationService.CanViewBenchmarks(actor, runB.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to compare benchmark runs across these sites.");
        }

        return Results.Ok(BenchmarkComparisonEvaluator.Compare(runA, runB));
    }

    private static BenchmarkRunDto ToRunDto(BenchmarkRunRecord r) =>
        new(
            r.RunId,
            r.DeviceId,
            r.SiteId,
            r.ProfileId,
            r.ProfileVersion,
            r.WorkloadKind,
            r.DatasetSha256,
            r.ScratchRootPath,
            r.Status.ToString(),
            r.ReasonCode,
            r.IsValidForComparison,
            r.ScratchCleaned,
            r.MedianValue,
            r.VarianceValue,
            r.Units,
            r.EnvironmentSummary,
            r.PowerPlan,
            r.PeakTempCelsius,
            r.RequestedBySid,
            r.Samples,
            r.StartedAtUtc,
            r.CompletedAtUtc);

    private static Task AppendAuditAsync(
        IAuditRepository auditRepository,
        HttpContext context,
        string actorSid,
        string action,
        string objectType,
        string objectId,
        string result,
        string? siteId,
        DateTimeOffset nowUtc,
        object metadata,
        CancellationToken cancellationToken) =>
        auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actorSid,
                action,
                objectType,
                objectId,
                result,
                siteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(metadata)),
            cancellationToken);
}
