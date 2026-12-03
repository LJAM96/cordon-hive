namespace Hive.Domain.Software;

/// <summary>What happens on lab PCs running an older version once a newer release of a tool is approved.</summary>
public enum SoftwareUpdatePolicy
{
    /// <summary>The PC's user is told a new version is available and installs it from Software Centre.</summary>
    NotifyOnly,

    /// <summary>The approved, signed release is queued for the PC and the agent installs it quietly (no restarts).</summary>
    ForceUpdate
}

public sealed record SoftwareUpdatePolicySetting(
    Guid ProductId,
    SoftwareUpdatePolicy Policy,
    string UpdatedBySid,
    DateTimeOffset UpdatedAtUtc);

public static class SoftwareUpdatePolicies
{
    /// <summary>Tools without an explicit setting only notify.</summary>
    public const SoftwareUpdatePolicy Default = SoftwareUpdatePolicy.NotifyOnly;

    public static bool TryParse(string? value, out SoftwareUpdatePolicy policy)
    {
        policy = Default;
        var normalized = value?.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        return !string.IsNullOrEmpty(normalized) &&
               Enum.TryParse(normalized, ignoreCase: true, out policy) &&
               Enum.IsDefined(policy);
    }

    /// <summary>
    /// True when the device runs an older version than <paramref name="approvedRelease"/> (and has no exemption).
    /// PCs without the tool, with conflicting or unverified versions, or already up to date are left alone.
    /// </summary>
    public static bool NeedsUpdate(
        Guid deviceId,
        SoftwareProduct product,
        SoftwareRelease approvedRelease,
        IReadOnlyList<DeviceSoftwareInstallation> inventoryItems,
        bool inventoryIsComplete,
        IReadOnlyList<SoftwareExemption> exemptions,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(inventoryItems);
        var matching = inventoryItems.Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product)).ToArray();
        var evaluation = SoftwareComplianceEvaluator.Evaluate(
            deviceId, product, approvedRelease, matching, inventoryIsComplete, exemptions, nowUtc);
        return evaluation.Status == ComplianceStatus.UpdateRequired;
    }
}
