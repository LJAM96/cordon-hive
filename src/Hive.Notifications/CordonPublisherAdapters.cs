using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hive.Notifications;

public sealed record PublisherRegistration(
    string SourceId,
    string DisplayName,
    string ApiKeyHashSha256,
    IReadOnlySet<NotificationType> AllowedTypes,
    IReadOnlySet<string> AllowedSiteIds,
    bool AllSitesAccess,
    bool IsEnabled);

/// <summary>
/// Validates Cordon publisher API keys, type permissions, and site scopes (V12).
/// </summary>
public static class NotificationPublisherValidator
{
    public static string ComputeApiKeyHashSha256(string rawApiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawApiKey);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawApiKey.Trim()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool ConstantTimeHashEquals(string expectedHex, string providedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex) || string.IsNullOrWhiteSpace(providedHex))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex.Trim().ToLowerInvariant());
        var providedBytes = Encoding.UTF8.GetBytes(providedHex.Trim().ToLowerInvariant());
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static bool ValidatePublishAuthorization(
        PublisherRegistration? publisher,
        NotificationType type,
        string? targetSiteId,
        out string reasonCode)
    {
        if (publisher is null)
        {
            reasonCode = "publisher_unknown";
            return false;
        }

        if (!publisher.IsEnabled)
        {
            reasonCode = "publisher_disabled";
            return false;
        }

        if (!publisher.AllowedTypes.Contains(type))
        {
            reasonCode = "publisher_type_forbidden";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(targetSiteId) &&
            !publisher.AllSitesAccess &&
            !publisher.AllowedSiteIds.Contains(targetSiteId.Trim()))
        {
            reasonCode = "publisher_site_forbidden";
            return false;
        }

        reasonCode = "publisher_authorized";
        return true;
    }
}

/// <summary>
/// Adapter for Cordon Alert Suite publishers enforcing fixed server-side SourceId and path sanitization.
/// </summary>
public sealed partial class CordonAlertNotificationAdapter : INotificationPublisherContract
{
    public const string CordonAlertSourceId = "cordon-alert";

    private readonly INotificationPublisherContract _inner;

    public CordonAlertNotificationAdapter(INotificationPublisherContract inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public Task<Guid> PublishAsync(PublishNotificationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sanitizedSummary = SanitizeSummary(request.SafeSummary);
        var sanitizedRequest = request with
        {
            SourceId = CordonAlertSourceId,
            SafeSummary = sanitizedSummary
        };

        return _inner.PublishAsync(sanitizedRequest, cancellationToken);
    }

    public static string SanitizeSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return string.Empty;
        }

        var redacted = DriveOrUncPathRegex().Replace(summary.Trim(), "[redacted-path]");
        return redacted.Length <= 512 ? redacted : redacted[..512];
    }

    [GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\)[^\s""'<>|]+", RegexOptions.CultureInvariant)]
    private static partial Regex DriveOrUncPathRegex();
}
