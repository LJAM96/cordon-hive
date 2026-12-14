using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Hive.Infrastructure.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        Assert.Equal(
            SoftwareUpdateNotificationSource.Format(product.ProductId, SoftwareUpdateNotificationStatus.Available),
            note.SourceId);
        Assert.Equal("SoftwareUpdate", note.Type);
        Assert.Contains("Magnet AXIOM 8.1.0", note.Title, StringComparison.Ordinal);
        Assert.Contains("Software Centre", note.SafeSummary, StringComparison.Ordinal);

        // Signing, re-reporting inventory or re-saving the policy never notifies the same PC twice.
        await UploadInventoryAsync(factory, pc, ("Magnet AXIOM", "8.0.0"));
        (await swAdmin.PutAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/update-policy",
            new SetSoftwareUpdatePolicyRequest("NotifyOnly"))).EnsureSuccessStatusCode();
        sync = await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        Assert.Null(Assert.Single(sync!.Items).CancelledAtUtc);

        // Updated by hand: the next inventory shows the approved version and the "available" notice is withdrawn.
        await UploadInventoryAsync(factory, pc, ("Magnet AXIOM", "8.1.0"));
        sync = await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        Assert.NotNull(Assert.Single(sync!.Items).CancelledAtUtc);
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
    public async Task ForcedInstall_TellsTheUser_WhenItWaitsForTheTool_WhenItStarts_AndWhenItIsDone()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");
        var device = await EnrollDeviceAsync(factory, admin, "WS-PROGRESS", "THUMB-UP-PROGRESS");
        using var pc = factory.CreateDeviceClient("THUMB-UP-PROGRESS");
        var detail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        (await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, Examiner, detail.RowVersion))).EnsureSuccessStatusCode();
        var product = await CreateProductAsync(admin, "Cellebrite Inseyets UFED", "Inseyets UFED");
        await UploadInventoryAsync(factory, pc, ("Inseyets UFED 10.11.1.457", "10.11.1.457"));
        var main = await StreamAsync(admin, "UFED Setup.exe", "UFED");
        (await admin.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/publish",
            new PublishSoftwareUpdateRequest("10.12.0.1016", main.PackageId, null, "InnoSetup", null,
                ["Exodus.CellebriteTouch.exe"], "ForceUpdate", null))).EnsureSuccessStatusCode();
        await HeartbeatAsync(pc, "WS-PROGRESS");
        var target = Assert.Single((await SyncAsync(pc)).PendingDeployments).TargetId;

        // Only the latest status for the tool stays open; each new one replaces the last.
        async Task<string[]> TitlesAsync() =>
            (await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications"))!.Items
                .Where(n => n.CancelledAtUtc is null)
                .Where(n => SoftwareUpdateNotificationSource.TryParse(n.SourceId, out var id, out _) && id == product.ProductId)
                .Select(n => n.Title)
                .ToArray();

        async Task<SoftwareUpdateNotificationStatus> StatusAsync()
        {
            var open = (await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications"))!.Items
                .Single(n => n.CancelledAtUtc is null);
            Assert.True(SoftwareUpdateNotificationSource.TryParse(open.SourceId, out _, out var status));
            return status;
        }

        await EventAsync(pc, target, "Downloading", "download_started");
        await EventAsync(pc, target, "Staged", "package_verified");
        Assert.Empty(await TitlesAsync());

        // UFED is open: told once, not on every 15-minute retry (the agent re-stages, then defers again).
        await EventAsync(pc, target, "Deferred", "protected_workload_active");
        await EventAsync(pc, target, "Staged", "retrying");
        await EventAsync(pc, target, "Deferred", "protected_workload_active");
        await EventAsync(pc, target, "Staged", "retrying");
        Assert.Equal(["Cellebrite Inseyets UFED update waiting for you to close it"], await TitlesAsync());
        Assert.Equal(SoftwareUpdateNotificationStatus.InProgress, await StatusAsync());

        var lease = await LeaseAsync(pc, target);
        Assert.True(lease.Granted, lease.Message);
        await EventAsync(pc, target, "Installing", "installer_started", lease.LeaseId);
        Assert.Equal(["Cellebrite Inseyets UFED is updating: don't open it"], await TitlesAsync());
        Assert.Equal(SoftwareUpdateNotificationStatus.InProgress, await StatusAsync());

        await EventAsync(pc, target, "Verifying", "installer_succeeded", lease.LeaseId, 0);
        await EventAsync(pc, target, "Verified", "install_verified", lease.LeaseId);
        Assert.Equal(["Cellebrite Inseyets UFED 10.12.0.1016 is ready"], await TitlesAsync());
        Assert.Equal(SoftwareUpdateNotificationStatus.Completed, await StatusAsync());
    }

    [Fact]
    public async Task Rollback_ArchivesTheBadVersion_AndPutsTheOlderOneBackOnPcsThatHaveIt()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");
        var device = await EnrollDeviceAsync(factory, admin, "WS-ROLLBACK", "THUMB-UP-ROLLBACK");
        using var pc = factory.CreateDeviceClient("THUMB-UP-ROLLBACK");
        var detail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        (await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, Examiner, detail.RowVersion))).EnsureSuccessStatusCode();

        var toolName = $"TeraCopy {Guid.NewGuid():N}"[..20];
        var product = await CreateProductAsync(admin, toolName, toolName);
        async Task<SoftwareReleaseDto> PublishAsync(string version)
        {
            var package = await StreamAsync(admin, $"TeraCopy-{version}.exe", $"TERACOPY-{version}");
            var response = await admin.PostAsJsonAsync(
                $"/api/v1/software/products/{product.ProductId:D}/publish",
                new PublishSoftwareUpdateRequest(version, package.PackageId, null, "InnoSetup", null, ["TeraCopy.exe"], "NotifyOnly", null));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!.Release;
        }

        // A Software Admin can submit but not release, so the submission waits in the tool's "pending" folder for an approver.
        using var softwareAdmin = factory.CreateUserClient("S-1-5-21-swadmin", "SoftwareAdmin", "*");
        var submittedPackage = await StreamAsync(softwareAdmin, "TeraCopy-4.2.0.exe", "TERACOPY-4.2.0");
        var submitted = await softwareAdmin.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/publish",
            new PublishSoftwareUpdateRequest("4.2.0", submittedPackage.PackageId, null, "InnoSetup", null, ["TeraCopy.exe"], "NotifyOnly", null));
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        var submittedResult = (await submitted.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!;
        Assert.False(submittedResult.Released);
        var pendingRelease = submittedResult.Release;
        var storeRoot = factory.Services.GetRequiredService<IOptions<PackageStorageOptions>>().Value.RootPath;
        var toolFolder = Path.Combine(storeRoot, toolName.ToLowerInvariant().Replace(' ', '-'));
        Assert.True(File.Exists(Path.Combine(toolFolder, "pending", "4.2.0", "TeraCopy-4.2.0.exe")));
        (await admin.PostAsJsonAsync(
            $"/api/v1/software/releases/{pendingRelease.ReleaseId:D}/withdraw",
            new WithdrawSoftwareReleaseRequest("Not this one"))).EnsureSuccessStatusCode();
        Assert.True(File.Exists(Path.Combine(toolFolder, "archive", "4.2.0", "TeraCopy-4.2.0.exe")));

        var good = await PublishAsync("4.0.5");
        factory.Clock.Advance(TimeSpan.FromDays(30));
        var bad = await PublishAsync("4.1.0");
        await UploadInventoryAsync(factory, pc, (toolName, "4.1.0"));
        await HeartbeatAsync(pc, "WS-ROLLBACK");
        Assert.Empty((await SyncAsync(pc)).PendingDeployments);

        // Each tool has its own folder: the current version, and every earlier one kept in the archive.
        var root = factory.Services.GetRequiredService<IOptions<PackageStorageOptions>>().Value.RootPath;
        var tool = Path.Combine(root, toolName.ToLowerInvariant().Replace(' ', '-'));
        Assert.True(File.Exists(Path.Combine(tool, "current", "4.1.0", "TeraCopy-4.1.0.exe")));
        Assert.True(File.Exists(Path.Combine(tool, "archive", "4.0.5", "TeraCopy-4.0.5.exe")));

        // Only approvers and administrators can roll back, with a reason, to an earlier version.
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/rollback",
            new RollbackSoftwareRequest(good.ReleaseId, "Corrupts copies"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/rollback",
            new RollbackSoftwareRequest(bad.ReleaseId, "Already current"))).StatusCode);

        var rolledBack = await admin.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/rollback",
            new RollbackSoftwareRequest(good.ReleaseId, "4.1.0 corrupts copies over SMB"));
        Assert.True(rolledBack.IsSuccessStatusCode, await rolledBack.Content.ReadAsStringAsync());
        var result = (await rolledBack.Content.ReadFromJsonAsync<RollbackSoftwareResponse>())!;
        Assert.Equal("Approved", result.Reinstated.ApprovalState);
        Assert.Equal("Withdrawn", result.Withdrawn.ApprovalState);
        Assert.Equal(1, result.QueuedDeviceCount);

        // The files swap places: 4.0.5 is current again and 4.1.0 is kept in the archive.
        Assert.True(File.Exists(Path.Combine(tool, "current", "4.0.5", "TeraCopy-4.0.5.exe")));
        Assert.True(File.Exists(Path.Combine(tool, "archive", "4.1.0", "TeraCopy-4.1.0.exe")));

        // The PC is told to remove 4.1.0 and put 4.0.5 back, even though the tool is only "notify" for updates.
        var pending = Assert.Single((await SyncAsync(pc)).PendingDeployments);
        Assert.Equal("Rollback", pending.Policy);
        Assert.Equal(good.ReleaseId, pending.ReleaseId);
        Assert.Equal("4.0.5", pending.Envelope.Manifest.Version);

        await EventAsync(pc, pending.TargetId, "Downloading", "download_started");
        await EventAsync(pc, pending.TargetId, "Staged", "package_verified");
        var lease = await LeaseAsync(pc, pending.TargetId);
        Assert.True(lease.Granted, lease.Message);
        await EventAsync(pc, pending.TargetId, "Installing", "installer_started", lease.LeaseId);
        await EventAsync(pc, pending.TargetId, "Verifying", "installer_succeeded", lease.LeaseId, 0);
        await EventAsync(pc, pending.TargetId, "Verified", "install_verified", lease.LeaseId);

        var open = (await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications"))!.Items
            .Where(n => n.CancelledAtUtc is null)
            .Select(n => n.Title)
            .ToArray();
        Assert.Contains($"{toolName} rolled back to 4.0.5", open);
        Assert.DoesNotContain(open, t => t.Contains("is being rolled back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SoftwareCentre_ListsApprovedTools_AndQueuesInstallReinstallAndUninstallForThisPc()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");
        var device = await EnrollDeviceAsync(factory, admin, "WS-CENTRE", "THUMB-UP-CENTRE");
        using var pc = factory.CreateDeviceClient("THUMB-UP-CENTRE");
        var detail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        (await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, Examiner, detail.RowVersion))).EnsureSuccessStatusCode();

        async Task<SoftwareProductDto> PublishToolAsync(string name, string version)
        {
            var product = await CreateProductAsync(admin, name, name);
            var package = await StreamAsync(admin, $"{name}-{version}.exe", $"{name}-{version}");
            var response = await admin.PostAsJsonAsync(
                $"/api/v1/software/products/{product.ProductId:D}/publish",
                new PublishSoftwareUpdateRequest(version, package.PackageId, null, "InnoSetup", null, [$"{name}.exe"], "NotifyOnly", "Fixes the copy bug."));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return product;
        }

        var installed = await PublishToolAsync("TeraCopy", "4.0.5");
        var missing = await PublishToolAsync("HashMyFiles", "2.44");
        await UploadInventoryAsync(factory, pc, ("TeraCopy", "4.0.5"));
        await HeartbeatAsync(pc, "WS-CENTRE");

        var catalogue = (await examiner.GetFromJsonAsync<SoftwareCatalogueDto>(
            $"/api/v1/software/catalogue?deviceId={device.DeviceId:D}"))!;
        Assert.False(catalogue.CanManage);
        var tera = Assert.Single(catalogue.Items, i => i.ProductId == installed.ProductId);
        Assert.Equal(("UpToDate", "4.0.5", "4.0.5", "Fixes the copy bug."), (tera.State, tera.InstalledVersion, tera.ApprovedVersion, tera.ReleaseNotes));
        Assert.NotNull(tera.ReleasedAtUtc);
        var hash = Assert.Single(catalogue.Items, i => i.ProductId == missing.ProductId);
        Assert.Equal("NotInstalled", hash.State);

        // Only actions that fit: no "Update" for an up-to-date tool, no "Uninstall" for one that isn't there.
        Assert.Equal(HttpStatusCode.Conflict, (await examiner.PostAsJsonAsync(
            "/api/v1/software/catalogue/actions",
            new SoftwareCatalogueActionRequest(device.DeviceId, installed.ProductId, "Update"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await examiner.PostAsJsonAsync(
            "/api/v1/software/catalogue/actions",
            new SoftwareCatalogueActionRequest(device.DeviceId, missing.ProductId, "Uninstall"))).StatusCode);

        var install = await examiner.PostAsJsonAsync(
            "/api/v1/software/catalogue/actions",
            new SoftwareCatalogueActionRequest(device.DeviceId, missing.ProductId, "Install"));
        Assert.True(install.IsSuccessStatusCode, await install.Content.ReadAsStringAsync());
        var uninstall = await examiner.PostAsJsonAsync(
            "/api/v1/software/catalogue/actions",
            new SoftwareCatalogueActionRequest(device.DeviceId, installed.ProductId, "Uninstall"));
        Assert.True(uninstall.IsSuccessStatusCode, await uninstall.Content.ReadAsStringAsync());

        // One action per tool at a time.
        Assert.Equal(HttpStatusCode.Conflict, (await examiner.PostAsJsonAsync(
            "/api/v1/software/catalogue/actions",
            new SoftwareCatalogueActionRequest(device.DeviceId, installed.ProductId, "Reinstall"))).StatusCode);

        var pending = (await SyncAsync(pc)).PendingDeployments;
        Assert.Equal("Mandatory", Assert.Single(pending, p => p.Envelope.Manifest.ProductId == missing.ProductId).Policy);
        var removal = Assert.Single(pending, p => p.Envelope.Manifest.ProductId == installed.ProductId);
        Assert.Equal("Uninstall", removal.Policy);
        catalogue = (await examiner.GetFromJsonAsync<SoftwareCatalogueDto>(
            $"/api/v1/software/catalogue?deviceId={device.DeviceId:D}"))!;
        Assert.Equal("Uninstall", catalogue.Items.Single(i => i.ProductId == installed.ProductId).ActiveAction);

        // The agent removes it (nothing to download) and the user is told it's gone.
        await EventAsync(pc, removal.TargetId, "Downloading", "download_started");
        await EventAsync(pc, removal.TargetId, "Staged", "nothing_to_download");
        var lease = await LeaseAsync(pc, removal.TargetId);
        Assert.True(lease.Granted, lease.Message);
        await EventAsync(pc, removal.TargetId, "Installing", "installer_started", lease.LeaseId);
        await EventAsync(pc, removal.TargetId, "Verifying", "uninstall_succeeded", lease.LeaseId);
        await EventAsync(pc, removal.TargetId, "Verified", "uninstall_verified", lease.LeaseId);
        await UploadInventoryAsync(factory, pc, ("Something Else", "1.0"));

        catalogue = (await examiner.GetFromJsonAsync<SoftwareCatalogueDto>(
            $"/api/v1/software/catalogue?deviceId={device.DeviceId:D}"))!;
        var removed = catalogue.Items.Single(i => i.ProductId == installed.ProductId);
        Assert.Equal(("NotInstalled", (string?)null, "Uninstall finished"), (removed.State, removed.ActiveAction, removed.LastActionResult));
        var open = (await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications"))!.Items
            .Where(n => n.CancelledAtUtc is null)
            .Select(n => n.Title)
            .ToArray();
        Assert.Contains("TeraCopy uninstalled", open);

        // Administrators see the tool on every PC; examiners don't.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await examiner.GetAsync($"/api/v1/software/products/{installed.ProductId:D}/machines")).StatusCode);
        var machines = (await admin.GetFromJsonAsync<SoftwareProductMachineDto[]>(
            $"/api/v1/software/products/{installed.ProductId:D}/machines"))!;
        var row = Assert.Single(machines);
        Assert.Equal(("WS-CENTRE", "NotInstalled"), (row.Hostname, row.State));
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

    [Fact]
    public async Task AdminPublishesAMultiFileExeUpdate_InOneStep_AndForceUpdateQueuesASilentSignedInstall()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");

        await EnrollDeviceAsync(factory, admin, "WS-UFED", "THUMB-PUB-UFED");
        using var pc = factory.CreateDeviceClient("THUMB-PUB-UFED");
        var product = await CreateProductAsync(admin, "Cellebrite Inseyets UFED", "Inseyets UFED");
        await UploadInventoryAsync(factory, pc, ("Inseyets UFED 10.11.1.457", "10.11.1.457"));

        var main = await StreamAsync(admin, "UFED Setup 10.12.exe", "MAIN-EXE");
        var bin1 = await StreamAsync(admin, "UFED Setup 10.12-1.bin", "BIN-ONE");
        var bin2 = await StreamAsync(admin, "UFED Setup 10.12-2.bin", "BIN-TWO");
        Assert.False(main.AlreadyStored);

        // Re-sending an identical file reuses the stored copy.
        var again = await StreamAsync(admin, "UFED Setup 10.12-1.bin", "BIN-ONE");
        Assert.True(again.AlreadyStored);
        Assert.Equal(bin1.PackageId, again.PackageId);

        var publish = await admin.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/publish",
            new PublishSoftwareUpdateRequest(
                "10.12.0.1016", main.PackageId, [bin1.PackageId, bin2.PackageId], "InnoSetup", null,
                ["Exodus.CellebriteTouch", "Loader.exe"], "ForceUpdate", null));
        Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());
        var result = (await publish.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!;
        Assert.True(result.Released);
        Assert.Equal(1, result.QueuedDeviceCount);
        Assert.Equal("Approved", result.Release.ApprovalState);
        Assert.Equal("S-1-5-21-admin", result.Release.ApprovedBySid);

        var pending = Assert.Single((await SyncAsync(pc)).PendingDeployments);
        Assert.Equal("Mandatory", pending.Policy);
        var manifest = pending.Envelope.Manifest;
        Assert.Equal("EXE", manifest.InstallerType);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /NOCANCEL", manifest.SilentArgs);
        Assert.Equal("UFED Setup 10.12.exe", manifest.PackageFileName);
        Assert.Equal(main.Sha256, manifest.PackageSha256);
        Assert.Equal(["Exodus.CellebriteTouch.exe", "Loader.exe"], manifest.ProtectedProcesses);
        Assert.NotNull(manifest.AdditionalFiles);
        Assert.Equal(["UFED Setup 10.12-1.bin", "UFED Setup 10.12-2.bin"], manifest.AdditionalFiles!.Select(f => f.FileName));
        Assert.Equal($"/api/v1/packages/{bin2.PackageId:D}/content", manifest.AdditionalFiles![1].DownloadRelativeUrl);
        Assert.Contains("\"additionalFiles\":[", pending.Envelope.ManifestCanonicalJson, StringComparison.Ordinal);

        // The side files download like any package.
        var content = await pc.GetByteArrayAsync(manifest.AdditionalFiles![0].DownloadRelativeUrl);
        Assert.Equal("BIN-ONE", Encoding.UTF8.GetString(content));
    }

    [Fact]
    public async Task StaffSubmittedUpdate_NeedsSomeoneElseToRelease_ThenTheUserStartsItFromTheirPc()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin,SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");
        using var otherExaminer = factory.CreateUserClient("S-1-5-21-someone-else", "Examiner", "CCU-LAB");

        var device = await EnrollDeviceAsync(factory, admin, "WS-PA", "THUMB-PUB-PA");
        using var pc = factory.CreateDeviceClient("THUMB-PUB-PA");
        var detail = (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{device.DeviceId:D}"))!;
        (await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, Examiner, detail.RowVersion))).EnsureSuccessStatusCode();

        var product = await CreateProductAsync(swAdmin, "Cellebrite Inseyets PA", "Cellebrite Inseyets PA 1");
        await UploadInventoryAsync(
            factory, pc,
            ("Cellebrite Inseyets PA 10.11.0", "10.11.0.3030"),
            ("Cellebrite Inseyets PA Prerequisites 10.10.0", "10.10.0.18"));

        var main = await StreamAsync(swAdmin, "Cellebrite_Inseyets_PA_10.12.0.958.exe", "PA-BUNDLE");
        var publish = await swAdmin.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/publish",
            new PublishSoftwareUpdateRequest(
                "10.12.0.958", main.PackageId, null, "WixBurn", null, ["CellebritePhysicalAnalyzer.exe"], null, "Beta check"));
        var submitted = (await publish.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!;
        Assert.False(submitted.Released);
        Assert.Equal("Draft", submitted.Release.ApprovalState);
        Assert.Empty((await examiner.GetFromJsonAsync<AvailableSoftwareUpdateDto[]>(
            $"/api/v1/software/updates?deviceId={device.DeviceId:D}"))!);

        // Even with SoftwareApprover, the submitter can't release their own update.
        var self = await swAdmin.PostAsync($"/api/v1/software/releases/{submitted.Release.ReleaseId:D}/release", null);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);

        var released = await admin.PostAsync($"/api/v1/software/releases/{submitted.Release.ReleaseId:D}/release", null);
        Assert.True(released.IsSuccessStatusCode, await released.Content.ReadAsStringAsync());
        var releaseResult = (await released.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!;
        Assert.Equal(1, releaseResult.NotifiedDeviceCount);
        Assert.Empty((await SyncAsync(pc)).PendingDeployments);

        var notes = await examiner.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        Assert.Contains("Cellebrite Inseyets PA 10.12.0.958", Assert.Single(notes!.Items).Title, StringComparison.Ordinal);

        var available = Assert.Single((await examiner.GetFromJsonAsync<AvailableSoftwareUpdateDto[]>(
            $"/api/v1/software/updates?deviceId={device.DeviceId:D}"))!);
        Assert.Equal("Available", available.Status);
        Assert.Equal("10.11.0.3030", available.InstalledVersion);
        Assert.Equal("NotifyOnly", available.Policy);

        var notMine = await otherExaminer.PostAsJsonAsync(
            "/api/v1/software/updates/start", new StartSoftwareUpdateRequest(device.DeviceId, available.ReleaseId));
        Assert.Equal(HttpStatusCode.Forbidden, notMine.StatusCode);

        var start = await examiner.PostAsJsonAsync(
            "/api/v1/software/updates/start", new StartSoftwareUpdateRequest(device.DeviceId, available.ReleaseId));
        Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
        var started = (await start.Content.ReadFromJsonAsync<AvailableSoftwareUpdateDto>())!;
        Assert.Equal("Pending", started.Status);
        Assert.NotNull(started.TargetId);

        var pending = Assert.Single((await SyncAsync(pc)).PendingDeployments);
        Assert.Equal(started.TargetId, pending.TargetId);
        Assert.Equal("/quiet /norestart", pending.Envelope.Manifest.SilentArgs);
        Assert.Null(pending.Envelope.Manifest.AdditionalFiles);

        // Pressing "Update now" twice doesn't queue a second install.
        var twice = await examiner.PostAsJsonAsync(
            "/api/v1/software/updates/start", new StartSoftwareUpdateRequest(device.DeviceId, available.ReleaseId));
        Assert.Equal(started.TargetId, (await twice.Content.ReadFromJsonAsync<AvailableSoftwareUpdateDto>())!.TargetId);
        Assert.Single((await SyncAsync(pc)).PendingDeployments);
    }

    [Fact]
    public async Task AnyLabUser_CanPutForwardAnUpdate_ButOnlyAnAdminReleasesIt_AndTheyCantChangeThePolicy()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");
        var product = await CreateProductAsync(admin, "Magnet AXIOM", "Magnet AXIOM");

        var installer = await StreamAsync(examiner, "AXIOM-8.1.exe", "AXIOM-81");
        var publish = await examiner.PostAsJsonAsync(
            $"/api/v1/software/products/{product.ProductId:D}/publish",
            new PublishSoftwareUpdateRequest("8.1", installer.PackageId, null, "NSIS", null, null, "ForceUpdate", null));
        Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());
        var submitted = (await publish.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!;
        Assert.False(submitted.Released);
        Assert.Equal("Draft", submitted.Release.ApprovalState);

        // Their policy choice is ignored: it would change every PC straight away.
        var policies = (await admin.GetFromJsonAsync<SoftwareUpdatePolicyDto[]>("/api/v1/software/update-policies"))!;
        Assert.DoesNotContain(policies, p => p.ProductId == product.ProductId && p.Policy == "ForceUpdate");

        var self = await examiner.PostAsync($"/api/v1/software/releases/{submitted.Release.ReleaseId:D}/release", null);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);

        var released = await admin.PostAsync($"/api/v1/software/releases/{submitted.Release.ReleaseId:D}/release", null);
        Assert.True(released.IsSuccessStatusCode, await released.Content.ReadAsStringAsync());
        Assert.True((await released.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!.Released);
    }

    [Fact]
    public async Task PublishRejectsUnsafeArgumentsMismatchedInstallersDuplicateNamesAndRepeatVersions()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var examiner = factory.CreateUserClient(Examiner, "Examiner", "CCU-LAB");
        var product = await CreateProductAsync(admin, "X-Ways Forensics", "X-Ways");
        var exe = await StreamAsync(admin, "setup.exe", "EXE");
        var bin = await StreamAsync(admin, "data.bin", "BIN-A");
        var binDup = await StreamAsync(admin, "DATA.bin", "BIN-B");

        async Task<HttpStatusCode> Publish(HttpClient client, PublishSoftwareUpdateRequest request) =>
            (await client.PostAsJsonAsync($"/api/v1/software/products/{product.ProductId:D}/publish", request)).StatusCode;

        Assert.Equal(HttpStatusCode.BadRequest, await Publish(admin, new("1.0", exe.PackageId, null, "Custom", "/LOG=\"C:\\x\"", null, null, null)));
        Assert.Equal(HttpStatusCode.BadRequest, await Publish(admin, new("1.0", exe.PackageId, null, "MSI", null, null, null, null)));
        Assert.Equal(HttpStatusCode.BadRequest, await Publish(admin, new("1.0", exe.PackageId, null, "Zip", null, null, null, null)));
        Assert.Equal(HttpStatusCode.BadRequest, await Publish(admin, new("1.0", exe.PackageId, [bin.PackageId, binDup.PackageId], "NSIS", null, null, null, null)));
        Assert.Equal(HttpStatusCode.BadRequest, await Publish(admin, new("1.0", exe.PackageId, null, "NSIS", null, ["..\\evil.exe"], null, null)));
        Assert.Equal(HttpStatusCode.OK, await Publish(admin, new("1.0", exe.PackageId, [bin.PackageId], "NSIS", null, null, null, null)));
        Assert.Equal(HttpStatusCode.Conflict, await Publish(admin, new("1.0", exe.PackageId, null, "NSIS", null, null, null, null)));

        var noName = await admin.PutAsync("/api/v1/packages/stream?fileName=..", new ByteArrayContent([1]));
        Assert.Equal(HttpStatusCode.BadRequest, noName.StatusCode);
    }

    [Fact]
    public async Task PortableTool_IsPublishedAsASignedFolderArchive_AndAgentsAreToldHowToFindIt()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        await EnrollDeviceAsync(factory, admin, "WS-XWAYS", "THUMB-PUB-XWAYS");
        using var pc = factory.CreateDeviceClient("THUMB-PUB-XWAYS");
        var product = await CreateProductAsync(admin, "X-Ways Forensics", "X-Ways Forensics");
        await UploadInventoryAsync(factory, pc, ("X-Ways Forensics", "21.2.0.0"));
        var zip = await StreamAsync(admin, "X-Ways Forensics 21.3.0.zip", "ZIP");
        var exe = await StreamAsync(admin, "xwb64.exe", "EXE");
        var url = $"/api/v1/software/products/{product.ProductId:D}/publish";
        var portable = new PortableInstallRequest(@"C:\Program Files\X-Ways Forensics", "xwb64.exe", "X-Ways Forensics");

        // Bad folders, missing details, and a non-zip package are refused.
        foreach (var bad in new[]
                 {
                     portable with { InstallDir = @"C:\Windows\System32\X" },
                     portable with { InstallDir = @"C:\Program Files\..\Windows" },
                     portable with { InstallDir = @"D:\Tools\XW" },
                     portable with { LaunchExe = @"..\xwb64.exe" },
                     portable with { ShortcutName = "a/b" }
                 })
        {
            var refused = await admin.PostAsJsonAsync(url, new PublishSoftwareUpdateRequest(
                "21.3.0", zip.PackageId, null, "Portable", null, null, null, null, bad));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, new PublishSoftwareUpdateRequest(
            "21.3.0", zip.PackageId, null, "Portable", null, null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, new PublishSoftwareUpdateRequest(
            "21.3.0", exe.PackageId, null, "Portable", null, null, null, null, portable))).StatusCode);

        var publish = await admin.PostAsJsonAsync(url, new PublishSoftwareUpdateRequest(
            "21.3.0", zip.PackageId, null, "Portable", null, ["xwb.exe"], "ForceUpdate", null, portable));
        Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());
        Assert.Equal(1, (await publish.Content.ReadFromJsonAsync<PublishSoftwareUpdateResponse>())!.QueuedDeviceCount);

        var sync = await SyncAsync(pc);
        var manifest = Assert.Single(sync.PendingDeployments).Envelope.Manifest;
        Assert.Equal("ZIP", manifest.InstallerType);
        Assert.Equal("validated-portable-folder", manifest.InstallProfile);
        Assert.Equal("FileVersion", manifest.VerificationType);
        Assert.Equal(@"C:\Program Files\X-Ways Forensics\xwb64.exe", manifest.VerificationTarget);
        Assert.Equal(["xwb64.exe", "xwb.exe"], manifest.ProtectedProcesses);
        Assert.Equal(new SignedPortableInstallDto(@"C:\Program Files\X-Ways Forensics", "xwb64.exe", "X-Ways Forensics"), manifest.Portable);

        var rule = Assert.Single(sync.PortableDetections!);
        Assert.Equal("X-Ways Forensics", rule.DisplayName);
        Assert.Equal(["xwb64.exe", "xwb.exe"], rule.ExeNames);
        Assert.Equal(@"C:\Program Files\X-Ways Forensics\xwb64.exe", rule.ManagedPath);
    }

    private static async Task<StreamedPackageResponse> StreamAsync(HttpClient client, string fileName, string content)
    {
        var response = await client.PutAsync(
            $"/api/v1/packages/stream?fileName={Uri.EscapeDataString(fileName)}",
            new ByteArrayContent(Encoding.UTF8.GetBytes(content)));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StreamedPackageResponse>())!;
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
