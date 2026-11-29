using Hive.Domain.Identity;
using Hive.Domain.Software;
using Hive.Domain.Support;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class SoftwareCentreDomainTests
{
    private static readonly DateTimeOffset NowUtc = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static SoftwareProduct CreateSampleProduct() =>
        new(
            Guid.NewGuid(),
            "Forensic Imager Pro",
            "Cordon Tools",
            VersionScheme.SemVer,
            "Forensic Imager Pro",
            1,
            ["imager.exe"],
            NowUtc.AddDays(-30));

    private static SoftwareRelease CreateRelease(Guid productId, string version, ReleaseApprovalState state) =>
        new(
            Guid.NewGuid(),
            productId,
            version,
            VersionScheme.SemVer,
            state,
            "VAL-2026-001",
            new string('a', 64),
            "digest-1",
            "S-1-5-21-author",
            state == ReleaseApprovalState.Approved ? "S-1-5-21-approver" : null,
            NowUtc.AddDays(-5),
            state == ReleaseApprovalState.Approved ? NowUtc.AddDays(-4) : null,
            state == ReleaseApprovalState.Withdrawn ? NowUtc.AddDays(-1) : null,
            state == ReleaseApprovalState.Withdrawn ? "superseded_defect" : null);

    private static SoftwareReleaseMetadata CreateValidMsiMetadata(Guid releaseId, bool rebootAllowed = false, bool historicalAllowed = false, bool prohibited = false, int? minOsBuild = null) =>
        new(
            releaseId,
            "Bug fixes and signed driver updates.",
            historicalAllowed,
            prohibited,
            prohibited ? "Known stability defect" : null,
            "MSI",
            64 * 1024 * 1024,
            rebootAllowed,
            minOsBuild,
            RollbackTargetReleaseId: null,
            MigrationNotes: null,
            NowUtc);

    [Fact]
    public void Eligibility_BlocksIneligibleWithdrawnDraftProhibitedUnsignedExeHistoricalAndForcedReboot()
    {
        var product = CreateSampleProduct();
        var catalog = new SoftwareCatalogMetadata(product.ProductId, "Forensics", "Disk acquisition suite", null, true, null, 0, NowUtc);

        var approved = CreateRelease(product.ProductId, "2.4.0", ReleaseApprovalState.Approved);
        Assert.True(SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId), catalog, true, isSigned: true).IsEligibleForSelfService);

        var draft = CreateRelease(product.ProductId, "2.5.0", ReleaseApprovalState.Draft);
        var draftDecision = SoftwareCentreEligibilityEvaluator.Evaluate(
            draft, CreateValidMsiMetadata(draft.ReleaseId), catalog, false, isSigned: true);
        Assert.False(draftDecision.IsEligibleForSelfService);
        Assert.Equal("release_not_approved", draftDecision.ReasonCode);

        var withdrawn = CreateRelease(product.ProductId, "2.3.0", ReleaseApprovalState.Withdrawn);
        var withdrawnDecision = SoftwareCentreEligibilityEvaluator.Evaluate(
            withdrawn, CreateValidMsiMetadata(withdrawn.ReleaseId), catalog, false, isSigned: true);
        Assert.False(withdrawnDecision.IsEligibleForSelfService);
        Assert.Equal("release_withdrawn", withdrawnDecision.ReasonCode);

        var prohibitedDecision = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId, prohibited: true), catalog, true, isSigned: true);
        Assert.False(prohibitedDecision.IsEligibleForSelfService);
        Assert.Equal("release_prohibited", prohibitedDecision.ReasonCode);

        var unsignedDecision = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId), catalog, true, isSigned: false);
        Assert.False(unsignedDecision.IsEligibleForSelfService);
        Assert.Equal("release_unsigned", unsignedDecision.ReasonCode);

        var exeMeta = CreateValidMsiMetadata(approved.ReleaseId) with { InstallerType = "EXE" };
        var exeDecision = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, exeMeta, catalog, true, isSigned: true);
        Assert.False(exeDecision.IsEligibleForSelfService);
        Assert.Equal("installer_type_not_approved", exeDecision.ReasonCode);

        var rebootDecision = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId, rebootAllowed: true), catalog, true, isSigned: true);
        Assert.False(rebootDecision.IsEligibleForSelfService);
        Assert.Equal("forced_reboot_prohibited", rebootDecision.ReasonCode);

        var historicalLocked = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId, historicalAllowed: false), catalog, isActiveApprovedRelease: false, isSigned: true);
        Assert.False(historicalLocked.IsEligibleForSelfService);
        Assert.Equal("historical_release_not_allowed", historicalLocked.ReasonCode);

        var historicalOptedIn = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId, historicalAllowed: true), catalog, isActiveApprovedRelease: false, isSigned: true);
        Assert.True(historicalOptedIn.IsEligibleForSelfService);

        var osIncompatible = SoftwareCentreEligibilityEvaluator.Evaluate(
            approved, CreateValidMsiMetadata(approved.ReleaseId, minOsBuild: 26100), catalog, true, isSigned: true, observedOsBuild: 22631);
        Assert.False(osIncompatible.IsEligibleForSelfService);
        Assert.Equal("os_build_incompatible", osIncompatible.ReasonCode);
    }

    [Fact]
    public void Eligibility_RoutesNonSelfServiceOrExhaustedLicencesToApprovalWorkflow()
    {
        var product = CreateSampleProduct();
        var approved = CreateRelease(product.ProductId, "3.0.0", ReleaseApprovalState.Approved);
        var meta = CreateValidMsiMetadata(approved.ReleaseId);

        var approvalCatalog = new SoftwareCatalogMetadata(product.ProductId, "Specialized", "Restricted software", null, SelfServiceEnabled: false, null, 0, NowUtc);
        var approvalDecision = SoftwareCentreEligibilityEvaluator.Evaluate(approved, meta, approvalCatalog, true, isSigned: true);
        Assert.False(approvalDecision.IsEligibleForSelfService);
        Assert.True(approvalDecision.RequiresApproval);
        Assert.Equal("approval_required", approvalDecision.ReasonCode);

        var exhaustedCatalog = new SoftwareCatalogMetadata(product.ProductId, "Specialized", "Limited seats", null, SelfServiceEnabled: true, LicenceEntitlementLimit: 5, LicenceEntitlementUsed: 5, NowUtc);
        var seatDecision = SoftwareCentreEligibilityEvaluator.Evaluate(approved, meta, exhaustedCatalog, true, isSigned: true);
        Assert.False(seatDecision.IsEligibleForSelfService);
        Assert.True(seatDecision.RequiresApproval);
        Assert.Equal("licence_entitlement_exhausted", seatDecision.ReasonCode);

        Assert.True(SupportTicketStateMachine.RequiresApproval(SupportTicketType.SoftwareRequest));
    }

    [Fact]
    public void SelfServiceRoleAndApprovalSeparation_EnforcesWorkstationOwnershipAndDualControl()
    {
        var siteA = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "site-a" };
        var examiner = new ActorIdentity("S-1-5-21-ex1", "Examiner 1", new HashSet<HiveRole> { HiveRole.Examiner }, siteA, false);
        var auditor = new ActorIdentity("S-1-5-21-aud", "Auditor", new HashSet<HiveRole> { HiveRole.Auditor }, siteA, false);
        var supervisor = new ActorIdentity("S-1-5-21-sup", "Supervisor", new HashSet<HiveRole> { HiveRole.Supervisor }, siteA, false);
        var device = new ActorIdentity("device", "WS-01", new HashSet<HiveRole>(), siteA, false, IsDevice: true, DeviceId: Guid.NewGuid());

        Assert.True(ScopeAuthorizationService.CanRequestSelfServiceInstall(examiner, "site-a", "S-1-5-21-ex1"));
        Assert.False(ScopeAuthorizationService.CanRequestSelfServiceInstall(examiner, "site-a", "S-1-5-21-ex2"));
        Assert.False(ScopeAuthorizationService.CanRequestSelfServiceInstall(examiner, "site-b", "S-1-5-21-ex1"));
        Assert.False(ScopeAuthorizationService.CanRequestSelfServiceInstall(auditor, "site-a", "S-1-5-21-ex1"));
        Assert.False(ScopeAuthorizationService.CanRequestSelfServiceInstall(device, "site-a", "S-1-5-21-ex1"));
        Assert.True(ScopeAuthorizationService.CanRequestSelfServiceInstall(supervisor, "site-a", "S-1-5-21-ex2"));

        // Self-approval denied even for Administrator
        var admin = new ActorIdentity("S-1-5-21-adm", "Admin", new HashSet<HiveRole> { HiveRole.Administrator }, siteA, false);
        Assert.False(ScopeAuthorizationService.CanApproveSoftwareCentreRequest(admin, "site-a", "S-1-5-21-adm"));
        Assert.True(ScopeAuthorizationService.CanApproveSoftwareCentreRequest(supervisor, "site-a", "S-1-5-21-ex1"));
    }

    [Fact]
    public void MaintenanceWindows_ValidateExpirySiteMismatchAndExecutionReconfirmation()
    {
        Assert.False(MaintenanceWindowValidator.ValidateDefinition(NowUtc, NowUtc).IsValid);
        Assert.False(MaintenanceWindowValidator.ValidateDefinition(NowUtc, NowUtc.AddHours(30)).IsValid);
        Assert.True(MaintenanceWindowValidator.ValidateDefinition(NowUtc, NowUtc.AddHours(4)).IsValid);

        var window = new MaintenanceWindow(
            Guid.NewGuid(),
            "site-a",
            "Overnight Patch Window",
            NowUtc.AddMinutes(-10),
            NowUtc.AddMinutes(50),
            IsActive: true,
            "S-1-5-21-adm",
            NowUtc.AddHours(-2));

        Assert.Equal("window_site_mismatch", MaintenanceWindowValidator.EvaluateForScheduling(window, "site-b", NowUtc).ReasonCode);
        Assert.True(MaintenanceWindowValidator.EvaluateForExecution(window, "site-a", deviceActive: true, protectedModeActive: false, NowUtc).Allowed);

        var protectedCheck = MaintenanceWindowValidator.EvaluateForExecution(window, "site-a", deviceActive: true, protectedModeActive: true, NowUtc);
        Assert.False(protectedCheck.Allowed);
        Assert.Equal("protected_workload_active", protectedCheck.ReasonCode);

        var expiredCheck = MaintenanceWindowValidator.EvaluateForExecution(window, "site-a", deviceActive: true, protectedModeActive: false, NowUtc.AddHours(2));
        Assert.False(expiredCheck.Allowed);
        Assert.Equal("window_expired", expiredCheck.ReasonCode);
    }

    [Fact]
    public void DependencyDag_ResolvesTopologicalOrderAndRejectsCyclesAndUnapprovedPrereqs()
    {
        var product = CreateSampleProduct();
        var rBase = CreateRelease(product.ProductId, "1.0.0", ReleaseApprovalState.Approved);
        var rMid = CreateRelease(product.ProductId, "2.0.0", ReleaseApprovalState.Approved);
        var rApp = CreateRelease(product.ProductId, "3.0.0", ReleaseApprovalState.Approved);

        var releases = new Dictionary<Guid, SoftwareRelease>
        {
            [rBase.ReleaseId] = rBase,
            [rMid.ReleaseId] = rMid,
            [rApp.ReleaseId] = rApp
        };
        var metadata = new Dictionary<Guid, SoftwareReleaseMetadata>();

        // Valid chain: rApp -> rMid -> rBase
        var validGraph = new Dictionary<Guid, IReadOnlyList<Guid>>
        {
            [rApp.ReleaseId] = [rMid.ReleaseId],
            [rMid.ReleaseId] = [rBase.ReleaseId]
        };

        var validPlan = DependencyGraphEvaluator.BuildExecutionPlan(rApp.ReleaseId, validGraph, releases, metadata);
        Assert.True(validPlan.IsValid);
        Assert.Equal([rBase.ReleaseId, rMid.ReleaseId, rApp.ReleaseId], validPlan.OrderedReleaseIds);

        // Cycle: rBase -> rApp -> rMid -> rBase
        var cycleGraph = new Dictionary<Guid, IReadOnlyList<Guid>>(validGraph)
        {
            [rBase.ReleaseId] = [rApp.ReleaseId]
        };
        var cyclePlan = DependencyGraphEvaluator.BuildExecutionPlan(rApp.ReleaseId, cycleGraph, releases, metadata);
        Assert.False(cyclePlan.IsValid);
        Assert.Equal("dependency_cycle_detected", cyclePlan.ReasonCode);

        // Unapproved prerequisite
        releases[rBase.ReleaseId] = rBase with { ApprovalState = ReleaseApprovalState.Withdrawn };
        var withdrawnPlan = DependencyGraphEvaluator.BuildExecutionPlan(rApp.ReleaseId, validGraph, releases, metadata);
        Assert.False(withdrawnPlan.IsValid);
        Assert.Equal("dependency_withdrawn", withdrawnPlan.ReasonCode);

        // Failure halts dependent work
        var (canProceed, haltCode, _) = DependencyGraphEvaluator.CanContinueDependentWork(
            new Dictionary<Guid, string> { [rBase.ReleaseId] = nameof(SoftwareRequestState.Failed) });
        Assert.False(canProceed);
        Assert.Equal("prerequisite_failed", haltCode);
    }

    [Fact]
    public void StagedRingsAndRollback_EnforceConcurrencyFailureAutoPausePromotionAndMigrationNotes()
    {
        var product = CreateSampleProduct();
        var rOld = CreateRelease(product.ProductId, "1.2.0", ReleaseApprovalState.Approved);
        var rNew = CreateRelease(product.ProductId, "1.5.0", ReleaseApprovalState.Approved);

        Assert.False(SoftwareRolloutRingEvaluator.ValidateConfiguration(0, 1024, 10).IsValid);
        Assert.False(SoftwareRolloutRingEvaluator.ValidateConfiguration(2, 16, 10).IsValid);

        var ring = new SoftwareRolloutRing(
            Guid.NewGuid(), "site-a", product.ProductId, rNew.ReleaseId,
            SoftwareRolloutRingStage.LabPilot, SoftwareRingStatus.Active,
            MaxConcurrentInstalls: 1, MaxBandwidthKbps: 2048, MaxFailurePercent: 25.0,
            ActiveCount: 1, SucceededCount: 0, FailedCount: 0, PauseReason: null, NowUtc);

        Assert.Equal("ring_concurrency_cap_reached", SoftwareRolloutRingEvaluator.CanAdmitInstall(ring).ReasonCode);

        // Record 1 success, 2 failures -> 66.7% > 25% triggers auto-pause
        ring = SoftwareRolloutRingEvaluator.ApplyOutcomeAndEvaluateAutoPause(ring, succeeded: true, NowUtc);
        ring = SoftwareRolloutRingEvaluator.ApplyOutcomeAndEvaluateAutoPause(ring, succeeded: false, NowUtc);
        ring = SoftwareRolloutRingEvaluator.ApplyOutcomeAndEvaluateAutoPause(ring, succeeded: false, NowUtc);
        Assert.Equal(SoftwareRingStatus.Paused, ring.Status);
        Assert.False(SoftwareRolloutRingEvaluator.CanPromote(ring, null).Allowed);

        // Active verified ring promotes cleanly
        var healthyPilot = ring with { Status = SoftwareRingStatus.Active, SucceededCount = 3, FailedCount = 0, PauseReason = null };
        Assert.True(SoftwareRolloutRingEvaluator.CanPromote(healthyPilot, null).Allowed);

        // Rollback validation
        var targetMeta = CreateValidMsiMetadata(rOld.ReleaseId);
        Assert.Equal("rollback_migration_notes_required", SoftwareRollbackEvaluator.Evaluate(product, rNew, rOld, targetMeta, true, "").ReasonCode);
        Assert.Equal("rollback_target_not_older", SoftwareRollbackEvaluator.Evaluate(product, rOld, rNew, targetMeta, true, "Export config first.").ReasonCode);
        Assert.True(SoftwareRollbackEvaluator.Evaluate(product, rNew, rOld, targetMeta, true, "Export case DB schema before downgrade.").IsEligibleForSelfService);

        // Unsafe release notes rejected
        Assert.False(ReleaseNotesSanitizer.Sanitize("<script>alert(1)</script>").IsValid);
        Assert.False(ReleaseNotesSanitizer.Sanitize("See https://evil.example/notes").IsValid);
        Assert.True(ReleaseNotesSanitizer.Sanitize("Plain text release summary v1.5").IsValid);
    }
}
