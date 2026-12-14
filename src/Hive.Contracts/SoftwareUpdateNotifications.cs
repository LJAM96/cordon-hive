namespace Hive.Contracts;

/// <summary>Where a tool update stands on a PC, as shown on its notification.</summary>
public enum SoftwareUpdateNotificationStatus
{
    /// <summary>A newer approved version can be installed from Software Centre (red alert).</summary>
    Available,

    /// <summary>Installing now, or waiting for the tool to be closed so it can install (spinner).</summary>
    InProgress,

    /// <summary>Installed and checked (green tick).</summary>
    Completed,

    /// <summary>Installed; finishes when the PC restarts.</summary>
    RestartRequired,

    /// <summary>The install did not complete; the previous version is still in place.</summary>
    Failed
}

/// <summary>
/// Notifications about a tool update carry the product and status in their source id
/// (<c>software:{productId}:{status}</c>). Each new status for a product replaces the previous one on that PC.
/// </summary>
public static class SoftwareUpdateNotificationSource
{
    private const string Prefix = "software:";

    public static string Format(Guid productId, SoftwareUpdateNotificationStatus status) =>
        $"{Prefix}{productId:D}:{status}";

    public static IReadOnlyList<string> AllFor(Guid productId) =>
        Enum.GetValues<SoftwareUpdateNotificationStatus>().Select(s => Format(productId, s)).ToArray();

    public static bool TryParse(string? sourceId, out Guid productId, out SoftwareUpdateNotificationStatus status)
    {
        productId = Guid.Empty;
        status = default;
        if (string.IsNullOrWhiteSpace(sourceId) || !sourceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = sourceId[Prefix.Length..].Split(':');
        return parts.Length == 2 &&
               Guid.TryParse(parts[0], out productId) &&
               Enum.TryParse(parts[1], ignoreCase: true, out status) &&
               Enum.IsDefined(status);
    }
}
