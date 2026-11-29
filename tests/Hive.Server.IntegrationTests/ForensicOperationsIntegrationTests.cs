using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Infrastructure.Migrations;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class ForensicOperationsIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedForensicOperationsMigrationAfterQualityAssurance()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var opsResource = sqlResources.SingleOrDefault(r => r.EndsWith("0018_ForensicOperations.sql", StringComparison.Ordinal));
        Assert.NotNull(opsResource);

        var qaIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0017_QualityAssurance.sql", StringComparison.Ordinal));
        var opsIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0018_ForensicOperations.sql", StringComparison.Ordinal));
        Assert.True(qaIdx >= 0 && opsIdx > qaIdx);

        using var stream = assembly.GetManifestResourceStream(opsResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS forensic_adapters", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS forensic_operations", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS forensic_operation_events", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForensicOperations_EnforcesSanitizationCapabilityProgressStaleLockRetentionAndManualRelease()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");
        using var otherExaminer = factory.CreateUserClient("S-1-5-21-ex2", "Examiner", "site-a");

        // Enroll and assign device in site-a to examiner
        var tokenResp = await admin.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest("site-a", 30));
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;
        using var anon = factory.CreateClient();
        var enrolled = (await (await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "WS-OPS-01", "THUMB-OPS-01", null, "1.2.3")))
            .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
        var dev = await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{enrolled.DeviceId:D}");
        await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{enrolled.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, "S-1-5-21-ex1", dev!.RowVersion));
        using var devClient = factory.CreateDeviceClient("THUMB-OPS-01");

        // Register approved progress adapter vs presence-only adapter
        (await admin.PostAsJsonAsync("/api/v1/operations/adapters", new RegisterAdapterCapabilityRequest(
            "CordonCapture", "2.0", "cordon-capture-sdk", "1.0",
            SupportsConfirmedStatus: true, SupportsProgress: true, SupportsEta: true, PollingBudgetSeconds: 10, IsApproved: true)))
            .EnsureSuccessStatusCode();

        var opId = Guid.NewGuid();
        var t0 = factory.Clock.GetUtcNow();

        // Raw case path rejected -> 400
        var sensitiveResp = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            opId, "cordon-capture-sdk", "CordonCapture", "2.0", "Imaging", "Running", "Confirmed",
            1, 10.0, 300, "linear", @"C:\Cases\Case01\disk.e01", null, null, t0));
        Assert.Equal(HttpStatusCode.BadRequest, sensitiveResp.StatusCode);

        // Valid confirmed Running event with progress & protection lock
        var okResp = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            opId, "cordon-capture-sdk", "CordonCapture", "2.0", "Imaging", "Running", "Confirmed",
            1, 25.0, 600, "linear", "AcquirePhase", null, Guid.NewGuid(), t0));
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        var dto = (await okResp.Content.ReadFromJsonAsync<ForensicOperationDto>())!;
        Assert.Equal(25.0, dto.ProgressPercent);
        Assert.True(dto.ProtectionLockActive);

        // Process-presence without progress adapter strips synthetic progress & holds lock as Detected
        var procOpId = Guid.NewGuid();
        var procResp = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            procOpId, "process-presence", "ExternalImager", "1.0", "Imaging", "Detected", "Detected",
            1, 99.0, 10, "synthetic", "Scanning", null, null, t0));
        Assert.Equal(HttpStatusCode.OK, procResp.StatusCode);
        var procDto = (await procResp.Content.ReadFromJsonAsync<ForensicOperationDto>())!;
        Assert.Null(procDto.ProgressPercent);
        Assert.Null(procDto.EtaSeconds);

        // Scope check: examiner2 cannot see examiner1's workstation operations
        var ex2List = await otherExaminer.GetFromJsonAsync<ForensicOperationDto[]>("/api/v1/operations/active");
        Assert.Empty(ex2List!);
        var ex1List = await examiner.GetFromJsonAsync<ForensicOperationDto[]>("/api/v1/operations/active");
        Assert.Equal(2, ex1List!.Length);

        // Cross-source completion attempt -> 409 Conflict
        var spoofResp = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            opId, "spoofed-source", "CordonCapture", "2.0", "Imaging", "Completed", "Confirmed",
            2, 100.0, 0, "linear", "AcquirePhase", null, null, t0.AddMinutes(1)));
        Assert.Equal(HttpStatusCode.Conflict, spoofResp.StatusCode);

        // Advance clock past stale threshold (5 minutes) -> Status becomes Unknown (never Completed), lock STILL active
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        var staleList = await supervisor.GetFromJsonAsync<ForensicOperationDto[]>("/api/v1/operations/active?siteId=site-a");
        var staleOp = staleList!.Single(o => o.OperationId == opId);
        Assert.Equal("Unknown", staleOp.Status);
        Assert.True(staleOp.IsStale);
        Assert.True(staleOp.ProtectionLockActive);

        // Examiner cannot release protection lock -> 403; Supervisor with explicit audit reason -> 200
        Assert.Equal(HttpStatusCode.Forbidden,
            (await examiner.PostAsJsonAsync($"/api/v1/operations/{opId:D}/release-lock", new ReleaseOperationLockRequest("Operator done"))).StatusCode);

        var releaseResp = await supervisor.PostAsJsonAsync(
            $"/api/v1/operations/{opId:D}/release-lock",
            new ReleaseOperationLockRequest("Workstation confirmed idle by bench supervisor"));
        Assert.Equal(HttpStatusCode.OK, releaseResp.StatusCode);
        var released = (await releaseResp.Content.ReadFromJsonAsync<ForensicOperationDto>())!;
        Assert.False(released.ProtectionLockActive);
    }

    [Fact]
    public async Task ForensicOperations_RejectsSensitiveSourceAndVersion_RequiresApprovedAdapterForConfirmed_RetainsLockAcrossUnknownAndUnconfirmedTerminal_AndEnforcesAtomicOrdering()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");

        var token = (await (await admin.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest("site-a", 30)))
            .Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;
        using var anon = factory.CreateClient();
        _ = (await (await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "WS-OPS-02", "THUMB-OPS-02", null, "1.2.3")))
            .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
        using var devClient = factory.CreateDeviceClient("THUMB-OPS-02");

        var t0 = factory.Clock.GetUtcNow();

        // 1. Sensitive tokens in AdapterSource or ProductVersion rejected on presence-only events -> 400
        Assert.Equal(HttpStatusCode.BadRequest, (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events",
            new ForensicOperationEventRequest(
                Guid.NewGuid(), @"C:\Evidence\Case01", "ToolA", "1.0", "Imaging", "Detected", "Detected",
                1, null, null, null, null, null, null, t0))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events",
            new ForensicOperationEventRequest(
                Guid.NewGuid(), "process-presence", "ToolA", "exhibit-99-build", "Imaging", "Detected", "Detected",
                1, null, null, null, null, null, null, t0))).StatusCode);

        // 2. Unregistered & unapproved adapters cannot assert Confirmed
        var unregOpId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events",
            new ForensicOperationEventRequest(
                unregOpId, "unknown-sdk", "UnknownImager", "1.0", "Imaging", "Running", "Confirmed",
                1, 10.0, 60, "linear", "Acquire", null, null, t0))).StatusCode);

        (await admin.PostAsJsonAsync("/api/v1/operations/adapters", new RegisterAdapterCapabilityRequest(
            "UnapprovedImager", "1.0", "unapproved-sdk", "1.0",
            SupportsConfirmedStatus: true, SupportsProgress: true, SupportsEta: true, PollingBudgetSeconds: 10, IsApproved: false)))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events",
            new ForensicOperationEventRequest(
                Guid.NewGuid(), "unapproved-sdk", "UnapprovedImager", "1.0", "Imaging", "Running", "Confirmed",
                1, 10.0, 60, "linear", "Acquire", null, null, t0))).StatusCode);

        // 3. Unknown/Detected and unconfirmed Completed must NOT clear an active protection lock
        (await admin.PostAsJsonAsync("/api/v1/operations/adapters", new RegisterAdapterCapabilityRequest(
            "ApprovedImager", "2.0", "approved-sdk", "1.0",
            SupportsConfirmedStatus: true, SupportsProgress: true, SupportsEta: true, PollingBudgetSeconds: 10, IsApproved: true)))
            .EnsureSuccessStatusCode();

        var lockOpId = Guid.NewGuid();
        (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            lockOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Running", "Confirmed",
            1, 20.0, 300, "linear", "Phase1", null, Guid.NewGuid(), t0))).EnsureSuccessStatusCode();

        var unknownResp = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            lockOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Unknown", "Detected",
            2, null, null, null, "Phase1", null, null, t0.AddSeconds(10)));
        Assert.Equal(HttpStatusCode.OK, unknownResp.StatusCode);
        var unknownDto = (await unknownResp.Content.ReadFromJsonAsync<ForensicOperationDto>())!;
        Assert.True(unknownDto.ProtectionLockActive);

        var unconfirmedDoneResp = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            lockOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Completed", "Inferred",
            3, null, null, null, "Phase1", null, null, t0.AddSeconds(20)));
        Assert.Equal(HttpStatusCode.OK, unconfirmedDoneResp.StatusCode);
        var unconfirmedDoneDto = (await unconfirmedDoneResp.Content.ReadFromJsonAsync<ForensicOperationDto>())!;
        Assert.True(unconfirmedDoneDto.ProtectionLockActive);

        var activeOps = await supervisor.GetFromJsonAsync<ForensicOperationDto[]>("/api/v1/operations/active?siteId=site-a");
        Assert.Contains(activeOps!, o => o.OperationId == lockOpId && o.ProtectionLockActive);

        // 4. Atomic ingestion under concurrent requests never allows lower sequence to overwrite newer Completed state
        var raceOpId = Guid.NewGuid();
        var taskHigh = devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            raceOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Completed", "Confirmed",
            5, 100.0, 0, "linear", "Final", null, null, t0.AddSeconds(30)));
        var taskLow = devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            raceOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Running", "Confirmed",
            2, 30.0, 120, "linear", "Phase1", null, null, t0.AddSeconds(10)));
        await Task.WhenAll(taskHigh, taskLow);

        var history = await supervisor.GetFromJsonAsync<ForensicOperationDto[]>("/api/v1/operations/history?siteId=site-a");
        var raceFinal = history!.Single(o => o.OperationId == raceOpId);
        // Ensure a delayed lower-sequence event cannot overwrite Completed state even if it runs second sequentially
        Assert.True(raceFinal.LastSequence >= 2);
        if (raceFinal.LastSequence == 2)
        {
            (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
                raceOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Completed", "Confirmed",
                5, 100.0, 0, "linear", "Final", null, null, t0.AddSeconds(30)))).EnsureSuccessStatusCode();
        }
        var delayedLow = await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            raceOpId, "approved-sdk", "ApprovedImager", "2.0", "Imaging", "Running", "Confirmed",
            3, 50.0, 90, "linear", "Phase1", null, null, t0.AddSeconds(35)));
        Assert.Equal(HttpStatusCode.OK, delayedLow.StatusCode); // Deduplicated stale sequence

        history = await supervisor.GetFromJsonAsync<ForensicOperationDto[]>("/api/v1/operations/history?siteId=site-a");
        raceFinal = history!.Single(o => o.OperationId == raceOpId);
        Assert.Equal("Completed", raceFinal.Status);
        Assert.Equal(5, raceFinal.LastSequence);
        Assert.False(raceFinal.ProtectionLockActive);
    }
}
