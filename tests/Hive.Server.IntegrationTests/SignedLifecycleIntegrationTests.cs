using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Lifecycle;
using Hive.Infrastructure.Migrations;
using Hive.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class SignedLifecycleIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedSignedLifecycleMigrationAfterFleetFoundations()
    {
        var sqlResources = typeof(PostgreSqlMigrationRunner).Assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(sqlResources, r => r.EndsWith("0009_SignedLifecycle.sql", StringComparison.Ordinal));
        var fleetIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0008_FleetFoundations.sql", StringComparison.Ordinal));
        var lifecycleIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0009_SignedLifecycle.sql", StringComparison.Ordinal));
        Assert.True(fleetIdx >= 0 && lifecycleIdx > fleetIdx);
    }

    [Fact]
    public async Task ComponentSigner_IsIndependentFromP5ReleaseSigner()
    {
        await using var factory = new HiveServerFactory();
        using var scope = factory.Services.CreateScope();
        var p5Signer = scope.ServiceProvider.GetRequiredService<ReleaseSigningService>();
        var componentSigner = scope.ServiceProvider.GetRequiredService<ComponentReleaseSigningService>();

        Assert.NotEqual(p5Signer.PublicKeyPem, componentSigner.PublicKeyPem);
        Assert.NotEqual(p5Signer.KeyId, componentSigner.KeyId);

        var bundle = componentSigner.GetTrustBundle(factory.Clock.GetUtcNow());
        Assert.Contains(componentSigner.PublicKeyPem, bundle.TrustedPublicKeyPems);
        Assert.DoesNotContain(p5Signer.PublicKeyPem, bundle.TrustedPublicKeyPems);
        Assert.Equal(factory.Clock.GetUtcNow().AddDays(30), bundle.ExpiresAtUtc);
    }

    [Fact]
    public async Task ComponentRelease_DualControl_AndOfflineTrustBundleVerification()
    {
        await using var factory = new HiveServerFactory();
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-examiner", "Examiner", "site-a");

        var device = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-LC-01", "THUMB-LC-01");
        using var devClient = factory.CreateDeviceClient("THUMB-LC-01");
        Assert.NotEqual(Guid.Empty, device.DeviceId);

        var createReq = BuildCreateReleaseRequest("Agent", "2.1.0", sequence: 10);

        // Examiner cannot publish component release -> 403
        var forbiddenCreate = await examiner.PostAsJsonAsync("/api/v1/component-releases", createReq);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCreate.StatusCode);

        // SoftwareAdmin creates release -> 201 Draft
        var createResp = await swAdmin.PostAsJsonAsync("/api/v1/component-releases", createReq);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<ComponentReleaseDto>())!;
        Assert.Equal("Draft", created.ApprovalState);
        Assert.Null(created.SignedEnvelope);

        // Creator cannot approve their own release (even if holding Administrator/SoftwareApprover) -> 403
        using var selfApprover = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin,SoftwareApprover", "*");
        var selfApproveResp = await selfApprover.PostAsync($"/api/v1/component-releases/{created.ReleaseId:D}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, selfApproveResp.StatusCode);

        // Second approver approves & signs -> 200 OK
        var approveResp = await swApprover.PostAsync($"/api/v1/component-releases/{created.ReleaseId:D}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        var approved = (await approveResp.Content.ReadFromJsonAsync<ComponentReleaseDto>())!;
        Assert.Equal("Approved", approved.ApprovalState);
        Assert.Equal("S-1-5-21-sw-approver", approved.ApprovedBySid);
        Assert.NotNull(approved.SignedEnvelope);

        // Offline trust bundle accessible to both user and device
        var trustBundleUserResp = await swAdmin.GetAsync("/api/v1/component-releases/trust-bundle");
        Assert.Equal(HttpStatusCode.OK, trustBundleUserResp.StatusCode);
        var trustBundle = await devClient.GetFromJsonAsync<OfflineTrustBundleDto>("/api/v1/component-releases/trust-bundle");
        Assert.NotNull(trustBundle);
        Assert.Equal(factory.Clock.GetUtcNow().AddDays(30), trustBundle.ExpiresAtUtc);

        // Offline signature verification succeeds with trust bundle
        Assert.True(ComponentManifestCrypto.Verify(
            approved.SignedEnvelope,
            trustBundle,
            out var verifyReason,
            factory.Clock.GetUtcNow()));
        Assert.Equal("manifest_valid", verifyReason);

        // Tampered manifest fails offline verification
        var tampered = approved.SignedEnvelope! with
        {
            Manifest = approved.SignedEnvelope.Manifest with { Version = "9.9.9" }
        };
        Assert.False(ComponentManifestCrypto.Verify(tampered, trustBundle, out var tamperReason, factory.Clock.GetUtcNow()));
        Assert.Equal("manifest_canonical_mismatch", tamperReason);
    }

    [Fact]
    public async Task RolloutCreation_ValidatesConfirmed_ReleaseState_RingPaused_EmergencyStop_AndCrossSite()
    {
        await using var factory = new HiveServerFactory();
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdminSiteA = factory.CreateUserClient("S-1-5-21-sw-a", "SoftwareAdmin", "site-a");
        using var swApprover = factory.CreateUserClient("S-1-5-21-approver", "SoftwareApprover", "*");

        var devA = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-RL-A1", "THUMB-RL-A1");
        var devB = await EnrollDeviceAsync(factory, adminAll, "site-b", "WS-RL-B1", "THUMB-RL-B1");

        // Create ring in site-a
        var ringResp = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/update-rings",
            new CreateUpdateRingRequest("Pilot-A", "site-a", "LabPilot", MaxConcurrentDevices: 3, FailurePauseThreshold: 2));
        Assert.Equal(HttpStatusCode.Created, ringResp.StatusCode);
        var ring = (await ringResp.Content.ReadFromJsonAsync<UpdateRingDto>())!;

        // Cross-site ring creation rejected -> 403
        var crossRingResp = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/update-rings",
            new CreateUpdateRingRequest("Pilot-B", "site-b", "LabPilot"));
        Assert.Equal(HttpStatusCode.Forbidden, crossRingResp.StatusCode);

        // Create draft release
        var relResp = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-releases",
            BuildCreateReleaseRequest("Widget", "1.4.0", sequence: 20));
        relResp.EnsureSuccessStatusCode();
        var release = (await relResp.Content.ReadFromJsonAsync<ComponentReleaseDto>())!;

        // Confirmed = false -> 400
        var unconfirmed = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(release.ReleaseId, ring.RingId, new[] { devA.DeviceId }, Confirmed: false));
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);

        // Unapproved release -> 409
        var unapproved = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(release.ReleaseId, ring.RingId, new[] { devA.DeviceId }, Confirmed: true));
        Assert.Equal(HttpStatusCode.Conflict, unapproved.StatusCode);

        // Approve release
        var approveResp = await swApprover.PostAsync($"/api/v1/component-releases/{release.ReleaseId:D}/approve", null);
        approveResp.EnsureSuccessStatusCode();

        // AllowRollback without reason -> 400
        var missingPermitReason = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(
                release.ReleaseId,
                ring.RingId,
                new[] { devA.DeviceId },
                Confirmed: true,
                AllowRollback: true,
                RollbackPermitReason: " "));
        Assert.Equal(HttpStatusCode.BadRequest, missingPermitReason.StatusCode);

        // Cross-site device targeting -> 403
        var crossDevice = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(release.ReleaseId, ring.RingId, new[] { devB.DeviceId }, Confirmed: true));
        Assert.Equal(HttpStatusCode.Forbidden, crossDevice.StatusCode);

        // Pause ring -> rollout rejected 409; then resume ring
        var pauseResp = await swAdminSiteA.PostAsync($"/api/v1/update-rings/{ring.RingId:D}/pause", null);
        Assert.Equal(HttpStatusCode.OK, pauseResp.StatusCode);
        Assert.True((await pauseResp.Content.ReadFromJsonAsync<UpdateRingDto>())!.IsPaused);

        var pausedRollout = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(release.ReleaseId, ring.RingId, new[] { devA.DeviceId }, Confirmed: true));
        Assert.Equal(HttpStatusCode.Conflict, pausedRollout.StatusCode);

        var resumeResp = await swAdminSiteA.PostAsync($"/api/v1/update-rings/{ring.RingId:D}/resume", null);
        Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
        Assert.False((await resumeResp.Content.ReadFromJsonAsync<UpdateRingDto>())!.IsPaused);

        // Activate emergency stop -> rollout rejected 409; then deactivate
        var estopOn = await adminAll.PostAsJsonAsync(
            "/api/v1/operations/emergency-stop",
            new EmergencyStopRequest(PauseDeployments: true, InvalidateActiveLeases: true, Reason: "Safety freeze"));
        estopOn.EnsureSuccessStatusCode();

        var estopRollout = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(release.ReleaseId, ring.RingId, new[] { devA.DeviceId }, Confirmed: true));
        Assert.Equal(HttpStatusCode.Conflict, estopRollout.StatusCode);

        var estopOff = await adminAll.PostAsJsonAsync(
            "/api/v1/operations/emergency-stop",
            new EmergencyStopRequest(PauseDeployments: false, InvalidateActiveLeases: false, Reason: "Cleared"));
        estopOff.EnsureSuccessStatusCode();

        // Revoked release -> rollout rejected 409
        var revokeResp = await swAdminSiteA.PostAsJsonAsync(
            $"/api/v1/component-releases/{release.ReleaseId:D}/revoke",
            new RevokeComponentReleaseRequest("Defective package"));
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);

        var revokedRollout = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(release.ReleaseId, ring.RingId, new[] { devA.DeviceId }, Confirmed: true));
        Assert.Equal(HttpStatusCode.Conflict, revokedRollout.StatusCode);
    }

    [Fact]
    public async Task LifecycleExecution_RevocationCancelsPending_FailureAutoPausesRing_EmergencyStopAndSafetyBlockInstalling_AndRollbackPermitIssued()
    {
        await using var factory = new HiveServerFactory();
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdminSiteA = factory.CreateUserClient("S-1-5-21-sw-a", "SoftwareAdmin", "site-a");
        using var swAdminSiteB = factory.CreateUserClient("S-1-5-21-sw-b", "SoftwareAdmin", "site-b");
        using var swApprover = factory.CreateUserClient("S-1-5-21-approver", "SoftwareApprover", "*");

        var dev1 = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-EXEC-01", "THUMB-EXEC-01");
        var dev2 = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-EXEC-02", "THUMB-EXEC-02");
        using var client1 = factory.CreateDeviceClient("THUMB-EXEC-01");
        using var client2 = factory.CreateDeviceClient("THUMB-EXEC-02");

        var ringResp = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/update-rings",
            new CreateUpdateRingRequest("Limited-A", "site-a", "Limited", MaxConcurrentDevices: 5, FailurePauseThreshold: 2));
        ringResp.EnsureSuccessStatusCode();
        var ring = (await ringResp.Content.ReadFromJsonAsync<UpdateRingDto>())!;

        // Release 1 (seq 10) and Release 2 (seq 20)
        var rel1 = await CreateAndApproveAsync(swAdminSiteA, swApprover, "Agent", "1.0.0", 10);
        var rel2 = await CreateAndApproveAsync(swAdminSiteA, swApprover, "Agent", "2.0.0", 20);

        // Roll out rel2 to dev1 and dev2
        var rolloutResp = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(rel2.ReleaseId, ring.RingId, new[] { dev1.DeviceId, dev2.DeviceId }, Confirmed: true));
        Assert.Equal(HttpStatusCode.Created, rolloutResp.StatusCode);
        var attempts = (await rolloutResp.Content.ReadFromJsonAsync<ComponentUpdateAttemptDto[]>())!;
        Assert.Equal(2, attempts.Length);

        var attempt1 = attempts.Single(a => a.DeviceId == dev1.DeviceId);
        var attempt2 = attempts.Single(a => a.DeviceId == dev2.DeviceId);

        // Cross-site attempts query denied -> 403
        var crossAttempts = await swAdminSiteB.GetAsync($"/api/v1/component-rollouts/attempts?ringId={ring.RingId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, crossAttempts.StatusCode);

        // Agent sync returns trust bundle + pending update
        var sync1 = await client1.GetFromJsonAsync<AgentComponentSyncResponse>("/api/v1/agent/component-updates");
        Assert.NotNull(sync1);
        Assert.Single(sync1.PendingUpdates);
        Assert.Equal(attempt1.AttemptId, sync1.PendingUpdates[0].AttemptId);
        Assert.True(ComponentManifestCrypto.Verify(sync1.PendingUpdates[0].Envelope, sync1.TrustBundle, out _, factory.Clock.GetUtcNow()));

        // Cross-device event reporting -> 403
        var crossDeviceEvt = await client2.PostAsJsonAsync(
            $"/api/v1/agent/component-updates/{attempt1.AttemptId:D}/events",
            new ComponentUpdateEventRequest("Downloading", "agent_downloading"));
        Assert.Equal(HttpStatusCode.Forbidden, crossDeviceEvt.StatusCode);

        // Installing with LocalSafetyStatePreserved = false -> 409
        var unsafeInstall = await client1.PostAsJsonAsync(
            $"/api/v1/agent/component-updates/{attempt1.AttemptId:D}/events",
            new ComponentUpdateEventRequest("Installing", "unsafe_state", LocalSafetyStatePreserved: false));
        Assert.Equal(HttpStatusCode.Conflict, unsafeInstall.StatusCode);

        // Installing while emergency stop active -> 409
        (await adminAll.PostAsJsonAsync("/api/v1/operations/emergency-stop", new EmergencyStopRequest(true, true, "Incident"))).EnsureSuccessStatusCode();
        var estopInstall = await client1.PostAsJsonAsync(
            $"/api/v1/agent/component-updates/{attempt1.AttemptId:D}/events",
            new ComponentUpdateEventRequest("Installing", "starting_install", LocalSafetyStatePreserved: true));
        Assert.Equal(HttpStatusCode.Conflict, estopInstall.StatusCode);
        (await adminAll.PostAsJsonAsync("/api/v1/operations/emergency-stop", new EmergencyStopRequest(false, false, "Cleared"))).EnsureSuccessStatusCode();

        // Both devices fail -> ring auto-pauses at FailurePauseThreshold = 2
        var fail1 = await client1.PostAsJsonAsync(
            $"/api/v1/agent/component-updates/{attempt1.AttemptId:D}/events",
            new ComponentUpdateEventRequest("Failed", "checksum_mismatch", Message: "Package hash failed"));
        Assert.Equal(HttpStatusCode.OK, fail1.StatusCode);

        var ringAfterOne = (await swAdminSiteA.GetFromJsonAsync<UpdateRingDto[]>("/api/v1/update-rings?siteId=site-a"))!
            .Single(r => r.RingId == ring.RingId);
        Assert.Equal(1, ringAfterOne.FailureCount);
        Assert.False(ringAfterOne.IsPaused);

        var fail2 = await client2.PostAsJsonAsync(
            $"/api/v1/agent/component-updates/{attempt2.AttemptId:D}/events",
            new ComponentUpdateEventRequest("Failed", "install_timeout", Message: "Installer timed out"));
        Assert.Equal(HttpStatusCode.OK, fail2.StatusCode);

        var ringAfterTwo = (await swAdminSiteA.GetFromJsonAsync<UpdateRingDto[]>("/api/v1/update-rings?siteId=site-a"))!
            .Single(r => r.RingId == ring.RingId);
        Assert.Equal(2, ringAfterTwo.FailureCount);
        Assert.True(ringAfterTwo.IsPaused);

        // Resume ring and test rollback permit generation + revocation cancelling pending attempts
        (await swAdminSiteA.PostAsync($"/api/v1/update-rings/{ring.RingId:D}/resume", null)).EnsureSuccessStatusCode();

        // Rollback rollout of rel1 to dev1 (with AllowRollback = true) and rel1 to dev2
        var rollbackRolloutResp = await swAdminSiteA.PostAsJsonAsync(
            "/api/v1/component-rollouts",
            new AssignComponentRolloutRequest(
                rel1.ReleaseId,
                ring.RingId,
                new[] { dev1.DeviceId, dev2.DeviceId },
                Confirmed: true,
                AllowRollback: true,
                RollbackPermitReason: "Recover known-good agent 1.0.0",
                RollbackPermitValidHours: 12));
        Assert.Equal(HttpStatusCode.Created, rollbackRolloutResp.StatusCode);
        var rollbackAttempts = (await rollbackRolloutResp.Content.ReadFromJsonAsync<ComponentUpdateAttemptDto[]>())!;
        Assert.All(rollbackAttempts, a => Assert.NotNull(a.RollbackPermitId));

        // Agent sync receives rollback permit
        var rollbackSync = await client1.GetFromJsonAsync<AgentComponentSyncResponse>("/api/v1/agent/component-updates");
        Assert.NotNull(rollbackSync);
        var pendingRollback = Assert.Single(rollbackSync.PendingUpdates);
        Assert.NotNull(pendingRollback.RollbackPermit);
        Assert.Equal(dev1.DeviceId, pendingRollback.RollbackPermit.TargetDeviceId);
        Assert.Equal(rel1.ReleaseId, pendingRollback.RollbackPermit.TargetReleaseId);
        Assert.Equal("Recover known-good agent 1.0.0", pendingRollback.RollbackPermit.Reason);
        Assert.Equal(10, pendingRollback.RollbackPermit.ToSequence);

        // Transition dev1 to Downloading, leave dev2 Pending, then revoke rel1 -> both Cancelled
        var dlResp = await client1.PostAsJsonAsync(
            $"/api/v1/agent/component-updates/{pendingRollback.AttemptId:D}/events",
            new ComponentUpdateEventRequest("Downloading", "fetching_package"));
        Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);

        var revokeResp = await swAdminSiteA.PostAsJsonAsync(
            $"/api/v1/component-releases/{rel1.ReleaseId:D}/revoke",
            new RevokeComponentReleaseRequest("Security advisory"));
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);

        var listedAttempts = await swAdminSiteA.GetFromJsonAsync<ComponentUpdateAttemptDto[]>(
            $"/api/v1/component-rollouts/attempts?releaseId={rel1.ReleaseId:D}");
        Assert.NotNull(listedAttempts);
        Assert.Equal(2, listedAttempts.Length);
        Assert.All(listedAttempts, a =>
        {
            Assert.Equal("Cancelled", a.State);
            Assert.Equal("release_revoked", a.LastReasonCode);
        });

        // Agent sync no longer returns cancelled updates
        var postRevokeSync = await client1.GetFromJsonAsync<AgentComponentSyncResponse>("/api/v1/agent/component-updates");
        Assert.NotNull(postRevokeSync);
        Assert.Empty(postRevokeSync.PendingUpdates);
    }

    private static async Task<ComponentReleaseDto> CreateAndApproveAsync(
        HttpClient creatorClient,
        HttpClient approverClient,
        string component,
        string version,
        long sequence)
    {
        var createResp = await creatorClient.PostAsJsonAsync(
            "/api/v1/component-releases",
            BuildCreateReleaseRequest(component, version, sequence));
        createResp.EnsureSuccessStatusCode();
        var created = (await createResp.Content.ReadFromJsonAsync<ComponentReleaseDto>())!;

        var approveResp = await approverClient.PostAsync(
            $"/api/v1/component-releases/{created.ReleaseId:D}/approve",
            null);
        approveResp.EnsureSuccessStatusCode();
        return (await approveResp.Content.ReadFromJsonAsync<ComponentReleaseDto>())!;
    }

    private static CreateComponentReleaseRequest BuildCreateReleaseRequest(
        string component,
        string version,
        long sequence)
    {
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{component}-{version}-{sequence}")))
            .ToLowerInvariant();
        return new CreateComponentReleaseRequest(
            component,
            version,
            "x64",
            sequence,
            MinOsBuild: 19045,
            MinServerProtocolVersion: "1.0.0",
            MaxServerProtocolVersion: "2.0.0",
            MinIpcVersion: 1,
            PackageId: Guid.NewGuid(),
            PackageSha256: sha,
            PackageSizeBytes: 1024 * 1024,
            InstallProfile: "service-stop-swap-start",
            ExpectedAuthenticodeThumbprint: "AABBCCDDEEFF00112233445566778899AABBCCDD",
            Dependencies: new[] { "Broker>=1.0" },
            RecoveryReference: $"REC-{sequence}",
            ValidDays: 90);
    }

    private static async Task<EnrollDeviceResponse> EnrollDeviceAsync(
        HiveServerFactory factory,
        HttpClient adminClient,
        string siteId,
        string hostname,
        string thumbprint)
    {
        var tokenResp = await adminClient.PostAsJsonAsync(
            "/api/v1/enrollment-tokens",
            new CreateEnrollmentTokenRequest(siteId, 30));
        tokenResp.EnsureSuccessStatusCode();
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;

        using var anon = factory.CreateClient();
        var enrollResp = await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, hostname, thumbprint, null, "1.2.3"));
        enrollResp.EnsureSuccessStatusCode();
        return (await enrollResp.Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
    }
}
