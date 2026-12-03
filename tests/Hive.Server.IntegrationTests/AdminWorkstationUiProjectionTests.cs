using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class AdminWorkstationUiProjectionTests
{
    [Fact]
    public async Task Workstations_Project_Metrics_FullestVolume_DisplayName_And_NullMetricsWhenOffline()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");

        // Create local user so assignedUserDisplayName resolves human-friendly name
        var createUserResp = await admin.PostAsJsonAsync(
            "/api/v1/users",
            new CreateUserRequest(
                "alice.examiner",
                "Alice Examiner",
                "Sup3rStr0ng!Pass#2026",
                ["Examiner"],
                ["site-a"],
                AllSitesAccess: false));
        createUserResp.EnsureSuccessStatusCode();
        var user = (await createUserResp.Content.ReadFromJsonAsync<UserAccountDto>())!;

        var token = (await (await admin.PostAsJsonAsync(
            "/api/v1/enrollment-tokens",
            new CreateEnrollmentTokenRequest("site-a", 30)))
            .Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;

        using var anon = factory.CreateClient();
        var device = (await (await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "WS-UI-01", "THUMB-UI-01", "AST-42", "1.4.0")))
            .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;

        using var devClient = factory.CreateDeviceClient("THUMB-UI-01");

        // Fetch initial detail for rowVersion and assign workstation to Alice Examiner
        var detail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        var assignResp = await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest("AST-42", user.UserId.ToString("D"), detail.RowVersion));
        assignResp.EnsureSuccessStatusCode();

        // Record heartbeat + telemetry metrics + 2 volumes (E:\ fuller than C:\)
        var now = factory.Clock.GetUtcNow();
        var hbResp = await devClient.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(
                Guid.NewGuid(),
                "1.4.0",
                ["telemetry", "forensic_operations"],
                [],
                "WS-UI-01"));
        hbResp.EnsureSuccessStatusCode();

        var metricsResp = await devClient.PostAsJsonAsync(
            "/api/v1/agent/metrics",
            new MetricsBatchRequest(
                [
                    new MetricSampleDto(
                        Guid.NewGuid(),
                        1,
                        now,
                        CpuPercent: 42.5,
                        MemoryUsedPercent: 62.5,
                        MemoryUsedBytes: 20_000_000_000,
                        MemoryTotalBytes: 32_000_000_000,
                        GpuPercent: 18.0,
                        DiskActivePercent: 12.0)
                ],
                [
                    new VolumeSnapshotDto(@"C:\", "Fixed", 1_000_000_000_000, 750_000_000_000, now),
                    new VolumeSnapshotDto(@"E:\", "Fixed", 2_000_000_000_000, 300_000_000_000, now)
                ],
                null));
        metricsResp.EnsureSuccessStatusCode();

        // Verify online fleet list projection
        var fleet = (await admin.GetFromJsonAsync<IReadOnlyList<DeviceSummaryDto>>("/api/v1/workstations?siteId=site-a"))!;
        var summary = Assert.Single(fleet, d => d.DeviceId == device.DeviceId);
        Assert.Equal("Alice Examiner", summary.AssignedUserDisplayName);
        Assert.False(summary.ProtectedModeActive);
        Assert.Equal("Online", summary.ConnectivityState);
        Assert.Equal(42.5, summary.CpuPercent);
        Assert.Equal(62.5, summary.MemoryUsedPercent);
        Assert.Equal(18.0, summary.GpuPercent);
        Assert.Equal(@"E:\", summary.FullestVolumeId);
        Assert.NotNull(summary.FullestVolumeUsedPercent);
        Assert.InRange(summary.FullestVolumeUsedPercent!.Value, 84.9, 85.1);

        // Verify detail endpoint also surfaces AssignedUserDisplayName
        var updatedDetail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        Assert.Equal("Alice Examiner", updatedDetail.AssignedUserDisplayName);

        // Advance clock past offline threshold: fleet summary MUST return null live metrics (never 0)
        factory.Clock.Advance(TimeSpan.FromMinutes(10));
        var offlineFleet = (await admin.GetFromJsonAsync<IReadOnlyList<DeviceSummaryDto>>("/api/v1/workstations?siteId=site-a"))!;
        var offlineSummary = Assert.Single(offlineFleet, d => d.DeviceId == device.DeviceId);
        Assert.Equal("Offline", offlineSummary.ConnectivityState);
        Assert.Null(offlineSummary.CpuPercent);
        Assert.Null(offlineSummary.MemoryUsedPercent);
        Assert.Null(offlineSummary.GpuPercent);
        Assert.Null(offlineSummary.FullestVolumeUsedPercent);
        Assert.Null(offlineSummary.FullestVolumeId);
    }

    [Fact]
    public async Task SupportTickets_Filter_By_DeviceId_ReturnsOnlyTargetDeviceTickets()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex", "Examiner", "site-a");

        var token = (await (await admin.PostAsJsonAsync(
            "/api/v1/enrollment-tokens",
            new CreateEnrollmentTokenRequest("site-a", 30)))
            .Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;
        using var anon = factory.CreateClient();
        var devA = (await (await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "WS-TKT-A", "THUMB-TKT-A", null, "1.4.0")))
            .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
        var devB = (await (await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "WS-TKT-B", "THUMB-TKT-B", null, "1.4.0")))
            .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;

        (await examiner.PostAsJsonAsync("/api/v1/support/tickets", new CreateSupportTicketRequest(
            "site-a", "FaultReport", "Medium", "Ticket A", "Device A fan noise", DeviceId: devA.DeviceId))).EnsureSuccessStatusCode();
        (await examiner.PostAsJsonAsync("/api/v1/support/tickets", new CreateSupportTicketRequest(
            "site-a", "Incident", "Low", "Ticket B", "Device B issue", DeviceId: devB.DeviceId))).EnsureSuccessStatusCode();
        (await examiner.PostAsJsonAsync("/api/v1/support/tickets", new CreateSupportTicketRequest(
            "site-a", "Incident", "Low", "Unlinked ticket", "General question"))).EnsureSuccessStatusCode();

        var deviceATickets = (await admin.GetFromJsonAsync<IReadOnlyList<SupportTicketDto>>(
            $"/api/v1/support/tickets?siteId=site-a&deviceId={devA.DeviceId:D}"))!;

        var onlyA = Assert.Single(deviceATickets);
        Assert.Equal("Ticket A", onlyA.Title);
        Assert.Equal(devA.DeviceId, onlyA.DeviceId);
    }
}
