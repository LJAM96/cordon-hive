using Hive.Contracts;
using Hive.Domain.Operations;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class ForensicOperationsDomainTests
{
    private static readonly DateTimeOffset NowUtc = new(2026, 11, 29, 17, 0, 0, TimeSpan.Zero);

    private static AdapterCapabilityRecord CreateApprovedProgressAdapter(bool supportsProgress = true, bool supportsEta = true) =>
        new(
            Guid.NewGuid(),
            "Cordon Capture",
            "3.1.0",
            "cordon-capture-sdk",
            "1.0",
            SupportsConfirmedStatus: true,
            SupportsProgress: supportsProgress,
            SupportsEta: supportsEta,
            PollingBudgetSeconds: 10,
            IsApproved: true,
            NowUtc);

    [Fact]
    public void Sanitizer_RejectsRawPathsCaseIdsExhibitsAndCommandLines()
    {
        Assert.False(ForensicOperationSanitizer.ValidateSafeToken(@"C:\Cases\Exhibit-101\disk.e01").IsSafe);
        Assert.False(ForensicOperationSanitizer.ValidateSafeToken(@"\\fileserver\evidence\image.dd").IsSafe);
        Assert.False(ForensicOperationSanitizer.ValidateSafeToken("Exhibit 42 parsing").IsSafe);
        Assert.False(ForensicOperationSanitizer.ValidateSafeToken("powershell.exe -enc abc").IsSafe);
        Assert.True(ForensicOperationSanitizer.ValidateSafeToken("HashVerificationPhase").IsSafe);
    }

    [Fact]
    public void PolicyEvaluator_EnforcesConfirmedCapabilitiesNoSyntheticProgressCrossSourceIsolationAndTerminalImmutability()
    {
        var adapterNoProgress = CreateApprovedProgressAdapter(supportsProgress: false, supportsEta: false);
        var opId = Guid.NewGuid();

        // Process presence cannot claim Confirmed confidence
        var invalidConfirmed = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            null,
            adapterNoProgress,
            new ForensicOperationEventRequest(
                opId, "process-presence", "Cordon Capture", "3.1.0",
                "Imaging", "Detected", "Confirmed", 1, null, null, null, null, null, null, NowUtc),
            ForensicOperationStatus.Detected,
            ForensicOperationConfidence.Confirmed);
        Assert.False(invalidConfirmed.Accepted);
        Assert.Equal("invalid_confidence_for_status", invalidConfirmed.ReasonCode);

        // Non-progress adapter strips any progress/ETA rather than fabricating synthetic percent
        var acceptedNoProg = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            null,
            adapterNoProgress,
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Running", "Confirmed", 1, 45.0, 120, "estimate", "Acquire", null, null, NowUtc),
            ForensicOperationStatus.Running,
            ForensicOperationConfidence.Confirmed);
        Assert.True(acceptedNoProg.Accepted);
        Assert.Null(acceptedNoProg.EffectiveProgressPercent);
        Assert.Null(acceptedNoProg.EffectiveEtaSeconds);
        Assert.True(acceptedNoProg.ShouldHoldProtectionLock);

        // Cross-source mutation rejected
        var existingRecord = new ForensicOperationRecord(
            opId, Guid.NewGuid(), "site-a", "cordon-capture-sdk", "Cordon Capture", "3.1.0",
            ForensicOperationType.Imaging, ForensicOperationStatus.Running, ForensicOperationConfidence.Confirmed,
            1, 45.0, 120, "linear", "Phase1", null, Guid.NewGuid(), true, NowUtc, NowUtc, NowUtc, null);

        var crossSource = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            existingRecord,
            CreateApprovedProgressAdapter(),
            new ForensicOperationEventRequest(
                opId, "other-source", "Cordon Capture", "3.1.0",
                "Imaging", "Completed", "Confirmed", 2, 100.0, 0, null, "Phase1", null, null, NowUtc),
            ForensicOperationStatus.Completed,
            ForensicOperationConfidence.Confirmed);
        Assert.False(crossSource.Accepted);
        Assert.Equal("source_mismatch", crossSource.ReasonCode);

        // Duplicate sequence deduplicated cleanly
        var dup = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            existingRecord,
            CreateApprovedProgressAdapter(),
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Running", "Confirmed", 1, 50.0, 100, "linear", "Phase1", null, null, NowUtc),
            ForensicOperationStatus.Running,
            ForensicOperationConfidence.Confirmed);
        Assert.True(dup.IsDuplicate);

        // Phase change resets ETA
        var phaseChange = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            existingRecord,
            CreateApprovedProgressAdapter(),
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Running", "Confirmed", 2, 60.0, 90, "linear", "Phase2", null, null, NowUtc),
            ForensicOperationStatus.Running,
            ForensicOperationConfidence.Confirmed);
        Assert.True(phaseChange.Accepted);
        Assert.Null(phaseChange.EffectiveEtaSeconds);
    }

    [Fact]
    public void LiveStateAndProtectionLock_HandleStaleUnknownPausedNoStallAndRetainLockAcrossEtaOrOutage()
    {
        var adapter = CreateApprovedProgressAdapter();
        var record = new ForensicOperationRecord(
            Guid.NewGuid(), Guid.NewGuid(), "site-a", "cordon-capture-sdk", "Cordon Capture", "3.1.0",
            ForensicOperationType.Imaging, ForensicOperationStatus.Running, ForensicOperationConfidence.Confirmed,
            3, 30.0, 60, "linear", "Acquire", null, Guid.NewGuid(), true, NowUtc, NowUtc, NowUtc, null);

        // Stale heartbeat becomes Unknown, NOT Completed, and lock remains held!
        var stale = ForensicOperationPolicyEvaluator.EvaluateLiveState(record, adapter, NowUtc.AddMinutes(5));
        Assert.Equal(ForensicOperationStatus.Unknown, stale.EffectiveStatus);
        Assert.True(stale.IsStale);
        Assert.True(ForensicOperationPolicyEvaluator.ShouldRetainProtectionLock(record, explicitAuthorizedManualRelease: false, confirmedTerminalByOwningSource: false));

        // Paused suppresses stall alert even after stallTimeout
        var paused = record with { Status = ForensicOperationStatus.Paused, LastUpdatedAtUtc = NowUtc.AddMinutes(15) };
        var pausedEval = ForensicOperationPolicyEvaluator.EvaluateLiveState(paused, adapter, NowUtc.AddMinutes(16));
        Assert.False(pausedEval.IsStalled);
    }

    [Fact]
    public void PolicyEvaluator_RequiresApprovedRegistryForConfirmedCapabilities_AndRetainsActiveLockAcrossUnknownOrUnconfirmedTerminal()
    {
        var opId = Guid.NewGuid();
        var unapprovedAdapter = CreateApprovedProgressAdapter(supportsProgress: true, supportsEta: true) with { IsApproved = false };

        // Unregistered adapter cannot assert Confirmed status
        var unregisteredConfirmed = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            null,
            adapter: null,
            new ForensicOperationEventRequest(
                opId, "unregistered-sdk", "UnknownTool", "1.0",
                "Imaging", "Running", "Confirmed", 1, 10.0, 60, "linear", "Phase1", null, null, NowUtc),
            ForensicOperationStatus.Running,
            ForensicOperationConfidence.Confirmed);
        Assert.False(unregisteredConfirmed.Accepted);
        Assert.Equal("adapter_lacks_confirmed_capability", unregisteredConfirmed.ReasonCode);

        // Registered but unapproved adapter cannot assert Confirmed status
        var unapprovedConfirmed = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            null,
            unapprovedAdapter,
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Running", "Confirmed", 1, 10.0, 60, "linear", "Phase1", null, null, NowUtc),
            ForensicOperationStatus.Running,
            ForensicOperationConfidence.Confirmed);
        Assert.False(unapprovedConfirmed.Accepted);
        Assert.Equal("adapter_lacks_confirmed_capability", unapprovedConfirmed.ReasonCode);

        // Unapproved adapter strips progress & ETA on Inferred presence events
        var unapprovedInferred = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            null,
            unapprovedAdapter,
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Inferred", "Inferred", 1, 55.0, 120, "linear", "Phase1", null, null, NowUtc),
            ForensicOperationStatus.Inferred,
            ForensicOperationConfidence.Inferred);
        Assert.True(unapprovedInferred.Accepted);
        Assert.Null(unapprovedInferred.EffectiveProgressPercent);
        Assert.Null(unapprovedInferred.EffectiveEtaSeconds);
        Assert.True(unapprovedInferred.ShouldHoldProtectionLock);

        // Existing active lock MUST be retained across Unknown or unconfirmed Completed/Failed/Cancelled events
        var activeRecord = new ForensicOperationRecord(
            opId, Guid.NewGuid(), "site-a", "cordon-capture-sdk", "Cordon Capture", "3.1.0",
            ForensicOperationType.Imaging, ForensicOperationStatus.Running, ForensicOperationConfidence.Confirmed,
            2, 45.0, 120, "linear", "Phase1", null, Guid.NewGuid(), ProtectionLockActive: true, NowUtc, NowUtc, NowUtc, null);

        var approvedAdapter = CreateApprovedProgressAdapter();
        var lostSignalUnknown = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            activeRecord,
            approvedAdapter,
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Unknown", "Detected", 3, null, null, null, "Phase1", null, null, NowUtc.AddMinutes(1)),
            ForensicOperationStatus.Unknown,
            ForensicOperationConfidence.Detected);
        Assert.True(lostSignalUnknown.Accepted);
        Assert.True(lostSignalUnknown.ShouldHoldProtectionLock);

        var unconfirmedCompleted = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            activeRecord,
            approvedAdapter,
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Completed", "Inferred", 4, null, null, null, "Phase1", null, null, NowUtc.AddMinutes(2)),
            ForensicOperationStatus.Completed,
            ForensicOperationConfidence.Inferred);
        Assert.True(unconfirmedCompleted.Accepted);
        Assert.True(unconfirmedCompleted.ShouldHoldProtectionLock);

        // Only owning-source Confirmed terminal releases the lock
        var confirmedCompleted = ForensicOperationPolicyEvaluator.EvaluateIncomingEvent(
            activeRecord with { LastSequence = 4 },
            approvedAdapter,
            new ForensicOperationEventRequest(
                opId, "cordon-capture-sdk", "Cordon Capture", "3.1.0",
                "Imaging", "Completed", "Confirmed", 5, 100.0, 0, "linear", "Phase1", null, null, NowUtc.AddMinutes(3)),
            ForensicOperationStatus.Completed,
            ForensicOperationConfidence.Confirmed);
        Assert.True(confirmedCompleted.Accepted);
        Assert.False(confirmedCompleted.ShouldHoldProtectionLock);
    }
}
