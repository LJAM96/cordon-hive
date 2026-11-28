using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Infrastructure.Migrations;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class AssetManagementIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedAssetManagementMigrationAfterPowerWakeOnLan()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var assetResource = sqlResources.SingleOrDefault(r => r.EndsWith("0011_AssetManagement.sql", StringComparison.Ordinal));
        Assert.NotNull(assetResource);

        var powerIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0010_PowerWakeOnLan.sql", StringComparison.Ordinal));
        var assetIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0011_AssetManagement.sql", StringComparison.Ordinal));
        Assert.True(powerIdx >= 0 && assetIdx > powerIdx);

        using var stream = assembly.GetManifestResourceStream(assetResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS assets", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS asset_assignments", sql, StringComparison.Ordinal);
        Assert.Contains("ux_asset_assignments_active", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS asset_events", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsset_RejectsExhibitsAndDuplicates()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");

        // Exhibit category rejected -> 400
        var exhibitCategoryResp = await admin.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                "EXH-001",
                "Exhibit",
                "site-a",
                "SanDisk",
                "Extreme Pro",
                "SN-EXH-1"));
        Assert.Equal(HttpStatusCode.BadRequest, exhibitCategoryResp.StatusCode);

        // Evidential notes rejected -> 400
        var exhibitNotesResp = await admin.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                "AST-EXH-NOTES",
                "LabStorage",
                "site-a",
                "Synology",
                "DS923+",
                "SN-LAB-1",
                Notes: "Contains seized case media drive"));
        Assert.Equal(HttpStatusCode.BadRequest, exhibitNotesResp.StatusCode);

        // Valid asset creation -> 201
        var createResp = await admin.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                "AST-WB-001",
                "ForensicWriteBlocker",
                "site-a",
                "Tableau",
                "T35u",
                "WB-SN-1001"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        // Duplicate asset number (case-insensitive) -> 409
        var duplicateResp = await admin.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                "ast-wb-001",
                "ForensicWriteBlocker",
                "site-a",
                "Tableau",
                "T35u",
                "WB-SN-1002"));
        Assert.Equal(HttpStatusCode.Conflict, duplicateResp.StatusCode);
    }

    [Fact]
    public async Task ForensicWriteBlocker_LifecycleTransitions_And_IllegalAllocatedToRetiredRejected()
    {
        await using var factory = new HiveServerFactory();
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");

        var createResp = await supervisor.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                "WB-2026-01",
                nameof(AssetCategory.ForensicWriteBlocker),
                "site-a",
                "Tableau",
                "T8u",
                "T8U-99001",
                LocationLabel: "Vault-Shelf-A1"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var asset = (await createResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.Equal("Draft", asset.Status);
        Assert.Equal(1, asset.RowVersion);
        Assert.Contains(asset.Events, e => e.EventType == "AssetCreated" && e.NewStatus == "Draft");

        // Draft -> Available
        asset = await TransitionAsync(supervisor, asset.AssetId, nameof(AssetStatus.Available), "Intake complete", asset.RowVersion);
        Assert.Equal("Available", asset.Status);

        // Available -> Allocated via transition (or transfer)
        asset = await TransitionAsync(supervisor, asset.AssetId, nameof(AssetStatus.Allocated), "Assigned to bench 3", asset.RowVersion);
        Assert.Equal("Allocated", asset.Status);

        // Illegal direct Allocated -> Retired rejected -> 409
        var illegalResp = await supervisor.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/transition",
            new TransitionAssetStatusRequest(nameof(AssetStatus.Retired), "Attempt direct disposal", asset.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, illegalResp.StatusCode);

        // Allocated -> Damaged -> Repair -> Available -> Retired
        asset = await TransitionAsync(supervisor, asset.AssetId, nameof(AssetStatus.Damaged), "USB-C port loose", asset.RowVersion, nameof(AssetCondition.Damaged));
        Assert.Equal("Damaged", asset.Status);
        Assert.Equal("Damaged", asset.Condition);

        asset = await TransitionAsync(supervisor, asset.AssetId, nameof(AssetStatus.Repair), "Sent to OEM repair", asset.RowVersion);
        Assert.Equal("Repair", asset.Status);

        asset = await TransitionAsync(supervisor, asset.AssetId, nameof(AssetStatus.Available), "Repaired and bench tested", asset.RowVersion, nameof(AssetCondition.Good));
        Assert.Equal("Available", asset.Status);
        Assert.Equal("Good", asset.Condition);

        // Verify asset condition and due date
        var nextDue = factory.Clock.GetUtcNow().AddMonths(6);
        var verifyResp = await supervisor.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/verify",
            new VerifyAssetRequest(nameof(AssetCondition.Good), "Annual calibration passed", asset.RowVersion, nextDue, "CAL-2026-01"));
        Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
        asset = (await verifyResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.Equal(factory.Clock.GetUtcNow(), asset.LastVerifiedAtUtc);
        Assert.Equal(nextDue, asset.NextVerificationDueUtc);
        Assert.Contains(asset.Events, e => e.EventType == "AssetVerified");

        // Available -> Retired
        asset = await TransitionAsync(supervisor, asset.AssetId, nameof(AssetStatus.Retired), "End of service life", asset.RowVersion);
        Assert.Equal("Retired", asset.Status);
    }

    [Fact]
    public async Task TransferAsset_EnforcesOptimisticConcurrency_AndPreservesPreviousLocationInHistoryAndEvents()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");

        var createResp = await admin.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                "DON-001",
                nameof(AssetCategory.LicenceDongle),
                "site-a",
                "Cellebrite",
                "UFED Dongle",
                "CF-88210",
                LocationLabel: "Safe-Drawer-1"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var asset = (await createResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;

        asset = await TransitionAsync(admin, asset.AssetId, nameof(AssetStatus.Available), "Ready for issue", asset.RowVersion);

        // First transfer: Available -> Allocated to examiner-1 at Bench-01
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        var transfer1Resp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/transfer",
            new TransferAssetRequest("S-1-5-21-ex1", null, "Bench-01", "Issued for case work", asset.RowVersion));
        Assert.Equal(HttpStatusCode.OK, transfer1Resp.StatusCode);
        var transferred1 = (await transfer1Resp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.Equal("Allocated", transferred1.Status);
        Assert.Equal("S-1-5-21-ex1", transferred1.AllocatedUserSid);
        Assert.Equal("Bench-01", transferred1.LocationLabel);

        // Stale RowVersion transfer collision -> 409 Conflict
        var staleResp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/transfer",
            new TransferAssetRequest("S-1-5-21-ex2", null, "Bench-02", "Stale transfer", asset.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, staleResp.StatusCode);

        // Second transfer with current RowVersion: closes first assignment, keeps Allocated, preserves Bench-01
        factory.Clock.Advance(TimeSpan.FromMinutes(10));
        var transfer2Resp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/transfer",
            new TransferAssetRequest("S-1-5-21-ex2", null, "Bench-02", "Handover to Examiner 2", transferred1.RowVersion));
        Assert.Equal(HttpStatusCode.OK, transfer2Resp.StatusCode);
        var transferred2 = (await transfer2Resp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.Equal("Allocated", transferred2.Status);
        Assert.Equal("S-1-5-21-ex2", transferred2.AllocatedUserSid);
        Assert.Equal("Bench-02", transferred2.LocationLabel);

        Assert.Equal(2, transferred2.AssignmentHistory.Count);
        var activeAssignment = Assert.Single(transferred2.AssignmentHistory, a => a.ValidToUtc is null);
        Assert.Equal("S-1-5-21-ex2", activeAssignment.AssignedUserSid);
        Assert.Equal("Bench-02", activeAssignment.LocationLabel);

        var closedAssignment = Assert.Single(transferred2.AssignmentHistory, a => a.ValidToUtc is not null);
        Assert.Equal("S-1-5-21-ex1", closedAssignment.AssignedUserSid);
        Assert.Equal("Bench-01", closedAssignment.LocationLabel);

        Assert.Contains(transferred2.Events, e =>
            e.EventType == "AssetTransferred" &&
            e.PreviousLocation == "Bench-01" &&
            e.NewLocation == "Bench-02");
    }

    [Fact]
    public async Task ExaminerVisibility_ShowsOnlyOwnAllocatedAssetsWithRedactedSerial_AndDeniesUnassignedOrManageEndpoints()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");
        using var examiner1 = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");
        using var auditor = factory.CreateUserClient("S-1-5-21-aud", "Auditor", "site-a");

        // Asset 1 allocated to examiner1
        var asset1 = await CreateAndMakeAvailableAsync(admin, "AST-EX-1", "site-a", "SN-SECRET-001");
        var assign1 = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset1.AssetId:D}/transfer",
            new TransferAssetRequest("S-1-5-21-ex1", null, "Desk-1", "Assigned to Examiner 1", asset1.RowVersion));
        assign1.EnsureSuccessStatusCode();

        // Asset 2 unassigned (Available)
        var asset2 = await CreateAndMakeAvailableAsync(admin, "AST-EX-2", "site-a", "SN-SECRET-002");

        // Examiner list sees only own allocated asset with redacted serial
        var listResp = await examiner1.GetFromJsonAsync<AssetSummaryDto[]>("/api/v1/assets");
        Assert.NotNull(listResp);
        var visible = Assert.Single(listResp);
        Assert.Equal(asset1.AssetId, visible.AssetId);
        Assert.Equal("[REDACTED]", visible.SerialNumber);

        // Examiner detail for own asset has redacted serial
        var ownDetail = await examiner1.GetFromJsonAsync<AssetDetailDto>($"/api/v1/assets/{asset1.AssetId:D}");
        Assert.NotNull(ownDetail);
        Assert.Equal("[REDACTED]", ownDetail.SerialNumber);

        // Examiner detail for unassigned asset -> 403 Forbidden
        var unassignedDetailResp = await examiner1.GetAsync($"/api/v1/assets/{asset2.AssetId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, unassignedDetailResp.StatusCode);

        // Examiner denied on manage and reconcile endpoints -> 403 Forbidden
        var createForbidden = await examiner1.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest("AST-EX-3", nameof(AssetCategory.Monitor), "site-a", "Dell", "U2723QE", "SN-3"));
        Assert.Equal(HttpStatusCode.Forbidden, createForbidden.StatusCode);

        var transitionForbidden = await examiner1.PostAsJsonAsync(
            $"/api/v1/assets/{asset1.AssetId:D}/transition",
            new TransitionAssetStatusRequest(nameof(AssetStatus.Damaged), "Broken", 3));
        Assert.Equal(HttpStatusCode.Forbidden, transitionForbidden.StatusCode);

        var enrolled = await EnrollDeviceAsync(factory, admin, "site-a", "WS-EX-01", "THUMB-EX-01");
        var reconcileForbidden = await examiner1.PostAsync($"/api/v1/assets/reconcile/{enrolled.DeviceId:D}", null);
        Assert.Equal(HttpStatusCode.Forbidden, reconcileForbidden.StatusCode);

        // Auditor CAN view serial numbers in site-a
        var auditorDetail = await auditor.GetFromJsonAsync<AssetDetailDto>($"/api/v1/assets/{asset1.AssetId:D}");
        Assert.NotNull(auditorDetail);
        Assert.Equal("SN-SECRET-001", auditorDetail.SerialNumber);
    }

    [Fact]
    public async Task QrPayload_RequiresAuth_ReturnsOpaqueUriAndAudits_AndRevokedReturns410Gone()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");
        using var anon = factory.CreateClient();

        var asset = await CreateAndMakeAvailableAsync(admin, "AST-QR-01", "site-a", "SN-QR-PRIVATE");

        // Never anonymous
        var anonResp = await anon.GetAsync($"/api/v1/assets/{asset.AssetId:D}/qr-payload");
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        // Authenticated fetch returns opaque URI with zero PII/serials/credentials
        var qrResp = await admin.GetAsync($"/api/v1/assets/{asset.AssetId:D}/qr-payload");
        Assert.Equal(HttpStatusCode.OK, qrResp.StatusCode);
        var payload = (await qrResp.Content.ReadFromJsonAsync<AssetQrPayloadDto>())!;
        Assert.Equal($"cordon-hive://asset/{asset.AssetId:D}", payload.OpaqueUri);
        Assert.False(payload.IsRevoked);
        Assert.DoesNotContain("SN-QR-PRIVATE", payload.OpaqueUri, StringComparison.OrdinalIgnoreCase);

        // Audit record exists for QR export
        var auditPage = await admin.GetFromJsonAsync<PagedResponse<AuditEventDto>>("/api/v1/audit?action=AssetQrExported");
        Assert.NotNull(auditPage);
        Assert.Contains(auditPage.Items, e => e.ObjectId == asset.AssetId.ToString("D") && e.Action == "AssetQrExported");

        // Revoke QR label -> subsequent payload request returns 410 Gone
        var revokeResp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/qr/revoke",
            new RevokeAssetQrRequest("Label damaged and replaced", asset.RowVersion));
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);
        var revokedAsset = (await revokeResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.True(revokedAsset.QrLabelRevoked);

        var goneResp = await admin.GetAsync($"/api/v1/assets/{asset.AssetId:D}/qr-payload");
        Assert.Equal(HttpStatusCode.Gone, goneResp.StatusCode);
    }

    [Fact]
    public async Task ReconcileDeviceAssets_FlagsBlankOem_DuplicateSerials_BoardReplacement_AndCleanSingleMatch()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");

        var device1 = await EnrollDeviceAsync(factory, admin, "site-a", "WS-REC-01", "THUMB-REC-01");
        using var device1Client = factory.CreateDeviceClient("THUMB-REC-01");

        // 1. Blank / OEM placeholder serial -> Conflict, RequiresManualReview = true
        await PutHardwareSerialAsync(device1Client, "To Be Filled By O.E.M.", factory.Clock.GetUtcNow());
        var oemResp = await admin.PostAsync($"/api/v1/assets/reconcile/{device1.DeviceId:D}", null);
        Assert.Equal(HttpStatusCode.OK, oemResp.StatusCode);
        var oemCandidate = (await oemResp.Content.ReadFromJsonAsync<AssetReconciliationCandidateDto>())!;
        Assert.Equal("Conflict", oemCandidate.Outcome);
        Assert.Equal("blank_serial_unmatchable", oemCandidate.ReasonCode);
        Assert.True(oemCandidate.RequiresManualReview);

        // 2. Duplicate serial conflict -> Conflict, RequiresManualReview = true
        await CreateAndMakeAvailableAsync(admin, "AST-DUP-1", "site-a", "DUP-SERIAL-777");
        await CreateAndMakeAvailableAsync(admin, "AST-DUP-2", "site-a", "DUP-SERIAL-777");
        await PutHardwareSerialAsync(device1Client, "DUP-SERIAL-777", factory.Clock.GetUtcNow());
        var dupResp = await admin.PostAsync($"/api/v1/assets/reconcile/{device1.DeviceId:D}", null);
        Assert.Equal(HttpStatusCode.OK, dupResp.StatusCode);
        var dupCandidate = (await dupResp.Content.ReadFromJsonAsync<AssetReconciliationCandidateDto>())!;
        Assert.Equal("Conflict", dupCandidate.Outcome);
        Assert.Equal("duplicate_serial_conflict", dupCandidate.ReasonCode);
        Assert.True(dupCandidate.RequiresManualReview);

        // 3. Replacement motherboard serial change on linked device -> Conflict, RequiresManualReview = true
        var linkedAsset = await CreateAndMakeAvailableAsync(admin, "AST-LINK-1", "site-a", "ORIG-BOARD-111");
        var linkResp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{linkedAsset.AssetId:D}/transfer",
            new TransferAssetRequest(null, device1.DeviceId, "Lab-Bay-1", "Linked to WS-REC-01", linkedAsset.RowVersion));
        linkResp.EnsureSuccessStatusCode();

        await PutHardwareSerialAsync(device1Client, "REPLACED-BOARD-222", factory.Clock.GetUtcNow());
        var changedResp = await admin.PostAsync($"/api/v1/assets/reconcile/{device1.DeviceId:D}", null);
        Assert.Equal(HttpStatusCode.OK, changedResp.StatusCode);
        var changedCandidate = (await changedResp.Content.ReadFromJsonAsync<AssetReconciliationCandidateDto>())!;
        Assert.Equal("Conflict", changedCandidate.Outcome);
        Assert.Equal("board_serial_changed_review_required", changedCandidate.ReasonCode);
        Assert.Equal(linkedAsset.AssetId, changedCandidate.MatchedAssetId);
        Assert.True(changedCandidate.RequiresManualReview);

        // 4. Clean single match -> Matched, RequiresManualReview = false
        var device2 = await EnrollDeviceAsync(factory, admin, "site-a", "WS-REC-02", "THUMB-REC-02");
        using var device2Client = factory.CreateDeviceClient("THUMB-REC-02");
        var cleanAsset = await CreateAndMakeAvailableAsync(admin, "AST-CLEAN-1", "site-a", "CLEAN-BOARD-999");
        await PutHardwareSerialAsync(device2Client, "CLEAN-BOARD-999", factory.Clock.GetUtcNow());

        var matchedResp = await admin.PostAsync($"/api/v1/assets/reconcile/{device2.DeviceId:D}", null);
        Assert.Equal(HttpStatusCode.OK, matchedResp.StatusCode);
        var matchedCandidate = (await matchedResp.Content.ReadFromJsonAsync<AssetReconciliationCandidateDto>())!;
        Assert.Equal("Matched", matchedCandidate.Outcome);
        Assert.Equal("matched_single_asset", matchedCandidate.ReasonCode);
        Assert.Equal(cleanAsset.AssetId, matchedCandidate.MatchedAssetId);
        Assert.False(matchedCandidate.RequiresManualReview);
    }

    private static async Task<AssetDetailDto> CreateAndMakeAvailableAsync(
        HttpClient client,
        string assetNumber,
        string siteId,
        string? serialNumber)
    {
        var createResp = await client.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(
                assetNumber,
                nameof(AssetCategory.Workstation),
                siteId,
                "Dell",
                "Precision 5860",
                serialNumber));
        createResp.EnsureSuccessStatusCode();
        var created = (await createResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        return await TransitionAsync(client, created.AssetId, nameof(AssetStatus.Available), "Commissioned", created.RowVersion);
    }

    private static async Task<AssetDetailDto> TransitionAsync(
        HttpClient client,
        Guid assetId,
        string targetStatus,
        string reason,
        long expectedRowVersion,
        string? updatedCondition = null)
    {
        var resp = await client.PostAsJsonAsync(
            $"/api/v1/assets/{assetId:D}/transition",
            new TransitionAssetStatusRequest(targetStatus, reason, expectedRowVersion, updatedCondition));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
    }

    private static async Task PutHardwareSerialAsync(
        HttpClient deviceClient,
        string boardSerial,
        DateTimeOffset observedAtUtc)
    {
        var obs = new HardwareObservationRequest(
            Guid.NewGuid(),
            1,
            observedAtUtc,
            new CpuHardwareDto("Intel Xeon W5-2455X", 24, 12, 3200.0, null, null, "Unavailable"),
            Array.Empty<GpuHardwareDto>(),
            new MemoryHardwareDto(64L * 1024 * 1024 * 1024, null, 4800, 4, null),
            Array.Empty<ManagedDiskDto>(),
            Array.Empty<NetworkAdapterDto>(),
            new SystemBoardHardwareDto("Dell Inc.", "0P123X", boardSerial, "1.10.0", true, true, true),
            Array.Empty<DisplayDeviceDto>(),
            "WMI",
            "Authoritative");

        var resp = await deviceClient.PutAsJsonAsync("/api/v1/agent/hardware", obs);
        resp.EnsureSuccessStatusCode();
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
