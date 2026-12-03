using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Fleet;

public enum OsPolicyState
{
    Draft,
    Active,
    Retired
}

public enum WindowsOsComplianceStatus
{
    Compliant,
    Outdated,
    AheadUnapproved,
    Exempt,
    Unknown,
    NotApplicable,
    PolicyConflict,
    UnsupportedEdition
}

/// <summary>
/// The lab's accepted Windows release, used whenever no explicit OS policy applies to a workstation.
/// Editions are registry <c>EditionID</c> values as the agent reports them.
/// </summary>
public sealed record WindowsBaseline(
    string Name,
    IReadOnlyList<string> AcceptedEditions,
    int BuildNumber)
{
    /// <summary>Windows 11 Pro for Workstations / Windows 11 Pro, version 25H2 (build 26200).</summary>
    public static WindowsBaseline Lab { get; } = new(
        "Windows 11 25H2",
        ["ProfessionalWorkstation", "Professional"],
        26200);

    /// <summary>The baseline in force; the server sets it from configuration at start-up.</summary>
    public static WindowsBaseline? Current { get; set; } = Lab;

    public static string FriendlyEdition(string? editionId) => editionId?.Trim() switch
    {
        "ProfessionalWorkstation" => "Windows 11 Pro for Workstations",
        "Professional" => "Windows 11 Pro",
        "Enterprise" => "Windows 11 Enterprise",
        "Education" => "Windows 11 Education",
        "Core" => "Windows 11 Home",
        null or "" => "Unknown edition",
        var other => other
    };
}

public sealed record HardwareObservationRecord(
    Guid DeviceId,
    HardwareObservationRequest Observation,
    DateTimeOffset ReceivedAtUtc);

public sealed record OsObservationRecord(
    Guid DeviceId,
    OsObservationRequest Observation,
    DateTimeOffset ReceivedAtUtc);

public sealed record OsPolicy(
    Guid PolicyId,
    string Name,
    string ScopeSiteId,
    string? TargetEdition,
    string? TargetArchitecture,
    int MinBuildNumber,
    int MinUbr,
    int? MaxBuildNumber,
    int? MaxUbr,
    IReadOnlyList<string> RequiredKbs,
    OsPolicyState State,
    int Revision,
    DateTimeOffset EffectiveFromUtc,
    DateTimeOffset? EffectiveUntilUtc,
    string CreatedBySid,
    DateTimeOffset CreatedAtUtc);

public sealed record OsPolicyException(
    Guid ExceptionId,
    Guid DeviceId,
    Guid PolicyId,
    string Reason,
    string ApprovedBySid,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record WindowsOsEvaluationResult(
    WindowsOsComplianceStatus Status,
    string Reason,
    Guid? MatchedPolicyId,
    Guid? ActiveExceptionId);

public sealed record HealthEventRecord(
    Guid EventRecordId,
    Guid DeviceId,
    string Fingerprint,
    string Channel,
    string Provider,
    int EventId,
    string Level,
    string Category,
    string SanitisedReason,
    long RecordId,
    long ChannelGeneration,
    DateTimeOffset OccurredAtUtc,
    int OccurrenceCount);

public sealed record HealthRule(
    Guid RuleId,
    string Channel,
    string Provider,
    int EventId,
    string Category,
    string Severity,
    int WindowMinutes,
    int ThresholdCount,
    bool IsEnabled);

public sealed record HealthEvaluationSummary(
    string OverallHealthStatus,
    IReadOnlyList<string> ActiveWarnings);

/// <summary>
/// Detects durable hardware configuration changes between consecutive observations (FR15, V25).
/// </summary>
public static class HardwareChangeDetector
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static IReadOnlyList<HardwareChangeDto> Diff(
        Guid deviceId,
        HardwareObservationRequest? previous,
        HardwareObservationRequest current,
        DateTimeOffset detectedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(current);

        var changes = new List<HardwareChangeDto>();
        if (previous is null)
        {
            changes.Add(new HardwareChangeDto(
                Guid.NewGuid(),
                deviceId,
                "SystemBaseline",
                "initial",
                "BaselineRecorded",
                null,
                JsonSerializer.Serialize(new
                {
                    cpu = current.Cpu?.Name,
                    memoryBytes = current.Memory?.TotalBytes,
                    gpuCount = current.Gpus.Count,
                    diskCount = current.ManagedDisks.Count,
                    nicCount = current.NetworkAdapters.Count
                }, SerializerOptions),
                current.Confidence,
                detectedAtUtc));
            return changes;
        }

        CompareSingleton(
            deviceId,
            "Cpu",
            "primary",
            previous.Cpu is null ? null : JsonSerializer.Serialize(new { previous.Cpu.Name, previous.Cpu.LogicalCores, previous.Cpu.PhysicalCores, previous.Cpu.MaxClockMhz }, SerializerOptions),
            current.Cpu is null ? null : JsonSerializer.Serialize(new { current.Cpu.Name, current.Cpu.LogicalCores, current.Cpu.PhysicalCores, current.Cpu.MaxClockMhz }, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        CompareSingleton(
            deviceId,
            "Memory",
            "physical",
            previous.Memory is null ? null : JsonSerializer.Serialize(new { previous.Memory.TotalBytes, previous.Memory.ConfiguredSpeedMhz, previous.Memory.SlotCount }, SerializerOptions),
            current.Memory is null ? null : JsonSerializer.Serialize(new { current.Memory.TotalBytes, current.Memory.ConfiguredSpeedMhz, current.Memory.SlotCount }, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        CompareSingleton(
            deviceId,
            "SystemBoard",
            "board",
            previous.SystemBoard is null ? null : JsonSerializer.Serialize(previous.SystemBoard, SerializerOptions),
            current.SystemBoard is null ? null : JsonSerializer.Serialize(current.SystemBoard, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        CompareKeyed(
            deviceId,
            "Gpu",
            previous.Gpus,
            current.Gpus,
            static g => $"{g.Name}|{g.DedicatedVramBytes}",
            static g => JsonSerializer.Serialize(new { g.Name, g.DriverVersion, g.DedicatedVramBytes }, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        CompareKeyed(
            deviceId,
            "ManagedDisk",
            previous.ManagedDisks,
            current.ManagedDisks,
            static d => d.DiskKey,
            static d => JsonSerializer.Serialize(new { d.DiskKey, d.Model, d.FirmwareVersion, d.SerialNumber, d.CapacityBytes, d.HealthStatus }, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        CompareKeyed(
            deviceId,
            "NetworkAdapter",
            previous.NetworkAdapters,
            current.NetworkAdapters,
            static n => n.AdapterKey,
            static n => JsonSerializer.Serialize(new { n.AdapterKey, n.Description, n.MacAddress }, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        CompareKeyed(
            deviceId,
            "Display",
            previous.Displays,
            current.Displays,
            static d => d.DisplayKey,
            static d => JsonSerializer.Serialize(d, SerializerOptions),
            current.Confidence,
            detectedAtUtc,
            changes);

        return changes;
    }

    private static void CompareSingleton(
        Guid deviceId,
        string category,
        string key,
        string? prevJson,
        string? currJson,
        string confidence,
        DateTimeOffset detectedAtUtc,
        List<HardwareChangeDto> changes)
    {
        if (string.Equals(prevJson, currJson, StringComparison.Ordinal))
        {
            return;
        }

        var changeType = prevJson is null ? "Added" : currJson is null ? "Removed" : "Updated";
        changes.Add(new HardwareChangeDto(
            Guid.NewGuid(),
            deviceId,
            category,
            key,
            changeType,
            prevJson,
            currJson,
            confidence,
            detectedAtUtc));
    }

    private static void CompareKeyed<T>(
        Guid deviceId,
        string category,
        IReadOnlyList<T> previous,
        IReadOnlyList<T> current,
        Func<T, string> keySelector,
        Func<T, string> serializer,
        string confidence,
        DateTimeOffset detectedAtUtc,
        List<HardwareChangeDto> changes)
    {
        var prevMap = previous
            .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => serializer(g.First()), StringComparer.OrdinalIgnoreCase);

        var currMap = current
            .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => serializer(g.First()), StringComparer.OrdinalIgnoreCase);

        foreach (var (key, currJson) in currMap)
        {
            if (!prevMap.TryGetValue(key, out var prevJson))
            {
                changes.Add(new HardwareChangeDto(
                    Guid.NewGuid(), deviceId, category, key, "Added", null, currJson, confidence, detectedAtUtc));
            }
            else if (!string.Equals(prevJson, currJson, StringComparison.Ordinal))
            {
                changes.Add(new HardwareChangeDto(
                    Guid.NewGuid(), deviceId, category, key, "Updated", prevJson, currJson, confidence, detectedAtUtc));
            }
        }

        foreach (var (key, prevJson) in prevMap)
        {
            if (!currMap.ContainsKey(key))
            {
                changes.Add(new HardwareChangeDto(
                    Guid.NewGuid(), deviceId, category, key, "Removed", prevJson, null, confidence, detectedAtUtc));
            }
        }
    }
}

/// <summary>
/// Evaluates Windows OS observations numerically against approved policies and time-bounded exceptions (FR16, V26).
/// </summary>
public static partial class WindowsOsPolicyEvaluator
{
    public static int CompareBuildAndUbr(int leftBuild, int leftUbr, int rightBuild, int rightUbr)
    {
        var buildCompare = leftBuild.CompareTo(rightBuild);
        return buildCompare != 0 ? buildCompare : leftUbr.CompareTo(rightUbr);
    }

    public static string SanitizeBitLockerStatus(string? rawStatus)
    {
        if (string.IsNullOrWhiteSpace(rawStatus) || RecoveryKeyPattern().IsMatch(rawStatus))
        {
            return "Unknown";
        }

        var trimmed = rawStatus.Trim();
        if (string.Equals(trimmed, "Protected", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "ProtectionOn", StringComparison.OrdinalIgnoreCase))
        {
            return "Protected";
        }

        if (string.Equals(trimmed, "Unprotected", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "ProtectionOff", StringComparison.OrdinalIgnoreCase))
        {
            return "Unprotected";
        }

        if (string.Equals(trimmed, "Encrypted", StringComparison.OrdinalIgnoreCase))
        {
            return "Encrypted";
        }

        return "Unknown";
    }

    public static WindowsOsEvaluationResult Evaluate(
        string deviceSiteId,
        OsObservationRequest? observation,
        IReadOnlyList<OsPolicy> policies,
        IReadOnlyList<OsPolicyException> exceptions,
        DateTimeOffset utcNow,
        WindowsBaseline? baseline = null)
    {
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(exceptions);

        if (observation is null ||
            observation.BuildNumber is null ||
            observation.Ubr is null ||
            observation.BuildNumber <= 0 ||
            observation.Ubr < 0 ||
            string.IsNullOrWhiteSpace(observation.Edition) ||
            string.IsNullOrWhiteSpace(observation.Architecture))
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.Unknown,
                "Windows edition, architecture, build, or UBR is missing or incomplete.",
                null,
                null);
        }

        var matchingPolicies = policies
            .Where(p => p.State == OsPolicyState.Active &&
                        p.EffectiveFromUtc <= utcNow &&
                        (p.EffectiveUntilUtc is null || p.EffectiveUntilUtc > utcNow) &&
                        (string.Equals(p.ScopeSiteId, "*", StringComparison.Ordinal) ||
                         string.Equals(p.ScopeSiteId, deviceSiteId, StringComparison.OrdinalIgnoreCase)) &&
                        (string.IsNullOrWhiteSpace(p.TargetEdition) ||
                         string.Equals(p.TargetEdition.Trim(), observation.Edition.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                        (string.IsNullOrWhiteSpace(p.TargetArchitecture) ||
                         string.Equals(p.TargetArchitecture.Trim(), observation.Architecture.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (matchingPolicies.Length == 0 && baseline is not null)
        {
            return EvaluateBaseline(baseline, observation);
        }

        if (matchingPolicies.Length == 0)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.NotApplicable,
                "No active Windows OS policy applies to this site/edition/architecture.",
                null,
                null);
        }

        if (matchingPolicies.Length > 1)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.PolicyConflict,
                $"Multiple active OS policies ({matchingPolicies.Length}) match this device cleanly; resolve scope precedence.",
                null,
                null);
        }

        var policy = matchingPolicies[0];

        var activeException = exceptions.FirstOrDefault(e =>
            e.PolicyId == policy.PolicyId &&
            e.ExpiresAtUtc > utcNow);
        if (activeException is not null)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.Exempt,
                $"Active OS exception approved until {activeException.ExpiresAtUtc:yyyy-MM-dd}.",
                policy.PolicyId,
                activeException.ExceptionId);
        }

        var build = observation.BuildNumber.Value;
        var ubr = observation.Ubr.Value;

        if (policy.MaxBuildNumber is int maxBuild)
        {
            var maxUbr = policy.MaxUbr ?? int.MaxValue;
            if (CompareBuildAndUbr(build, ubr, maxBuild, maxUbr) > 0)
            {
                return new WindowsOsEvaluationResult(
                    WindowsOsComplianceStatus.AheadUnapproved,
                    $"Observed Windows build {build}.{ubr} exceeds approved upper bound {maxBuild}.{maxUbr} and requires review.",
                    policy.PolicyId,
                    null);
            }
        }

        if (CompareBuildAndUbr(build, ubr, policy.MinBuildNumber, policy.MinUbr) < 0)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.Outdated,
                $"Observed Windows build {build}.{ubr} is below approved minimum {policy.MinBuildNumber}.{policy.MinUbr}.",
                policy.PolicyId,
                null);
        }

        var observedKbSet = observation.ObservedKbs
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(static k => k.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missingKbs = policy.RequiredKbs
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(static k => k.Trim())
            .Where(k => !observedKbSet.Contains(k))
            .ToArray();

        if (missingKbs.Length > 0)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.Outdated,
                $"Missing required approved updates: {string.Join(", ", missingKbs)}.",
                policy.PolicyId,
                null);
        }

        return new WindowsOsEvaluationResult(
            WindowsOsComplianceStatus.Compliant,
            $"Windows build {build}.{ubr} matches active policy '{policy.Name}'.",
            policy.PolicyId,
            null);
    }

    private static WindowsOsEvaluationResult EvaluateBaseline(WindowsBaseline baseline, OsObservationRequest observation)
    {
        var edition = observation.Edition!.Trim();
        var build = observation.BuildNumber!.Value;
        var accepted = string.Join(" or ", baseline.AcceptedEditions.Select(WindowsBaseline.FriendlyEdition));

        if (!baseline.AcceptedEditions.Any(e => string.Equals(e.Trim(), edition, StringComparison.OrdinalIgnoreCase)))
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.UnsupportedEdition,
                $"{WindowsBaseline.FriendlyEdition(edition)} is not an accepted edition (accepted: {accepted}).",
                null,
                null);
        }

        if (build < baseline.BuildNumber)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.Outdated,
                $"Build {build} is older than the accepted release, {baseline.Name} (build {baseline.BuildNumber}).",
                null,
                null);
        }

        if (build > baseline.BuildNumber)
        {
            return new WindowsOsEvaluationResult(
                WindowsOsComplianceStatus.AheadUnapproved,
                $"Build {build} is newer than the accepted release, {baseline.Name} (build {baseline.BuildNumber}), and needs approval.",
                null,
                null);
        }

        return new WindowsOsEvaluationResult(
            WindowsOsComplianceStatus.Compliant,
            $"{WindowsBaseline.FriendlyEdition(edition)}, {baseline.Name} (build {build}.{observation.Ubr}) is the accepted release.",
            null,
            null);
    }

    [GeneratedRegex(@"\b\d{6}(?:-\d{6}){7}\b", RegexOptions.CultureInvariant)]
    private static partial Regex RecoveryKeyPattern();
}

/// <summary>
/// Allowlist, fingerprint computation, path/user redaction, and threshold evaluation for Event Log health (FR17, V27).
/// </summary>
public static partial class EventHealthSanitizer
{
    public const int MaxSanitizedReasonLength = 256;

    private static readonly HashSet<string> DefaultAllowedProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHEA-Logger",
        "Microsoft-Windows-WHEA-Logger",
        "disk",
        "stornvme",
        "Ntfs",
        "Microsoft-Windows-Ntfs",
        "Microsoft-Windows-Kernel-Power",
        "BugCheck",
        "Microsoft-Windows-WindowsUpdateClient",
        "Service Control Manager",
        "Application Error",
        "CordonHiveAgent"
    };

    private static readonly HashSet<string> AllowedChannels = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "Application",
        "Microsoft-Windows-WHEA-Logger/Operational",
        "Microsoft-Windows-StorageSpaces-Driver/Operational",
        "Microsoft-Windows-Ntfs/Operational",
        "Microsoft-Windows-Kernel-Power/Thermal",
        "Microsoft-Windows-WindowsUpdateClient/Operational"
    };

    public static bool IsChannelAllowed(string? channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
        {
            return false;
        }

        var trimmed = channel.Trim();
        if (string.Equals(trimmed, "Security", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return AllowedChannels.Contains(trimmed);
    }

    public static bool IsEventAllowed(string? channel, string? provider, IReadOnlyList<HealthRule>? customRules = null)
    {
        if (!IsChannelAllowed(channel) || string.IsNullOrWhiteSpace(provider))
        {
            return false;
        }

        var trimmedProvider = provider.Trim();
        if (DefaultAllowedProviders.Contains(trimmedProvider))
        {
            return true;
        }

        return customRules is not null && customRules.Any(r =>
            r.IsEnabled &&
            string.Equals(r.Channel, channel!.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Provider, trimmedProvider, StringComparison.OrdinalIgnoreCase));
    }

    public static string ComputeFingerprint(string channel, string provider, long channelGeneration, long recordId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);

        var raw = $"{channel.Trim().ToLowerInvariant()}|{provider.Trim().ToLowerInvariant()}|{channelGeneration}|{recordId}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string SanitizeReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Event recorded.";
        }

        var cleaned = XmlTagRegex().Replace(raw.Trim(), " ");
        cleaned = DriveOrUncPathRegex().Replace(cleaned, "[redacted-path]");
        cleaned = DomainUserRegex().Replace(cleaned, "[redacted-user]");
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();

        if (string.IsNullOrEmpty(cleaned))
        {
            return "Event recorded.";
        }

        return cleaned.Length <= MaxSanitizedReasonLength
            ? cleaned
            : cleaned[..MaxSanitizedReasonLength];
    }

    public static HealthEvaluationSummary EvaluateHealthSummary(
        IReadOnlyList<HealthEventRecord> recentEvents,
        IReadOnlyList<HealthRule> rules,
        bool hasRecentLogGap,
        DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(recentEvents);
        ArgumentNullException.ThrowIfNull(rules);

        var warnings = new List<string>();
        var criticalTriggered = false;
        var warningTriggered = hasRecentLogGap;

        if (hasRecentLogGap)
        {
            warnings.Add("Event log rollover or clear gap detected; telemetry rebaselined.");
        }

        foreach (var rule in rules.Where(static r => r.IsEnabled))
        {
            var windowStart = utcNow.AddMinutes(-Math.Max(1, rule.WindowMinutes));
            var count = recentEvents
                .Where(e =>
                    e.OccurredAtUtc >= windowStart &&
                    string.Equals(e.Channel, rule.Channel, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.Provider, rule.Provider, StringComparison.OrdinalIgnoreCase) &&
                    e.EventId == rule.EventId)
                .Sum(e => Math.Max(1, e.OccurrenceCount));

            if (count >= Math.Max(1, rule.ThresholdCount))
            {
                warnings.Add($"Rule '{rule.Category}' ({rule.Provider} #{rule.EventId}): {count} occurrence(s) in {rule.WindowMinutes}m.");
                if (string.Equals(rule.Severity, "Critical", StringComparison.OrdinalIgnoreCase))
                {
                    criticalTriggered = true;
                }
                else
                {
                    warningTriggered = true;
                }
            }
        }

        if (rules.Count == 0 && recentEvents.Count > 0)
        {
            var unscheduledShutdownOrBugCheck = recentEvents.Any(e =>
                (e.EventId == 41 && string.Equals(e.Provider, "Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(e.Provider, "BugCheck", StringComparison.OrdinalIgnoreCase));

            if (unscheduledShutdownOrBugCheck)
            {
                warningTriggered = true;
                warnings.Add("Unexpected restart or BugCheck event observed (requires investigation; not definitive root cause).");
            }
        }

        var status = criticalTriggered
            ? "Critical"
            : warningTriggered
                ? "Warning"
                : "Healthy";

        return new HealthEvaluationSummary(status, warnings);
    }

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlTagRegex();

    [GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\)[^\s""'<>|]+", RegexOptions.CultureInvariant)]
    private static partial Regex DriveOrUncPathRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._-]+\\[A-Za-z0-9._$-]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex DomainUserRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
