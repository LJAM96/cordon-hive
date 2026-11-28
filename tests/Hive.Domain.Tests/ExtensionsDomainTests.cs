using Hive.Domain.Devices;
using Hive.Domain.RemoteAccess;
using Hive.Domain.Telemetry;
using Hive.Notifications;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class ExtensionsDomainTests
{
    private sealed class CapturingPublisherContract : INotificationPublisherContract
    {
        public PublishNotificationRequest? LastRequest { get; private set; }
        public Guid ReturnNotificationId { get; } = Guid.NewGuid();

        public Task<Guid> PublishAsync(PublishNotificationRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(ReturnNotificationId);
        }
    }

    private static Device CreateActiveOnlineDevice(
        DateTimeOffset nowUtc,
        bool protectedModeActive = false,
        EnrollmentState enrollmentState = EnrollmentState.Active,
        TimeSpan? age = null) =>
        new(
            DeviceId: Guid.NewGuid(),
            SiteId: "site-a",
            Hostname: "DFU-WS-01",
            AssetNumber: "AST-1001",
            AssignedUserSid: "S-1-5-21-1001",
            CertificateThumbprint: "AABBCCDD",
            EnrollmentState: enrollmentState,
            EnrolledAtUtc: nowUtc.AddDays(-7),
            LastSeenUtc: nowUtc - (age ?? TimeSpan.FromSeconds(10)),
            BootId: Guid.NewGuid(),
            AgentVersion: "1.0.0",
            PolicyRevision: 1,
            RowVersion: 1,
            ProtectedModeActive: protectedModeActive);

    private static DeviceSession CreateSession(Guid deviceId, string state, DateTimeOffset nowUtc) =>
        new(
            DeviceId: deviceId,
            BootId: Guid.NewGuid(),
            SessionId: 1,
            UserSid: "S-1-5-21-1001",
            SessionState: state,
            ObservedAtUtc: nowUtc);

    [Fact]
    public void NotificationPublisherValidator_HashesAndComparesInConstantTime()
    {
        const string rawKey = "  cordon-suite-secret-key-01  ";
        var hash = NotificationPublisherValidator.ComputeApiKeyHashSha256(rawKey);
        var normalizedHash = NotificationPublisherValidator.ComputeApiKeyHashSha256("cordon-suite-secret-key-01");

        Assert.Equal(64, hash.Length);
        Assert.Equal(normalizedHash, hash);
        Assert.True(NotificationPublisherValidator.ConstantTimeHashEquals(hash, $"  {hash.ToUpperInvariant()} "));
        Assert.False(NotificationPublisherValidator.ConstantTimeHashEquals(hash, new string('0', 64)));
        Assert.False(NotificationPublisherValidator.ConstantTimeHashEquals(hash, hash[..^1]));
        Assert.False(NotificationPublisherValidator.ConstantTimeHashEquals(hash, string.Empty));
        Assert.False(NotificationPublisherValidator.ConstantTimeHashEquals(" ", hash));
        Assert.Throws<ArgumentException>(() => NotificationPublisherValidator.ComputeApiKeyHashSha256("   "));
    }

    [Fact]
    public void NotificationPublisherValidator_EnforcesPublisherStateTypeAndSiteScope()
    {
        var publisher = new PublisherRegistration(
            SourceId: "cordon-alert",
            DisplayName: "Cordon Alert Suite",
            ApiKeyHashSha256: NotificationPublisherValidator.ComputeApiKeyHashSha256("key-1"),
            AllowedTypes: new HashSet<NotificationType> { NotificationType.CriticalCondition, NotificationType.Informational },
            AllowedSiteIds: new HashSet<string>(["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: false,
            IsEnabled: true);

        Assert.False(NotificationPublisherValidator.ValidatePublishAuthorization(
            null, NotificationType.Informational, "site-a", out var unknownReason));
        Assert.Equal("publisher_unknown", unknownReason);

        var disabled = publisher with { IsEnabled = false };
        Assert.False(NotificationPublisherValidator.ValidatePublishAuthorization(
            disabled, NotificationType.Informational, "site-a", out var disabledReason));
        Assert.Equal("publisher_disabled", disabledReason);

        Assert.False(NotificationPublisherValidator.ValidatePublishAuthorization(
            publisher, NotificationType.SoftwareUpdate, "site-a", out var typeReason));
        Assert.Equal("publisher_type_forbidden", typeReason);

        Assert.False(NotificationPublisherValidator.ValidatePublishAuthorization(
            publisher, NotificationType.CriticalCondition, "site-b", out var siteReason));
        Assert.Equal("publisher_site_forbidden", siteReason);

        Assert.True(NotificationPublisherValidator.ValidatePublishAuthorization(
            publisher, NotificationType.CriticalCondition, "site-a", out var okReason));
        Assert.Equal("publisher_authorized", okReason);

        var allSites = publisher with { AllSitesAccess = true };
        Assert.True(NotificationPublisherValidator.ValidatePublishAuthorization(
            allSites, NotificationType.Informational, "site-z", out var allSitesReason));
        Assert.Equal("publisher_authorized", allSitesReason);
    }

    [Fact]
    public async Task CordonAlertNotificationAdapter_ForcesSourceIdAndRedactsDriveAndUncPaths()
    {
        var inner = new CapturingPublisherContract();
        var adapter = new CordonAlertNotificationAdapter(inner);

        var request = new PublishNotificationRequest(
            SourceId: "spoofed-source",
            Type: NotificationType.CriticalCondition,
            Priority: NotificationPriority.High,
            Title: "Extraction alert",
            SafeSummary: @"  Hash mismatch on C:\Evidence\Case01\disk.E01 and mirror \\nas\share\cases\img.dd during triage.  ",
            CorrelationId: "corr-123",
            TargetType: "Site",
            TargetKey: "site-a",
            DueAtUtc: null);

        var returnedId = await adapter.PublishAsync(request);

        Assert.Equal(inner.ReturnNotificationId, returnedId);
        Assert.NotNull(inner.LastRequest);
        Assert.Equal(CordonAlertNotificationAdapter.CordonAlertSourceId, inner.LastRequest!.SourceId);
        Assert.DoesNotContain(@"C:\Evidence", inner.LastRequest.SafeSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\nas\share", inner.LastRequest.SafeSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Hash mismatch on [redacted-path] and mirror [redacted-path] during triage.", inner.LastRequest.SafeSummary);
    }

    [Fact]
    public void TelemetryHistoryAggregator_AggregatesAlignedBucketsAndPreservesNulls()
    {
        var deviceId = Guid.NewGuid();
        var bootId = Guid.NewGuid();
        var windowStart = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var windowEnd = windowStart.AddHours(3);

        var samples = new List<DeviceMetricSample>
        {
            // Out of window (before)
            new(deviceId, bootId, 1, windowStart.AddMinutes(-1), windowStart, 99, 99, null, null, null, 99),
            // Bucket 0: 10:00 - 11:00 (CPU 20, 40 -> avg 30, max 40; RAM 50, null -> avg 50, max 50; Disk null, null -> null)
            new(deviceId, bootId, 2, windowStart.AddMinutes(5), windowStart.AddMinutes(5), 20.0, 50.0, null, null, null, null),
            new(deviceId, bootId, 3, windowStart.AddMinutes(45), windowStart.AddMinutes(45), 40.0, null, null, null, null, null),
            // Bucket 1: 11:00 - 12:00 (CPU null; RAM 70, 80 -> avg 75, max 80; Disk 12.345 -> 12.35)
            new(deviceId, bootId, 4, windowStart.AddMinutes(75), windowStart.AddMinutes(75), null, 70.0, null, null, null, 12.345),
            new(deviceId, bootId, 5, windowStart.AddMinutes(90), windowStart.AddMinutes(90), null, 80.0, null, null, null, null),
            // Out of window (after)
            new(deviceId, bootId, 6, windowEnd.AddSeconds(1), windowEnd.AddSeconds(1), 99, 99, null, null, null, 99)
        };

        var buckets = TelemetryHistoryAggregator.AggregateBuckets(samples, windowStart, windowEnd, TimeSpan.FromHours(1));

        Assert.Equal(2, buckets.Count);

        Assert.Equal(windowStart, buckets[0].BucketStartUtc);
        Assert.Equal(30.0, buckets[0].AvgCpuPercent);
        Assert.Equal(40.0, buckets[0].MaxCpuPercent);
        Assert.Equal(50.0, buckets[0].AvgMemoryUsedPercent);
        Assert.Equal(50.0, buckets[0].MaxMemoryUsedPercent);
        Assert.Null(buckets[0].AvgDiskActivePercent);
        Assert.Equal(2, buckets[0].SampleCount);

        Assert.Equal(windowStart.AddHours(1), buckets[1].BucketStartUtc);
        Assert.Null(buckets[1].AvgCpuPercent);
        Assert.Null(buckets[1].MaxCpuPercent);
        Assert.Equal(75.0, buckets[1].AvgMemoryUsedPercent);
        Assert.Equal(80.0, buckets[1].MaxMemoryUsedPercent);
        Assert.Equal(12.35, buckets[1].AvgDiskActivePercent);
        Assert.Equal(2, buckets[1].SampleCount);
    }

    [Fact]
    public void TelemetryHistoryAggregator_RejectsInvalidBucketSizeOrInvertedWindow()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.Throws<ArgumentNullException>(() =>
            TelemetryHistoryAggregator.AggregateBuckets(null!, now.AddHours(-1), now, TimeSpan.FromMinutes(15)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TelemetryHistoryAggregator.AggregateBuckets([], now.AddHours(-1), now, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TelemetryHistoryAggregator.AggregateBuckets([], now.AddHours(-1), now, TimeSpan.FromMinutes(-5)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TelemetryHistoryAggregator.AggregateBuckets([], now, now.AddMinutes(-1), TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void RemoteAssistancePolicyEvaluator_DeniesFailClosedAndAllowsConsentedOnlineActiveSession()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var activeDevice = CreateActiveOnlineDevice(now);
        var activeSessions = new[] { CreateSession(activeDevice.DeviceId, "Active", now) };

        var noConsent = RemoteAssistancePolicyEvaluator.Evaluate(activeDevice, activeSessions, requireUserConsent: false, now);
        Assert.False(noConsent.Allowed);
        Assert.Equal("user_consent_required", noConsent.DenyReason);

        var pendingDevice = CreateActiveOnlineDevice(now, enrollmentState: EnrollmentState.Pending);
        var notActive = RemoteAssistancePolicyEvaluator.Evaluate(pendingDevice, activeSessions, requireUserConsent: true, now);
        Assert.False(notActive.Allowed);
        Assert.Equal("device_not_active", notActive.DenyReason);

        var staleDevice = CreateActiveOnlineDevice(now, age: TimeSpan.FromSeconds(60));
        var staleResult = RemoteAssistancePolicyEvaluator.Evaluate(staleDevice, activeSessions, requireUserConsent: true, now);
        Assert.False(staleResult.Allowed);
        Assert.Equal("device_not_online", staleResult.DenyReason);

        var offlineDevice = CreateActiveOnlineDevice(now, age: TimeSpan.FromMinutes(5));
        var offlineResult = RemoteAssistancePolicyEvaluator.Evaluate(offlineDevice, activeSessions, requireUserConsent: true, now);
        Assert.False(offlineResult.Allowed);
        Assert.Equal("device_not_online", offlineResult.DenyReason);

        var protectedDevice = CreateActiveOnlineDevice(now, protectedModeActive: true);
        var protectedResult = RemoteAssistancePolicyEvaluator.Evaluate(protectedDevice, activeSessions, requireUserConsent: true, now);
        Assert.False(protectedResult.Allowed);
        Assert.Equal("protected_work_mode_active", protectedResult.DenyReason);

        var disconnectedOnly = new[] { CreateSession(activeDevice.DeviceId, "Disconnected", now) };
        var noSessionResult = RemoteAssistancePolicyEvaluator.Evaluate(activeDevice, disconnectedOnly, requireUserConsent: true, now);
        Assert.False(noSessionResult.Allowed);
        Assert.Equal("no_active_user_session", noSessionResult.DenyReason);

        var emptySessionsResult = RemoteAssistancePolicyEvaluator.Evaluate(activeDevice, [], requireUserConsent: true, now);
        Assert.False(emptySessionsResult.Allowed);
        Assert.Equal("no_active_user_session", emptySessionsResult.DenyReason);

        var allowedResult = RemoteAssistancePolicyEvaluator.Evaluate(activeDevice, activeSessions, requireUserConsent: true, now);
        Assert.True(allowedResult.Allowed);
        Assert.Equal(RemoteAssistancePolicyEvaluator.UserConsentedMsraMode, allowedResult.Mode);
        Assert.Null(allowedResult.DenyReason);
        Assert.NotEmpty(allowedResult.Warnings);
    }
}
