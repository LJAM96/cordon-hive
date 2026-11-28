using System.Text.RegularExpressions;
using Hive.Domain.Devices;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Notifications;
using Microsoft.Extensions.Options;

namespace Hive.Server.Services;

public sealed class PublisherRegistrationConfig
{
    public string SourceId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string ApiKeyHashSha256 { get; set; } = string.Empty;

    public List<string> AllowedTypes { get; set; } = new();

    public List<string> AllowedSiteIds { get; set; } = new();

    public bool AllSitesAccess { get; set; }

    public bool IsEnabled { get; set; } = true;
}

public sealed class PublisherRegistryOptions
{
    public const string SectionName = "NotificationPublishers";

    public List<PublisherRegistrationConfig> Publishers { get; set; } = new();
}

/// <summary>
/// Normalizes configured external notification publishers and authenticates API keys in constant time.
/// </summary>
public sealed partial class PublisherRegistryService
{
    private readonly IOptionsMonitor<PublisherRegistryOptions> _optionsMonitor;

    public PublisherRegistryService(IOptionsMonitor<PublisherRegistryOptions> optionsMonitor)
    {
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
    }

    public IReadOnlyList<PublisherRegistration> ListRegistrations() => BuildRegistrations();

    public PublisherRegistration? Authenticate(string? rawApiKey)
    {
        if (string.IsNullOrWhiteSpace(rawApiKey))
        {
            return null;
        }

        var providedHash = NotificationPublisherValidator.ComputeApiKeyHashSha256(rawApiKey);
        PublisherRegistration? matched = null;

        foreach (var registration in BuildRegistrations())
        {
            if (NotificationPublisherValidator.ConstantTimeHashEquals(registration.ApiKeyHashSha256, providedHash))
            {
                matched ??= registration;
            }
        }

        return matched;
    }

    private IReadOnlyList<PublisherRegistration> BuildRegistrations()
    {
        var configured = _optionsMonitor.CurrentValue?.Publishers;
        if (configured is null || configured.Count == 0)
        {
            return Array.Empty<PublisherRegistration>();
        }

        var result = new List<PublisherRegistration>();
        var seenSourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in configured)
        {
            if (entry is null ||
                string.IsNullOrWhiteSpace(entry.SourceId) ||
                string.IsNullOrWhiteSpace(entry.ApiKeyHashSha256))
            {
                continue;
            }

            var sourceId = entry.SourceId.Trim();
            var normalizedHash = entry.ApiKeyHashSha256.Trim().ToLowerInvariant();
            if (!Sha256HexRegex().IsMatch(normalizedHash) || !seenSourceIds.Add(sourceId))
            {
                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(entry.DisplayName)
                ? sourceId
                : entry.DisplayName.Trim();

            var allowedTypes = new HashSet<NotificationType>();
            if (entry.AllowedTypes is not null)
            {
                foreach (var rawType in entry.AllowedTypes)
                {
                    if (!string.IsNullOrWhiteSpace(rawType) &&
                        Enum.TryParse<NotificationType>(rawType.Trim(), ignoreCase: true, out var parsedType) &&
                        Enum.IsDefined(parsedType))
                    {
                        allowedTypes.Add(parsedType);
                    }
                }
            }

            var allowedSites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (entry.AllowedSiteIds is not null)
            {
                foreach (var rawSite in entry.AllowedSiteIds)
                {
                    if (!string.IsNullOrWhiteSpace(rawSite))
                    {
                        allowedSites.Add(rawSite.Trim());
                    }
                }
            }

            result.Add(new PublisherRegistration(
                sourceId,
                displayName,
                normalizedHash,
                allowedTypes,
                allowedSites,
                entry.AllSitesAccess,
                entry.IsEnabled));
        }

        return result;
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexRegex();
}

/// <summary>
/// Persists publisher notifications, resolves target recipients, and enqueues outbox updates.
/// </summary>
public sealed class HiveNotificationPublisherService : INotificationPublisherContract
{
    private readonly INotificationRepository _notificationRepository;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IUserAccountRepository _userAccountRepository;
    private readonly IOutboxRepository _outboxRepository;
    private readonly TimeProvider _timeProvider;

    public HiveNotificationPublisherService(
        INotificationRepository notificationRepository,
        IDeviceRepository deviceRepository,
        IUserAccountRepository userAccountRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider)
    {
        _notificationRepository = notificationRepository ?? throw new ArgumentNullException(nameof(notificationRepository));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _userAccountRepository = userAccountRepository ?? throw new ArgumentNullException(nameof(userAccountRepository));
        _outboxRepository = outboxRepository ?? throw new ArgumentNullException(nameof(outboxRepository));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task<Guid> PublishAsync(
        PublishNotificationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.SourceId))
        {
            throw new ArgumentException("SourceId is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw new ArgumentException("Title is required.", nameof(request));
        }

        if (!Enum.TryParse<NotificationTargetType>(request.TargetType?.Trim(), ignoreCase: true, out var targetType) ||
            !Enum.IsDefined(targetType))
        {
            throw new ArgumentException("TargetType must be User, Device, Site, or AllUsers.", nameof(request));
        }

        var recipientKeys = await ResolveRecipientKeysAsync(targetType, request.TargetKey, cancellationToken);
        if (recipientKeys.Length == 0)
        {
            throw new ArgumentException("No recipients resolved for the specified notification target.", nameof(request));
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var sourceId = request.SourceId.Trim();
        var entity = new NotificationEntity(
            Guid.NewGuid(),
            sourceId,
            request.Type,
            request.Priority,
            request.Title.Trim(),
            request.SafeSummary?.Trim() ?? string.Empty,
            targetType,
            $"publisher:{sourceId}",
            nowUtc,
            request.DueAtUtc,
            Revision: 1,
            CancelledAtUtc: null);

        await _notificationRepository.CreateWithRecipientsAsync(entity, recipientKeys, cancellationToken);

        var userSids = recipientKeys
            .Where(k => k.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
            .Select(k => k[5..])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (userSids.Length == 0)
        {
            await _outboxRepository.EnqueueAsync(
                new OutboxEventRecord(
                    Guid.NewGuid(),
                    "notification.changed",
                    entity.NotificationId,
                    entity.Revision,
                    null,
                    null,
                    nowUtc),
                cancellationToken);
        }
        else
        {
            foreach (var userSid in userSids)
            {
                await _outboxRepository.EnqueueAsync(
                    new OutboxEventRecord(
                        Guid.NewGuid(),
                        "notification.changed",
                        entity.NotificationId,
                        entity.Revision,
                        null,
                        userSid,
                        nowUtc),
                    cancellationToken);
            }
        }

        return entity.NotificationId;
    }

    private async Task<string[]> ResolveRecipientKeysAsync(
        NotificationTargetType targetType,
        string? rawTargetKey,
        CancellationToken cancellationToken)
    {
        var target = rawTargetKey?.Trim() ?? string.Empty;
        var resolvedKeys = new List<string>();

        switch (targetType)
        {
            case NotificationTargetType.User:
                if (!string.IsNullOrWhiteSpace(target))
                {
                    var key = target.StartsWith("user:", StringComparison.OrdinalIgnoreCase)
                        ? $"user:{target[5..].Trim()}"
                        : $"user:{target}";
                    if (key.Length > 5)
                    {
                        resolvedKeys.Add(key);
                    }
                }
                break;

            case NotificationTargetType.Device:
                var rawGuid = target.StartsWith("device:", StringComparison.OrdinalIgnoreCase)
                    ? target[7..].Trim()
                    : target;
                if (!Guid.TryParse(rawGuid, out var deviceGuid))
                {
                    throw new ArgumentException($"Invalid device target GUID '{rawTargetKey}'.", nameof(rawTargetKey));
                }

                resolvedKeys.Add($"device:{deviceGuid:D}");
                break;

            case NotificationTargetType.Site:
                if (string.IsNullOrWhiteSpace(target))
                {
                    throw new ArgumentException("Site ID is required for Site target.", nameof(rawTargetKey));
                }

                var siteSet = new HashSet<string>([target], StringComparer.OrdinalIgnoreCase);
                var siteDevices = await _deviceRepository.ListAsync(
                    allowedSiteIds: siteSet,
                    allSites: false,
                    cancellationToken: cancellationToken);
                foreach (var device in siteDevices)
                {
                    if (device.EnrollmentState == EnrollmentState.Active)
                    {
                        resolvedKeys.Add($"device:{device.DeviceId:D}");
                    }
                }

                var siteUsers = await _userAccountRepository.ListAsync(cancellationToken);
                foreach (var user in siteUsers)
                {
                    if (user.IsActive && (user.AllSitesAccess || user.AllowedSiteIds.Overlaps(siteSet)))
                    {
                        resolvedKeys.Add($"user:{user.SubjectId}");
                    }
                }
                break;

            case NotificationTargetType.AllUsers:
                var allUsers = await _userAccountRepository.ListAsync(cancellationToken);
                foreach (var user in allUsers)
                {
                    if (user.IsActive)
                    {
                        resolvedKeys.Add($"user:{user.SubjectId}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(target) && !string.Equals(target, "*", StringComparison.Ordinal))
                {
                    var key = target.StartsWith("user:", StringComparison.OrdinalIgnoreCase)
                        ? $"user:{target[5..].Trim()}"
                        : $"user:{target}";
                    if (key.Length > 5)
                    {
                        resolvedKeys.Add(key);
                    }
                }
                break;
        }

        return resolvedKeys
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
