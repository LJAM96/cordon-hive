using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Domain.Power;
using Hive.Infrastructure.Migrations;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class PowerWakeOnLanIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedPowerWakeOnLanMigrationAfterSignedLifecycle()
    {
        var sqlResources = typeof(PostgreSqlMigrationRunner).Assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(sqlResources, r => r.EndsWith("0010_PowerWakeOnLan.sql", StringComparison.Ordinal));
        var lifecycleIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0009_SignedLifecycle.sql", StringComparison.Ordinal));
        var powerIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0010_PowerWakeOnLan.sql", StringComparison.Ordinal));
        Assert.True(lifecycleIdx >= 0 && powerIdx > lifecycleIdx);
    }

    [Fact]
    public async Task WakeCapabilities_Validation_Approval_And_FailClosedMacChange()
    {
        await using var factory = new HiveServerFactory();
        using var adminA = factory.CreateUserClient("S-1-5-21-admin-a", "Administrator", "site-a");
        using var supervisorA = factory.CreateUserClient("S-1-5-21-sup-a", "Supervisor", "site-a");

        var target = await EnrollDeviceAsync(factory, adminA, "site-a", "WS-WOL-01", "THUMB-WOL-01");
        using var targetClient = factory.CreateDeviceClient("THUMB-WOL-01");

        // Public IP subnet rejected -> 400
        var publicSubnetResp = await targetClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest("eth0", "AA:BB:CC:DD:EE:01", "8.8.8.0/24", "8.8.8.255", "S3", "S4", "S5", true));
        Assert.Equal(HttpStatusCode.BadRequest, publicSubnetResp.StatusCode);

        // Global broadcast 255.255.255.255 rejected -> 400
        var globalBcastResp = await targetClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest("eth0", "AA:BB:CC:DD:EE:01", "10.20.30.0/24", "255.255.255.255", "S3", "S4", "S5", true));
        Assert.Equal(HttpStatusCode.BadRequest, globalBcastResp.StatusCode);

        // Valid private capability reported -> IsApproved = false
        var reportResp = await targetClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest("eth0", "aa-bb-cc-dd-ee-01", "10.20.30.0/24", "10.20.30.255", "S3", "S4", "S5", true));
        Assert.Equal(HttpStatusCode.OK, reportResp.StatusCode);
        var reported = (await reportResp.Content.ReadFromJsonAsync<WakeCapabilityDto>())!;
        Assert.Equal("AA:BB:CC:DD:EE:01", reported.MacAddress);
        Assert.False(reported.IsApproved);

        // Unapproved target wake request denied -> 409 Conflict
        var unapprovedWake = await supervisorA.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake",
            new CreateWakeRequest("Morning imaging"));
        Assert.Equal(HttpStatusCode.Conflict, unapprovedWake.StatusCode);

        // Evidence zone tag relay rejected -> 400
        var evidenceRelayResp = await adminA.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake-capability/approve",
            new ApproveWakeCapabilityRequest("AA:BB:CC:DD:EE:01", "10.20.30.0/24", "10.20.30.255", IsApprovedRelay: true, RelayZoneTag: "Evidence-VLAN"));
        Assert.Equal(HttpStatusCode.BadRequest, evidenceRelayResp.StatusCode);

        // Approve public IP or 255.255.255.255 rejected -> 400
        var approvePublicResp = await adminA.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake-capability/approve",
            new ApproveWakeCapabilityRequest("AA:BB:CC:DD:EE:01", "198.51.100.0/24", "198.51.100.255", IsApprovedRelay: false));
        Assert.Equal(HttpStatusCode.BadRequest, approvePublicResp.StatusCode);

        // Valid admin approval succeeds
        var approveResp = await adminA.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake-capability/approve",
            new ApproveWakeCapabilityRequest("AA:BB:CC:DD:EE:01", "10.20.30.0/24", "10.20.30.255", IsApprovedRelay: true, RelayZoneTag: "Lab-Ops"));
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        var approved = (await approveResp.Content.ReadFromJsonAsync<WakeCapabilityDto>())!;
        Assert.True(approved.IsApproved);
        Assert.True(approved.IsApprovedRelay);

        // Re-reporting identical network identity preserves approval; changing MAC resets approval (fail closed)
        var unchangedReport = await targetClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest("eth0", "AA:BB:CC:DD:EE:01", "10.20.30.0/24", "10.20.30.255", "S3", "S4", "S5", true));
        Assert.True((await unchangedReport.Content.ReadFromJsonAsync<WakeCapabilityDto>())!.IsApproved);

        var spoofedMacReport = await targetClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest("eth0", "AA:BB:CC:DD:EE:99", "10.20.30.0/24", "10.20.30.255", "S3", "S4", "S5", true));
        var spoofedDto = (await spoofedMacReport.Content.ReadFromJsonAsync<WakeCapabilityDto>())!;
        Assert.False(spoofedDto.IsApproved);
        Assert.False(spoofedDto.IsApprovedRelay);
    }

    [Fact]
    public async Task RelaySelection_SkipsWrongSubnetOfflineAndWireless_AndSelectsValidSameSubnetWiredRelay()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var remoteUser = factory.CreateUserClient("S-1-5-21-ra", "RemoteAccess", "site-a");

        // Target workstation in 10.10.1.0/24
        var target = await EnrollDeviceAsync(factory, admin, "site-a", "WS-TGT-01", "THUMB-TGT-01");
        using var targetClient = factory.CreateDeviceClient("THUMB-TGT-01");
        await ReportAndApproveAsync(targetClient, admin, target.DeviceId, "AA:11:22:33:44:01", "10.10.1.0/24", "10.10.1.255", isWired: true, isRelay: false);

        // Relay 1: wrong subnet (10.10.2.0/24), online & wired
        var wrongSubnetRelay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-REL-SUBNET", "THUMB-REL-SUBNET");
        using var wrongSubnetClient = factory.CreateDeviceClient("THUMB-REL-SUBNET");
        await SendHeartbeatAsync(wrongSubnetClient, "WS-REL-SUBNET");
        await ReportAndApproveAsync(wrongSubnetClient, admin, wrongSubnetRelay.DeviceId, "AA:11:22:33:44:02", "10.10.2.0/24", "10.10.2.255", isWired: true, isRelay: true);

        // Relay 2: same subnet, online, but wireless (isWired = false)
        var wirelessRelay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-REL-WIFI", "THUMB-REL-WIFI");
        using var wirelessClient = factory.CreateDeviceClient("THUMB-REL-WIFI");
        await SendHeartbeatAsync(wirelessClient, "WS-REL-WIFI");
        await ReportAndApproveAsync(wirelessClient, admin, wirelessRelay.DeviceId, "AA:11:22:33:44:03", "10.10.1.0/24", "10.10.1.255", isWired: false, isRelay: true);

        // Relay 3: same subnet, wired, approved, but offline (no heartbeat)
        var offlineRelay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-REL-OFFLINE", "THUMB-REL-OFFLINE");
        using var offlineClient = factory.CreateDeviceClient("THUMB-REL-OFFLINE");
        await ReportAndApproveAsync(offlineClient, admin, offlineRelay.DeviceId, "AA:11:22:33:44:04", "10.10.1.0/24", "10.10.1.255", isWired: true, isRelay: true);

        // No eligible relay yet -> 409
        var noRelayResp = await remoteUser.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake",
            new CreateWakeRequest("Need remote access"));
        Assert.Equal(HttpStatusCode.Conflict, noRelayResp.StatusCode);

        // Relay 4: same subnet, wired, online, approved, non-evidence -> selected!
        var validRelay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-REL-VALID", "THUMB-REL-VALID");
        using var validClient = factory.CreateDeviceClient("THUMB-REL-VALID");
        await SendHeartbeatAsync(validClient, "WS-REL-VALID");
        await ReportAndApproveAsync(validClient, admin, validRelay.DeviceId, "AA:11:22:33:44:05", "10.10.1.0/24", "10.10.1.255", isWired: true, isRelay: true, zoneTag: "Corp-Wired");

        var wakeResp = await remoteUser.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake",
            new CreateWakeRequest("Need remote access", FollowUpRdpRequested: true));
        Assert.Equal(HttpStatusCode.Created, wakeResp.StatusCode);
        var wake = (await wakeResp.Content.ReadFromJsonAsync<WakeRequestDto>())!;
        Assert.Equal("Queued", wake.State);
        Assert.Equal(validRelay.DeviceId, wake.AssignedRelayDeviceId);
        Assert.True(wake.FollowUpRdpRequested);

        // Wireless relay gets empty permits list
        var wirelessPermits = await wirelessClient.GetFromJsonAsync<AgentWakePermitsResponse>("/api/v1/agent/wake-permits");
        Assert.NotNull(wirelessPermits);
        Assert.Empty(wirelessPermits.Permits);
    }

    [Fact]
    public async Task EndToEndWakeLifecycle_PermitVerify_SentTransitionsToAwaitingHeartbeat_HeartbeatConfirms()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");

        var target = await EnrollDeviceAsync(factory, admin, "site-a", "WS-E2E-TGT", "THUMB-E2E-TGT");
        var relay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-E2E-REL", "THUMB-E2E-REL");
        var otherRelay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-E2E-OTHER", "THUMB-E2E-OTHER");

        using var targetClient = factory.CreateDeviceClient("THUMB-E2E-TGT");
        using var relayClient = factory.CreateDeviceClient("THUMB-E2E-REL");
        using var otherRelayClient = factory.CreateDeviceClient("THUMB-E2E-OTHER");

        await SendHeartbeatAsync(relayClient, "WS-E2E-REL");
        await ReportAndApproveAsync(targetClient, admin, target.DeviceId, "00:11:22:33:44:55", "192.168.50.0/24", "192.168.50.255", isWired: true, isRelay: false);
        await ReportAndApproveAsync(relayClient, admin, relay.DeviceId, "00:11:22:33:44:66", "192.168.50.0/24", "192.168.50.255", isWired: true, isRelay: true);

        var wakeResp = await supervisor.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake",
            new CreateWakeRequest("Remote forensic review", FollowUpRdpRequested: true));
        Assert.Equal(HttpStatusCode.Created, wakeResp.StatusCode);
        var wake = (await wakeResp.Content.ReadFromJsonAsync<WakeRequestDto>())!;
        Assert.Equal(relay.DeviceId, wake.AssignedRelayDeviceId);

        // Relay polls permits and verifies ECDSA signature via WakePermitCrypto.Verify
        var permitsResp = await relayClient.GetFromJsonAsync<AgentWakePermitsResponse>("/api/v1/agent/wake-permits");
        Assert.NotNull(permitsResp);
        var permit = Assert.Single(permitsResp.Permits);
        Assert.Equal(wake.WakeRequestId, permit.WakeRequestId);
        Assert.Equal("00:11:22:33:44:55", permit.TargetMacAddress);
        Assert.True(WakePermitCrypto.Verify(
            permit,
            permitsResp.PermitSigningPublicKeyPem,
            relay.DeviceId,
            factory.Clock.GetUtcNow(),
            out var verifyReason));
        Assert.Equal("permit_valid", verifyReason);

        // Wrong relay attempting to report attempt -> 403 Forbidden
        var wrongRelayAttempt = await otherRelayClient.PostAsJsonAsync(
            $"/api/v1/agent/wake/{wake.WakeRequestId:D}/attempt",
            new ReportWakeAttemptRequest(permit.PermitId, "Sent", "Spoofed"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongRelayAttempt.StatusCode);

        // Relay reports "Sent" -> transitions to AwaitingHeartbeat (NEVER Confirmed!)
        factory.Clock.Advance(TimeSpan.FromSeconds(10));
        var sentResp = await relayClient.PostAsJsonAsync(
            $"/api/v1/agent/wake/{wake.WakeRequestId:D}/attempt",
            new ReportWakeAttemptRequest(permit.PermitId, "Sent", "Magic packet sent via eth0"));
        Assert.Equal(HttpStatusCode.OK, sentResp.StatusCode);
        var awaiting = (await sentResp.Content.ReadFromJsonAsync<WakeRequestDto>())!;
        Assert.Equal("AwaitingHeartbeat", awaiting.State);
        Assert.NotNull(awaiting.SentAtUtc);
        Assert.Null(awaiting.ConfirmedAtUtc);

        // Relay cannot report "Confirmed" directly -> 400
        var invalidOutcome = await relayClient.PostAsJsonAsync(
            $"/api/v1/agent/wake/{wake.WakeRequestId:D}/attempt",
            new ReportWakeAttemptRequest(permit.PermitId, "Confirmed", "Fake"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidOutcome.StatusCode);

        // Target sends authenticated heartbeat -> automatically transitions to Confirmed with ConfirmedAtUtc!
        factory.Clock.Advance(TimeSpan.FromSeconds(25));
        var expectedConfirmTime = factory.Clock.GetUtcNow();
        await SendHeartbeatAsync(targetClient, "WS-E2E-TGT");

        var confirmed = await supervisor.GetFromJsonAsync<WakeRequestDto>($"/api/v1/wake-requests/{wake.WakeRequestId:D}");
        Assert.NotNull(confirmed);
        Assert.Equal("Confirmed", confirmed.State);
        Assert.Equal(expectedConfirmTime, confirmed.ConfirmedAtUtc);

        // Expired queued wake transitions to Timeout when relay polls
        var shortWakeResp = await supervisor.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake",
            new CreateWakeRequest("Short expiry wake", ExpiryMinutes: 2));
        Assert.Equal(HttpStatusCode.Created, shortWakeResp.StatusCode);
        var shortWake = (await shortWakeResp.Content.ReadFromJsonAsync<WakeRequestDto>())!;

        factory.Clock.Advance(TimeSpan.FromMinutes(3));
        await SendHeartbeatAsync(relayClient, "WS-E2E-REL");
        var postExpiryPermits = await relayClient.GetFromJsonAsync<AgentWakePermitsResponse>("/api/v1/agent/wake-permits");
        Assert.NotNull(postExpiryPermits);
        Assert.Empty(postExpiryPermits.Permits);

        var timedOut = await supervisor.GetFromJsonAsync<WakeRequestDto>($"/api/v1/wake-requests/{shortWake.WakeRequestId:D}");
        Assert.NotNull(timedOut);
        Assert.Equal("Timeout", timedOut.State);
    }

    [Fact]
    public async Task RateLimit_BulkWake_Cancel_And_AuthorizationBoundaries()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supA = factory.CreateUserClient("S-1-5-21-sup-a", "Supervisor", "site-a");
        using var supB = factory.CreateUserClient("S-1-5-21-sup-b", "Supervisor", "site-b");
        using var examinerA = factory.CreateUserClient("S-1-5-21-exam-a", "Examiner", "site-a");

        var target1 = await EnrollDeviceAsync(factory, admin, "site-a", "WS-RL-1", "THUMB-RL-1");
        var target2 = await EnrollDeviceAsync(factory, admin, "site-a", "WS-RL-2", "THUMB-RL-2");
        var targetB = await EnrollDeviceAsync(factory, admin, "site-b", "WS-RL-B", "THUMB-RL-B");
        var relay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-RL-REL", "THUMB-RL-REL");

        using var t1Client = factory.CreateDeviceClient("THUMB-RL-1");
        using var t2Client = factory.CreateDeviceClient("THUMB-RL-2");
        using var tbClient = factory.CreateDeviceClient("THUMB-RL-B");
        using var relayClient = factory.CreateDeviceClient("THUMB-RL-REL");

        await SendHeartbeatAsync(relayClient, "WS-RL-REL");
        await ReportAndApproveAsync(t1Client, admin, target1.DeviceId, "02:00:00:00:00:01", "172.16.10.0/24", "172.16.10.255", isWired: true, isRelay: false);
        await ReportAndApproveAsync(t2Client, admin, target2.DeviceId, "02:00:00:00:00:02", "172.16.10.0/24", "172.16.10.255", isWired: true, isRelay: false);
        await ReportAndApproveAsync(tbClient, admin, targetB.DeviceId, "02:00:00:00:00:03", "172.16.10.0/24", "172.16.10.255", isWired: true, isRelay: false);
        await ReportAndApproveAsync(relayClient, admin, relay.DeviceId, "02:00:00:00:00:09", "172.16.10.0/24", "172.16.10.255", isWired: true, isRelay: true);

        // Examiner cannot request wake, approve capability, or list/cancel wake requests -> 403
        Assert.Equal(HttpStatusCode.Forbidden,
            (await examinerA.PostAsJsonAsync($"/api/v1/workstations/{target1.DeviceId:D}/wake", new CreateWakeRequest("Examiner test"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await examinerA.PostAsJsonAsync($"/api/v1/workstations/{target1.DeviceId:D}/wake-capability/approve",
                new ApproveWakeCapabilityRequest("02:00:00:00:00:01", "172.16.10.0/24", "172.16.10.255", false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await examinerA.GetAsync("/api/v1/wake-requests")).StatusCode);

        // Wrong-site supervisor cannot wake site-a workstation -> 403
        Assert.Equal(HttpStatusCode.Forbidden,
            (await supB.PostAsJsonAsync($"/api/v1/workstations/{target1.DeviceId:D}/wake", new CreateWakeRequest("Cross site"))).StatusCode);

        // Idempotent replay works without creating duplicate or consuming extra rate-limit slots
        var idemResp1 = await supA.PostAsJsonAsync(
            $"/api/v1/workstations/{target1.DeviceId:D}/wake",
            new CreateWakeRequest("Wake #1", IdempotencyKey: "req-idem-1"));
        Assert.Equal(HttpStatusCode.Created, idemResp1.StatusCode);
        var req1 = (await idemResp1.Content.ReadFromJsonAsync<WakeRequestDto>())!;

        var idemReplay = await supA.PostAsJsonAsync(
            $"/api/v1/workstations/{target1.DeviceId:D}/wake",
            new CreateWakeRequest("Wake #1", IdempotencyKey: "req-idem-1"));
        Assert.Equal(HttpStatusCode.OK, idemReplay.StatusCode);
        Assert.Equal(req1.WakeRequestId, (await idemReplay.Content.ReadFromJsonAsync<WakeRequestDto>())!.WakeRequestId);

        // Create 4 more requests (total 5 in 15m); 6th returns 429 TooManyRequests
        for (var i = 2; i <= 5; i++)
        {
            var okResp = await supA.PostAsJsonAsync(
                $"/api/v1/workstations/{target1.DeviceId:D}/wake",
                new CreateWakeRequest($"Wake #{i}"));
            Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
        }

        var rateLimitedResp = await supA.PostAsJsonAsync(
            $"/api/v1/workstations/{target1.DeviceId:D}/wake",
            new CreateWakeRequest("Wake #6"));
        Assert.Equal(HttpStatusCode.TooManyRequests, rateLimitedResp.StatusCode);

        // Cancel queued wake #1 works; wrong-site supervisor -> 403; examiner -> 403
        Assert.Equal(HttpStatusCode.Forbidden,
            (await supB.PostAsync($"/api/v1/wake-requests/{req1.WakeRequestId:D}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await examinerA.PostAsync($"/api/v1/wake-requests/{req1.WakeRequestId:D}/cancel", null)).StatusCode);

        var cancelResp = await supA.PostAsync($"/api/v1/wake-requests/{req1.WakeRequestId:D}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
        Assert.Equal("Cancelled", (await cancelResp.Content.ReadFromJsonAsync<WakeRequestDto>())!.State);

        // Bulk wake requires Confirmed == true -> 400
        var unconfirmedBulk = await supA.PostAsJsonAsync(
            "/api/v1/wake-requests/bulk",
            new BulkWakeRequest("site-a", new[] { target2.DeviceId }, "Batch wake", Confirmed: false));
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmedBulk.StatusCode);

        // Bulk wake isolates cross-site and missing targets cleanly into Rejections
        var missingId = Guid.NewGuid();
        var bulkResp = await supA.PostAsJsonAsync(
            "/api/v1/wake-requests/bulk",
            new BulkWakeRequest(
                "site-a",
                new[] { target2.DeviceId, targetB.DeviceId, missingId },
                "Batch wake",
                Confirmed: true));
        Assert.Equal(HttpStatusCode.OK, bulkResp.StatusCode);
        var bulk = (await bulkResp.Content.ReadFromJsonAsync<BulkWakeResponse>())!;
        Assert.Equal(1, bulk.AcceptedCount);
        Assert.Equal(2, bulk.RejectedCount);
        Assert.Single(bulk.Requests);
        Assert.Equal(target2.DeviceId, bulk.Requests[0].TargetDeviceId);

        // List wake requests is site-scoped
        var listSiteB = await supB.GetFromJsonAsync<WakeRequestDto[]>("/api/v1/wake-requests");
        Assert.NotNull(listSiteB);
        Assert.Empty(listSiteB);

        var listSiteA = await supA.GetFromJsonAsync<WakeRequestDto[]>($"/api/v1/wake-requests?targetDeviceId={target2.DeviceId:D}");
        Assert.NotNull(listSiteA);
        Assert.Single(listSiteA);
    }

    private static async Task ReportAndApproveAsync(
        HttpClient deviceClient,
        HttpClient adminClient,
        Guid deviceId,
        string mac,
        string subnetCidr,
        string broadcast,
        bool isWired,
        bool isRelay,
        string? zoneTag = null)
    {
        var reportResp = await deviceClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest(
                isWired ? "Ethernet0" : "Wi-Fi",
                mac,
                subnetCidr,
                broadcast,
                "S3",
                "S4",
                "S5",
                isWired));
        reportResp.EnsureSuccessStatusCode();

        var approveResp = await adminClient.PostAsJsonAsync(
            $"/api/v1/workstations/{deviceId:D}/wake-capability/approve",
            new ApproveWakeCapabilityRequest(mac, subnetCidr, broadcast, isRelay, zoneTag));
        approveResp.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AutoApproval_ApprovesWiredCapabilities_AsTargetAndRelay_AndWakeSucceeds()
    {
        await using var factory = new HiveServerFactory { AutoApproveWakeCapabilities = true };
        using var admin = factory.CreateUserClient("S-1-5-21-admin-auto", "Administrator", "site-a");

        var target = await EnrollDeviceAsync(factory, admin, "site-a", "WS-AUTO-TGT", "THUMB-AUTO-TGT");
        using var targetClient = factory.CreateDeviceClient("THUMB-AUTO-TGT");
        var relay = await EnrollDeviceAsync(factory, admin, "site-a", "WS-AUTO-REL", "THUMB-AUTO-REL");
        using var relayClient = factory.CreateDeviceClient("THUMB-AUTO-REL");
        await SendHeartbeatAsync(relayClient, "WS-AUTO-REL");

        foreach (var (client, mac) in new[] { (targetClient, "AA:BB:CC:00:00:01"), (relayClient, "AA:BB:CC:00:00:02") })
        {
            var resp = await client.PutAsJsonAsync(
                "/api/v1/agent/wake-capability",
                new ReportWakeCapabilityRequest("Ethernet", mac, "10.40.0.0/24", "10.40.0.255", "Supported", "Supported", "Supported", true));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var dto = (await resp.Content.ReadFromJsonAsync<WakeCapabilityDto>())!;
            Assert.True(dto.IsApproved);
            Assert.True(dto.IsApprovedRelay);
            Assert.Equal("auto-approval", dto.ApprovedBySid);
        }

        var wake = await admin.PostAsJsonAsync(
            $"/api/v1/workstations/{target.DeviceId:D}/wake",
            new CreateWakeRequest("Morning imaging"));
        Assert.True(wake.IsSuccessStatusCode, await wake.Content.ReadAsStringAsync());
        var created = (await wake.Content.ReadFromJsonAsync<WakeRequestDto>())!;
        Assert.Equal(relay.DeviceId, created.AssignedRelayDeviceId);

        // A moved device (new subnet) is re-approved automatically for its new network.
        var moved = await targetClient.PutAsJsonAsync(
            "/api/v1/agent/wake-capability",
            new ReportWakeCapabilityRequest("Ethernet", "AA:BB:CC:00:00:01", "10.41.0.0/24", "10.41.0.255", "Supported", "Supported", "Supported", true));
        var movedDto = (await moved.Content.ReadFromJsonAsync<WakeCapabilityDto>())!;
        Assert.True(movedDto.IsApproved);
        Assert.Equal("10.41.0.0/24", movedDto.SubnetCidr);
    }

    [Fact]
    public async Task AutoApproval_NeverApprovesWireless_AndIsOffByDefault()
    {
        await using (var factory = new HiveServerFactory { AutoApproveWakeCapabilities = true })
        {
            using var admin = factory.CreateUserClient("S-1-5-21-admin-auto", "Administrator", "site-a");
            await EnrollDeviceAsync(factory, admin, "site-a", "WS-AUTO-WIFI", "THUMB-AUTO-WIFI");
            using var wifi = factory.CreateDeviceClient("THUMB-AUTO-WIFI");
            var resp = await wifi.PutAsJsonAsync(
                "/api/v1/agent/wake-capability",
                new ReportWakeCapabilityRequest("Wi-Fi", "AA:BB:CC:00:00:03", "10.40.0.0/24", "10.40.0.255", "Supported", "Supported", "Supported", false));
            Assert.False((await resp.Content.ReadFromJsonAsync<WakeCapabilityDto>())!.IsApproved);
        }

        await using (var factory = new HiveServerFactory())
        {
            using var admin = factory.CreateUserClient("S-1-5-21-admin-auto", "Administrator", "site-a");
            await EnrollDeviceAsync(factory, admin, "site-a", "WS-MANUAL", "THUMB-MANUAL");
            using var wired = factory.CreateDeviceClient("THUMB-MANUAL");
            var resp = await wired.PutAsJsonAsync(
                "/api/v1/agent/wake-capability",
                new ReportWakeCapabilityRequest("Ethernet", "AA:BB:CC:00:00:04", "10.40.0.0/24", "10.40.0.255", "Supported", "Supported", "Supported", true));
            Assert.False((await resp.Content.ReadFromJsonAsync<WakeCapabilityDto>())!.IsApproved);
        }
    }

    private static async Task SendHeartbeatAsync(HttpClient deviceClient, string hostname)
    {
        var hbResp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(Guid.NewGuid(), "1.2.3", Array.Empty<string>(), Array.Empty<ObservedSessionDto>(), hostname));
        hbResp.EnsureSuccessStatusCode();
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
