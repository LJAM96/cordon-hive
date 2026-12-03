using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class SoftwareUpdatePolicyIntegrationTests
{
    private const string Examiner = "S-1-5-21-update-examiner";

    [Fact]
    public async Task ForceUpdate_QueuesMandatoryInstall_OnlyForPcsRunningAnOlderVersion_Once()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");

        await EnrollDeviceAsync(factory, admin, "WS-OLD", "THUMB-UP-OLD");
        await EnrollDeviceAsync(factory, admin, "WS-NEW", "THUMB-UP-NEW");
        await EnrollDeviceAsync(factory, admin, "WS-NONE", "THUMB-UP-NONE");
        using var oldPc = factory.CreateDeviceClient("THUMB-UP-OLD");
        using var newPc = factory.CreateDeviceClient("THUMB-UP-NEW");
        using var nonePc = factory.CreateDeviceClient("THUMB-UP-NONE");

        var product = await CreateProductAsync(swAdmin, "Arsenal Image Mounter", "Arsenal");
        var policyResp = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("ForceUpdate"));
        Assert.True(policyResp.IsSuccessStatusCode, await policyResp.Content.ReadAsStringAsync());

        await UploadInventoryAsync(factory, oldPc, ("Arsenal Image Mounter", "3.10.0"));
        await UploadInventoryAsync(factory, newPc, ("Arsenal Image Mounter", "3.11.0"));
        await UploadInventoryAsync(factory, nonePc, ("Some Other Tool", "1.0"));

        var package = await UploadPackageAsync(swAdmin, Encoding.UTF8.GetBytes("AIM-3.11-MSI"), "aim-3.11.msi");
        var release = await CreateReleaseAsync(swAdmin, product.ProductId, "3.11.0", package.Sha256);
        await ApproveAsync(swApprover, release.ReleaseId);

        // Approved but not signed: nothing the agent could install yet.
        Assert.Empty((await SyncAsync(oldPc)).PendingDeployments);

        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{release.ReleaseId:D}/sign", new SignReleaseRequest()))
            .EnsureSuccessStatusCode();

        var pending = Assert.Single((await SyncAsync(oldPc)).PendingDeployments);
        Assert.Equal(release.ReleaseId, pending.ReleaseId);
        Assert.Equal("Mandatory", pending.Policy);
        Assert.Equal("Pending", pending.State);
        Assert.Equal($"/api/v1/packages/{package.Id:D}/content", pending.Envelope.Manifest.DownloadRelativeUrl);

        Assert.Empty((await SyncAsync(newPc)).PendingDeployments);
        Assert.Empty((await SyncAsync(nonePc)).PendingDeployments);

        // Re-reporting the same old inventory does not queue a second install.
        await UploadInventoryAsync(factory, oldPc, ("Arsenal Image Mounter", "3.10.0"));
        Assert.Single((await SyncAsync(oldPc)).PendingDeployments);

        var policies = await swAdmin.GetFromJsonAsync<SoftwareUpdatePolicyDto[]>("/api/v1/software/update-policies");
        Assert.Equal("ForceUpdate", Assert.Single(policies!, p => p.ProductId == product.ProductId).Policy);
    }

    [Fact]
    public async Task NotifyOnly_IsTheDefault_AndTellsTheAssignedUser_WithoutQueueingAnything()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");

        var device = await EnrollDeviceAsync(factory, admin, "WS-NOTIFY", "THUMB-UP-NOTIFY");
        using var pc = factory.CreateDeviceClient("THUMB-UP-NOTIFY");
        var detail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        (await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, Examiner, detail.RowVersion))).EnsureSuccessStatusCode();

        var product = await CreateProductAsync(swAdmin, "Magnet AXIOM", "AXIOM");
        var policies = await swAdmin.GetFromJsonAsync<SoftwareUpdatePolicyDto[]>("/api/v1/software/update-policies");
        Assert.Equal("NotifyOnly", Assert.Single(policies!, p => p.ProductId == product.ProductId).Policy);

        await UploadInventoryAsync(factory, pc, ("Magnet AXIOM", "8.0.0"));

        var package = await UploadPackageAsync(swAdmin, Encoding.UTF8.GetBytes("AXIOM-8.1"), "axiom-8.1.msi");
        var release = await CreateReleaseAsync(swAdmin, product.ProductId, "8.1.0", package.Sha256);
        await ApproveAsync(swApprover, release.ReleaseId);
        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{release.ReleaseId:D}/sign", new SignReleaseRequest()))
            .EnsureSuccessStatusCode();

        Assert.Empty((await SyncAsync(pc)).PendingDeployments);

        var sync = await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        var note = Assert.Single(sync!.Items);
        Assert.Equal("software-centre", note.SourceId);
        Assert.Equal("SoftwareUpdate", note.Type);
        Assert.Contains("Magnet AXIOM 8.1.0", note.Title, StringComparison.Ordinal);
        Assert.Contains("Software Centre", note.SafeSummary, StringComparison.Ordinal);

        // Signing, re-reporting inventory or re-saving the policy never notifies the same PC twice.
        await UploadInventoryAsync(factory, pc, ("Magnet AXIOM", "8.0.0"));
        (await swAdmin.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("NotifyOnly"))).EnsureSuccessStatusCode();
        sync = await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        Assert.Single(sync!.Items);
    }

    [Fact]
    public async Task SwitchingToForceUpdate_QueuesPcsAlreadyBehind_AndPolicyChangesNeedCatalogueRights()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");

        await EnrollDeviceAsync(factory, admin, "WS-SWITCH", "THUMB-UP-SWITCH");
        using var pc = factory.CreateDeviceClient("THUMB-UP-SWITCH");
        var product = await CreateProductAsync(swAdmin, "FTK Imager", "FTK Imager");
        await UploadInventoryAsync(factory, pc, ("FTK Imager", "4.7.1"));

        var package = await UploadPackageAsync(swAdmin, Encoding.UTF8.GetBytes("FTK-4.7.3"), "ftk-4.7.3.msi");
        var release = await CreateReleaseAsync(swAdmin, product.ProductId, "4.7.3", package.Sha256);
        await ApproveAsync(swApprover, release.ReleaseId);
        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{release.ReleaseId:D}/sign", new SignReleaseRequest()))
            .EnsureSuccessStatusCode();
        Assert.Empty((await SyncAsync(pc)).PendingDeployments);

        var forbidden = await examiner.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("ForceUpdate"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var invalid = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("Sometimes"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // This PC was already notified about 4.7.3 under NotifyOnly, so switching does not also force it.
        var switched = await swAdmin.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("ForceUpdate"));
        var body = (await switched.Content.ReadFromJsonAsync<SetSoftwareUpdatePolicyResponse>())!;
        Assert.Equal("ForceUpdate", body.Policy.Policy);
        Assert.Equal(0, body.QueuedDeviceCount);

        // A newer release (approved later) is forced on it.
        factory.Clock.Advance(TimeSpan.FromDays(1));
        var package2 = await UploadPackageAsync(swAdmin, Encoding.UTF8.GetBytes("FTK-4.7.4"), "ftk-4.7.4.msi");
        var release2 = await CreateReleaseAsync(swAdmin, product.ProductId, "4.7.4", package2.Sha256);
        await ApproveAsync(swApprover, release2.ReleaseId);
        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{release2.ReleaseId:D}/sign", new SignReleaseRequest()))
            .EnsureSuccessStatusCode();
        var pending = Assert.Single((await SyncAsync(pc)).PendingDeployments);
        Assert.Equal(release2.ReleaseId, pending.ReleaseId);
        Assert.Equal("Mandatory", pending.Policy);
    }

    [Fact]
    public async Task ForcedInstall_FollowsTheAgentSequence_AndIsVerifiedAfterARebootWithAFreshLease()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var swApprover = factory.CreateUserClient("S-1-5-21-sw-approver", "SoftwareApprover", "*");

        await EnrollDeviceAsync(factory, admin, "WS-AGENT", "THUMB-UP-AGENT");
        using var pc = factory.CreateDeviceClient("THUMB-UP-AGENT");
        var product = await CreateProductAsync(swAdmin, "Autopsy", "Autopsy");
        (await swAdmin.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("ForceUpdate"))).EnsureSuccessStatusCode();
        await UploadInventoryAsync(factory, pc, ("Autopsy", "4.21.0"));
        var package = await UploadPackageAsync(swAdmin, Encoding.UTF8.GetBytes("AUTOPSY-4.22"), "autopsy-4.22.msi");
        var release = await CreateReleaseAsync(swAdmin, product.ProductId, "4.22.0", package.Sha256);
        await ApproveAsync(swApprover, release.ReleaseId);
        (await swApprover.PostAsJsonAsync($"/api/v1/software/releases/{release.ReleaseId:D}/sign", new SignReleaseRequest()))
            .EnsureSuccessStatusCode();

        await HeartbeatAsync(pc, "WS-AGENT");
        var target = Assert.Single((await SyncAsync(pc)).PendingDeployments).TargetId;

        // The agent downloads the package the manifest points at.
        var content = await pc.GetAsync($"/api/v1/packages/{package.Id:D}/content");
        Assert.Equal("AUTOPSY-4.22", await content.Content.ReadAsStringAsync());

        await EventAsync(pc, target, "Downloading", "download_started");
        await EventAsync(pc, target, "Staged", "package_verified");
        var lease = await LeaseAsync(pc, target);
        Assert.True(lease.Granted, lease.Message);
        await EventAsync(pc, target, "Installing", "installer_started", lease.LeaseId);
        await EventAsync(pc, target, "Verifying", "installer_succeeded", lease.LeaseId, 3010);
        await EventAsync(pc, target, "PendingReboot", "reboot_required", lease.LeaseId, 3010);
        Assert.Equal("PendingReboot", Assert.Single((await SyncAsync(pc)).PendingDeployments).State);

        // Some time later, after the PC restarted: the old lease has expired, a new one verifies the install.
        factory.Clock.Advance(TimeSpan.FromMinutes(30));
        await HeartbeatAsync(pc, "WS-AGENT");
        var fresh = await LeaseAsync(pc, target);
        Assert.True(fresh.Granted, fresh.Message);
        await EventAsync(pc, target, "Verifying", "verifying_after_restart", fresh.LeaseId);
        await EventAsync(pc, target, "Verified", "install_verified", fresh.LeaseId);
        Assert.Empty((await SyncAsync(pc)).PendingDeployments);
    }

    private static async Task HeartbeatAsync(HttpClient device, string hostname) =>
        (await device.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(Guid.NewGuid(), "1.2.3", ["deployments"], [], hostname, false, null)))
        .EnsureSuccessStatusCode();

    private static async Task<DeploymentLeaseResponse> LeaseAsync(HttpClient device, Guid targetId)
    {
        var resp = await device.PostAsync($"/api/v1/agent/deployments/{targetId:D}/lease", null);
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<DeploymentLeaseResponse>())!;
    }

    private static async Task EventAsync(
        HttpClient device, Guid targetId, string state, string reason, Guid? leaseId = null, int? exitCode = null)
    {
        var resp = await device.PostAsJsonAsync(
            $"/api/v1/agent/deployments/{targetId:D}/events",
            new DeploymentEventRequest(state, reason, null, leaseId, exitCode));
        Assert.True(resp.IsSuccessStatusCode, $"{state}: {await resp.Content.ReadAsStringAsync()}");
    }

    private static async Task<AgentSyncResponse> SyncAsync(HttpClient device) =>
        (await device.GetFromJsonAsync<AgentSyncResponse>("/api/v1/agent/sync"))!;

    private static async Task UploadInventoryAsync(HiveServerFactory factory, HttpClient device, params (string Name, string Version)[] items)
    {
        var now = factory.Clock.GetUtcNow();
        var resp = await device.PutAsJsonAsync(
            "/api/v1/agent/inventory",
            new InventorySnapshotRequest(
                1,
                IsComplete: true,
                items.Select(i => new InstalledSoftwareItemDto(i.Name, "Vendor", i.Version, "Registry", "Machine", "Verified", now)).ToArray(),
                now));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<SoftwareProductDto> CreateProductAsync(HttpClient client, string name, string matchPattern)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/software/products",
            new CreateSoftwareProductRequest(name, "Vendor", "NumericSegments", matchPattern));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SoftwareProductDto>())!;
    }

    private static async Task<SoftwareReleaseDto> CreateReleaseAsync(HttpClient client, Guid productId, string version, string sha256)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/software/releases",
            new CreateSoftwareReleaseRequest(productId, version, $"VAL-{version}", sha256));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SoftwareReleaseDto>())!;
    }

    private static async Task ApproveAsync(HttpClient approver, Guid releaseId) =>
        (await approver.PostAsJsonAsync(
            $"/api/v1/software/releases/{releaseId:D}/approve",
            new ApproveSoftwareReleaseRequest("Validated"))).EnsureSuccessStatusCode();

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

    private static async Task<EnrollDeviceResponse> EnrollDeviceAsync(
        WebApplicationFactory<Program> factory,
        HttpClient adminClient,
        string hostname,
        string thumbprint)
    {
        var tokenResp = await adminClient.PostAsJsonAsync(
            "/api/v1/enrollment-tokens",
            new CreateEnrollmentTokenRequest("CCU-LAB", 30));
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
