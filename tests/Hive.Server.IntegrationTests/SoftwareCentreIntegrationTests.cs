using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Software;
using Hive.Infrastructure.Migrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class SoftwareCentreIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedSoftwareCentreMigrationAfterHighAvailability()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var scResource = sqlResources.SingleOrDefault(r => r.EndsWith("0016_SoftwareCentre.sql", StringComparison.Ordinal));
        Assert.NotNull(scResource);

        var haIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0015_ServerHighAvailability.sql", StringComparison.Ordinal));
        var scIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0016_SoftwareCentre.sql", StringComparison.Ordinal));
        Assert.True(haIdx >= 0 && scIdx > haIdx);

        using var stream = assembly.GetManifestResourceStream(scResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_centre_catalog", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_centre_release_metadata", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_release_dependencies", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_maintenance_windows", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_rollout_rings", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_centre_requests", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS software_centre_history", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FeatureFlagDefaultOff_BlocksSelfServiceExecutionWhileAllowingCatalogAndApprovalFlow()
    {
        await using var factory = new HiveServerFactory { EnableSoftwareCentreExecution = false };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var approver = factory.CreateUserClient("S-1-5-21-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");

        var (device, product, release) = await SeedSignedApprovedProductAsync(
            factory, admin, swAdmin, approver, "site-a", "WS-SC-OFF", "THUMB-SC-OFF", "S-1-5-21-ex1", "1.0.0");

        var catalog = await examiner.GetFromJsonAsync<SoftwareCentreCatalogResponse>($"/api/v1/software-centre/catalog?deviceId={device.DeviceId:D}");
        Assert.NotNull(catalog);
        Assert.False(catalog.FeatureStatus.SelfServiceExecutionEnabled);
        Assert.False(catalog.FeatureStatus.PeerSharingAllowed);
        Assert.Single(catalog.Items);

        // Self-service install fails closed with 403 when EnableSelfServiceExecution = false
        var execBlocked = await examiner.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device.DeviceId, product.ProductId, release.ReleaseId));
        Assert.Equal(HttpStatusCode.Forbidden, execBlocked.StatusCode);

        // Configure product as approval-required -> request routes cleanly into PendingApproval + Service Desk ticket
        var metaResp = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/products/{product.ProductId:D}/catalog",
            new UpsertCatalogMetadataRequest("Forensics", "Restricted forensic tool", null, SelfServiceEnabled: false));
        metaResp.EnsureSuccessStatusCode();

        var approvalResp = await examiner.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(
                device.DeviceId,
                product.ProductId,
                release.ReleaseId,
                Justification: "Need tool for case work",
                CreateSupportTicketIfApprovalRequired: true));
        Assert.Equal(HttpStatusCode.Created, approvalResp.StatusCode);
        var created = (await approvalResp.Content.ReadFromJsonAsync<SoftwareCentreRequestDto>())!;
        Assert.Equal("ApprovalRequest", created.Kind);
        Assert.Equal("PendingApproval", created.State);
        Assert.NotNull(created.LinkedSupportTicketId);
    }

    [Fact]
    public async Task SelfServiceInstall_EnforcesOwnershipRolesIdempotencyAndTypedDeploymentCreation()
    {
        await using var factory = new HiveServerFactory { EnableSoftwareCentreExecution = true };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var approver = factory.CreateUserClient("S-1-5-21-approver", "SoftwareApprover", "*");
        using var examiner1 = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");
        using var examiner2 = factory.CreateUserClient("S-1-5-21-ex2", "Examiner", "site-a");
        using var auditor = factory.CreateUserClient("S-1-5-21-aud", "Auditor", "site-a");

        var (device1, product, release) = await SeedSignedApprovedProductAsync(
            factory, admin, swAdmin, approver, "site-a", "WS-SC-01", "THUMB-SC-01", "S-1-5-21-ex1", "2.0.0");

        // Unsafe HTML in release notes rejected -> 400
        var badNotesResp = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/releases/{release.ReleaseId:D}/metadata",
            new UpsertReleaseMetadataRequest("<script>alert(1)</script>", false, false, null, "MSI", 4096, false));
        Assert.Equal(HttpStatusCode.BadRequest, badNotesResp.StatusCode);

        // Valid plain-text release notes accepted
        var goodNotesResp = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/releases/{release.ReleaseId:D}/metadata",
            new UpsertReleaseMetadataRequest("Verified forensics release 2.0.0", false, false, null, "MSI", 4096, false));
        goodNotesResp.EnsureSuccessStatusCode();

        // Auditor cannot request install -> 403
        var audResp = await auditor.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device1.DeviceId, product.ProductId, release.ReleaseId));
        Assert.Equal(HttpStatusCode.Forbidden, audResp.StatusCode);

        // Other examiner cannot request install on examiner1's workstation -> 403
        var crossResp = await examiner2.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device1.DeviceId, product.ProductId, release.ReleaseId));
        Assert.Equal(HttpStatusCode.Forbidden, crossResp.StatusCode);

        // Examiner1 self-service install on own workstation creates typed P5 deployment target
        var idempotencyKey = "idem-ex1-v2";
        var installResp = await examiner1.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device1.DeviceId, product.ProductId, release.ReleaseId, IdempotencyKey: idempotencyKey));
        Assert.Equal(HttpStatusCode.Created, installResp.StatusCode);
        var created = (await installResp.Content.ReadFromJsonAsync<SoftwareCentreRequestDto>())!;
        Assert.Equal("SelfServiceInstall", created.Kind);
        Assert.Equal("QueuedForDeployment", created.State);
        Assert.NotNull(created.LinkedDeploymentJobId);
        Assert.NotNull(created.LinkedDeploymentTargetId);

        // Idempotent retry returns same request & target IDs
        var replayResp = await examiner1.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device1.DeviceId, product.ProductId, release.ReleaseId, IdempotencyKey: idempotencyKey));
        Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
        var replayed = (await replayResp.Content.ReadFromJsonAsync<SoftwareCentreRequestDto>())!;
        Assert.Equal(created.RequestId, replayed.RequestId);
        Assert.Equal(created.LinkedDeploymentTargetId, replayed.LinkedDeploymentTargetId);
    }

    [Fact]
    public async Task MaintenanceWindowExpiry_DependencyCycle_RingAutoPause_AndValidatedRollback_EndToEnd()
    {
        await using var factory = new HiveServerFactory { EnableSoftwareCentreExecution = true };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var approver = factory.CreateUserClient("S-1-5-21-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");

        var (device, product, relV1) = await SeedSignedApprovedProductAsync(
            factory, admin, swAdmin, approver, "site-a", "WS-SC-02", "THUMB-SC-02", "S-1-5-21-ex1", "1.0.0");

        // Publish newer v2.0.0 release afterwards so v1.0.0 becomes historical and rollback target
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var pkgV2 = await UploadDummyPackageAsync(swAdmin, "tool-2.0.msi");
        var relV2 = await CreateAndApproveSignedReleaseAsync(swAdmin, approver, product.ProductId, "2.0.0", pkgV2.Sha256);

        // Configure dependency v2 -> v1, then try creating cycle v1 -> v2 (must fail with 400)
        var depOk = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/releases/{relV2.ReleaseId:D}/dependencies",
            new SetReleaseDependenciesRequest([relV1.ReleaseId]));
        depOk.EnsureSuccessStatusCode();

        var cycleResp = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/releases/{relV1.ReleaseId:D}/dependencies",
            new SetReleaseDependenciesRequest([relV2.ReleaseId]));
        Assert.Equal(HttpStatusCode.BadRequest, cycleResp.StatusCode);

        // Clear dependency on v2 before rollback test
        await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/releases/{relV2.ReleaseId:D}/dependencies",
            new SetReleaseDependenciesRequest([]));

        // Future maintenance window schedules request without dispatching deployment target yet
        var winStart = factory.Clock.GetUtcNow().AddMinutes(15);
        var winEnd = winStart.AddMinutes(30);
        var winResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/software-centre/windows",
            new CreateMaintenanceWindowRequest("site-a", "Night Window", winStart, winEnd));
        Assert.Equal(HttpStatusCode.Created, winResp.StatusCode);
        var window = (await winResp.Content.ReadFromJsonAsync<MaintenanceWindowDto>())!;

        var scheduledResp = await examiner.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device.DeviceId, product.ProductId, relV2.ReleaseId, MaintenanceWindowId: window.WindowId));
        Assert.Equal(HttpStatusCode.Created, scheduledResp.StatusCode);
        var scheduled = (await scheduledResp.Content.ReadFromJsonAsync<SoftwareCentreRequestDto>())!;
        Assert.Equal("Scheduled", scheduled.State);

        // Advance clock past window end -> execute fails closed with window_expired & marks request Expired
        factory.Clock.Advance(TimeSpan.FromHours(1));
        var execExpired = await examiner.PostAsync($"/api/v1/software-centre/requests/{scheduled.RequestId:D}/execute", null);
        Assert.Equal(HttpStatusCode.Conflict, execExpired.StatusCode);

        var updatedReq = await examiner.GetFromJsonAsync<SoftwareCentreRequestDto[]>($"/api/v1/software-centre/requests?deviceId={device.DeviceId:D}");
        Assert.Contains(updatedReq!, r => r.RequestId == scheduled.RequestId && r.State == "Expired");

        // Staged ring auto-pauses when failure rate exceeds threshold, blocking installs & promotion
        var ringResp = await swAdmin.PutAsJsonAsync(
            "/api/v1/software-centre/rings",
            new UpsertSoftwareRolloutRingRequest("site-a", product.ProductId, relV2.ReleaseId, "LabPilot", 2, 4096, 20.0));
        ringResp.EnsureSuccessStatusCode();
        var ring = (await ringResp.Content.ReadFromJsonAsync<SoftwareRolloutRingDto>())!;

        await swAdmin.PostAsJsonAsync($"/api/v1/software-centre/rings/{ring.RingId:D}/outcome", new RecordRingOutcomeRequest(true));
        await swAdmin.PostAsJsonAsync($"/api/v1/software-centre/rings/{ring.RingId:D}/outcome", new RecordRingOutcomeRequest(false));
        var thirdOutcome = await swAdmin.PostAsJsonAsync($"/api/v1/software-centre/rings/{ring.RingId:D}/outcome", new RecordRingOutcomeRequest(false));
        var pausedRing = (await thirdOutcome.Content.ReadFromJsonAsync<SoftwareRolloutRingDto>())!;
        Assert.Equal("Paused", pausedRing.Status);

        var promotePaused = await swAdmin.PostAsync($"/api/v1/software-centre/rings/{ring.RingId:D}/promote", null);
        Assert.Equal(HttpStatusCode.Conflict, promotePaused.StatusCode);

        var blockedByRing = await examiner.PostAsJsonAsync(
            "/api/v1/software-centre/requests",
            new CreateSoftwareCentreRequest(device.DeviceId, product.ProductId, relV2.ReleaseId));
        Assert.Equal(HttpStatusCode.Conflict, blockedByRing.StatusCode);

        // Validated rollback from v2 -> v1 with migration notes queues typed P5 deployment target & records history
        var rollbackResp = await approver.PostAsJsonAsync(
            "/api/v1/software-centre/rollback",
            new CreateSoftwareRollbackRequest(
                device.DeviceId,
                product.ProductId,
                relV2.ReleaseId,
                relV1.ReleaseId,
                "Backup user profile sqlite DB before downgrade.",
                "Regression in v2.0.0 driver"));
        Assert.Equal(HttpStatusCode.Created, rollbackResp.StatusCode);
        var rollbackReq = (await rollbackResp.Content.ReadFromJsonAsync<SoftwareCentreRequestDto>())!;
        Assert.Equal("Rollback", rollbackReq.Kind);
        Assert.Equal("QueuedForDeployment", rollbackReq.State);
        Assert.NotNull(rollbackReq.LinkedDeploymentTargetId);

        var history = await examiner.GetFromJsonAsync<SoftwareCentreHistoryEntryDto[]>($"/api/v1/software-centre/history?deviceId={device.DeviceId:D}");
        Assert.NotNull(history);
        Assert.NotEmpty(history);
    }

    private static async Task<(DeviceDetailDto Device, SoftwareProductDto Product, SoftwareReleaseDto Release)> SeedSignedApprovedProductAsync(
        HiveServerFactory factory,
        HttpClient admin,
        HttpClient swAdmin,
        HttpClient approver,
        string siteId,
        string hostname,
        string thumbprint,
        string assignedUserSid,
        string version)
    {
        var tokenResp = await admin.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest(siteId, 30));
        tokenResp.EnsureSuccessStatusCode();
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;

        using var anon = factory.CreateClient();
        var enrollResp = await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, hostname, thumbprint, null, "1.2.3"));
        enrollResp.EnsureSuccessStatusCode();
        var enrolled = (await enrollResp.Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;

        var devResp = await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{enrolled.DeviceId:D}");
        var assignResp = await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{enrolled.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, assignedUserSid, devResp!.RowVersion));
        assignResp.EnsureSuccessStatusCode();
        var assignedDevice = (await assignResp.Content.ReadFromJsonAsync<DeviceDetailDto>())!;

        var prodResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/software/products",
            new CreateSoftwareProductRequest($"Tool-{hostname}", "Cordon", "SemVer", $"Tool-{hostname}", ["tool.exe"]));
        prodResp.EnsureSuccessStatusCode();
        var product = (await prodResp.Content.ReadFromJsonAsync<SoftwareProductDto>())!;

        var pkg = await UploadDummyPackageAsync(swAdmin, $"tool-{version}.msi");
        var release = await CreateAndApproveSignedReleaseAsync(swAdmin, approver, product.ProductId, version, pkg.Sha256);

        return (assignedDevice, product, release);
    }

    private static async Task<PackageUploadResponse> UploadDummyPackageAsync(HttpClient swAdmin, string fileName)
    {
        var payload = Encoding.UTF8.GetBytes($"SYNTHETIC-MSI-{fileName}");
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(content, "file", fileName);
        var uploadResp = await swAdmin.PostAsync("/api/v1/packages", form);
        uploadResp.EnsureSuccessStatusCode();
        return (await uploadResp.Content.ReadFromJsonAsync<PackageUploadResponse>())!;
    }

    private static async Task<SoftwareReleaseDto> CreateAndApproveSignedReleaseAsync(
        HttpClient swAdmin,
        HttpClient approver,
        Guid productId,
        string version,
        string sha256)
    {
        var relResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/software/releases",
            new CreateSoftwareReleaseRequest(productId, version, $"VAL-{version}", sha256));
        relResp.EnsureSuccessStatusCode();
        var rel = (await relResp.Content.ReadFromJsonAsync<SoftwareReleaseDto>())!;

        (await approver.PostAsJsonAsync($"/api/v1/software/releases/{rel.ReleaseId:D}/approve", new ApproveSoftwareReleaseRequest("OK"))).EnsureSuccessStatusCode();
        (await approver.PostAsJsonAsync($"/api/v1/software/releases/{rel.ReleaseId:D}/sign", new SignReleaseRequest())).EnsureSuccessStatusCode();
        (await swAdmin.PutAsJsonAsync(
            $"/api/v1/software-centre/releases/{rel.ReleaseId:D}/metadata",
            new UpsertReleaseMetadataRequest($"Validated release {version}", false, false, null, "MSI", 4096, false))).EnsureSuccessStatusCode();
        return rel;
    }
}
