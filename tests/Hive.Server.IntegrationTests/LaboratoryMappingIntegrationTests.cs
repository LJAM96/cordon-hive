using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Software;
using Hive.Infrastructure.Migrations;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class LaboratoryMappingIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedLaboratoryMappingMigrationAfterServiceDesk()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var labResource = sqlResources.SingleOrDefault(r => r.EndsWith("0013_LaboratoryMapping.sql", StringComparison.Ordinal));
        Assert.NotNull(labResource);

        var serviceDeskIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0012_ServiceDesk.sql", StringComparison.Ordinal));
        var labIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0013_LaboratoryMapping.sql", StringComparison.Ordinal));
        Assert.True(serviceDeskIdx >= 0 && labIdx > serviceDeskIdx);

        using var stream = assembly.GetManifestResourceStream(labResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS lab_locations", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS floor_plans", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS floor_plan_revisions", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS asset_placements", sql, StringComparison.Ordinal);
        Assert.Contains("ux_asset_placements_primary_active", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocationHierarchy_CreationAndInvalidHierarchyRejection()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");

        // Invalid: Room at root without parent -> 400
        var rootRoomResp = await admin.PostAsJsonAsync(
            "/api/v1/laboratory/locations",
            new CreateLocationRequest("site-a", "Room", null, "Lab 1", "RM-1"));
        Assert.Equal(HttpStatusCode.BadRequest, rootRoomResp.StatusCode);

        // Valid hierarchy: Site -> Building -> Floor -> Room -> Zone
        var siteLoc = await CreateLocationAsync(admin, "site-a", "Site", null, "Digital Forensics HQ", "SITE-A");
        var bldgLoc = await CreateLocationAsync(admin, "site-a", "Building", siteLoc.LocationId, "Main Building", "BLDG-1");
        var floorLoc = await CreateLocationAsync(admin, "site-a", "Floor", bldgLoc.LocationId, "Level 2", "FLR-2");
        var roomLoc = await CreateLocationAsync(admin, "site-a", "Room", floorLoc.LocationId, "Imaging Suite", "RM-201");
        var zoneLoc = await CreateLocationAsync(admin, "site-a", "Zone", roomLoc.LocationId, "High-Speed Bench", "ZN-201A");

        Assert.Equal("Room", roomLoc.Kind);
        Assert.Equal(floorLoc.LocationId, roomLoc.ParentLocationId);
        Assert.Equal("Zone", zoneLoc.Kind);

        // Invalid: Room directly under Site -> 400
        var skipParentResp = await admin.PostAsJsonAsync(
            "/api/v1/laboratory/locations",
            new CreateLocationRequest("site-a", "Room", siteLoc.LocationId, "Invalid Room", "RM-BAD"));
        Assert.Equal(HttpStatusCode.BadRequest, skipParentResp.StatusCode);

        // Invalid: Site under Building -> 400
        var invertedResp = await admin.PostAsJsonAsync(
            "/api/v1/laboratory/locations",
            new CreateLocationRequest("site-a", "Site", bldgLoc.LocationId, "Nested Site", "SITE-BAD"));
        Assert.Equal(HttpStatusCode.BadRequest, invertedResp.StatusCode);

        // Duplicate code within same site -> 409
        var dupResp = await admin.PostAsJsonAsync(
            "/api/v1/laboratory/locations",
            new CreateLocationRequest("site-a", "Floor", bldgLoc.LocationId, "Duplicate Floor", "flr-2"));
        Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);

        // Examiner can neither create nor list locations: the map is for administrators only
        var examinerCreateResp = await examiner.PostAsJsonAsync(
            "/api/v1/laboratory/locations",
            new CreateLocationRequest("site-a", "Zone", roomLoc.LocationId, "Blocked Zone", "ZN-BLK"));
        Assert.Equal(HttpStatusCode.Forbidden, examinerCreateResp.StatusCode);

        var examinerList = await examiner.GetAsync("/api/v1/laboratory/locations?siteId=site-a");
        Assert.Equal(HttpStatusCode.Forbidden, examinerList.StatusCode);

        var listResp = await admin.GetFromJsonAsync<LocationDto[]>("/api/v1/laboratory/locations?siteId=site-a");
        Assert.NotNull(listResp);
        Assert.Equal(5, listResp.Length);
    }

    [Fact]
    public async Task BackgroundUploadAndRetrieval_EnforcesValidationSecurityHeadersAndSiteScope()
    {
        await using var factory = new HiveServerFactory();
        using var adminA = factory.CreateUserClient("S-1-5-21-admin-a", "Administrator", "site-a");
        using var examinerA = factory.CreateUserClient("S-1-5-21-ex-a", "Examiner", "site-a");
        using var adminB = factory.CreateUserClient("S-1-5-21-admin-b", "Administrator", "site-b");

        var (_, _, _, roomA) = await CreateLabHierarchyAsync(adminA, "site-a", "A");
        var floorPlan = await CreateFloorPlanAsync(adminA, "site-a", roomA.LocationId, "Suite A Map");

        // Reject SVG upload -> 400
        var svgBytes = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        var svgResp = await UploadBackgroundAsync(adminA, floorPlan.FloorPlanId, svgBytes, "map.svg", "image/svg+xml");
        Assert.Equal(HttpStatusCode.BadRequest, svgResp.StatusCode);

        // Reject HTML disguised as PNG -> 400
        var htmlBytes = Encoding.UTF8.GetBytes("<!doctype html><html><script>evil()</script></html>");
        var htmlResp = await UploadBackgroundAsync(adminA, floorPlan.FloorPlanId, htmlBytes, "map.png", "image/png");
        Assert.Equal(HttpStatusCode.BadRequest, htmlResp.StatusCode);

        // Reject oversized > 5MB -> 400
        var oversized = new byte[(5 * 1024 * 1024) + 128];
        Array.Copy(CreateValidPngBytes(800, 600), oversized, 33);
        var oversizedResp = await UploadBackgroundAsync(adminA, floorPlan.FloorPlanId, oversized, "huge.png", "image/png");
        Assert.Equal(HttpStatusCode.BadRequest, oversizedResp.StatusCode);

        // Valid PNG upload -> 200
        var pngBytes = CreateValidPngBytes(1600, 1000);
        var pngUploadResp = await UploadBackgroundAsync(adminA, floorPlan.FloorPlanId, pngBytes, "suite-a.png", "image/png");
        Assert.Equal(HttpStatusCode.OK, pngUploadResp.StatusCode);
        var updatedSummary = (await pngUploadResp.Content.ReadFromJsonAsync<FloorPlanSummaryDto>())!;
        Assert.True(updatedSummary.HasBackgroundImage);
        Assert.Equal("image/png", updatedSummary.BackgroundContentType);
        Assert.Equal(1600, updatedSummary.BackgroundWidthPx);
        Assert.Equal(1000, updatedSummary.BackgroundHeightPx);

        // Examiners can't see the map at all
        var examinerBg = await examinerA.GetAsync($"/api/v1/laboratory/floorplans/{floorPlan.FloorPlanId:D}/background");
        Assert.Equal(HttpStatusCode.Forbidden, examinerBg.StatusCode);

        // Authorized retrieval by a supervisor in the same site -> 200 with no-store & nosniff
        using var supervisorA = factory.CreateUserClient("S-1-5-21-sup-a", "Supervisor", "site-a");
        var getBgResp = await supervisorA.GetAsync($"/api/v1/laboratory/floorplans/{floorPlan.FloorPlanId:D}/background");
        Assert.Equal(HttpStatusCode.OK, getBgResp.StatusCode);
        Assert.Equal("image/png", getBgResp.Content.Headers.ContentType?.MediaType);
        Assert.True(getBgResp.Headers.CacheControl?.NoStore);
        Assert.True(getBgResp.Headers.TryGetValues("X-Content-Type-Options", out var nosniffValues));
        Assert.Contains("nosniff", nosniffValues);
        var retrievedBytes = await getBgResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(pngBytes, retrievedBytes);

        // Cross-site retrieval -> 403 Forbidden
        var crossSiteResp = await adminB.GetAsync($"/api/v1/laboratory/floorplans/{floorPlan.FloorPlanId:D}/background");
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResp.StatusCode);

        // Valid JPEG upload replaces background -> 200
        var jpegBytes = CreateValidJpegBytes(1200, 800);
        var jpegUploadResp = await UploadBackgroundAsync(adminA, floorPlan.FloorPlanId, jpegBytes, "suite-a.jpg", "image/jpeg");
        Assert.Equal(HttpStatusCode.OK, jpegUploadResp.StatusCode);
        var jpegSummary = (await jpegUploadResp.Content.ReadFromJsonAsync<FloorPlanSummaryDto>())!;
        Assert.Equal("image/jpeg", jpegSummary.BackgroundContentType);
        Assert.Equal(1200, jpegSummary.BackgroundWidthPx);
        Assert.Equal(800, jpegSummary.BackgroundHeightPx);
    }

    [Fact]
    public async Task SaveLayout_DerivesLiveOverlayState_UpdatesUnplacedQueue_AndEnforcesConcurrencyAndPrimaryUniqueness()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");

        var (_, _, floorLoc, room1) = await CreateLabHierarchyAsync(admin, "site-a", "1");
        var room2 = await CreateLocationAsync(admin, "site-a", "Room", floorLoc.LocationId, "Annex Room", "RM-2");

        var plan1 = await CreateFloorPlanAsync(admin, "site-a", room1.LocationId, "Primary Lab");
        var plan2 = await CreateFloorPlanAsync(admin, "site-a", room2.LocationId, "Annex Lab");

        // Enroll a workstation and send heartbeat + software compliance + health event
        var device = await EnrollDeviceAsync(factory, admin, "site-a", "WS-MAP-01", "THUMB-MAP-01");
        using var deviceClient = factory.CreateDeviceClient("THUMB-MAP-01");

        await SendHeartbeatAsync(deviceClient, protectedModeActive: true, protectedModeReason: "Case #42 Imaging");
        await SendHealthWarningAsync(deviceClient, factory.Clock.GetUtcNow());
        using var approver = factory.CreateUserClient("S-1-5-21-approver", "SoftwareApprover", "site-a");
        await ConfigureCompliantSoftwareAsync(admin, approver, deviceClient, factory.Clock.GetUtcNow());

        // Create two assets: asset1 linked to device, asset2 unlinked
        var asset1 = await CreateAndMakeAvailableAsync(admin, "AST-MAP-01", "site-a", "SN-MAP-01");
        var transferResp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset1.AssetId:D}/transfer",
            new TransferAssetRequest(null, device.DeviceId, "Bench-1", "Link to WS-MAP-01", asset1.RowVersion));
        transferResp.EnsureSuccessStatusCode();
        asset1 = (await transferResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;

        var asset2 = await CreateAndMakeAvailableAsync(admin, "AST-MAP-02", "site-a", "SN-MAP-02");

        // Initially both assets appear in UnplacedAssets
        var initialDetail = await admin.GetFromJsonAsync<FloorPlanDetailDto>($"/api/v1/laboratory/floorplans/{plan1.FloorPlanId:D}");
        Assert.NotNull(initialDetail);
        Assert.Empty(initialDetail.Placements);
        Assert.Equal(2, initialDetail.UnplacedAssets.Count);

        // Examiners can't open the map: it shows every PC
        var examinerDetail = await examiner.GetAsync($"/api/v1/laboratory/floorplans/{plan1.FloorPlanId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, examinerDetail.StatusCode);

        // Save layout on plan1 placing asset1 (primary)
        var save1Resp = await admin.PutAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan1.FloorPlanId:D}/layout",
            new SaveFloorPlanLayoutRequest(
                "Initial workstation placement",
                plan1.RowVersion,
                new[]
                {
                    new AssetPlacementInputDto(asset1.AssetId, "Bay 1", 0.25, 0.50, 90.0, IsAlias: false, LinkedDeviceId: device.DeviceId)
                }));
        Assert.Equal(HttpStatusCode.OK, save1Resp.StatusCode);
        var saved1 = (await save1Resp.Content.ReadFromJsonAsync<FloorPlanDetailDto>())!;
        Assert.Equal(1, saved1.Summary.CurrentRevisionNumber);
        Assert.Equal(plan1.RowVersion + 1, saved1.Summary.RowVersion);

        var placed = Assert.Single(saved1.Placements);
        Assert.Equal(asset1.AssetId, placed.AssetId);
        Assert.Equal("Bay 1", placed.PlacementLabel);
        Assert.Equal("Online", placed.ConnectivityState);
        Assert.Equal("Normal", placed.ProtectionState);
        Assert.Equal("Warning", placed.HealthSeverity);
        Assert.Equal(nameof(ComplianceStatus.Compliant), placed.ComplianceStatus);
        Assert.False(placed.IsStale);
        Assert.Equal(factory.Clock.GetUtcNow(), placed.LastSeenAtUtc);

        // UnplacedAssets now only contains asset2
        var unplaced = Assert.Single(saved1.UnplacedAssets);
        Assert.Equal(asset2.AssetId, unplaced.AssetId);

        // Stale ExpectedRowVersion -> 409 Conflict
        var staleResp = await admin.PutAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan1.FloorPlanId:D}/layout",
            new SaveFloorPlanLayoutRequest(
                "Stale edit",
                plan1.RowVersion,
                Array.Empty<AssetPlacementInputDto>()));
        Assert.Equal(HttpStatusCode.Conflict, staleResp.StatusCode);

        // Duplicate primary placement of asset1 on plan2 -> 409 Conflict
        var dupPrimaryResp = await admin.PutAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan2.FloorPlanId:D}/layout",
            new SaveFloorPlanLayoutRequest(
                "Attempt duplicate primary placement",
                plan2.RowVersion,
                new[]
                {
                    new AssetPlacementInputDto(asset1.AssetId, "Annex Duplicate", 0.4, 0.4, 0, IsAlias: false)
                }));
        Assert.Equal(HttpStatusCode.Conflict, dupPrimaryResp.StatusCode);

        // Alias placement of asset1 on plan2 IS allowed -> 200 OK
        var aliasResp = await admin.PutAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan2.FloorPlanId:D}/layout",
            new SaveFloorPlanLayoutRequest(
                "Place alias reference and asset2 primary",
                plan2.RowVersion,
                new[]
                {
                    new AssetPlacementInputDto(asset1.AssetId, "Alias View", 0.4, 0.4, 0, IsAlias: true),
                    new AssetPlacementInputDto(asset2.AssetId, "Bench 2", 0.7, 0.3, 0, IsAlias: false)
                }));
        Assert.Equal(HttpStatusCode.OK, aliasResp.StatusCode);
        var saved2 = (await aliasResp.Content.ReadFromJsonAsync<FloorPlanDetailDto>())!;
        Assert.Equal(2, saved2.Placements.Count);
        Assert.Empty(saved2.UnplacedAssets);

        // Advance clock past stale threshold (120s+) -> live overlay reflects Offline/Stale without modifying layout
        factory.Clock.Advance(TimeSpan.FromMinutes(3));
        var agedDetail = await admin.GetFromJsonAsync<FloorPlanDetailDto>($"/api/v1/laboratory/floorplans/{plan1.FloorPlanId:D}");
        Assert.NotNull(agedDetail);
        var agedPlacement = Assert.Single(agedDetail.Placements);
        Assert.Equal("Offline", agedPlacement.ConnectivityState);
        Assert.True(agedPlacement.IsStale);
    }

    [Fact]
    public async Task RevertRevision_CreatesNewImmutableRevisionRestoringEarlierLayout()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");

        var (_, _, _, room) = await CreateLabHierarchyAsync(admin, "site-a", "REV");
        var plan = await CreateFloorPlanAsync(admin, "site-a", room.LocationId, "Revision Lab");

        var asset1 = await CreateAndMakeAvailableAsync(admin, "AST-REV-1", "site-a", "SN-REV-1");
        var asset2 = await CreateAndMakeAvailableAsync(admin, "AST-REV-2", "site-a", "SN-REV-2");

        // Revision 1: asset1 at (0.2, 0.2)
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var rev1Resp = await admin.PutAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan.FloorPlanId:D}/layout",
            new SaveFloorPlanLayoutRequest(
                "Rev 1: initial bench",
                plan.RowVersion,
                new[] { new AssetPlacementInputDto(asset1.AssetId, "Bench A", 0.2, 0.2, 0) }));
        rev1Resp.EnsureSuccessStatusCode();
        var rev1 = (await rev1Resp.Content.ReadFromJsonAsync<FloorPlanDetailDto>())!;
        Assert.Equal(1, rev1.Summary.CurrentRevisionNumber);

        // Revision 2: moved asset1 to (0.8, 0.8) and added asset2
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var rev2Resp = await admin.PutAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan.FloorPlanId:D}/layout",
            new SaveFloorPlanLayoutRequest(
                "Rev 2: moved and added second asset",
                rev1.Summary.RowVersion,
                new[]
                {
                    new AssetPlacementInputDto(asset1.AssetId, "Bench A Moved", 0.8, 0.8, 180),
                    new AssetPlacementInputDto(asset2.AssetId, "Bench B", 0.5, 0.5, 0)
                }));
        rev2Resp.EnsureSuccessStatusCode();
        var rev2 = (await rev2Resp.Content.ReadFromJsonAsync<FloorPlanDetailDto>())!;
        Assert.Equal(2, rev2.Summary.CurrentRevisionNumber);
        Assert.Equal(2, rev2.Placements.Count);

        // Stale RowVersion on revert -> 409
        var staleRevertResp = await admin.PostAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan.FloorPlanId:D}/revert",
            new RevertFloorPlanRevisionRequest(1, "Wrong row version", rev1.Summary.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, staleRevertResp.StatusCode);

        // Revert to Revision 1 -> creates Revision 3 (immutable history preserved)
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var revertResp = await admin.PostAsJsonAsync(
            $"/api/v1/laboratory/floorplans/{plan.FloorPlanId:D}/revert",
            new RevertFloorPlanRevisionRequest(1, "Restore original bench layout", rev2.Summary.RowVersion));
        Assert.Equal(HttpStatusCode.OK, revertResp.StatusCode);
        var rev3 = (await revertResp.Content.ReadFromJsonAsync<FloorPlanDetailDto>())!;

        Assert.Equal(3, rev3.Summary.CurrentRevisionNumber);
        var restoredPlacement = Assert.Single(rev3.Placements);
        Assert.Equal(asset1.AssetId, restoredPlacement.AssetId);
        Assert.Equal("Bench A", restoredPlacement.PlacementLabel);
        Assert.Equal(0.2, restoredPlacement.NormalizedX);
        Assert.Equal(0.2, restoredPlacement.NormalizedY);
        Assert.Equal(0, restoredPlacement.RotationDegrees);
        Assert.Equal(3, restoredPlacement.RevisionNumber);

        // asset2 is back in unplaced queue
        var unplaced = Assert.Single(rev3.UnplacedAssets);
        Assert.Equal(asset2.AssetId, unplaced.AssetId);

        // All 3 revisions remain in history, sorted newest first
        Assert.Equal(new[] { 3, 2, 1 }, rev3.Revisions.Select(r => r.RevisionNumber).ToArray());
        Assert.Equal(1, rev3.Revisions.Single(r => r.RevisionNumber == 1).PlacementCount);
        Assert.Equal(2, rev3.Revisions.Single(r => r.RevisionNumber == 2).PlacementCount);
        Assert.Equal(1, rev3.Revisions.Single(r => r.RevisionNumber == 3).PlacementCount);
    }

    private static async Task<(LocationDto Site, LocationDto Building, LocationDto Floor, LocationDto Room)> CreateLabHierarchyAsync(
        HttpClient client,
        string siteId,
        string suffix)
    {
        var site = await CreateLocationAsync(client, siteId, "Site", null, $"Site {suffix}", $"SITE-{suffix}");
        var building = await CreateLocationAsync(client, siteId, "Building", site.LocationId, $"Building {suffix}", $"BLD-{suffix}");
        var floor = await CreateLocationAsync(client, siteId, "Floor", building.LocationId, $"Floor {suffix}", $"FLR-{suffix}");
        var room = await CreateLocationAsync(client, siteId, "Room", floor.LocationId, $"Room {suffix}", $"RM-{suffix}");
        return (site, building, floor, room);
    }

    private static async Task<LocationDto> CreateLocationAsync(
        HttpClient client,
        string siteId,
        string kind,
        Guid? parentId,
        string name,
        string code)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/laboratory/locations",
            new CreateLocationRequest(siteId, kind, parentId, name, code));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<LocationDto>())!;
    }

    private static async Task<FloorPlanSummaryDto> CreateFloorPlanAsync(
        HttpClient client,
        string siteId,
        Guid locationId,
        string title)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/laboratory/floorplans",
            new CreateFloorPlanRequest(siteId, locationId, title));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<FloorPlanSummaryDto>())!;
    }

    private static async Task<HttpResponseMessage> UploadBackgroundAsync(
        HttpClient client,
        Guid floorPlanId,
        byte[] bytes,
        string fileName,
        string contentType)
    {
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(content, "file", fileName);
        return await client.PostAsync($"/api/v1/laboratory/floorplans/{floorPlanId:D}/background", form);
    }

    private static byte[] CreateValidPngBytes(int width, int height)
    {
        var bytes = new byte[33];
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8, 4), 13);
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        bytes[24] = 8;
        bytes[25] = 6;
        return bytes;
    }

    private static byte[] CreateValidJpegBytes(int width, int height)
    {
        var bytes = new byte[17];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), 11);
        bytes[6] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(7, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(9, 2), (ushort)width);
        bytes[11] = 3;
        bytes[15] = 0xFF;
        bytes[16] = 0xD9;
        return bytes;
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

        var transResp = await client.PostAsJsonAsync(
            $"/api/v1/assets/{created.AssetId:D}/transition",
            new TransitionAssetStatusRequest(nameof(AssetStatus.Available), "Commissioned", created.RowVersion));
        transResp.EnsureSuccessStatusCode();
        return (await transResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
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

    private static async Task SendHeartbeatAsync(
        HttpClient deviceClient,
        bool protectedModeActive,
        string? protectedModeReason)
    {
        var resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(
                Guid.NewGuid(),
                "1.2.3",
                Array.Empty<string>(),
                Array.Empty<ObservedSessionDto>(),
                null,
                protectedModeActive,
                protectedModeReason));
        resp.EnsureSuccessStatusCode();
    }

    private static async Task SendHealthWarningAsync(HttpClient deviceClient, DateTimeOffset occurredAtUtc)
    {
        var resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/health-events",
            new HealthEventBatchRequest(
                Guid.NewGuid(),
                1,
                LogGapDetected: false,
                GapReason: null,
                new[]
                {
                    new SanitizedHealthEventDto(
                        "System",
                        "Microsoft-Windows-Kernel-Power",
                        41,
                        "Critical",
                        "Power",
                        "Unexpected restart observed",
                        1,
                        1,
                        occurredAtUtc,
                        1)
                }));
        resp.EnsureSuccessStatusCode();
    }

    private static async Task ConfigureCompliantSoftwareAsync(
        HttpClient adminClient,
        HttpClient approverClient,
        HttpClient deviceClient,
        DateTimeOffset observedAtUtc)
    {
        var prodResp = await adminClient.PostAsJsonAsync(
            "/api/v1/software/products",
            new CreateSoftwareProductRequest(
                "Cordon Imager",
                "Cordon",
                "SemVer",
                "Cordon Imager"));
        prodResp.EnsureSuccessStatusCode();
        var product = (await prodResp.Content.ReadFromJsonAsync<SoftwareProductDto>())!;

        var relResp = await adminClient.PostAsJsonAsync(
            "/api/v1/software/releases",
            new CreateSoftwareReleaseRequest(product.ProductId, "2.0.0", "VAL-2026-01"));
        relResp.EnsureSuccessStatusCode();
        var release = (await relResp.Content.ReadFromJsonAsync<SoftwareReleaseDto>())!;

        var approveResp = await approverClient.PostAsJsonAsync(
            $"/api/v1/software/releases/{release.ReleaseId:D}/approve",
            new ApproveSoftwareReleaseRequest("Approved for lab"));
        approveResp.EnsureSuccessStatusCode();

        var invResp = await deviceClient.PutAsJsonAsync(
            "/api/v1/agent/inventory",
            new InventorySnapshotRequest(
                1,
                IsComplete: true,
                new[]
                {
                    new InstalledSoftwareItemDto(
                        "Cordon Imager",
                        "Cordon",
                        "2.0.0",
                        "Registry",
                        "Machine",
                        "Verified",
                        observedAtUtc)
                },
                observedAtUtc));
        invResp.EnsureSuccessStatusCode();
    }
}
