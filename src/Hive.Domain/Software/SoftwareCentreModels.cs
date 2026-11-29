using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Software;

public enum SoftwareRequestKind
{
    SelfServiceInstall,
    ApprovalRequest,
    Rollback
}

public enum SoftwareRequestState
{
    PendingApproval,
    Approved,
    Scheduled,
    QueuedForDeployment,
    Deferred,
    Completed,
    Rejected,
    Cancelled,
    Expired,
    Failed
}

public enum SoftwareRolloutRingStage
{
    LabPilot,
    Limited,
    Broader
}

public enum SoftwareRingStatus
{
    Active,
    Paused,
    Completed
}

public sealed record SoftwareCatalogMetadata(
    Guid ProductId,
    string Category,
    string Description,
    string? InternalSupportRef,
    bool SelfServiceEnabled,
    int? LicenceEntitlementLimit,
    int LicenceEntitlementUsed,
    DateTimeOffset UpdatedAtUtc);

public sealed record SoftwareReleaseMetadata(
    Guid ReleaseId,
    string ReleaseNotesPlain,
    bool IsHistoricalInstallAllowed,
    bool IsProhibited,
    string? ProhibitedReason,
    string InstallerType,
    long PackageSizeBytes,
    bool RebootAllowed,
    int? MinOsBuild,
    Guid? RollbackTargetReleaseId,
    string? MigrationNotes,
    DateTimeOffset UpdatedAtUtc);

public sealed record MaintenanceWindow(
    Guid WindowId,
    string SiteId,
    string Name,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    bool IsActive,
    string CreatedBySid,
    DateTimeOffset CreatedAtUtc);

public sealed record SoftwareRolloutRing(
    Guid RingId,
    string SiteId,
    Guid ProductId,
    Guid ReleaseId,
    SoftwareRolloutRingStage Stage,
    SoftwareRingStatus Status,
    int MaxConcurrentInstalls,
    int MaxBandwidthKbps,
    double MaxFailurePercent,
    int ActiveCount,
    int SucceededCount,
    int FailedCount,
    string? PauseReason,
    DateTimeOffset UpdatedAtUtc);

public sealed record SoftwareCentreRequestRecord(
    Guid RequestId,
    string SiteId,
    Guid DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    SoftwareRequestKind Kind,
    SoftwareRequestState State,
    string RequestedBySid,
    string? IdempotencyKey,
    Guid? MaintenanceWindowId,
    DateTimeOffset? DeferredUntilUtc,
    Guid? LinkedDeploymentJobId,
    Guid? LinkedDeploymentTargetId,
    Guid? LinkedSupportTicketId,
    Guid? RollbackFromReleaseId,
    string? MigrationNotes,
    IReadOnlyList<Guid> DependencyReleaseIds,
    string ReasonCode,
    string? Message,
    string? ApprovedBySid,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record SoftwareCentreHistoryRecord(
    Guid EntryId,
    Guid? RequestId,
    Guid DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string Action,
    string State,
    string ActorSid,
    string ReasonCode,
    string? Message,
    DateTimeOffset OccurredAtUtc);

public sealed record SoftwareEligibilityDecision(
    bool IsEligibleForSelfService,
    bool RequiresApproval,
    string ReasonCode,
    string Message);

public sealed record MaintenanceWindowCheckResult(
    bool Allowed,
    string ReasonCode,
    string Message);

public sealed record RolloutRingDecision(
    bool Allowed,
    string ReasonCode,
    string Message,
    SoftwareRolloutRing? UpdatedRing = null);

public sealed record DependencyPlanResult(
    bool IsValid,
    string ReasonCode,
    string Message,
    IReadOnlyList<Guid> OrderedReleaseIds);

/// <summary>
/// Sanitizes Software Centre release notes to safe plain text, rejecting HTML, script tags,
/// and active URI schemes so the client never renders untrusted markup or fetches external content.
/// </summary>
public static partial class ReleaseNotesSanitizer
{
    public const int MaxReleaseNotesLength = 8192;

    [GeneratedRegex(@"<\s*/?\s*[a-zA-Z!][^>]*>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"(javascript:|vbscript:|data\s*:\s*text/html|https?://)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UnsafeSchemeOrExternalUrlRegex();

    public static (bool IsValid, string SanitizedText, string ReasonCode) Sanitize(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return (true, string.Empty, "release_notes_empty");
        }

        var normalized = rawText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();

        if (UnsafeSchemeOrExternalUrlRegex().IsMatch(normalized))
        {
            return (false, string.Empty, "release_notes_unsafe_uri_or_external_link");
        }

        if (HtmlTagRegex().IsMatch(normalized))
        {
            var stripped = HtmlTagRegex().Replace(normalized, string.Empty).Trim();
            if (stripped.Length > MaxReleaseNotesLength)
            {
                stripped = stripped[..MaxReleaseNotesLength];
            }

            return (false, stripped, "release_notes_html_markup_rejected");
        }

        if (normalized.Length > MaxReleaseNotesLength)
        {
            normalized = normalized[..MaxReleaseNotesLength];
        }

        return (true, normalized, "release_notes_valid");
    }
}

/// <summary>
/// Validates prerequisite release dependency graphs for cycles and unapproved/prohibited prerequisites (V33).
/// </summary>
public static class DependencyGraphEvaluator
{
    private enum VisitState
    {
        Unvisited = 0,
        Visiting = 1,
        Visited = 2
    }

    public static DependencyPlanResult BuildExecutionPlan(
        Guid targetReleaseId,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> adjacency,
        IReadOnlyDictionary<Guid, SoftwareRelease> releases,
        IReadOnlyDictionary<Guid, SoftwareReleaseMetadata> metadataByRelease)
    {
        ArgumentNullException.ThrowIfNull(adjacency);
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(metadataByRelease);

        if (targetReleaseId == Guid.Empty || !releases.ContainsKey(targetReleaseId))
        {
            return new DependencyPlanResult(
                false,
                "dependency_target_missing",
                "Target release does not exist.",
                Array.Empty<Guid>());
        }

        var state = new Dictionary<Guid, VisitState>();
        var ordered = new List<Guid>();

        var result = Visit(targetReleaseId, targetReleaseId, adjacency, releases, metadataByRelease, state, ordered);
        if (!result.IsValid)
        {
            return new DependencyPlanResult(false, result.ReasonCode, result.Message, Array.Empty<Guid>());
        }

        return new DependencyPlanResult(true, "dependency_plan_valid", "Dependency plan is acyclic and approved.", ordered);
    }

    public static (bool CanProceed, string ReasonCode, string Message) CanContinueDependentWork(
        IReadOnlyDictionary<Guid, string> prerequisiteStates)
    {
        ArgumentNullException.ThrowIfNull(prerequisiteStates);

        foreach (var (prereqId, rawState) in prerequisiteStates)
        {
            if (string.Equals(rawState, nameof(SoftwareRequestState.Failed), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rawState, nameof(SoftwareRequestState.Cancelled), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rawState, nameof(SoftwareRequestState.Rejected), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rawState, nameof(SoftwareRequestState.Expired), StringComparison.OrdinalIgnoreCase))
            {
                return (false, "prerequisite_failed", $"Prerequisite release {prereqId:D} is in terminal failure state '{rawState}'.");
            }
        }

        return (true, "prerequisites_healthy", "No prerequisite failures detected.");
    }

    private static (bool IsValid, string ReasonCode, string Message) Visit(
        Guid releaseId,
        Guid rootTargetId,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> adjacency,
        IReadOnlyDictionary<Guid, SoftwareRelease> releases,
        IReadOnlyDictionary<Guid, SoftwareReleaseMetadata> metadataByRelease,
        Dictionary<Guid, VisitState> state,
        List<Guid> ordered)
    {
        if (state.TryGetValue(releaseId, out var existing))
        {
            if (existing == VisitState.Visiting)
            {
                return (false, "dependency_cycle_detected", $"Dependency cycle detected involving release {releaseId:D}.");
            }

            return (true, "ok", string.Empty);
        }

        state[releaseId] = VisitState.Visiting;

        if (!releases.TryGetValue(releaseId, out var release))
        {
            return (false, "dependency_missing", $"Prerequisite release {releaseId:D} does not exist.");
        }

        if (releaseId != rootTargetId)
        {
            if (release.ApprovalState == ReleaseApprovalState.Withdrawn)
            {
                return (false, "dependency_withdrawn", $"Prerequisite release {releaseId:D} has been withdrawn.");
            }

            if (release.ApprovalState != ReleaseApprovalState.Approved)
            {
                return (false, "dependency_not_approved", $"Prerequisite release {releaseId:D} is not approved.");
            }

            if (metadataByRelease.TryGetValue(releaseId, out var meta) && meta.IsProhibited)
            {
                return (false, "dependency_prohibited", $"Prerequisite release {releaseId:D} is prohibited.");
            }
        }

        if (adjacency.TryGetValue(releaseId, out var dependencies))
        {
            foreach (var depId in dependencies.Distinct())
            {
                if (depId == releaseId)
                {
                    return (false, "dependency_cycle_detected", $"Release {releaseId:D} cannot depend on itself.");
                }

                var sub = Visit(depId, rootTargetId, adjacency, releases, metadataByRelease, state, ordered);
                if (!sub.IsValid)
                {
                    return sub;
                }
            }
        }

        state[releaseId] = VisitState.Visited;
        ordered.Add(releaseId);
        return (true, "ok", string.Empty);
    }
}

/// <summary>
/// Validates maintenance window definitions, scheduling eligibility, and execution-time expiry (V33).
/// </summary>
public static class MaintenanceWindowValidator
{
    public static readonly TimeSpan MaxWindowDuration = TimeSpan.FromHours(24);

    public static (bool IsValid, string ReasonCode, string Message) ValidateDefinition(
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc)
    {
        if (endsAtUtc <= startsAtUtc)
        {
            return (false, "window_invalid_range", "Maintenance window end time must be after start time.");
        }

        if (endsAtUtc - startsAtUtc > MaxWindowDuration)
        {
            return (false, "window_duration_exceeded", $"Maintenance window cannot exceed {MaxWindowDuration.TotalHours:0} hours.");
        }

        return (true, "window_valid", "Maintenance window bounds are valid.");
    }

    public static MaintenanceWindowCheckResult EvaluateForScheduling(
        MaintenanceWindow? window,
        string deviceSiteId,
        DateTimeOffset nowUtc)
    {
        var baseCheck = EvaluateScopeAndExpiry(window, deviceSiteId, nowUtc);
        if (!baseCheck.Allowed)
        {
            return baseCheck;
        }

        return new MaintenanceWindowCheckResult(
            true,
            "window_schedulable",
            "Maintenance window is active and available for scheduling.");
    }

    public static MaintenanceWindowCheckResult EvaluateForExecution(
        MaintenanceWindow? window,
        string deviceSiteId,
        bool deviceActive,
        bool protectedModeActive,
        DateTimeOffset nowUtc)
    {
        if (!deviceActive)
        {
            return new MaintenanceWindowCheckResult(false, "device_not_active", "Workstation is not in Active enrollment state.");
        }

        if (protectedModeActive)
        {
            return new MaintenanceWindowCheckResult(
                false,
                "protected_workload_active",
                "Workstation is currently in Protected Forensic Work Mode; execution deferred.");
        }

        var scopeCheck = EvaluateScopeAndExpiry(window, deviceSiteId, nowUtc);
        if (!scopeCheck.Allowed)
        {
            return scopeCheck;
        }

        if (window is not null && nowUtc < window.StartsAtUtc)
        {
            return new MaintenanceWindowCheckResult(
                false,
                "window_not_yet_open",
                $"Maintenance window '{window.Name}' does not open until {window.StartsAtUtc:u}.");
        }

        return new MaintenanceWindowCheckResult(
            true,
            "window_open_for_execution",
            "Maintenance window and workstation safety checks confirmed.");
    }

    private static MaintenanceWindowCheckResult EvaluateScopeAndExpiry(
        MaintenanceWindow? window,
        string deviceSiteId,
        DateTimeOffset nowUtc)
    {
        if (window is null)
        {
            return new MaintenanceWindowCheckResult(false, "window_not_found", "Referenced maintenance window was not found.");
        }

        if (!window.IsActive)
        {
            return new MaintenanceWindowCheckResult(false, "window_inactive", $"Maintenance window '{window.Name}' has been deactivated.");
        }

        if (!string.Equals(window.SiteId, "*", StringComparison.Ordinal) &&
            !string.Equals(window.SiteId, deviceSiteId, StringComparison.OrdinalIgnoreCase))
        {
            return new MaintenanceWindowCheckResult(
                false,
                "window_site_mismatch",
                $"Maintenance window '{window.Name}' applies to site '{window.SiteId}', not '{deviceSiteId}'.");
        }

        if (nowUtc >= window.EndsAtUtc)
        {
            return new MaintenanceWindowCheckResult(
                false,
                "window_expired",
                $"Maintenance window '{window.Name}' expired at {window.EndsAtUtc:u}.");
        }

        return new MaintenanceWindowCheckResult(true, "ok", string.Empty);
    }
}

/// <summary>
/// Evaluates release eligibility for Software Centre self-service and controlled approval routing (FR24, V33).
/// Enforces signed MSI baseline, explicit historical release opt-in, prohibition checks, and no forced reboot.
/// </summary>
public static class SoftwareCentreEligibilityEvaluator
{
    public const string ApprovedInstallerTypeMsi = "MSI";

    public static SoftwareEligibilityDecision Evaluate(
        SoftwareRelease release,
        SoftwareReleaseMetadata? releaseMetadata,
        SoftwareCatalogMetadata? catalogMetadata,
        bool isActiveApprovedRelease,
        bool isSigned,
        int? observedOsBuild = null)
    {
        ArgumentNullException.ThrowIfNull(release);

        if (release.ApprovalState == ReleaseApprovalState.Withdrawn)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "release_withdrawn",
                $"Release {release.VersionRaw} has been withdrawn and is kept for audit history only.");
        }

        if (release.ApprovalState != ReleaseApprovalState.Approved)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "release_not_approved",
                $"Release {release.VersionRaw} is in '{release.ApprovalState}' state and not eligible for install.");
        }

        if (releaseMetadata?.IsProhibited == true)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "release_prohibited",
                string.IsNullOrWhiteSpace(releaseMetadata.ProhibitedReason)
                    ? $"Release {release.VersionRaw} is explicitly prohibited."
                    : $"Release {release.VersionRaw} is prohibited: {releaseMetadata.ProhibitedReason}");
        }

        var isHistorical = !isActiveApprovedRelease;
        if (isHistorical && releaseMetadata?.IsHistoricalInstallAllowed != true)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "historical_release_not_allowed",
                $"Historical release {release.VersionRaw} is not approved for self-service reinstall.");
        }

        if (!isSigned)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "release_unsigned",
                $"Release {release.VersionRaw} does not have a verified signed deployment manifest.");
        }

        var installerType = releaseMetadata?.InstallerType?.Trim();
        if (!string.Equals(installerType, ApprovedInstallerTypeMsi, StringComparison.OrdinalIgnoreCase))
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "installer_type_not_approved",
                $"Installer type '{installerType ?? "Unspecified"}' is not permitted for unattended self-service (MSI baseline required).");
        }

        if (releaseMetadata?.RebootAllowed == true)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "forced_reboot_prohibited",
                $"Release {release.VersionRaw} requires reboot capability which is prohibited in Software Centre self-service.");
        }

        if (releaseMetadata?.MinOsBuild is int minOsBuild &&
            observedOsBuild.HasValue &&
            observedOsBuild.Value < minOsBuild)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "os_build_incompatible",
                $"Workstation OS build {observedOsBuild.Value} is below minimum required build {minOsBuild}.");
        }

        if (catalogMetadata?.LicenceEntitlementLimit is int limit &&
            catalogMetadata.LicenceEntitlementUsed >= limit)
        {
            return new SoftwareEligibilityDecision(
                false,
                true,
                "licence_entitlement_exhausted",
                $"Licence entitlement ({catalogMetadata.LicenceEntitlementUsed}/{limit}) exhausted; supervisor/approver review required.");
        }

        if (catalogMetadata is not null && !catalogMetadata.SelfServiceEnabled)
        {
            return new SoftwareEligibilityDecision(
                false,
                true,
                "approval_required",
                "Product requires explicit approval through the Software Centre / Service Desk workflow.");
        }

        return new SoftwareEligibilityDecision(
            true,
            false,
            "eligible_self_service",
            $"Release {release.VersionRaw} is approved, signed, and eligible for self-service deployment.");
    }
}

/// <summary>
/// Evaluates Software Centre staged ring admission, automatic failure pausing, and promotion (V33).
/// </summary>
public static class SoftwareRolloutRingEvaluator
{
    public const int MinimumSampleCountForAutoPause = 3;

    public static (bool IsValid, string ReasonCode, string Message) ValidateConfiguration(
        int maxConcurrentInstalls,
        int maxBandwidthKbps,
        double maxFailurePercent)
    {
        if (maxConcurrentInstalls is < 1 or > 500)
        {
            return (false, "ring_invalid_concurrency", "MaxConcurrentInstalls must be between 1 and 500.");
        }

        if (maxBandwidthKbps is < 64 or > 10_000_000)
        {
            return (false, "ring_invalid_bandwidth", "MaxBandwidthKbps must be between 64 and 10,000,000 Kbps.");
        }

        if (double.IsNaN(maxFailurePercent) || double.IsInfinity(maxFailurePercent) ||
            maxFailurePercent <= 0 || maxFailurePercent > 100)
        {
            return (false, "ring_invalid_failure_threshold", "MaxFailurePercent must be in (0, 100].");
        }

        return (true, "ring_config_valid", "Ring configuration is valid.");
    }

    public static RolloutRingDecision CanAdmitInstall(SoftwareRolloutRing ring)
    {
        ArgumentNullException.ThrowIfNull(ring);

        if (ring.Status == SoftwareRingStatus.Paused)
        {
            return new RolloutRingDecision(
                false,
                "ring_paused",
                string.IsNullOrWhiteSpace(ring.PauseReason)
                    ? $"Rollout ring '{ring.Stage}' is currently paused."
                    : $"Rollout ring '{ring.Stage}' is paused: {ring.PauseReason}");
        }

        if (ring.Status == SoftwareRingStatus.Completed)
        {
            return new RolloutRingDecision(false, "ring_completed", $"Rollout ring '{ring.Stage}' is already closed.");
        }

        if (ring.ActiveCount >= ring.MaxConcurrentInstalls)
        {
            return new RolloutRingDecision(
                false,
                "ring_concurrency_cap_reached",
                $"Rollout ring '{ring.Stage}' reached its concurrency cap ({ring.ActiveCount}/{ring.MaxConcurrentInstalls}).");
        }

        return new RolloutRingDecision(true, "ring_admitted", $"Rollout ring '{ring.Stage}' admitted installation.");
    }

    public static SoftwareRolloutRing ApplyOutcomeAndEvaluateAutoPause(
        SoftwareRolloutRing ring,
        bool succeeded,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(ring);

        var nextActive = Math.Max(0, ring.ActiveCount - 1);
        var nextSucceeded = ring.SucceededCount + (succeeded ? 1 : 0);
        var nextFailed = ring.FailedCount + (succeeded ? 0 : 1);
        var totalCompleted = nextSucceeded + nextFailed;

        var status = ring.Status;
        var pauseReason = ring.PauseReason;

        if (!succeeded && totalCompleted >= MinimumSampleCountForAutoPause)
        {
            var failurePercent = (double)nextFailed / totalCompleted * 100.0;
            if (failurePercent > ring.MaxFailurePercent)
            {
                status = SoftwareRingStatus.Paused;
                pauseReason = $"Auto-paused: failure rate {failurePercent:F1}% exceeded threshold {ring.MaxFailurePercent:F1}%.";
            }
        }

        return ring with
        {
            ActiveCount = nextActive,
            SucceededCount = nextSucceeded,
            FailedCount = nextFailed,
            Status = status,
            PauseReason = pauseReason,
            UpdatedAtUtc = nowUtc
        };
    }

    public static RolloutRingDecision CanPromote(
        SoftwareRolloutRing currentRing,
        SoftwareRolloutRing? priorStageRing)
    {
        ArgumentNullException.ThrowIfNull(currentRing);

        if (currentRing.Status == SoftwareRingStatus.Paused)
        {
            return new RolloutRingDecision(false, "ring_paused", "Paused ring cannot be promoted while halted.");
        }

        if (currentRing.Stage == SoftwareRolloutRingStage.Broader)
        {
            return new RolloutRingDecision(false, "ring_already_final", "Broader ring is the final rollout stage.");
        }

        if (currentRing.SucceededCount <= 0)
        {
            return new RolloutRingDecision(
                false,
                "ring_unverified_cannot_promote",
                $"Ring '{currentRing.Stage}' requires at least one verified success before promotion.");
        }

        if (currentRing.Stage == SoftwareRolloutRingStage.Limited &&
            (priorStageRing is null || priorStageRing.Status == SoftwareRingStatus.Paused || priorStageRing.SucceededCount <= 0))
        {
            return new RolloutRingDecision(
                false,
                "prior_ring_not_verified",
                "LabPilot ring must be unpaused and verified before promoting Limited.");
        }

        var nextStage = currentRing.Stage == SoftwareRolloutRingStage.LabPilot
            ? SoftwareRolloutRingStage.Limited
            : SoftwareRolloutRingStage.Broader;

        return new RolloutRingDecision(
            true,
            "ring_promotion_allowed",
            $"Ring can promote from {currentRing.Stage} to {nextStage}.");
    }
}

/// <summary>
/// Validates controlled software rollback requests against validated target releases and migration notes (V33).
/// Rollback is strictly a separately approved signed package rather than an unvalidated uninstall.
/// </summary>
public static class SoftwareRollbackEvaluator
{
    public static SoftwareEligibilityDecision Evaluate(
        SoftwareProduct product,
        SoftwareRelease fromRelease,
        SoftwareRelease targetRollbackRelease,
        SoftwareReleaseMetadata? targetMetadata,
        bool isTargetSigned,
        string? migrationNotes)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(fromRelease);
        ArgumentNullException.ThrowIfNull(targetRollbackRelease);

        if (targetRollbackRelease.ProductId != product.ProductId ||
            fromRelease.ProductId != product.ProductId)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "rollback_product_mismatch",
                "Rollback source and target releases must belong to the same product.");
        }

        if (targetRollbackRelease.ReleaseId == fromRelease.ReleaseId)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "rollback_same_release",
                "Rollback target release cannot be identical to the source release.");
        }

        if (targetRollbackRelease.ApprovalState != ReleaseApprovalState.Approved)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "rollback_target_not_approved",
                $"Rollback target release {targetRollbackRelease.VersionRaw} is '{targetRollbackRelease.ApprovalState}' and cannot be deployed.");
        }

        if (targetMetadata?.IsProhibited == true)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "rollback_target_prohibited",
                $"Rollback target release {targetRollbackRelease.VersionRaw} is prohibited.");
        }

        if (!isTargetSigned)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "rollback_target_unsigned",
                $"Rollback target release {targetRollbackRelease.VersionRaw} does not have a valid signed manifest.");
        }

        if (targetMetadata?.RebootAllowed == true)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "forced_reboot_prohibited",
                "Rollback package cannot require forced reboot.");
        }

        var comparison = SoftwareVersionComparer.Compare(
            targetRollbackRelease.VersionRaw,
            fromRelease.VersionRaw,
            product.VersionScheme);

        if (comparison != VersionComparisonOutcome.Older)
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                "rollback_target_not_older",
                $"Rollback target version '{targetRollbackRelease.VersionRaw}' must be strictly older than '{fromRelease.VersionRaw}'.");
        }

        var (notesValid, sanitizedNotes, reasonCode) = ReleaseNotesSanitizer.Sanitize(migrationNotes);
        if (!notesValid || string.IsNullOrWhiteSpace(sanitizedNotes))
        {
            return new SoftwareEligibilityDecision(
                false,
                false,
                string.IsNullOrWhiteSpace(sanitizedNotes) ? "rollback_migration_notes_required" : reasonCode,
                "Validated data/configuration migration limitations must be recorded before authorizing rollback.");
        }

        return new SoftwareEligibilityDecision(
            true,
            false,
            "rollback_authorized",
            $"Rollback from {fromRelease.VersionRaw} to approved release {targetRollbackRelease.VersionRaw} validated.");
    }
}
