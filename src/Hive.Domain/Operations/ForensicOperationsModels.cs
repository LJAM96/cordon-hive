using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Operations;

public enum ForensicOperationType
{
    Imaging,
    Extraction,
    Processing,
    Indexing,
    Classification,
    OtherApproved
}

public enum ForensicOperationConfidence
{
    Detected,
    Inferred,
    Confirmed
}

public enum ForensicOperationStatus
{
    Detected,
    Inferred,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled,
    Unknown
}

public sealed record AdapterCapabilityRecord(
    Guid AdapterId,
    string ProductName,
    string ProductVersion,
    string AdapterSource,
    string SchemaVersion,
    bool SupportsConfirmedStatus,
    bool SupportsProgress,
    bool SupportsEta,
    int PollingBudgetSeconds,
    bool IsApproved,
    DateTimeOffset UpdatedAtUtc);

public sealed record ForensicOperationRecord(
    Guid OperationId,
    Guid DeviceId,
    string SiteId,
    string AdapterSource,
    string ProductName,
    string ProductVersion,
    ForensicOperationType OperationType,
    ForensicOperationStatus Status,
    ForensicOperationConfidence Confidence,
    long LastSequence,
    double? ProgressPercent,
    int? EtaSeconds,
    string? EtaMethodology,
    string? PhaseName,
    string? SafeErrorCategory,
    Guid? ProtectionLeaseId,
    bool ProtectionLockActive,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastUpdatedAtUtc,
    DateTimeOffset LastProgressChangedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record OperationEventDecision(
    bool Accepted,
    bool IsDuplicate,
    string ReasonCode,
    string Message,
    double? EffectiveProgressPercent,
    int? EffectiveEtaSeconds,
    bool ShouldHoldProtectionLock);

/// <summary>
/// Sanitizes forensic operation telemetry fields to ensure zero raw case IDs, exhibit numbers,
/// file paths, command lines, or credentials ever cross into Hive telemetry (FR26, V35).
/// </summary>
public static partial class ForensicOperationSanitizer
{
    [GeneratedRegex(@"([a-zA-Z]:\\|\\\\|/\w+/|\b(exhibit|case[\s_-]?ref|case[\s_-]?id|evidence|password|secret|token|cmd\.exe|powershell\.exe|\.dd\b|\.e01\b|\.ufdr\b))", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SensitiveContentRegex();

    public static (bool IsSafe, string? Normalized, string ReasonCode) ValidateSafeToken(
        string? raw,
        int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (true, null, "empty_ok");
        }

        var trimmed = raw.Trim();
        if (SensitiveContentRegex().IsMatch(trimmed))
        {
            return (false, null, "sensitive_case_field_rejected");
        }

        return (true, trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength], "safe_token");
    }
}

/// <summary>
/// Evaluates forensic operation adapter capabilities, sequence dedupe, source isolation,
/// progress/ETA credibility, staleness/stalls, and fail-closed protection locks (FR26, V35).
/// </summary>
public static class ForensicOperationPolicyEvaluator
{
    public static readonly TimeSpan DefaultStaleTimeout = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(10);

    public static bool IsTerminal(ForensicOperationStatus status) =>
        status is ForensicOperationStatus.Completed or ForensicOperationStatus.Failed or ForensicOperationStatus.Cancelled;

    public static OperationEventDecision EvaluateIncomingEvent(
        ForensicOperationRecord? existing,
        AdapterCapabilityRecord? adapter,
        ForensicOperationEventRequest evt,
        ForensicOperationStatus parsedStatus,
        ForensicOperationConfidence parsedConfidence)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (evt.Sequence <= 0)
        {
            return new OperationEventDecision(false, false, "invalid_sequence", "Event Sequence must be positive.", null, null, false);
        }

        if (existing is not null)
        {
            if (!string.Equals(existing.AdapterSource, evt.AdapterSource.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new OperationEventDecision(false, false, "source_mismatch", "One adapter source cannot mutate or complete another source's operation.", null, null, existing.ProtectionLockActive);
            }

            if (evt.Sequence <= existing.LastSequence)
            {
                return new OperationEventDecision(false, true, "duplicate_or_stale_sequence", $"Sequence {evt.Sequence} already processed (last {existing.LastSequence}).", existing.ProgressPercent, existing.EtaSeconds, existing.ProtectionLockActive);
            }

            if (IsTerminal(existing.Status) && !evt.IsCorrectionEvent)
            {
                return new OperationEventDecision(false, false, "terminal_state_immutable", $"Operation already in terminal state '{existing.Status}' and requires explicit correction flag.", existing.ProgressPercent, existing.EtaSeconds, existing.ProtectionLockActive);
            }
        }

        var isApprovedAdapter = adapter is { IsApproved: true };
        if (parsedConfidence == ForensicOperationConfidence.Confirmed &&
            (!isApprovedAdapter || !adapter!.SupportsConfirmedStatus))
        {
            var reasonTarget = adapter is null
                ? $"{evt.ProductName.Trim()} ({evt.AdapterSource.Trim()})"
                : adapter.AdapterSource;
            return new OperationEventDecision(
                false,
                false,
                "adapter_lacks_confirmed_capability",
                $"Adapter '{reasonTarget}' is not approved for Confirmed state assertions.",
                null,
                null,
                existing?.ProtectionLockActive ?? false);
        }

        if (parsedStatus is ForensicOperationStatus.Detected or ForensicOperationStatus.Inferred &&
            parsedConfidence == ForensicOperationConfidence.Confirmed)
        {
            return new OperationEventDecision(
                false,
                false,
                "invalid_confidence_for_status",
                "Process presence or inferred resource load cannot assert Confirmed status.",
                null,
                null,
                existing?.ProtectionLockActive ?? false);
        }

        // Progress & ETA only admitted when an approved adapter supports progress/ETA.
        double? effectiveProgress = null;
        if (evt.ProgressPercent.HasValue)
        {
            var canReportProgress = isApprovedAdapter && adapter!.SupportsProgress;
            if (canReportProgress && !double.IsNaN(evt.ProgressPercent.Value) && !double.IsInfinity(evt.ProgressPercent.Value))
            {
                effectiveProgress = Math.Clamp(evt.ProgressPercent.Value, 0.0, 100.0);
            }
        }

        int? effectiveEta = null;
        var phaseChanged = existing is not null &&
                           !string.Equals(existing.PhaseName ?? string.Empty, evt.PhaseName?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        if (!phaseChanged && evt.EtaSeconds.HasValue && evt.EtaSeconds.Value >= 0 && isApprovedAdapter && adapter!.SupportsEta)
        {
            effectiveEta = evt.EtaSeconds.Value;
        }

        var confirmedTerminalByOwningSource = parsedConfidence == ForensicOperationConfidence.Confirmed && IsTerminal(parsedStatus);
        var incomingRequestsLock = parsedConfidence == ForensicOperationConfidence.Confirmed
            ? !IsTerminal(parsedStatus)
            : parsedStatus is ForensicOperationStatus.Detected or ForensicOperationStatus.Inferred or ForensicOperationStatus.Running or ForensicOperationStatus.Paused;

        var holdLock = existing is not null
            ? (existing.ProtectionLockActive
                ? ShouldRetainProtectionLock(existing, explicitAuthorizedManualRelease: false, confirmedTerminalByOwningSource)
                : incomingRequestsLock)
            : incomingRequestsLock;

        return new OperationEventDecision(true, false, "event_accepted", "Operation event validated.", effectiveProgress, effectiveEta, holdLock);
    }

    public static (ForensicOperationStatus EffectiveStatus, bool IsStale, bool IsStalled, string Note) EvaluateLiveState(
        ForensicOperationRecord record,
        AdapterCapabilityRecord? adapter,
        DateTimeOffset nowUtc,
        TimeSpan? staleTimeout = null,
        TimeSpan? stallTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (IsTerminal(record.Status))
        {
            return (record.Status, false, false, $"Terminal ({record.Status}) at {record.CompletedAtUtc ?? record.LastUpdatedAtUtc:u}");
        }

        var staleSpan = staleTimeout ?? DefaultStaleTimeout;
        var stallSpan = stallTimeout ?? DefaultStallTimeout;

        if (nowUtc - record.LastUpdatedAtUtc > staleSpan)
        {
            return (ForensicOperationStatus.Unknown, true, false, $"Telemetry stale since {record.LastUpdatedAtUtc:u}; retaining protection lock fail-closed.");
        }

        var supportsApprovedProgress = adapter is { IsApproved: true, SupportsProgress: true };
        var isStalled = false;
        if (record.Status == ForensicOperationStatus.Running &&
            supportsApprovedProgress &&
            nowUtc - record.LastProgressChangedAtUtc > stallSpan)
        {
            isStalled = true;
        }

        var note = record.Status == ForensicOperationStatus.Paused
            ? "Paused by workstation/operator; stall alert suppressed."
            : isStalled
                ? $"Progress unchanged since {record.LastProgressChangedAtUtc:u}; possible stall."
                : supportsApprovedProgress
                    ? "Active monitored operation."
                    : "Status progress unavailable (presence/inferred or non-progress adapter).";

        return (record.Status, false, isStalled, note);
    }

    /// <summary>
    /// Fail-closed lock retention: ETA expiry, absent heartbeats, idle app, or server restart
    /// MUST NEVER automatically release an active forensic protection lock (V35).
    /// </summary>
    public static bool ShouldRetainProtectionLock(
        ForensicOperationRecord record,
        bool explicitAuthorizedManualRelease,
        bool confirmedTerminalByOwningSource)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (explicitAuthorizedManualRelease || confirmedTerminalByOwningSource)
        {
            return false;
        }

        return record.ProtectionLockActive || !IsTerminal(record.Status);
    }
}
