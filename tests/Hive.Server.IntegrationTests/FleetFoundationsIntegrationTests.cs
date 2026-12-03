using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Fleet;
using Hive.Infrastructure.Migrations;
using Hive.Infrastructure.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class FleetFoundationsIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedFleetFoundationsMigrationAfterSafeDeployments()
    {
        var sqlResources = typeof(PostgreSqlMigrationRunner).Assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(sqlResources, r => r.EndsWith("0008_FleetFoundations.sql", StringComparison.Ordinal));
        var deployIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0007_SafeDeployments.sql", StringComparison.Ordinal));
        var fleetIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0008_FleetFoundations.sql", StringComparison.Ordinal));
        Assert.True(deployIdx >= 0 && fleetIdx > deployIdx);
    }

    [Fact]
    public async Task V25_HardwareBaselineAndUpgradeDiff_RecordsChangesAndPreservesNullSensors()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");

        var enrolled = await EnrollDeviceAsync(factory, admin, "site-a", "WS-HW-01", "THUMB-HW-01");
        using var deviceClient = factory.CreateDeviceClient("THUMB-HW-01");

        var bootId = Guid.NewGuid();
        var t0 = factory.Clock.GetUtcNow();

        var baseline = new HardwareObservationRequest(
            bootId,
            1,
            t0,
            new CpuHardwareDto("AMD Ryzen 9 7950X", 32, 16, 4500.0, null, null, "Sensor unavailable in VM"),
            new[]
            {
                new GpuHardwareDto("NVIDIA RTX 4070", "551.23", 12L * 1024 * 1024 * 1024, null, "Temp sensor disabled")
            },
            new MemoryHardwareDto(32L * 1024 * 1024 * 1024, null, 4800, 2, "AvailableBytes omitted"),
            new[]
            {
                new ManagedDiskDto("disk-0", "Samsung 990 PRO 2TB", "4B2QJXD7", "SN-001", 2000L * 1000 * 1000 * 1000, null, null, "Healthy", "SMART temp unavailable")
            },
            new[]
            {
                new NetworkAdapterDto("nic-0", "Intel I225-V", "00:11:22:33:44:55", 2_500_000_000, true)
            },
            new SystemBoardHardwareDto("ASUS", "ProArt X670E", "MB-001", "1904", true, true, true),
            new[]
            {
                new DisplayDeviceDto("disp-0", "DELL U2723QE", 3840, 2160)
            },
            "WMI+DXGI",
            "Authoritative");

        var put1 = await deviceClient.PutAsJsonAsync("/api/v1/agent/hardware", baseline);
        Assert.Equal(HttpStatusCode.OK, put1.StatusCode);
        var put1Json = await put1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, put1Json.GetProperty("recordedChanges").GetInt32());

        factory.Clock.Advance(TimeSpan.FromMinutes(10));
        var t1 = factory.Clock.GetUtcNow();

        // Upgrade RAM 32GB -> 64GB and GPU RTX 4070 -> RTX 4090
        var upgraded = baseline with
        {
            Sequence = 2,
            ObservedAtUtc = t1,
            Memory = new MemoryHardwareDto(64L * 1024 * 1024 * 1024, null, 5200, 4, "AvailableBytes omitted"),
            Gpus = new[]
            {
                new GpuHardwareDto("NVIDIA RTX 4090", "555.85", 24L * 1024 * 1024 * 1024, null, "Temp sensor disabled")
            }
        };

        var put2 = await deviceClient.PutAsJsonAsync("/api/v1/agent/hardware", upgraded);
        Assert.Equal(HttpStatusCode.OK, put2.StatusCode);
        var put2Json = await put2.Content.ReadFromJsonAsync<JsonElement>();
        // Memory Updated + GPU Added (RTX 4090) + GPU Removed (RTX 4070) = 3 changes
        Assert.Equal(3, put2Json.GetProperty("recordedChanges").GetInt32());

        var hwResp = await supervisor.GetAsync($"/api/v1/workstations/{enrolled.DeviceId:D}/hardware");
        Assert.Equal(HttpStatusCode.OK, hwResp.StatusCode);
        var hw = (await hwResp.Content.ReadFromJsonAsync<WorkstationHardwareResponse>())!;

        Assert.Equal(enrolled.DeviceId, hw.DeviceId);
        Assert.Equal("WS-HW-01", hw.Hostname);
        Assert.NotNull(hw.LatestObservation);
        Assert.Equal(64L * 1024 * 1024 * 1024, hw.LatestObservation!.Memory!.TotalBytes);
        Assert.Null(hw.LatestObservation.Cpu!.TemperatureCelsius);
        Assert.Null(hw.LatestObservation.Cpu.IsThrottling);
        Assert.Equal("Sensor unavailable in VM", hw.LatestObservation.Cpu.ReasonIfUnavailable);
        Assert.Null(hw.LatestObservation.Gpus[0].TemperatureCelsius);
        Assert.Null(hw.LatestObservation.ManagedDisks[0].TemperatureCelsius);
        Assert.Null(hw.LatestObservation.ManagedDisks[0].WearPercentRemaining);

        Assert.Contains(hw.RecentChanges, c => c.ComponentCategory == "SystemBaseline" && c.ChangeType == "BaselineRecorded");
        Assert.Contains(hw.RecentChanges, c => c.ComponentCategory == "Memory" && c.ChangeType == "Updated");
        Assert.Contains(hw.RecentChanges, c => c.ComponentCategory == "Gpu" && c.ChangeType == "Added" && c.ComponentKey.Contains("4090", StringComparison.Ordinal));
        Assert.Contains(hw.RecentChanges, c => c.ComponentCategory == "Gpu" && c.ChangeType == "Removed" && c.ComponentKey.Contains("4070", StringComparison.Ordinal));
    }

    [Fact]
    public async Task V26_OsPolicyEvaluationAndBitLockerSanitization_CoversAllStatesAndRejectsRecoveryKeys()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var siteAdmin = factory.CreateUserClient("S-1-5-21-site-admin", "Administrator", "site-a");
        using var auditor = factory.CreateUserClient("S-1-5-21-auditor", "Auditor", "*");

        var enrolled = await EnrollDeviceAsync(factory, admin, "site-a", "WS-OS-01", "THUMB-OS-01");
        using var deviceClient = factory.CreateDeviceClient("THUMB-OS-01");

        var now = factory.Clock.GetUtcNow();
        var bootId = Guid.NewGuid();

        // 1. Recovery key pattern in BitLockerStatus must be rejected with 400
        var recoveryKeyObs = new OsObservationRequest(
            bootId,
            1,
            now,
            "Enterprise",
            "x64",
            "23H2",
            22631,
            3447,
            now.AddMonths(-3),
            new[] { "KB5036893" },
            false,
            "123456-234567-345678-456789-567890-678901-789012-890123",
            "WMI",
            "Authoritative");

        var rejectedOsResp = await deviceClient.PutAsJsonAsync("/api/v1/agent/os", recoveryKeyObs);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedOsResp.StatusCode);

        // Also verify repository-level redaction turns any accidental recovery key into "Unknown"
        var fleetRepo = factory.Services.GetRequiredService<IFleetIntelligenceRepository>();
        await fleetRepo.SaveOsObservationAsync(enrolled.DeviceId, recoveryKeyObs, now);
        var redactedRecord = await fleetRepo.GetOsObservationAsync(enrolled.DeviceId);
        Assert.NotNull(redactedRecord);
        Assert.Equal("Unknown", redactedRecord!.Observation.BitLockerStatus);

        // 2. Submit clean OS observation (build 22631.3447)
        var cleanObs = recoveryKeyObs with
        {
            Sequence = 2,
            BitLockerStatus = "ProtectionOn"
        };
        var okOsResp = await deviceClient.PutAsJsonAsync("/api/v1/agent/os", cleanObs);
        Assert.Equal(HttpStatusCode.OK, okOsResp.StatusCode);

        // 3. Create Draft policy (min 22631.3447, max 22631.4000, requires KB5036893) -> NotApplicable while Draft
        var draftResp = await siteAdmin.PostAsJsonAsync(
            "/api/v1/os-policies",
            new CreateOsPolicyRequest(
                "Win11 23H2 Baseline",
                "site-a",
                "Enterprise",
                "x64",
                22631,
                3447,
                22631,
                4000,
                new[] { "KB5036893" },
                now.AddMinutes(-5),
                now.AddDays(30)));
        Assert.Equal(HttpStatusCode.Created, draftResp.StatusCode);
        var policy1 = (await draftResp.Content.ReadFromJsonAsync<OsPolicyDto>())!;
        Assert.Equal("Draft", policy1.State);

        var notApplicableOs = (await siteAdmin.GetFromJsonAsync<WorkstationOsResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/os"))!;
        // No active policy yet, so the lab baseline (Windows 11 Pro / Pro for Workstations 25H2) applies; Enterprise isn't accepted.
        Assert.Equal("UnsupportedEdition", notApplicableOs.ComplianceStatus);
        Assert.Equal("Protected", notApplicableOs.LatestObservation!.BitLockerStatus);

        // 4. Activate policy -> Compliant
        var activateResp = await siteAdmin.PostAsync($"/api/v1/os-policies/{policy1.PolicyId:D}/activate", null);
        Assert.Equal(HttpStatusCode.OK, activateResp.StatusCode);
        var activatedPolicy = (await activateResp.Content.ReadFromJsonAsync<OsPolicyDto>())!;
        Assert.Equal("Active", activatedPolicy.State);

        var compliantOs = (await siteAdmin.GetFromJsonAsync<WorkstationOsResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/os"))!;
        Assert.Equal("Compliant", compliantOs.ComplianceStatus);
        Assert.Equal(policy1.PolicyId, compliantOs.MatchedPolicyId);

        // 5. Lower UBR (22631.3000 < 22631.3447) -> Outdated
        await deviceClient.PutAsJsonAsync("/api/v1/agent/os", cleanObs with { Sequence = 3, Ubr = 3000 });
        var outdatedOs = (await siteAdmin.GetFromJsonAsync<WorkstationOsResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/os"))!;
        Assert.Equal("Outdated", outdatedOs.ComplianceStatus);

        // 6. Grant time-bounded OS exception -> Exempt
        var excResp = await siteAdmin.PostAsJsonAsync(
            "/api/v1/os-exceptions",
            new CreateOsExceptionRequest(
                enrolled.DeviceId,
                policy1.PolicyId,
                "Lab hardware driver hold",
                now.AddDays(7)));
        Assert.Equal(HttpStatusCode.Created, excResp.StatusCode);
        var excDto = (await excResp.Content.ReadFromJsonAsync<OsExceptionDto>())!;

        var exemptOs = (await siteAdmin.GetFromJsonAsync<WorkstationOsResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/os"))!;
        Assert.Equal("Exempt", exemptOs.ComplianceStatus);
        Assert.Equal(excDto.ExceptionId, exemptOs.ActiveExceptionId);

        // 7. Advance clock past exception expiry & report ahead-of-max build (26100.1000 > 22631.4000) -> AheadUnapproved
        factory.Clock.Advance(TimeSpan.FromDays(8));
        var futureNow = factory.Clock.GetUtcNow();
        await deviceClient.PutAsJsonAsync("/api/v1/agent/os", cleanObs with
        {
            Sequence = 4,
            ObservedAtUtc = futureNow,
            BuildNumber = 26100,
            Ubr = 1000
        });

        var aheadOs = (await siteAdmin.GetFromJsonAsync<WorkstationOsResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/os"))!;
        Assert.Equal("AheadUnapproved", aheadOs.ComplianceStatus);

        // 8. Activate second overlapping policy for site-a -> PolicyConflict
        var draft2Resp = await siteAdmin.PostAsJsonAsync(
            "/api/v1/os-policies",
            new CreateOsPolicyRequest(
                "Win11 Overlapping Policy",
                "site-a",
                "Enterprise",
                "x64",
                22631,
                3447,
                null,
                null,
                Array.Empty<string>(),
                futureNow.AddMinutes(-5),
                null));
        Assert.Equal(HttpStatusCode.Created, draft2Resp.StatusCode);
        var policy2 = (await draft2Resp.Content.ReadFromJsonAsync<OsPolicyDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await siteAdmin.PostAsync($"/api/v1/os-policies/{policy2.PolicyId:D}/activate", null)).StatusCode);

        var conflictOs = (await siteAdmin.GetFromJsonAsync<WorkstationOsResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/os"))!;
        Assert.Equal("PolicyConflict", conflictOs.ComplianceStatus);

        // Verify audit trail captured policy creation, activation, and exception
        var audit = (await auditor.GetFromJsonAsync<PagedResponse<AuditEventDto>>("/api/v1/audit?siteId=site-a&pageSize=100"))!;
        Assert.Contains(audit.Items, a => a.Action == "OsPolicyCreated" && a.ObjectId == policy1.PolicyId.ToString("D"));
        Assert.Contains(audit.Items, a => a.Action == "OsPolicyActivated" && a.ObjectId == policy1.PolicyId.ToString("D"));
        Assert.Contains(audit.Items, a => a.Action == "OsExceptionCreated" && a.ObjectId == excDto.ExceptionId.ToString("D"));
    }

    [Fact]
    public async Task V27_HealthEvents_RejectsSecurityChannel_DeduplicatesReplay_AndEscalatesRuleThresholds()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");

        var enrolled = await EnrollDeviceAsync(factory, admin, "site-a", "WS-HLT-01", "THUMB-HLT-01");
        using var deviceClient = factory.CreateDeviceClient("THUMB-HLT-01");

        var now = factory.Clock.GetUtcNow();
        var bootId = Guid.NewGuid();

        // 1. Create a critical threshold rule: 2 occurrences of stornvme #129 within 30m
        var ruleResp = await admin.PostAsJsonAsync(
            "/api/v1/health-rules",
            new CreateHealthRuleRequest(
                "System",
                "stornvme",
                129,
                "NvmeReset",
                "Critical",
                30,
                2));
        Assert.Equal(HttpStatusCode.Created, ruleResp.StatusCode);

        // 2. Reject any batch containing Security channel -> 400
        var securityBatch = new HealthEventBatchRequest(
            bootId,
            1,
            false,
            null,
            new[]
            {
                new SanitizedHealthEventDto("Security", "Microsoft-Windows-Security-Auditing", 4624, "Information", "Auth", "Logon", 10, 1, now)
            });
        var securityResp = await deviceClient.PostAsJsonAsync("/api/v1/agent/health-events", securityBatch);
        Assert.Equal(HttpStatusCode.BadRequest, securityResp.StatusCode);

        // 3. Ingest 1 allowlisted stornvme #129 event with path/user PII -> Accepted=1, Duplicate=0, AlertsRaised=0
        var ev1 = new SanitizedHealthEventDto(
            "System",
            "stornvme",
            129,
            "Warning",
            "NvmeReset",
            @"<b>Reset</b> issued for C:\Evidence\Case99\img.E01 by CORP\examiner01",
            1001,
            7,
            now.AddMinutes(-2));

        var batch1Resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/health-events",
            new HealthEventBatchRequest(bootId, 2, false, null, new[] { ev1 }));
        Assert.Equal(HttpStatusCode.OK, batch1Resp.StatusCode);
        var batch1 = (await batch1Resp.Content.ReadFromJsonAsync<HealthEventBatchResponse>())!;
        Assert.Equal(1, batch1.AcceptedEvents);
        Assert.Equal(0, batch1.DuplicateEvents);
        Assert.Equal(0, batch1.AlertsRaised);

        // 4. Replay exact same event -> Accepted=0, Duplicate=1
        var replayResp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/health-events",
            new HealthEventBatchRequest(bootId, 3, false, null, new[] { ev1 }));
        Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
        var replay = (await replayResp.Content.ReadFromJsonAsync<HealthEventBatchResponse>())!;
        Assert.Equal(0, replay.AcceptedEvents);
        Assert.Equal(1, replay.DuplicateEvents);

        // 5. Ingest 2nd distinct stornvme #129 event -> triggers Critical threshold rule (AlertsRaised >= 1)
        var ev2 = ev1 with
        {
            RecordId = 1002,
            OccurredAtUtc = now.AddMinutes(-1)
        };
        var batch2Resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/health-events",
            new HealthEventBatchRequest(bootId, 4, false, null, new[] { ev2 }));
        Assert.Equal(HttpStatusCode.OK, batch2Resp.StatusCode);
        var batch2 = (await batch2Resp.Content.ReadFromJsonAsync<HealthEventBatchResponse>())!;
        Assert.Equal(1, batch2.AcceptedEvents);
        Assert.Equal(0, batch2.DuplicateEvents);
        Assert.Equal(1, batch2.AlertsRaised);

        // 6. Verify GET /api/v1/workstations/{id}/health returns Critical, redacted reason, and warning
        var health = (await supervisor.GetFromJsonAsync<WorkstationHealthResponse>($"/api/v1/workstations/{enrolled.DeviceId:D}/health"))!;
        Assert.Equal("Critical", health.OverallHealthStatus);
        Assert.False(health.HasRecentLogGap);
        Assert.Equal(2, health.RecentEvents.Count);
        Assert.All(health.RecentEvents, e =>
        {
            Assert.DoesNotContain(@"C:\Evidence", e.SanitisedReason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"CORP\examiner01", e.SanitisedReason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<b>", e.SanitisedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[redacted-path]", e.SanitisedReason, StringComparison.Ordinal);
            Assert.Contains("[redacted-user]", e.SanitisedReason, StringComparison.Ordinal);
        });
        Assert.Contains(health.ActiveWarnings, w => w.Contains("NvmeReset", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Authorization_DeniesExaminerPolicyAndUnassignedWorkstationAccess_AndEnforcesSiteAdminScope()
    {
        await using var factory = new HiveServerFactory();
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var siteAdminA = factory.CreateUserClient("S-1-5-21-site-a-admin", "Administrator", "site-a");
        using var examinerAssigned = factory.CreateUserClient("S-1-5-21-examiner-1", "Examiner", "site-a");
        using var examinerOther = factory.CreateUserClient("S-1-5-21-examiner-2", "Examiner", "site-a");

        var wsA = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-AUTH-A", "THUMB-AUTH-A");
        var wsB = await EnrollDeviceAsync(factory, adminAll, "site-b", "WS-AUTH-B", "THUMB-AUTH-B");

        var assignResp = await adminAll.PatchAsJsonAsync(
            $"/api/v1/workstations/{wsA.DeviceId:D}/assignment",
            new UpdateAssignmentRequest("AST-AUTH-A", "S-1-5-21-examiner-1", 1));
        Assert.Equal(HttpStatusCode.OK, assignResp.StatusCode);

        var now = factory.Clock.GetUtcNow();

        // Examiner gets 403 on policy & rule endpoints
        Assert.Equal(HttpStatusCode.Forbidden, (await examinerAssigned.GetAsync("/api/v1/os-policies")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await examinerAssigned.PostAsJsonAsync(
                "/api/v1/os-policies",
                new CreateOsPolicyRequest("Denied", "site-a", "Enterprise", "x64", 22631, 1, null, null, Array.Empty<string>(), now, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await examinerAssigned.GetAsync("/api/v1/health-rules")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await examinerAssigned.PostAsJsonAsync(
                "/api/v1/health-rules",
                new CreateHealthRuleRequest("System", "stornvme", 129, "Nvme", "Warning", 15, 2))).StatusCode);

        // Site Admin A can create & activate policy for site-a, but gets 403 for site-b
        var createA = await siteAdminA.PostAsJsonAsync(
            "/api/v1/os-policies",
            new CreateOsPolicyRequest("Site A Policy", "site-a", "Enterprise", "x64", 22631, 1, null, null, Array.Empty<string>(), now, null));
        Assert.Equal(HttpStatusCode.Created, createA.StatusCode);
        var policyA = (await createA.Content.ReadFromJsonAsync<OsPolicyDto>())!;

        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await siteAdminA.PostAsJsonAsync(
                "/api/v1/os-policies",
                new CreateOsPolicyRequest("Site B Policy", "site-b", "Enterprise", "x64", 22631, 1, null, null, Array.Empty<string>(), now, null))).StatusCode);

        // Examiner cannot grant OS exceptions (403); Site Admin A cannot grant exception for site-b workstation (403)
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await examinerAssigned.PostAsJsonAsync(
                "/api/v1/os-exceptions",
                new CreateOsExceptionRequest(wsA.DeviceId, policyA.PolicyId, "Not allowed", now.AddDays(1)))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await siteAdminA.PostAsJsonAsync(
                "/api/v1/os-exceptions",
                new CreateOsExceptionRequest(wsB.DeviceId, policyA.PolicyId, "Cross-site", now.AddDays(1)))).StatusCode);

        // Examiner gets 403 on unassigned workstation hardware/os/health, and 200 on own assigned workstation
        Assert.Equal(HttpStatusCode.Forbidden, (await examinerOther.GetAsync($"/api/v1/workstations/{wsA.DeviceId:D}/hardware")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await examinerOther.GetAsync($"/api/v1/workstations/{wsA.DeviceId:D}/os")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await examinerOther.GetAsync($"/api/v1/workstations/{wsA.DeviceId:D}/health")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await examinerAssigned.GetAsync($"/api/v1/workstations/{wsA.DeviceId:D}/hardware")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await examinerAssigned.GetAsync($"/api/v1/workstations/{wsA.DeviceId:D}/os")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await examinerAssigned.GetAsync($"/api/v1/workstations/{wsA.DeviceId:D}/health")).StatusCode);

        // Site Admin A gets 403 viewing site-b workstation hardware/os/health
        Assert.Equal(HttpStatusCode.Forbidden, (await siteAdminA.GetAsync($"/api/v1/workstations/{wsB.DeviceId:D}/hardware")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await siteAdminA.GetAsync($"/api/v1/workstations/{wsB.DeviceId:D}/os")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await siteAdminA.GetAsync($"/api/v1/workstations/{wsB.DeviceId:D}/health")).StatusCode);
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
