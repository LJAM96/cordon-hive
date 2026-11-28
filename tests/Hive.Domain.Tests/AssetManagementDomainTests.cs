using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Identity;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class AssetManagementDomainTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static ActorIdentity CreateUser(
        string sid = "S-1-5-21-1001",
        IEnumerable<HiveRole>? roles = null,
        IEnumerable<string>? sites = null,
        bool allSites = false) =>
        new(
            UserSid: sid,
            DisplayName: "Operator",
            Roles: new HashSet<HiveRole>(roles ?? []),
            AllowedSiteIds: new HashSet<string>(sites ?? [], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: allSites,
            IsDevice: false,
            DeviceId: null);

    private static ActorIdentity CreateDevice(Guid? deviceId = null, params HiveRole[] roles) =>
        new(
            UserSid: "device",
            DisplayName: "LAB-PC-01",
            Roles: new HashSet<HiveRole>(roles),
            AllowedSiteIds: new HashSet<string>(["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: true,
            IsDevice: true,
            DeviceId: deviceId ?? Guid.NewGuid());

    private static AssetSummaryDto CreateAssetSummary(
        Guid? assetId = null,
        string assetNumber = "AST-001",
        string category = nameof(AssetCategory.Workstation),
        string siteId = "site-a",
        string status = nameof(AssetStatus.Available),
        string? serialNumber = "SN-VALID-001",
        Guid? linkedDeviceId = null,
        string? allocatedUserSid = null) =>
        new(
            AssetId: assetId ?? Guid.NewGuid(),
            AssetNumber: assetNumber,
            Category: category,
            SiteId: siteId,
            Status: status,
            Condition: nameof(AssetCondition.Good),
            Manufacturer: "Dell",
            Model: "Precision 7960",
            SerialNumber: serialNumber,
            SerialProvenance: nameof(AssetSerialProvenance.Manual),
            LocationLabel: "Lab-A Bench 1",
            LinkedDeviceId: linkedDeviceId,
            AllocatedUserSid: allocatedUserSid,
            QrLabelRevoked: false,
            RowVersion: 1,
            UpdatedAtUtc: BaseUtc);

    private static HardwareObservationRequest CreateObservation(
        string? boardSerial,
        string? boardModel = "Precision 7960") =>
        new(
            BootId: Guid.NewGuid(),
            Sequence: 1,
            ObservedAtUtc: BaseUtc,
            Cpu: null,
            Gpus: [],
            Memory: null,
            ManagedDisks: [],
            NetworkAdapters: [],
            SystemBoard: new SystemBoardHardwareDto(
                Manufacturer: "Dell Inc.",
                Model: boardModel,
                SerialNumber: boardSerial,
                BiosVersion: "1.12.0",
                TpmPresent: true,
                TpmReady: true,
                SecureBootEnabled: true),
            Displays: [],
            Source: "WMI",
            Confidence: "Confirmed");

    // -------------------------------------------------------------------------
    // 1. AssetEvidenceExclusionValidator
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Exhibit", null)]
    [InlineData("Forensic Exhibit", null)]
    [InlineData("Evidence", null)]
    [InlineData("Evidential Media", null)]
    [InlineData("Case Media", null)]
    [InlineData("CaseMedia", null)]
    [InlineData("Seized Drive", null)]
    [InlineData("Suspect Phone", null)]
    public void EvidenceExclusion_ForbiddenCategories_AreBlocked(string rawCategory, string? notes)
    {
        var excluded = AssetEvidenceExclusionValidator.IsExcludedAsExhibit(rawCategory, notes, out var reasonCode);

        Assert.True(excluded);
        Assert.Equal("exhibit_category_forbidden", reasonCode);
    }

    [Theory]
    [InlineData("LabStorage", "Holds exhibit 2026-001")]
    [InlineData("Workstation", "Contains evidence from raid")]
    [InlineData("SpareHardware", "Evidential drive backup")]
    [InlineData("AdapterCable", "For case media imaging")]
    [InlineData("LabStorage", "CaseMedia drawer")]
    [InlineData("MobileExtractionEquipment", "Seized handset kit")]
    [InlineData("Monitor", "Assigned to suspect desk")]
    public void EvidenceExclusion_ForbiddenTokensInNotes_AreBlocked(string rawCategory, string notes)
    {
        var excluded = AssetEvidenceExclusionValidator.IsExcludedAsExhibit(rawCategory, notes, out var reasonCode);

        Assert.True(excluded);
        Assert.Equal("exhibit_reference_forbidden", reasonCode);
    }

    [Theory]
    [InlineData(nameof(AssetCategory.Workstation), "Imaging workstation for Room 2")]
    [InlineData(nameof(AssetCategory.Monitor), "Dell UltraSharp 27-inch")]
    [InlineData(nameof(AssetCategory.LabStorage), "Sanitised scratch NAS tray")]
    [InlineData(nameof(AssetCategory.ForensicWriteBlocker), "Tableau T35u hardware bridge")]
    [InlineData(nameof(AssetCategory.LicenceDongle), "Cellebrite/XRY lab licence dongle")]
    [InlineData(nameof(AssetCategory.MobileExtractionEquipment), "Faraday bag and UFED kit")]
    [InlineData(nameof(AssetCategory.AdapterCable), "USB-C to SATA lab bridge cable")]
    [InlineData(nameof(AssetCategory.SpareHardware), null)]
    public void EvidenceExclusion_ValidLabCategories_ArePermitted(string category, string? notes)
    {
        var excluded = AssetEvidenceExclusionValidator.IsExcludedAsExhibit(category, notes, out var reasonCode);

        Assert.False(excluded);
        Assert.Equal("permitted_lab_asset", reasonCode);
    }

    // -------------------------------------------------------------------------
    // 2. AssetLifecycleStateMachine
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(AssetStatus.Draft, AssetStatus.Available)]
    [InlineData(AssetStatus.Available, AssetStatus.Allocated)]
    [InlineData(AssetStatus.Available, AssetStatus.Damaged)]
    [InlineData(AssetStatus.Available, AssetStatus.Missing)]
    [InlineData(AssetStatus.Available, AssetStatus.Quarantined)]
    [InlineData(AssetStatus.Available, AssetStatus.Repair)]
    [InlineData(AssetStatus.Available, AssetStatus.Retired)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Available)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Damaged)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Missing)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Quarantined)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Repair)]
    [InlineData(AssetStatus.Damaged, AssetStatus.Available)]
    [InlineData(AssetStatus.Damaged, AssetStatus.Repair)]
    [InlineData(AssetStatus.Damaged, AssetStatus.Quarantined)]
    [InlineData(AssetStatus.Damaged, AssetStatus.Retired)]
    [InlineData(AssetStatus.Missing, AssetStatus.Available)]
    [InlineData(AssetStatus.Missing, AssetStatus.Retired)]
    [InlineData(AssetStatus.Quarantined, AssetStatus.Available)]
    [InlineData(AssetStatus.Quarantined, AssetStatus.Repair)]
    [InlineData(AssetStatus.Quarantined, AssetStatus.Retired)]
    [InlineData(AssetStatus.Repair, AssetStatus.Available)]
    [InlineData(AssetStatus.Repair, AssetStatus.Damaged)]
    [InlineData(AssetStatus.Repair, AssetStatus.Quarantined)]
    [InlineData(AssetStatus.Repair, AssetStatus.Retired)]
    public void LifecycleStateMachine_LegalTransitions_Succeed(AssetStatus from, AssetStatus to)
    {
        Assert.True(AssetLifecycleStateMachine.CanTransition(from, to));
        Assert.Equal(to, AssetLifecycleStateMachine.Transition(from, to));
    }

    [Theory]
    [InlineData(AssetStatus.Draft)]
    [InlineData(AssetStatus.Available)]
    [InlineData(AssetStatus.Allocated)]
    [InlineData(AssetStatus.Damaged)]
    [InlineData(AssetStatus.Missing)]
    [InlineData(AssetStatus.Quarantined)]
    [InlineData(AssetStatus.Repair)]
    [InlineData(AssetStatus.Retired)]
    public void LifecycleStateMachine_RetiredTerminalState_RejectsAllTransitions(AssetStatus target)
    {
        Assert.False(AssetLifecycleStateMachine.CanTransition(AssetStatus.Retired, target));
        Assert.Throws<InvalidOperationException>(() =>
            AssetLifecycleStateMachine.Transition(AssetStatus.Retired, target));
    }

    [Fact]
    public void LifecycleStateMachine_AllocatedToRetired_IsBlockedWithoutUnallocatingOrFlaggingDamagedOrMissing()
    {
        Assert.False(AssetLifecycleStateMachine.CanTransition(AssetStatus.Allocated, AssetStatus.Retired));
        Assert.Throws<InvalidOperationException>(() =>
            AssetLifecycleStateMachine.Transition(AssetStatus.Allocated, AssetStatus.Retired));

        // Permitted paths to Retired after Allocated require unallocating or marking Damaged/Missing first:
        Assert.Equal(AssetStatus.Retired,
            AssetLifecycleStateMachine.Transition(
                AssetLifecycleStateMachine.Transition(AssetStatus.Allocated, AssetStatus.Available),
                AssetStatus.Retired));

        Assert.Equal(AssetStatus.Retired,
            AssetLifecycleStateMachine.Transition(
                AssetLifecycleStateMachine.Transition(AssetStatus.Allocated, AssetStatus.Damaged),
                AssetStatus.Retired));

        Assert.Equal(AssetStatus.Retired,
            AssetLifecycleStateMachine.Transition(
                AssetLifecycleStateMachine.Transition(AssetStatus.Allocated, AssetStatus.Missing),
                AssetStatus.Retired));
    }

    [Theory]
    [InlineData(AssetStatus.Draft, AssetStatus.Allocated)]
    [InlineData(AssetStatus.Draft, AssetStatus.Retired)]
    [InlineData(AssetStatus.Draft, AssetStatus.Draft)]
    [InlineData(AssetStatus.Available, AssetStatus.Draft)]
    [InlineData(AssetStatus.Available, AssetStatus.Available)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Draft)]
    [InlineData(AssetStatus.Allocated, AssetStatus.Allocated)]
    [InlineData(AssetStatus.Damaged, AssetStatus.Allocated)]
    [InlineData(AssetStatus.Damaged, AssetStatus.Missing)]
    [InlineData(AssetStatus.Missing, AssetStatus.Allocated)]
    [InlineData(AssetStatus.Missing, AssetStatus.Repair)]
    [InlineData(AssetStatus.Quarantined, AssetStatus.Allocated)]
    [InlineData(AssetStatus.Repair, AssetStatus.Allocated)]
    public void LifecycleStateMachine_IllegalTransitions_ThrowInvalidOperationException(AssetStatus from, AssetStatus to)
    {
        Assert.False(AssetLifecycleStateMachine.CanTransition(from, to));
        Assert.Throws<InvalidOperationException>(() => AssetLifecycleStateMachine.Transition(from, to));
    }

    // -------------------------------------------------------------------------
    // 3. AssetReconciliationEngine
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("none")]
    [InlineData("N/A")]
    [InlineData("na")]
    [InlineData("Unknown")]
    [InlineData("Default string")]
    [InlineData("To Be Filled By O.E.M.")]
    [InlineData("System Serial Number")]
    [InlineData("00000000")]
    [InlineData("123456789")]
    public void ReconciliationEngine_BlankOrPlaceholderSerial_RequiresManualReview(string? observedSerial)
    {
        var deviceId = Guid.NewGuid();
        var siteAssets = new[] { CreateAssetSummary(serialNumber: observedSerial ?? string.Empty) };
        var observation = CreateObservation(observedSerial);

        var candidate = AssetReconciliationEngine.EvaluateObservation(deviceId, observation, siteAssets);

        Assert.Equal("Conflict", candidate.Outcome);
        Assert.Equal("blank_serial_unmatchable", candidate.ReasonCode);
        Assert.Null(candidate.MatchedAssetId);
        Assert.True(candidate.RequiresManualReview);
    }

    [Fact]
    public void ReconciliationEngine_DuplicateSerialsInSite_RequiresManualReview()
    {
        var deviceId = Guid.NewGuid();
        var siteAssets = new[]
        {
            CreateAssetSummary(assetNumber: "AST-101", serialNumber: "SN-DUP-777"),
            CreateAssetSummary(assetNumber: "AST-102", serialNumber: " sn-dup-777 ")
        };
        var observation = CreateObservation("SN-DUP-777");

        var candidate = AssetReconciliationEngine.EvaluateObservation(deviceId, observation, siteAssets);

        Assert.Equal("Conflict", candidate.Outcome);
        Assert.Equal("duplicate_serial_conflict", candidate.ReasonCode);
        Assert.Null(candidate.MatchedAssetId);
        Assert.True(candidate.RequiresManualReview);
    }

    [Fact]
    public void ReconciliationEngine_ChangedMotherboardSerialOnLinkedDevice_RequiresManualReview()
    {
        var deviceId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var siteAssets = new[]
        {
            CreateAssetSummary(
                assetId: assetId,
                assetNumber: "AST-201",
                status: nameof(AssetStatus.Allocated),
                serialNumber: "SN-ORIGINAL-111",
                linkedDeviceId: deviceId)
        };
        var observation = CreateObservation("SN-REPLACED-222");

        var candidate = AssetReconciliationEngine.EvaluateObservation(deviceId, observation, siteAssets);

        Assert.Equal("Conflict", candidate.Outcome);
        Assert.Equal("board_serial_changed_review_required", candidate.ReasonCode);
        Assert.Equal(assetId, candidate.MatchedAssetId);
        Assert.Equal("SN-REPLACED-222", candidate.ObservedSerial);
        Assert.True(candidate.RequiresManualReview);
    }

    [Fact]
    public void ReconciliationEngine_SingleUnambiguousMatch_SucceedsWithoutManualReview()
    {
        var deviceId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var siteAssets = new[]
        {
            CreateAssetSummary(
                assetId: assetId,
                assetNumber: "AST-301",
                serialNumber: "SN-UNIQUE-999",
                linkedDeviceId: null),
            CreateAssetSummary(
                assetNumber: "AST-302",
                serialNumber: "SN-OTHER-888")
        };
        var observation = CreateObservation(" sn-unique-999 ");

        var candidate = AssetReconciliationEngine.EvaluateObservation(deviceId, observation, siteAssets);

        Assert.Equal("Matched", candidate.Outcome);
        Assert.Equal("matched_single_asset", candidate.ReasonCode);
        Assert.Equal(assetId, candidate.MatchedAssetId);
        Assert.Equal("sn-unique-999", candidate.ObservedSerial);
        Assert.False(candidate.RequiresManualReview);
    }

    [Fact]
    public void ReconciliationEngine_SerialLinkedToDifferentDevice_RequiresManualReview()
    {
        var deviceId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var siteAssets = new[]
        {
            CreateAssetSummary(
                assetId: assetId,
                serialNumber: "SN-BOUND-555",
                linkedDeviceId: otherDeviceId)
        };
        var observation = CreateObservation("SN-BOUND-555");

        var candidate = AssetReconciliationEngine.EvaluateObservation(deviceId, observation, siteAssets);

        Assert.Equal("Conflict", candidate.Outcome);
        Assert.Equal("serial_linked_to_other_device", candidate.ReasonCode);
        Assert.Equal(assetId, candidate.MatchedAssetId);
        Assert.True(candidate.RequiresManualReview);
    }

    [Fact]
    public void ReconciliationEngine_NoMatchingSerial_ReturnsUnregisteredForReview()
    {
        var deviceId = Guid.NewGuid();
        var siteAssets = new[] { CreateAssetSummary(serialNumber: "SN-EXISTING-111") };
        var observation = CreateObservation("SN-NEW-444");

        var candidate = AssetReconciliationEngine.EvaluateObservation(deviceId, observation, siteAssets);

        Assert.Equal("Unregistered", candidate.Outcome);
        Assert.Equal("no_registered_asset_match", candidate.ReasonCode);
        Assert.Null(candidate.MatchedAssetId);
        Assert.True(candidate.RequiresManualReview);
    }

    // -------------------------------------------------------------------------
    // 4. AssetQrPayloadFormatter
    // -------------------------------------------------------------------------

    [Fact]
    public void QrPayloadFormatter_ValidGuid_RoundTripsOpaqueUri()
    {
        var assetId = Guid.NewGuid();

        var uri = AssetQrPayloadFormatter.FormatOpaqueUri(assetId);
        Assert.StartsWith(AssetQrPayloadFormatter.SchemePrefix, uri, StringComparison.Ordinal);

        var ok = AssetQrPayloadFormatter.TryParseOpaqueUri($"  {uri}  ", out var parsedId);
        Assert.True(ok);
        Assert.Equal(assetId, parsedId);
    }

    [Fact]
    public void QrPayloadFormatter_EmptyGuid_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => AssetQrPayloadFormatter.FormatOpaqueUri(Guid.Empty));
        Assert.False(AssetQrPayloadFormatter.TryParseOpaqueUri(
            "cordon-hive://asset/00000000-0000-0000-0000-000000000000",
            out var parsed));
        Assert.Equal(Guid.Empty, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://example.com/asset/11111111-1111-1111-1111-111111111111")]
    [InlineData("https://cordon-hive.local/asset/11111111-1111-1111-1111-111111111111")]
    [InlineData("http://localhost/asset/11111111-1111-1111-1111-111111111111")]
    [InlineData("cordon-hive://asset/not-a-guid")]
    [InlineData("cordon-hive://asset/11111111111111111111111111111111")]
    public void QrPayloadFormatter_ExternalOrMalformedUris_AreRejected(string? uri)
    {
        Assert.False(AssetQrPayloadFormatter.TryParseOpaqueUri(uri, out var parsed));
        Assert.Equal(Guid.Empty, parsed);
    }

    // -------------------------------------------------------------------------
    // 5. ScopeAuthorizationService (Assets)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.Supervisor, true)]
    [InlineData(HiveRole.Auditor, false)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.SoftwareAdmin, false)]
    [InlineData(HiveRole.SoftwareApprover, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorization_CanManageAssets_EnforcesRoleAndSiteScope(HiveRole role, bool expectedOnAllowedSite)
    {
        var actor = CreateUser(roles: [role], sites: ["site-a"]);

        Assert.Equal(expectedOnAllowedSite, ScopeAuthorizationService.CanManageAssets(actor, "site-a"));
        Assert.False(ScopeAuthorizationService.CanManageAssets(actor, "site-b"));
        Assert.False(ScopeAuthorizationService.CanManageAssets(actor, " "));
    }

    [Fact]
    public void ScopeAuthorization_CanViewAssets_ExaminerSeesOwnAllocatedAssetOnly()
    {
        var examiner = CreateUser(sid: "S-1-5-21-2001", roles: [HiveRole.Examiner], sites: ["site-a"]);

        Assert.True(ScopeAuthorizationService.CanViewAssets(examiner, "site-a", "s-1-5-21-2001"));
        Assert.False(ScopeAuthorizationService.CanViewAssets(examiner, "site-a", "S-1-5-21-2002"));
        Assert.False(ScopeAuthorizationService.CanViewAssets(examiner, "site-a", null));
        Assert.False(ScopeAuthorizationService.CanViewAssets(examiner, "site-a", " "));
        Assert.False(ScopeAuthorizationService.CanViewAssets(examiner, "site-b", "S-1-5-21-2001"));
    }

    [Theory]
    [InlineData(HiveRole.Administrator)]
    [InlineData(HiveRole.Supervisor)]
    [InlineData(HiveRole.Auditor)]
    public void ScopeAuthorization_CanViewAssets_PrivilegedRolesSeeAnyAssetInAllowedSite(HiveRole role)
    {
        var actor = CreateUser(sid: "S-1-5-21-1001", roles: [role], sites: ["site-a"]);

        Assert.True(ScopeAuthorizationService.CanViewAssets(actor, "site-a", null));
        Assert.True(ScopeAuthorizationService.CanViewAssets(actor, "site-a", "S-1-5-21-9999"));
        Assert.False(ScopeAuthorizationService.CanViewAssets(actor, "site-b", "S-1-5-21-9999"));
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.Supervisor, true)]
    [InlineData(HiveRole.Auditor, true)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.SoftwareAdmin, false)]
    [InlineData(HiveRole.SoftwareApprover, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorization_CanViewAssetSerialNumbers_DeniesExaminer(HiveRole role, bool expectedOnAllowedSite)
    {
        var actor = CreateUser(sid: "S-1-5-21-3001", roles: [role], sites: ["site-a"]);

        Assert.Equal(expectedOnAllowedSite, ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, "site-a"));
        Assert.False(ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, "site-b"));
    }

    [Fact]
    public void ScopeAuthorization_DeviceAndRolelessActors_AreDeniedAllAssetCapabilities()
    {
        var device = CreateDevice(roles: Enum.GetValues<HiveRole>());
        var roleless = CreateUser(roles: [], sites: ["site-a"], allSites: true);

        Assert.False(ScopeAuthorizationService.CanManageAssets(device, "site-a"));
        Assert.False(ScopeAuthorizationService.CanViewAssets(device, "site-a", "device"));
        Assert.False(ScopeAuthorizationService.CanViewAssetSerialNumbers(device, "site-a"));

        Assert.False(ScopeAuthorizationService.CanManageAssets(roleless, "site-a"));
        Assert.False(ScopeAuthorizationService.CanViewAssets(roleless, "site-a", roleless.UserSid));
        Assert.False(ScopeAuthorizationService.CanViewAssetSerialNumbers(roleless, "site-a"));
    }
}
