using System.Buffers.Binary;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Laboratory;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class LaboratoryMappingDomainTests
{
    private static byte[] CreateMinimalPng(uint width, uint height)
    {
        var bytes = new byte[29];
        // PNG signature
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        // IHDR length (13)
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13);
        // Chunk type "IHDR"
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), height);
        bytes[24] = 8; // bit depth
        bytes[25] = 2; // color type
        return bytes;
    }

    private static byte[] CreateMinimalJpeg(ushort width, ushort height, byte sofMarker = 0xC0)
    {
        // SOI (2) + APP0 segment (2 + 6 = 8) + SOF segment (2 + 11 = 13) + EOI (2)
        var bytes = new byte[25];
        // SOI
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        // APP0 marker + length (6)
        bytes[2] = 0xFF;
        bytes[3] = 0xE0;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), 6);
        // SOF marker + length (11)
        bytes[10] = 0xFF;
        bytes[11] = sofMarker;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(12, 2), 11);
        bytes[14] = 8; // precision
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(15, 2), height);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(17, 2), width);
        bytes[19] = 3; // components
        // EOI
        bytes[23] = 0xFF;
        bytes[24] = 0xD9;
        return bytes;
    }

    private static ActorIdentity CreateUser(
        string sid = "S-1-5-21-1001",
        IEnumerable<HiveRole>? roles = null,
        IEnumerable<string>? sites = null,
        bool allSites = false) =>
        new(
            UserSid: sid,
            DisplayName: "Lab User",
            Roles: new HashSet<HiveRole>(roles ?? []),
            AllowedSiteIds: new HashSet<string>(sites ?? [], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: allSites,
            IsDevice: false,
            DeviceId: null);

    private static ActorIdentity CreateDevice(params HiveRole[] roles) =>
        new(
            UserSid: "device",
            DisplayName: "LAB-PC-01",
            Roles: new HashSet<HiveRole>(roles),
            AllowedSiteIds: new HashSet<string>(["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: true,
            IsDevice: true,
            DeviceId: Guid.NewGuid());

    // -------------------------------------------------------------------------
    // 1. FloorPlanImageValidator
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("image/png")]
    [InlineData("application/octet-stream")]
    [InlineData(null)]
    public void FloorPlanImageValidator_ValidPng_ParsesDimensionsAndHash(string? contentType)
    {
        var png = CreateMinimalPng(1920, 1080);

        var result = FloorPlanImageValidator.Validate(contentType, png);

        Assert.True(result.IsValid);
        Assert.Equal("image/png", result.NormalizedContentType);
        Assert.Equal(1920, result.WidthPx);
        Assert.Equal(1080, result.HeightPx);
        Assert.Equal(64, result.Sha256Hex.Length);
        Assert.Null(result.RejectionReason);
    }

    [Theory]
    [InlineData("image/jpeg", (byte)0xC0)]
    [InlineData("image/jpg", (byte)0xC2)]
    [InlineData("application/octet-stream", (byte)0xC0)]
    [InlineData(null, (byte)0xC0)]
    public void FloorPlanImageValidator_ValidJpeg_ParsesDimensionsAndHash(string? contentType, byte sofMarker)
    {
        var jpeg = CreateMinimalJpeg(3840, 2160, sofMarker);

        var result = FloorPlanImageValidator.Validate(contentType, jpeg);

        Assert.True(result.IsValid);
        Assert.Equal("image/jpeg", result.NormalizedContentType);
        Assert.Equal(3840, result.WidthPx);
        Assert.Equal(2160, result.HeightPx);
        Assert.Equal(64, result.Sha256Hex.Length);
        Assert.Null(result.RejectionReason);
    }

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>")]
    [InlineData("<?xml version=\"1.0\"?><svg></svg>")]
    [InlineData("<!DOCTYPE html><html><body>x</body></html>")]
    [InlineData("<html><script>alert(1)</script></html>")]
    [InlineData("<script>alert(1)</script>")]
    public void FloorPlanImageValidator_RejectsSvgHtmlXmlAndScripts(string payloadText)
    {
        var payload = Encoding.UTF8.GetBytes(payloadText);

        var result = FloorPlanImageValidator.Validate("image/png", payload);

        Assert.False(result.IsValid);
        Assert.NotNull(result.RejectionReason);
    }

    [Theory]
    [InlineData(new byte[] { (byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00 })]
    [InlineData(new byte[] { (byte)'P', (byte)'K', 0x03, 0x04, 0x14, 0x00 })]
    [InlineData(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 0x02, 0x01 })]
    public void FloorPlanImageValidator_RejectsExecutableAndZipHeaders(byte[] payload)
    {
        var result = FloorPlanImageValidator.Validate("image/png", payload);

        Assert.False(result.IsValid);
        Assert.NotNull(result.RejectionReason);
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("image/gif")]
    [InlineData("image/webp")]
    [InlineData("text/html")]
    [InlineData("application/pdf")]
    public void FloorPlanImageValidator_RejectsUnsupportedDeclaredContentType(string declaredContentType)
    {
        var validPng = CreateMinimalPng(640, 480);

        var result = FloorPlanImageValidator.Validate(declaredContentType, validPng);

        Assert.False(result.IsValid);
        Assert.Contains("Unsupported floor plan image content type", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FloorPlanImageValidator_RejectsOversizedBytePayload()
    {
        var oversized = new byte[FloorPlanImageValidator.MaxImageBytes + 1];
        var header = CreateMinimalPng(800, 600);
        header.CopyTo(oversized, 0);

        var result = FloorPlanImageValidator.Validate("image/png", oversized);

        Assert.False(result.IsValid);
        Assert.NotNull(result.RejectionReason);
    }

    [Theory]
    [InlineData(8193u, 600u)]
    [InlineData(600u, 8193u)]
    public void FloorPlanImageValidator_RejectsOversizedPngDimensions(uint width, uint height)
    {
        var png = CreateMinimalPng(width, height);

        var result = FloorPlanImageValidator.Validate("image/png", png);

        Assert.False(result.IsValid);
        Assert.Contains("exceed allowed bounds", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData((ushort)8193, (ushort)600)]
    [InlineData((ushort)600, (ushort)8193)]
    public void FloorPlanImageValidator_RejectsOversizedJpegDimensions(ushort width, ushort height)
    {
        var jpeg = CreateMinimalJpeg(width, height);

        var result = FloorPlanImageValidator.Validate("image/jpeg", jpeg);

        Assert.False(result.IsValid);
        Assert.Contains("exceed allowed bounds", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FloorPlanImageValidator_RejectsZeroByteAndCorruptPayloads()
    {
        Assert.False(FloorPlanImageValidator.Validate("image/png", ReadOnlySpan<byte>.Empty).IsValid);

        // Truncated PNG
        Assert.False(FloorPlanImageValidator.Validate("image/png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }).IsValid);

        // PNG with zero dimension
        Assert.False(FloorPlanImageValidator.Validate("image/png", CreateMinimalPng(0, 100)).IsValid);

        // JPEG without SOF marker
        Assert.False(FloorPlanImageValidator.Validate("image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xD9 }).IsValid);

        // Random non-image bytes
        Assert.False(FloorPlanImageValidator.Validate("image/jpeg", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }).IsValid);
    }

    // -------------------------------------------------------------------------
    // 2. PlacementCoordinateValidator
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0.0, 0.0, 0.0)]
    [InlineData(1.0, 1.0, 360.0)]
    [InlineData(0.5, 0.25, -360.0)]
    [InlineData(0.125, 0.875, 90.0)]
    public void PlacementCoordinateValidator_AcceptsValidBounds(double x, double y, double rotation)
    {
        var placement = new AssetPlacementInputDto(
            AssetId: Guid.NewGuid(),
            PlacementLabel: "Bench A1",
            NormalizedX: x,
            NormalizedY: y,
            RotationDegrees: rotation);

        var ok = PlacementCoordinateValidator.TryValidatePlacement(placement, out var error);

        Assert.True(ok);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(-0.001, 0.5, 0.0)]
    [InlineData(1.001, 0.5, 0.0)]
    [InlineData(0.5, -0.001, 0.0)]
    [InlineData(0.5, 1.001, 0.0)]
    [InlineData(double.NaN, 0.5, 0.0)]
    [InlineData(0.5, double.NaN, 0.0)]
    [InlineData(double.PositiveInfinity, 0.5, 0.0)]
    [InlineData(0.5, double.NegativeInfinity, 0.0)]
    [InlineData(0.5, 0.5, double.NaN)]
    [InlineData(0.5, 0.5, double.PositiveInfinity)]
    [InlineData(0.5, 0.5, -360.1)]
    [InlineData(0.5, 0.5, 360.1)]
    public void PlacementCoordinateValidator_RejectsOutOfRangeOrNonFiniteValues(double x, double y, double rotation)
    {
        var placement = new AssetPlacementInputDto(
            AssetId: Guid.NewGuid(),
            PlacementLabel: "Bench",
            NormalizedX: x,
            NormalizedY: y,
            RotationDegrees: rotation);

        var ok = PlacementCoordinateValidator.TryValidatePlacement(placement, out var error);

        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public void PlacementCoordinateValidator_RejectsEmptyAssetIdAndOverlongLabel()
    {
        var emptyAsset = new AssetPlacementInputDto(Guid.Empty, "Bench", 0.5, 0.5);
        Assert.False(PlacementCoordinateValidator.TryValidatePlacement(emptyAsset, out _));

        var overlongLabel = new AssetPlacementInputDto(Guid.NewGuid(), new string('A', 129), 0.5, 0.5);
        Assert.False(PlacementCoordinateValidator.TryValidatePlacement(overlongLabel, out _));
    }

    [Fact]
    public void PlacementCoordinateValidator_BatchRejectsDuplicatePrimaryAsset_ButAllowsExplicitAlias()
    {
        var assetId = Guid.NewGuid();
        var duplicatePrimary = new[]
        {
            new AssetPlacementInputDto(assetId, "Primary", 0.2, 0.3, IsAlias: false),
            new AssetPlacementInputDto(assetId, "Duplicate", 0.4, 0.5, IsAlias: false)
        };

        var dupOk = PlacementCoordinateValidator.TryValidateBatch(duplicatePrimary, out var dupError);
        Assert.False(dupOk);
        Assert.Contains("IsAlias=true", dupError, StringComparison.OrdinalIgnoreCase);

        var primaryWithAlias = new[]
        {
            new AssetPlacementInputDto(assetId, "Primary", 0.2, 0.3, IsAlias: false),
            new AssetPlacementInputDto(assetId, "Alias 1", 0.4, 0.5, IsAlias: true),
            new AssetPlacementInputDto(assetId, "Alias 2", 0.6, 0.7, IsAlias: true)
        };

        var aliasOk = PlacementCoordinateValidator.TryValidateBatch(primaryWithAlias, out var aliasError);
        Assert.True(aliasOk);
        Assert.Null(aliasError);
    }

    // -------------------------------------------------------------------------
    // 3. LocationHierarchyValidator
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(LocationKind.Site, null)]
    [InlineData(LocationKind.Building, LocationKind.Site)]
    [InlineData(LocationKind.Floor, LocationKind.Building)]
    [InlineData(LocationKind.Room, LocationKind.Floor)]
    [InlineData(LocationKind.Zone, LocationKind.Floor)]
    [InlineData(LocationKind.Zone, LocationKind.Room)]
    public void LocationHierarchyValidator_AcceptsValidHierarchyPairs(LocationKind child, LocationKind? parent)
    {
        var valid = LocationHierarchyValidator.IsValidParent(child, parent, out var error);

        Assert.True(valid);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(LocationKind.Site, LocationKind.Site)]
    [InlineData(LocationKind.Site, LocationKind.Building)]
    [InlineData(LocationKind.Building, null)]
    [InlineData(LocationKind.Building, LocationKind.Building)]
    [InlineData(LocationKind.Building, LocationKind.Floor)]
    [InlineData(LocationKind.Floor, null)]
    [InlineData(LocationKind.Floor, LocationKind.Site)]
    [InlineData(LocationKind.Floor, LocationKind.Room)]
    [InlineData(LocationKind.Room, null)]
    [InlineData(LocationKind.Room, LocationKind.Site)]
    [InlineData(LocationKind.Room, LocationKind.Building)]
    [InlineData(LocationKind.Room, LocationKind.Room)]
    [InlineData(LocationKind.Zone, null)]
    [InlineData(LocationKind.Zone, LocationKind.Site)]
    [InlineData(LocationKind.Zone, LocationKind.Building)]
    [InlineData(LocationKind.Zone, LocationKind.Zone)]
    public void LocationHierarchyValidator_RejectsInvalidParentPairs(LocationKind child, LocationKind? parent)
    {
        var valid = LocationHierarchyValidator.IsValidParent(child, parent, out var error);

        Assert.False(valid);
        Assert.NotNull(error);
    }

    [Fact]
    public void LocationHierarchyValidator_TryParseKind_ParsesValidAndRejectsUnknown()
    {
        Assert.True(LocationHierarchyValidator.TryParseKind("room", out var parsed));
        Assert.Equal(LocationKind.Room, parsed);
        Assert.False(LocationHierarchyValidator.TryParseKind("Rack", out _));
        Assert.False(LocationHierarchyValidator.TryParseKind("999", out _));
    }

    // -------------------------------------------------------------------------
    // 4. ScopeAuthorizationService (Laboratory Map)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(HiveRole.Administrator, true, true)]
    [InlineData(HiveRole.Supervisor, true, true)]
    [InlineData(HiveRole.Auditor, true, false)]
    [InlineData(HiveRole.Examiner, false, false)]
    [InlineData(HiveRole.SoftwareAdmin, false, false)]
    [InlineData(HiveRole.SoftwareApprover, false, false)]
    [InlineData(HiveRole.RemoteAccess, false, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false, false)]
    public void LaboratoryMapAuthorization_EnforcesRoleCapabilities(HiveRole role, bool expectedView, bool expectedEdit)
    {
        var actor = CreateUser(roles: [role], sites: ["site-a"]);

        Assert.Equal(expectedView, ScopeAuthorizationService.CanViewLaboratoryMap(actor, "site-a"));
        Assert.Equal(expectedEdit, ScopeAuthorizationService.CanEditLaboratoryMap(actor, "site-a"));
    }

    [Fact]
    public void LaboratoryMapAuthorization_EnforcesSiteScopeAndRejectsDevices()
    {
        var scopedAdmin = CreateUser(roles: [HiveRole.Administrator], sites: ["site-a"], allSites: false);
        Assert.True(ScopeAuthorizationService.CanViewLaboratoryMap(scopedAdmin, "site-a"));
        Assert.True(ScopeAuthorizationService.CanEditLaboratoryMap(scopedAdmin, "site-a"));
        Assert.False(ScopeAuthorizationService.CanViewLaboratoryMap(scopedAdmin, "site-b"));
        Assert.False(ScopeAuthorizationService.CanEditLaboratoryMap(scopedAdmin, "site-b"));
        Assert.False(ScopeAuthorizationService.CanViewLaboratoryMap(scopedAdmin, " "));

        var globalSupervisor = CreateUser(roles: [HiveRole.Supervisor], allSites: true);
        Assert.True(ScopeAuthorizationService.CanViewLaboratoryMap(globalSupervisor, "site-z"));
        Assert.True(ScopeAuthorizationService.CanEditLaboratoryMap(globalSupervisor, "site-z"));

        var noRoleUser = CreateUser(roles: [], allSites: true);
        Assert.False(ScopeAuthorizationService.CanViewLaboratoryMap(noRoleUser, "site-a"));
        Assert.False(ScopeAuthorizationService.CanEditLaboratoryMap(noRoleUser, "site-a"));

        var device = CreateDevice(Enum.GetValues<HiveRole>());
        Assert.False(ScopeAuthorizationService.CanViewLaboratoryMap(device, "site-a"));
        Assert.False(ScopeAuthorizationService.CanEditLaboratoryMap(device, "site-a"));
    }
}
