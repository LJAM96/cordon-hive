using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Resilience;
using Hive.Infrastructure.Migrations;
using Hive.Infrastructure.Repositories;
using Hive.Server.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class HighAvailabilityIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedServerHighAvailabilityAfterResilienceAndPeerCache()
    {
        var sqlResources = typeof(PostgreSqlMigrationRunner).Assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(sqlResources, r => r.EndsWith("0015_ServerHighAvailability.sql", StringComparison.Ordinal));
        var resIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0014_ResilienceAndPeerCache.sql", StringComparison.Ordinal));
        var haIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0015_ServerHighAvailability.sql", StringComparison.Ordinal));
        Assert.True(resIdx >= 0 && haIdx > resIdx);
    }

    [Fact]
    public async Task StandbyReadOnlyNode_FailsClosedOnHealthReady_AndRefusesWorkerLeaseAcquisition()
    {
        await using var standbyFactory = new HiveServerFactory
        {
            EnableHighAvailability = true,
            HaNodeRole = "StandbyReadOnly",
            HaInstanceId = "api-standby-01"
        };

        using var anon = standbyFactory.CreateClient();
        var readyResp = await anon.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readyResp.StatusCode);

        var coordinator = standbyFactory.Services.GetRequiredService<IDistributedWorkerLeaseCoordinator>();
        Assert.False(await coordinator.TryAcquireLeaseAsync("outbox-dispatcher"));
    }

    [Fact]
    public async Task WorkerLeaseCoordinator_PreventsDuplicateBackgroundExecutionAcrossReplicas()
    {
        var store = new InMemoryHiveStore();
        var repo = new InMemoryHighAvailabilityRepository(store);
        var clock = new MutableTimeProvider();

        var coord1 = new DistributedWorkerLeaseCoordinator(
            repo,
            Options.Create(new HighAvailabilityOptions
            {
                Enabled = true,
                InstanceId = "api-replica-1",
                NodeRole = "Primary",
                PrimaryNodeId = "pg-primary-01",
                WorkerLeaseDurationSeconds = 30
            }),
            clock);

        var coord2 = new DistributedWorkerLeaseCoordinator(
            repo,
            Options.Create(new HighAvailabilityOptions
            {
                Enabled = true,
                InstanceId = "api-replica-2",
                NodeRole = "Primary",
                PrimaryNodeId = "pg-primary-01",
                WorkerLeaseDurationSeconds = 30
            }),
            clock);

        Assert.True(await coord1.TryAcquireLeaseAsync("outbox-dispatcher"));
        // Replica 2 must NOT acquire the lease while replica 1 holds it.
        Assert.False(await coord2.TryAcquireLeaseAsync("outbox-dispatcher"));
        // Replica 1 can renew its own lease.
        Assert.True(await coord1.TryAcquireLeaseAsync("outbox-dispatcher"));

        // After lease expiry, replica 2 takes over cleanly.
        clock.Advance(TimeSpan.FromSeconds(35));
        Assert.True(await coord2.TryAcquireLeaseAsync("outbox-dispatcher"));
        Assert.False(await coord1.TryAcquireLeaseAsync("outbox-dispatcher"));
    }

    [Fact]
    public async Task FencedFailover_InvalidatesLeasesAndPeerGrants_PreservesEmergencyStop_Audits_AndSupportsFailback()
    {
        const string expectedManifestSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        await using var factory = new HiveServerFactory
        {
            EnablePeerPackageCache = true,
            EnableHighAvailability = true,
            HaNodeRole = "Primary",
            HaInstanceId = "api-primary-01",
            HaArtifactManifestSha256 = expectedManifestSha
        };

        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var siteAdmin = factory.CreateUserClient("S-1-5-21-site-admin", "Administrator", "site-a");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");
        using var auditor = factory.CreateUserClient("S-1-5-21-auditor", "Auditor", "*");

        // 1. Seed active deployment lease & active peer cache grant + activate emergency stop.
        var seedDev = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-HA-SEED", "THUMB-HA-SEED");
        var recvDev = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-HA-RECV", "THUMB-HA-RECV");
        using var seedClient = factory.CreateDeviceClient("THUMB-HA-SEED");
        using var recvClient = factory.CreateDeviceClient("THUMB-HA-RECV");
        await SendHeartbeatAsync(seedClient, "WS-HA-SEED");
        await SendHeartbeatAsync(recvClient, "WS-HA-RECV");

        var pkg = await UploadPackageAsync(swAdmin, Encoding.UTF8.GetBytes("HA-FAILOVER-MSI"), "ha-tool.msi");
        var prod = await CreateProductAsync(swAdmin, "HaTool", "Vendor", "NumericSegments", "HaTool");
        var rel = await CreateReleaseAsync(swAdmin, prod.ProductId, "1.0.0", "VAL-HA", pkg.Sha256);
        await ApproveReleaseAsync(swApprover, rel.ReleaseId);
        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{rel.ReleaseId:D}/sign", new SignReleaseRequest())).EnsureSuccessStatusCode();

        // Create deployment job & acquire active lease
        var jobResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/deployments",
            new CreateDeploymentJobRequest("site-a", rel.ReleaseId, [recvDev.DeviceId], "Mandatory", Confirmed: true));
        jobResp.EnsureSuccessStatusCode();
        var job = (await jobResp.Content.ReadFromJsonAsync<DeploymentJobDto>())!;
        var targetId = job.Targets[0].TargetId;
        var leaseResp = await recvClient.PostAsync($"/api/v1/agent/deployments/{targetId:D}/lease", null);
        leaseResp.EnsureSuccessStatusCode();

        // Approve peer cache host & issue active transfer grant
        (await adminAll.PostAsJsonAsync(
            "/api/v1/peer-cache/hosts/approve",
            new ApproveCacheHostRequest(seedDev.DeviceId, "lab", "https://10.10.0.2:8443", "eth0", 10_000_000, 100, "LIC-HA"))).EnsureSuccessStatusCode();
        (await seedClient.PostAsJsonAsync(
            "/api/v1/agent/cache-advertisements",
            new AdvertiseCachePackageRequest(pkg.Id, pkg.Sha256, pkg.SizeBytes, 60))).EnsureSuccessStatusCode();
        var grantIssued = (await (await recvClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants",
            new RequestTransferGrantRequest(pkg.Id, pkg.Sha256, "lab")))
            .Content.ReadFromJsonAsync<TransferGrantIssuanceResponse>())!;
        Assert.True(grantIssued.PeerEligible);
        var activeGrant = grantIssued.Grant!;

        // Activate emergency stop so failover must preserve it.
        (await adminAll.PostAsJsonAsync(
            "/api/v1/operations/emergency-stop",
            new EmergencyStopRequest(PauseDeployments: true, InvalidateActiveLeases: false, "Pre-failover pause"))).EnsureSuccessStatusCode();

        // 2. Report replication health (lag 0, but stale independent backup -> alert detected).
        var now = factory.Clock.GetUtcNow();
        var escrowVault = factory.Services.GetRequiredService<EscrowVaultService>();
        var repResp = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/replication-health",
            new ReportReplicationHealthRequest(
                "pg-standby-01",
                "Async",
                StandbyLagSeconds: 0.4,
                StandbyLagBytes: 4096,
                WalRetainedBytes: 1024 * 1024,
                SlotActive: true,
                LastIndependentBackupUtc: now.AddHours(-30),
                LastPitrCheckpointUtc: now.AddMinutes(-1),
                StandbyArtifactManifestSha256: expectedManifestSha,
                StandbyEscrowKeyVersion: escrowVault.ActiveKeyVersion,
                StandbyEscrowKeyFingerprintSha256: escrowVault.KeyFingerprintSha256));
        repResp.EnsureSuccessStatusCode();
        var repHealth = (await repResp.Content.ReadFromJsonAsync<ReplicationHealthDto>())!;
        Assert.Contains("independent_backup_stale_or_missing", repHealth.Alerts);

        // 3. Site-scoped admin cannot manage global HA -> 403
        var siteAdminPromote = await siteAdmin.PostAsJsonAsync(
            "/api/v1/ha/failover/promote",
            new PromotePrimaryRequest("pg-standby-01", 1, true, "fenced", "reason"));
        Assert.Equal(HttpStatusCode.Forbidden, siteAdminPromote.StatusCode);

        // Un-fenced promotion rejected -> 400
        var unfencedPromote = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/failover/promote",
            new PromotePrimaryRequest("pg-standby-01", 1, false, "heartbeat lost", "auto"));
        Assert.Equal(HttpStatusCode.BadRequest, unfencedPromote.StatusCode);

        // Escrow key mismatch rejected -> 409
        var badKeyPromote = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/failover/promote",
            new PromotePrimaryRequest(
                "pg-standby-01",
                1,
                true,
                "IPMI fenced",
                "Switchover",
                VerifyArtifactAndKeyConsistency: true,
                TargetArtifactManifestSha256: expectedManifestSha,
                TargetEscrowKeyVersion: 99,
                TargetEscrowKeyFingerprintSha256: escrowVault.KeyFingerprintSha256));
        Assert.Equal(HttpStatusCode.Conflict, badKeyPromote.StatusCode);

        // 4. Valid fenced promotion succeeds -> increments epoch, invalidates deployment lease + peer grant, preserves emergency stop.
        var promoteResp = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/failover/promote",
            new PromotePrimaryRequest(
                "pg-standby-01",
                ExpectedFencingEpoch: 1,
                FencingConfirmed: true,
                OldPrimaryFencedEvidence: "pg-primary-01 power fenced via IPMI",
                Reason: "Primary host maintenance switchover",
                VerifyArtifactAndKeyConsistency: true,
                TargetArtifactManifestSha256: expectedManifestSha,
                TargetEscrowKeyVersion: escrowVault.ActiveKeyVersion,
                TargetEscrowKeyFingerprintSha256: escrowVault.KeyFingerprintSha256));
        promoteResp.EnsureSuccessStatusCode();
        var promoted = (await promoteResp.Content.ReadFromJsonAsync<PromotePrimaryResponse>())!;
        Assert.True(promoted.Promoted);
        Assert.Equal(2, promoted.NewFencingEpoch);
        Assert.Equal(1, promoted.InvalidatedDeploymentLeases);
        Assert.Equal(1, promoted.RevokedPeerCacheGrants);
        Assert.True(promoted.EmergencyStopRechecked);
        Assert.True(promoted.ResyncHintEmitted);

        // Verify peer cache grant was revoked during failover.
        var validateGrantAfter = (await (await seedClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants/validate",
            new ValidateTransferGrantRequest(activeGrant.GrantId, recvDev.DeviceId, pkg.Sha256, activeGrant.Nonce)))
            .Content.ReadFromJsonAsync<ValidateTransferGrantResponse>())!;
        Assert.False(validateGrantAfter.Valid);

        // Verify resync cursor reflects new epoch & persisted emergency stop.
        var cursor = await recvClient.GetFromJsonAsync<ClusterResyncCursorDto>("/api/v1/ha/resync-cursor");
        Assert.NotNull(cursor);
        Assert.Equal(2, cursor!.FencingEpoch);
        Assert.Equal("pg-standby-01", cursor.PrimaryNodeId);
        Assert.True(cursor.DeploymentsPaused);
        Assert.True(cursor.PollingFallbackRecommended);

        // 5. Failback without pg_rewind verification rejected -> 400; verified failback succeeds -> 200.
        var unverifiedFailback = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/failback/rejoin",
            new FailbackRejoinRequest("pg-primary-01", 2, false, "", "Rejoin"));
        Assert.Equal(HttpStatusCode.BadRequest, unverifiedFailback.StatusCode);

        var okFailback = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/failback/rejoin",
            new FailbackRejoinRequest("pg-primary-01", 2, true, "pg_rewind verified", "Rejoin old primary as standby"));
        okFailback.EnsureSuccessStatusCode();

        // 6. Record RPO/RTO drill & verify HA status + audit trail.
        var drillResp = await adminAll.PostAsJsonAsync(
            "/api/v1/ha/drills",
            new RecordRpoRtoDrillRequest("FailoverAndPitr", 120.5, 42.3, true, true, true, "Verified RPO/RTO"));
        drillResp.EnsureSuccessStatusCode();
        var drill = (await drillResp.Content.ReadFromJsonAsync<RpoRtoDrillRecordDto>())!;
        Assert.True(drill.MeetsRpo);
        Assert.True(drill.MeetsRto);

        var haStatus = await auditor.GetFromJsonAsync<ClusterTopologyStatusDto>("/api/v1/ha/status");
        Assert.NotNull(haStatus);
        Assert.True(haStatus!.Enabled);
        Assert.Equal(2, haStatus.FencingEpoch);
        Assert.True(haStatus.DeploymentsPaused);

        var auditPage = await auditor.GetFromJsonAsync<PagedResponse<AuditEventDto>>("/api/v1/audit?page=1&pageSize=100");
        Assert.NotNull(auditPage);
        Assert.Contains(auditPage!.Items, e => e.Action == "HaPrimaryPromoted");
        Assert.Contains(auditPage.Items, e => e.Action == "HaStandbyRejoined");
        Assert.Contains(auditPage.Items, e => e.Action == "HaDrillRecorded");
    }

    private static async Task<EnrollDeviceResponse> EnrollDeviceAsync(
        WebApplicationFactory<Program> factory,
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

    private static async Task SendHeartbeatAsync(HttpClient deviceClient, string hostname)
    {
        var resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(Guid.NewGuid(), "1.2.3", ["deployments"], [], hostname, false, null));
        resp.EnsureSuccessStatusCode();
    }

    private static async Task<PackageUploadResponse> UploadPackageAsync(HttpClient client, byte[] bytes, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(content, "file", fileName);
        var resp = await client.PostAsync("/api/v1/packages", form);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<PackageUploadResponse>())!;
    }

    private static async Task<SoftwareProductDto> CreateProductAsync(
        HttpClient client,
        string name,
        string publisher,
        string versionScheme,
        string matchPattern)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/software/products",
            new CreateSoftwareProductRequest(name, publisher, versionScheme, matchPattern, null));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SoftwareProductDto>())!;
    }

    private static async Task<SoftwareReleaseDto> CreateReleaseAsync(
        HttpClient client,
        Guid productId,
        string version,
        string validationRef,
        string packageSha256)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/software/releases",
            new CreateSoftwareReleaseRequest(productId, version, validationRef, packageSha256));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SoftwareReleaseDto>())!;
    }

    private static async Task ApproveReleaseAsync(HttpClient approverClient, Guid releaseId)
    {
        var resp = await approverClient.PostAsJsonAsync(
            $"/api/v1/software/releases/{releaseId:D}/approve",
            new ApproveSoftwareReleaseRequest("Approved for E13 test"));
        resp.EnsureSuccessStatusCode();
    }
}
