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
}
