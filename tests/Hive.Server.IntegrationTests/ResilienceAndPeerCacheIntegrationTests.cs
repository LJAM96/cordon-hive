using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Hive.Infrastructure.Migrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class ResilienceAndPeerCacheIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedResilienceAndPeerCacheMigrationAfterLaboratoryMapping()
    {
        var sqlResources = typeof(PostgreSqlMigrationRunner).Assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(sqlResources, r => r.EndsWith("0014_ResilienceAndPeerCache.sql", StringComparison.Ordinal));
        var labIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0013_LaboratoryMapping.sql", StringComparison.Ordinal));
        var resIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0014_ResilienceAndPeerCache.sql", StringComparison.Ordinal));
        Assert.True(labIdx >= 0 && resIdx > labIdx);
    }

    [Fact]
    public async Task E11_ResilientEventIngest_DeduplicatesLostAckReplays_RejectsSecrets_AndReportsCapacity()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-examiner", "Examiner", "site-a");
        var device = await EnrollDeviceAsync(factory, admin, "site-a", "WS-RES-01", "THUMB-RES-01");
        using var devClient = factory.CreateDeviceClient("THUMB-RES-01");

        var now = factory.Clock.GetUtcNow();
        var bootId = Guid.NewGuid();
        var ev1 = new ResilientEventEnvelopeDto(Guid.NewGuid(), device.DeviceId, bootId, 1, "protection_state", "agent", 1, true, now, null, "{\"locked\":true}");
        var ev2 = new ResilientEventEnvelopeDto(Guid.NewGuid(), device.DeviceId, bootId, 2, "telemetry_batch", "agent", 1, false, now.AddSeconds(5), null, "{\"cpu\":22.0}");
        var badSecret = new ResilientEventEnvelopeDto(Guid.NewGuid(), device.DeviceId, bootId, 3, "health_event", "agent", 1, false, now.AddSeconds(6), null, "{\"password\":\"leaked\"}");

        var queueHealth = new LocalQueueHealthDto(3, 1, 2, 1024, 1_000_000, 4, 1, 2, true, "Critical space warning", now.AddMinutes(-5), now, now);

        var resp1 = await devClient.PostAsJsonAsync(
            "/api/v1/agent/resilient-events",
            new IngestResilientEventsRequest([ev1, ev2, badSecret], queueHealth));
        resp1.EnsureSuccessStatusCode();
        var body1 = (await resp1.Content.ReadFromJsonAsync<IngestResilientEventsResponse>())!;
        Assert.Equal(2, body1.AcceptedCount);
        Assert.Equal(0, body1.DuplicateCount);
        Assert.Equal(1, body1.RejectedCount);
        Assert.Contains("forbidden_credential_data", body1.Rejections.Select(r => r.ReasonCode));

        // Simulate lost ACK replay of same EventId (ev1) and same BootId+SequenceNumber with new EventId (ev2Replay)
        var ev2Replay = ev2 with { EventId = Guid.NewGuid() };
        var resp2 = await devClient.PostAsJsonAsync(
            "/api/v1/agent/resilient-events",
            new IngestResilientEventsRequest([ev1, ev2Replay], queueHealth));
        resp2.EnsureSuccessStatusCode();
        var body2 = (await resp2.Content.ReadFromJsonAsync<IngestResilientEventsResponse>())!;
        Assert.Equal(0, body2.AcceptedCount);
        Assert.Equal(2, body2.DuplicateCount);

        // Examiner cannot read operations capacity -> 403
        var forbiddenCap = await examiner.GetAsync("/api/v1/operations/capacity");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCap.StatusCode);

        // Admin reads capacity snapshot reflecting degraded queue, dropped routine items, and dedup total
        var capResp = await admin.GetAsync("/api/v1/operations/capacity");
        capResp.EnsureSuccessStatusCode();
        var cap = (await capResp.Content.ReadFromJsonAsync<CapacitySnapshotDto>())!;
        Assert.Equal(1, cap.TotalDevices);
        Assert.Equal(1, cap.DevicesWithDegradedQueues);
        Assert.Equal(4, cap.TotalReportedDroppedRoutineItems);
        Assert.Equal(2, cap.DeduplicatedEventsTotal);
    }

    [Fact]
    public async Task E11_ReconnectNegotiation_ThrottlesStorms_AndValidatesUserIntentConflicts()
    {
        await using var factory = new HiveServerFactory
        {
            MaxReconnectPerMinuteFleet = 3,
            MaxReconnectPerMinutePerDevice = 2
        };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var userA = factory.CreateUserClient("S-1-5-21-user-a", "Supervisor", "site-a");
        var dev = await EnrollDeviceAsync(factory, admin, "site-a", "WS-THROTTLE-01", "THUMB-THROTTLE-01");
        using var devClient = factory.CreateDeviceClient("THUMB-THROTTLE-01");

        var now = factory.Clock.GetUtcNow();
        var negReq = new ReconnectNegotiationRequest(
            "0.1.0",
            ProtocolConstants.ProtocolVersion,
            Guid.NewGuid(),
            0,
            new LocalQueueHealthDto(0, 0, 0, 0, 1024, 0, 0, 0, false, null, now, null, now));

        var r1 = await devClient.PostAsJsonAsync("/api/v1/agent/reconnect-negotiate", negReq);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var neg1 = (await r1.Content.ReadFromJsonAsync<ReconnectNegotiationResponse>())!;
        Assert.False(neg1.PeerCacheEnabled); // Default disabled

        var r2 = await devClient.PostAsJsonAsync("/api/v1/agent/reconnect-negotiate", negReq);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

        // 3rd attempt within 60s exceeds per-device limit (2) -> 429 TooManyRequests + Retry-After
        var r3 = await devClient.PostAsJsonAsync("/api/v1/agent/reconnect-negotiate", negReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
        Assert.True(r3.Headers.Contains("Retry-After"));

        // Create an asset at RowVersion 1, then mutate it to RowVersion 2 so offline intent at ExpectedVersion 1 triggers explicit conflict review.
        var createAsset = await userA.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest("AST-RES-1", "Workstation", "site-a", "Dell", "Latitude", "SN-1"));
        createAsset.EnsureSuccessStatusCode();
        var asset = (await createAsset.Content.ReadFromJsonAsync<AssetDetailDto>())!;

        var transitionResp = await userA.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/transition",
            new TransitionAssetStatusRequest("Available", "Made available while user offline", asset.RowVersion, null));
        transitionResp.EnsureSuccessStatusCode();
        var updatedAsset = (await transitionResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.True(updatedAsset.RowVersion > asset.RowVersion);

        var validateResp = await userA.PostAsJsonAsync(
            "/api/v1/resilience/intents/validate",
            new ValidateUserIntentsRequest(
            [
                new UserIntentSubmissionDto("intent-stale", "S-1-5-21-user-a", "asset", asset.AssetId, asset.RowVersion, "idem-stale", now),
                new UserIntentSubmissionDto("intent-fresh", "S-1-5-21-user-a", "asset", asset.AssetId, updatedAsset.RowVersion, "idem-fresh", now)
            ]));
        validateResp.EnsureSuccessStatusCode();
        var validation = (await validateResp.Content.ReadFromJsonAsync<ValidateUserIntentsResponse>())!;
        Assert.Single(validation.EligibleIntentIds);
        Assert.Equal("intent-fresh", validation.EligibleIntentIds[0]);
        var conflict = Assert.Single(validation.Conflicts);
        Assert.Equal("intent-stale", conflict.IntentId);
        Assert.Equal("version_conflict", conflict.ReasonCode);
        Assert.True(conflict.RequiresUserReview);
    }

    [Fact]
    public async Task E12_DefaultDisabled_DeniesHostApprovalAndGrantsWithCentralFallback()
    {
        await using var factory = new HiveServerFactory { EnablePeerPackageCache = false };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        var ws = await EnrollDeviceAsync(factory, admin, "site-a", "WS-DEF-01", "THUMB-DEF-01");
        using var devClient = factory.CreateDeviceClient("THUMB-DEF-01");

        var status = await admin.GetFromJsonAsync<PeerCacheStatusDto>("/api/v1/peer-cache/status");
        Assert.NotNull(status);
        Assert.False(status!.Enabled);

        var approveResp = await admin.PostAsJsonAsync(
            "/api/v1/peer-cache/hosts/approve",
            new ApproveCacheHostRequest(ws.DeviceId, "lab-general", "https://10.10.1.5:8443", "eth0", 10_000_000, 100, "LIC-OK"));
        Assert.Equal(HttpStatusCode.BadRequest, approveResp.StatusCode);

        var grantResp = await devClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants",
            new RequestTransferGrantRequest(Guid.NewGuid(), new string('a', 64), "lab-general"));
        grantResp.EnsureSuccessStatusCode();
        var grantBody = (await grantResp.Content.ReadFromJsonAsync<TransferGrantIssuanceResponse>())!;
        Assert.False(grantBody.PeerEligible);
        Assert.Equal("peer_cache_disabled", grantBody.ReasonCode);
        Assert.StartsWith("/api/v1/packages/", grantBody.CentralFallbackPath);
    }

    [Fact]
    public async Task E12_EndToEnd_HostApproval_Grants_ZoneIsolation_OnlineValidation_Quarantine_AndKillSwitch()
    {
        await using var factory = new HiveServerFactory { EnablePeerPackageCache = true };
        using var adminA = factory.CreateUserClient("S-1-5-21-admin-a", "Administrator", "site-a");
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin-all", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-examiner", "Examiner", "site-a");

        var sourceWs = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-SEED-01", "THUMB-SEED-01");
        var receiverWs = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-RECV-01", "THUMB-RECV-01");
        var siteBWs = await EnrollDeviceAsync(factory, adminAll, "site-b", "WS-SITEB-01", "THUMB-SITEB-01");

        using var sourceClient = factory.CreateDeviceClient("THUMB-SEED-01");
        using var receiverClient = factory.CreateDeviceClient("THUMB-RECV-01");
        using var siteBClient = factory.CreateDeviceClient("THUMB-SITEB-01");

        // Heartbeats keep source healthy and unprotected
        await SendHeartbeatAsync(sourceClient, "WS-SEED-01", protectedModeActive: false);
        await SendHeartbeatAsync(receiverClient, "WS-RECV-01", protectedModeActive: false);
        await SendHeartbeatAsync(siteBClient, "WS-SITEB-01", protectedModeActive: false);

        // Upload, create product/release, approve & sign package
        var pkgBytes = Encoding.UTF8.GetBytes("SIGNED-INSTALLER-PAYLOAD-FOR-PEER-CACHE");
        var pkg = await UploadPackageAsync(swAdmin, pkgBytes, "forensic-tool.msi");
        var prod = await CreateProductAsync(swAdmin, "Tool", "Vendor", "NumericSegments", "Tool");
        var rel = await CreateReleaseAsync(swAdmin, prod.ProductId, "1.0.0", "VAL-1", pkg.Sha256);
        await ApproveReleaseAsync(swApprover, rel.ReleaseId);
        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{rel.ReleaseId:D}/sign", new SignReleaseRequest())).EnsureSuccessStatusCode();

        // Examiner cannot approve or list peer cache hosts -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.PostAsJsonAsync(
            "/api/v1/peer-cache/hosts/approve",
            new ApproveCacheHostRequest(sourceWs.DeviceId, "lab-ops", "https://10.20.0.5:8443", "eth0", 10_000_000, 100, "LIC-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.GetAsync("/api/v1/peer-cache/hosts")).StatusCode);

        // Public IP and Evidence security zone rejected -> 400
        Assert.Equal(HttpStatusCode.BadRequest, (await adminA.PostAsJsonAsync(
            "/api/v1/peer-cache/hosts/approve",
            new ApproveCacheHostRequest(sourceWs.DeviceId, "lab-ops", "https://8.8.8.8:8443", "eth0", 10_000_000, 100, "LIC-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await adminA.PostAsJsonAsync(
            "/api/v1/peer-cache/hosts/approve",
            new ApproveCacheHostRequest(sourceWs.DeviceId, "evidence", "https://10.20.0.5:8443", "eth0", 10_000_000, 100, "LIC-1"))).StatusCode);

        // Valid approval succeeds
        var approveResp = await adminA.PostAsJsonAsync(
            "/api/v1/peer-cache/hosts/approve",
            new ApproveCacheHostRequest(sourceWs.DeviceId, "lab-ops", "https://10.20.0.5:8443", "eth0", 10_000_000, 100, "LIC-CORP-2026"));
        approveResp.EnsureSuccessStatusCode();

        // Advertise verified digest
        var adResp = await sourceClient.PostAsJsonAsync(
            "/api/v1/agent/cache-advertisements",
            new AdvertiseCachePackageRequest(pkg.Id, pkg.Sha256, pkg.SizeBytes, 120));
        adResp.EnsureSuccessStatusCode();

        // Cross-site & cross-zone & metered requests fall back cleanly
        var crossSiteGrant = (await (await siteBClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants",
            new RequestTransferGrantRequest(pkg.Id, pkg.Sha256, "lab-ops"))).Content.ReadFromJsonAsync<TransferGrantIssuanceResponse>())!;
        Assert.False(crossSiteGrant.PeerEligible);

        var crossZoneGrant = (await (await receiverClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants",
            new RequestTransferGrantRequest(pkg.Id, pkg.Sha256, "other-zone"))).Content.ReadFromJsonAsync<TransferGrantIssuanceResponse>())!;
        Assert.False(crossZoneGrant.PeerEligible);
        Assert.Equal("security_zone_mismatch", crossZoneGrant.ReasonCode);

        var meteredGrant = (await (await receiverClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants",
            new RequestTransferGrantRequest(pkg.Id, pkg.Sha256, "lab-ops", IsMeteredConnection: true))).Content.ReadFromJsonAsync<TransferGrantIssuanceResponse>())!;
        Assert.False(meteredGrant.PeerEligible);
        Assert.Equal("metered_connection_disallowed", meteredGrant.ReasonCode);

        // Valid same-site, same-zone request issues signed grant
        var grantResp = await receiverClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants",
            new RequestTransferGrantRequest(pkg.Id, pkg.Sha256, "lab-ops"));
        grantResp.EnsureSuccessStatusCode();
        var issued = (await grantResp.Content.ReadFromJsonAsync<TransferGrantIssuanceResponse>())!;
        Assert.True(issued.PeerEligible);
        Assert.NotNull(issued.Grant);
        Assert.Equal(sourceWs.DeviceId, issued.Grant!.SourceDeviceId);

        // Online grant validation succeeds
        var valOk = (await (await sourceClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants/validate",
            new ValidateTransferGrantRequest(issued.Grant.GrantId, receiverWs.DeviceId, pkg.Sha256, issued.Grant.Nonce)))
            .Content.ReadFromJsonAsync<ValidateTransferGrantResponse>())!;
        Assert.True(valOk.Valid);

        // Reporting CorruptHash automatically quarantines source host & revokes active grants
        var corruptEventResp = await receiverClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-events",
            new ReportTransferEventRequest(
                issued.Grant.GrantId,
                sourceWs.DeviceId,
                pkg.Id,
                pkg.Sha256,
                0,
                150,
                UsedCentralFallback: true,
                Outcome: "CorruptHash",
                ReasonCode: "sha256_mismatch",
                QuarantineSourceSuggested: true));
        corruptEventResp.EnsureSuccessStatusCode();

        // Online validation now fails closed because source was quarantined & grant revoked
        var valAfterQuarantine = (await (await sourceClient.PostAsJsonAsync(
            "/api/v1/agent/package-transfer-grants/validate",
            new ValidateTransferGrantRequest(issued.Grant.GrantId, receiverWs.DeviceId, pkg.Sha256, issued.Grant.Nonce)))
            .Content.ReadFromJsonAsync<ValidateTransferGrantResponse>())!;
        Assert.False(valAfterQuarantine.Valid);

        var hosts = await adminA.GetFromJsonAsync<IReadOnlyList<CacheHostDto>>("/api/v1/peer-cache/hosts");
        Assert.NotNull(hosts);
        var quarantined = Assert.Single(hosts!);
        Assert.True(quarantined.IsQuarantined);

        // Kill switch activates & audits
        var killResp = await adminAll.PostAsJsonAsync(
            "/api/v1/peer-cache/kill-switch",
            new PeerCacheKillSwitchRequest(EnableKillSwitch: true, RevokeActiveGrants: true, "Emergency incident drill"));
        killResp.EnsureSuccessStatusCode();
        var statusAfterKill = (await adminAll.GetFromJsonAsync<PeerCacheStatusDto>("/api/v1/peer-cache/status"))!;
        Assert.True(statusAfterKill.KillSwitchActive);
        Assert.Equal(1, statusAfterKill.QuarantinedHostCount);
        Assert.Equal(1, statusAfterKill.CorruptPeerEventsTotal);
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

    private static async Task SendHeartbeatAsync(HttpClient deviceClient, string hostname, bool protectedModeActive)
    {
        var resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(
                Guid.NewGuid(),
                "1.2.3",
                ["deployments"],
                Array.Empty<ObservedSessionDto>(),
                hostname,
                protectedModeActive,
                protectedModeActive ? "Active forensic job" : null));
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
            new ApproveSoftwareReleaseRequest("Approved for E12 test"));
        resp.EnsureSuccessStatusCode();
    }
}
