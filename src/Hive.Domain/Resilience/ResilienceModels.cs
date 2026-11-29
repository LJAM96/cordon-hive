using System.Text;
using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Resilience;

public sealed record OfflineQueueQuotaPolicy(
    int MaxTotalItems = 1000,
    long MaxTotalBytes = 16L * 1024L * 1024L,
    long CriticalReservedBytes = 4L * 1024L * 1024L,
    TimeSpan? MaxRoutineAge = null,
    TimeSpan? MaxCriticalAge = null,
    int MaxPayloadBytes = ProtocolConstants.MaxIpcMessageBytes)
{
    public TimeSpan EffectiveMaxRoutineAge => MaxRoutineAge ?? TimeSpan.FromHours(24);

    public TimeSpan EffectiveMaxCriticalAge => MaxCriticalAge ?? TimeSpan.FromDays(7);

    public (bool Valid, string? Error) Validate()
    {
        if (MaxTotalItems <= 0)
        {
            return (false, "MaxTotalItems must be positive.");
        }

        if (MaxTotalBytes <= 0)
        {
            return (false, "MaxTotalBytes must be positive.");
        }

        if (CriticalReservedBytes < 0 || CriticalReservedBytes > MaxTotalBytes)
        {
            return (false, "CriticalReservedBytes must be between 0 and MaxTotalBytes.");
        }

        if (MaxPayloadBytes <= 0 || MaxPayloadBytes > MaxTotalBytes)
        {
            return (false, "MaxPayloadBytes must be positive and within MaxTotalBytes.");
        }

        if (EffectiveMaxRoutineAge <= TimeSpan.Zero || EffectiveMaxCriticalAge <= TimeSpan.Zero)
        {
            return (false, "Retention durations must be positive.");
        }

        return (true, null);
    }
}

public sealed record PrivilegedWorkEligibilityResult(
    bool Allowed,
    string ReasonCode,
    string Message);

/// <summary>
/// Fails closed whenever local critical queue persistence is degraded, central authority
/// is unreachable/stale, or local workload protection state is stale/unknown (FR27, V38).
/// </summary>
public static class QueueHealthEvaluator
{
    public static PrivilegedWorkEligibilityResult EvaluatePrivilegedWorkEligibility(
        LocalQueueHealthDto queueHealth,
        bool isServerAuthorityAvailable,
        bool isProtectionStateFresh)
    {
        ArgumentNullException.ThrowIfNull(queueHealth);

        if (queueHealth.CriticalPersistenceDegraded)
        {
            return new PrivilegedWorkEligibilityResult(
                false,
                "critical_persistence_degraded",
                string.IsNullOrWhiteSpace(queueHealth.DegradedReason)
                    ? "Local critical queue persistence is degraded; new privileged work is blocked fail-closed."
                    : queueHealth.DegradedReason);
        }

        if (!isServerAuthorityAvailable)
        {
            return new PrivilegedWorkEligibilityResult(
                false,
                "central_authority_unavailable",
                "Central Hive server authority is unavailable; new privileged work is blocked fail-closed.");
        }

        if (!isProtectionStateFresh)
        {
            return new PrivilegedWorkEligibilityResult(
                false,
                "protection_state_stale",
                "Workstation protection state is stale or unknown; new privileged work is blocked fail-closed.");
        }

        return new PrivilegedWorkEligibilityResult(
            true,
            "privileged_work_eligible",
            "Central authority, protection freshness, and critical persistence are healthy.");
    }
}

/// <summary>
/// Ensures API or PostgreSQL outages never infer that offline workstations are powered off,
/// healthy, or compliant (RESILIENCE_AND_PEER_ASSIST.md / V38).
/// </summary>
public static class DeviceOutageStatusEvaluator
{
    public static (string DisplayStatus, string Explanation) EvaluateDisplayState(
        bool isCentralDatabaseOrApiAvailable,
        bool isHeartbeatFresh)
    {
        if (!isCentralDatabaseOrApiAvailable)
        {
            return (
                "Unknown",
                "Central authority unavailable — device state is stale, never inferred as powered off, healthy, or compliant.");
        }

        if (!isHeartbeatFresh)
        {
            return (
                "Stale",
                "Last central heartbeat exceeded freshness window — connectivity is stale, not proven powered off or compliant.");
        }

        return (
            "Online",
            "Fresh central heartbeat verified.");
    }
}

public sealed record ResilientEventValidationResult(
    bool Valid,
    string ReasonCode,
    string Message);

/// <summary>
/// Validates durable offline-queued event envelopes and blocks secrets, raw Security logs,
/// and case/evidence file paths from entering local or central queues (FR27, V38).
/// </summary>
public static partial class ResilientEventValidator
{
    public static readonly IReadOnlySet<string> AllowedItemTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "telemetry_batch",
        "inventory_snapshot",
        "health_event",
        "deployment_event",
        "component_update_event",
        "protection_state",
        "queue_gap_marker",
        "heartbeat_summary"
    };

    [GeneratedRegex(@"\b\d{6}-\d{6}-\d{6}-\d{6}-\d{6}-\d{6}-\d{6}-\d{6}\b", RegexOptions.Compiled)]
    private static partial Regex BitLockerRecoveryKeyRegex();

    [GeneratedRegex(@"""(?:password|plaintextPassword|escrowPassword|secretKey|privateKeyPem)""\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SensitiveJsonFieldRegex();

    public static ResilientEventValidationResult Validate(
        ResilientEventEnvelopeDto? envelope,
        Guid authenticatedDeviceId,
        int maxPayloadBytes = ProtocolConstants.MaxIpcMessageBytes)
    {
        if (envelope is null)
        {
            return new ResilientEventValidationResult(false, "envelope_null", "Event envelope is required.");
        }

        if (envelope.EventId == Guid.Empty)
        {
            return new ResilientEventValidationResult(false, "event_id_empty", "EventId must be a non-empty UUID.");
        }

        if (envelope.DeviceId != authenticatedDeviceId)
        {
            return new ResilientEventValidationResult(false, "device_identity_mismatch", "Event DeviceId does not match authenticated mTLS device.");
        }

        if (envelope.BootId == Guid.Empty)
        {
            return new ResilientEventValidationResult(false, "boot_id_empty", "BootId must be a non-empty UUID.");
        }

        if (envelope.SequenceNumber <= 0)
        {
            return new ResilientEventValidationResult(false, "sequence_invalid", "SequenceNumber must be positive.");
        }

        if (envelope.SchemaVersion < 1)
        {
            return new ResilientEventValidationResult(false, "schema_version_invalid", "SchemaVersion must be >= 1.");
        }

        if (string.IsNullOrWhiteSpace(envelope.ItemType) || !AllowedItemTypes.Contains(envelope.ItemType.Trim()))
        {
            return new ResilientEventValidationResult(false, "item_type_not_allowed", $"ItemType '{envelope.ItemType}' is not allowlisted.");
        }

        if (string.IsNullOrWhiteSpace(envelope.Source) || envelope.Source.Trim().Length > 128)
        {
            return new ResilientEventValidationResult(false, "source_invalid", "Source must be between 1 and 128 characters.");
        }

        if (string.IsNullOrWhiteSpace(envelope.PayloadJson))
        {
            return new ResilientEventValidationResult(false, "payload_empty", "PayloadJson must not be empty.");
        }

        var byteLength = Encoding.UTF8.GetByteCount(envelope.PayloadJson);
        if (byteLength > maxPayloadBytes)
        {
            return new ResilientEventValidationResult(false, "payload_too_large", $"PayloadJson exceeds max size of {maxPayloadBytes} bytes.");
        }

        var payload = envelope.PayloadJson;
        if (BitLockerRecoveryKeyRegex().IsMatch(payload))
        {
            return new ResilientEventValidationResult(false, "forbidden_recovery_key", "Payload appears to contain a BitLocker recovery key.");
        }

        if (SensitiveJsonFieldRegex().IsMatch(payload) ||
            payload.Contains("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return new ResilientEventValidationResult(false, "forbidden_credential_data", "Payload appears to contain credential or bearer token material.");
        }

        if (payload.Contains("\"security_log\"", StringComparison.OrdinalIgnoreCase) ||
            payload.Contains("Security.evtx", StringComparison.OrdinalIgnoreCase))
        {
            return new ResilientEventValidationResult(false, "forbidden_security_log", "Raw Windows Security event log data is forbidden.");
        }

        if (payload.Contains("\\Evidence\\", StringComparison.OrdinalIgnoreCase) ||
            payload.Contains("/Evidence/", StringComparison.OrdinalIgnoreCase) ||
            payload.Contains(".e01", StringComparison.OrdinalIgnoreCase) ||
            payload.Contains(".aff4", StringComparison.OrdinalIgnoreCase))
        {
            return new ResilientEventValidationResult(false, "forbidden_evidence_path", "Case or evidence file paths are forbidden.");
        }

        return new ResilientEventValidationResult(true, "valid", "Event envelope is valid.");
    }
}

public sealed record UserIntentEvaluationResult(
    bool Eligible,
    UserIntentConflictDto? Conflict);

/// <summary>
/// Re-evaluates queued offline user intents upon reconnect: checks active user status,
/// current permissions, and resource version concurrency without silent last-writer-wins (V38).
/// </summary>
public static class UserIntentReconciler
{
    public static UserIntentEvaluationResult Evaluate(
        UserIntentSubmissionDto intent,
        string authenticatedUserSid,
        bool userIsActive,
        bool hasCurrentPermission,
        long? currentResourceVersion)
    {
        ArgumentNullException.ThrowIfNull(intent);

        if (!userIsActive)
        {
            return new UserIntentEvaluationResult(
                false,
                new UserIntentConflictDto(
                    intent.IntentId,
                    intent.ResourceType,
                    intent.ResourceId,
                    intent.ExpectedVersion,
                    currentResourceVersion ?? 0,
                    "user_inactive",
                    "User account is no longer active; queued intent cannot be submitted.",
                    RequiresUserReview: false));
        }

        if (string.IsNullOrWhiteSpace(intent.UserSid) ||
            !string.Equals(intent.UserSid.Trim(), authenticatedUserSid, StringComparison.OrdinalIgnoreCase))
        {
            return new UserIntentEvaluationResult(
                false,
                new UserIntentConflictDto(
                    intent.IntentId,
                    intent.ResourceType,
                    intent.ResourceId,
                    intent.ExpectedVersion,
                    currentResourceVersion ?? 0,
                    "user_subject_mismatch",
                    "Queued intent belongs to a different user identity.",
                    RequiresUserReview: false));
        }

        if (!hasCurrentPermission)
        {
            return new UserIntentEvaluationResult(
                false,
                new UserIntentConflictDto(
                    intent.IntentId,
                    intent.ResourceType,
                    intent.ResourceId,
                    intent.ExpectedVersion,
                    currentResourceVersion ?? 0,
                    "permission_revoked",
                    "Current permissions no longer authorize this queued intent.",
                    RequiresUserReview: false));
        }

        if (currentResourceVersion is null)
        {
            return new UserIntentEvaluationResult(
                false,
                new UserIntentConflictDto(
                    intent.IntentId,
                    intent.ResourceType,
                    intent.ResourceId,
                    intent.ExpectedVersion,
                    0,
                    "resource_not_found",
                    "Target resource no longer exists.",
                    RequiresUserReview: true));
        }

        if (currentResourceVersion.Value != intent.ExpectedVersion)
        {
            return new UserIntentEvaluationResult(
                false,
                new UserIntentConflictDto(
                    intent.IntentId,
                    intent.ResourceType,
                    intent.ResourceId,
                    intent.ExpectedVersion,
                    currentResourceVersion.Value,
                    "version_conflict",
                    $"Resource changed from version {intent.ExpectedVersion} to {currentResourceVersion.Value} while offline; explicit user review is required.",
                    RequiresUserReview: true));
        }

        return new UserIntentEvaluationResult(true, null);
    }
}

/// <summary>
/// Sliding-window fleet and per-device reconnect throttle plus deterministic jittered
/// exponential backoff to prevent thundering-herd reconnect storms (V38, V39).
/// </summary>
public sealed class ReconnectStormController
{
    private readonly object _syncRoot = new();
    private readonly Queue<DateTimeOffset> _fleetWindow = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _deviceWindows = new();

    public ReconnectStormController(int maxPerMinuteFleet = 120, int maxPerMinutePerDevice = 6)
    {
        if (maxPerMinuteFleet <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPerMinuteFleet));
        }

        if (maxPerMinutePerDevice <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPerMinutePerDevice));
        }

        MaxPerMinuteFleet = maxPerMinuteFleet;
        MaxPerMinutePerDevice = maxPerMinutePerDevice;
    }

    public int MaxPerMinuteFleet { get; }

    public int MaxPerMinutePerDevice { get; }

    public bool TryAcquire(
        Guid deviceId,
        DateTimeOffset nowUtc,
        out int retryAfterSeconds,
        out int currentFleetWindowCount)
    {
        var cutoff = nowUtc.AddMinutes(-1);

        lock (_syncRoot)
        {
            PruneQueue(_fleetWindow, cutoff);

            if (!_deviceWindows.TryGetValue(deviceId, out var deviceQueue))
            {
                deviceQueue = new Queue<DateTimeOffset>();
                _deviceWindows[deviceId] = deviceQueue;
            }
            else
            {
                PruneQueue(deviceQueue, cutoff);
            }

            if (deviceQueue.Count >= MaxPerMinutePerDevice)
            {
                var oldest = deviceQueue.Peek();
                retryAfterSeconds = Math.Clamp((int)Math.Ceiling((oldest.AddMinutes(1) - nowUtc).TotalSeconds), 1, 60);
                currentFleetWindowCount = _fleetWindow.Count;
                return false;
            }

            if (_fleetWindow.Count >= MaxPerMinuteFleet)
            {
                var oldest = _fleetWindow.Peek();
                retryAfterSeconds = Math.Clamp((int)Math.Ceiling((oldest.AddMinutes(1) - nowUtc).TotalSeconds), 1, 60);
                currentFleetWindowCount = _fleetWindow.Count;
                return false;
            }

            _fleetWindow.Enqueue(nowUtc);
            deviceQueue.Enqueue(nowUtc);
            retryAfterSeconds = 0;
            currentFleetWindowCount = _fleetWindow.Count;
            return true;
        }
    }

    public int GetCurrentFleetWindowCount(DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc.AddMinutes(-1);
        lock (_syncRoot)
        {
            PruneQueue(_fleetWindow, cutoff);
            return _fleetWindow.Count;
        }
    }

    public static TimeSpan ComputeJitteredBackoff(
        int attempt,
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        double jitterFraction = 0.25,
        int? seed = null)
    {
        var clampedAttempt = Math.Clamp(attempt, 1, 16);
        var clampedJitter = Math.Clamp(jitterFraction, 0.0, 0.5);
        var expSeconds = baseDelay.TotalSeconds * Math.Pow(2, clampedAttempt - 1);
        var cappedSeconds = Math.Min(expSeconds, maxDelay.TotalSeconds);

        var random = seed.HasValue ? new Random(seed.Value) : Random.Shared;
        var offset = (random.NextDouble() * 2.0 - 1.0) * clampedJitter;
        var finalSeconds = Math.Max(1.0, cappedSeconds * (1.0 + offset));
        return TimeSpan.FromSeconds(finalSeconds);
    }

    private static void PruneQueue(Queue<DateTimeOffset> queue, DateTimeOffset cutoff)
    {
        while (queue.Count > 0 && queue.Peek() <= cutoff)
        {
            queue.Dequeue();
        }
    }
}

public static class CapacityProjectionCalculator
{
    public static double EstimateDailyLogicalSamples(int deviceCount, int sampleIntervalSeconds = 10)
    {
        if (deviceCount <= 0 || sampleIntervalSeconds <= 0)
        {
            return 0;
        }

        return deviceCount * (86400.0 / sampleIntervalSeconds);
    }
}
