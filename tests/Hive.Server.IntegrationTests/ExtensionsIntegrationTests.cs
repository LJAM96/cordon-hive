using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Notifications;
using Hive.Server.Authentication;
using Hive.Server.Endpoints;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class ExtensionsIntegrationTests
{
    private const string CordonAlertKey = "cordon-alert-live-secret-key-01";
    private const string DisabledPublisherKey = "cordon-disabled-secret-key-02";

    [Fact]
    public async Task PublisherApi_EnforcesKeyAuthTypeAndSiteScope_SanitizesSummary_AndDeliversToUserFeed()
    {
        await using var baseFactory = new HiveServerFactory();
        await using var factory = CreateFactoryWithPublishers(baseFactory);

        using var adminAll = CreateUserClient(factory, "S-1-5-21-admin", "Administrator", "*");
        using var auditor = CreateUserClient(factory, "S-1-5-21-auditor", "Auditor", "*");
        using var examinerSiteA = CreateUserClient(factory, "S-1-5-21-examiner-a", "Examiner", "site-a");
        using var examinerSiteB = CreateUserClient(factory, "S-1-5-21-examiner-b", "Examiner", "site-b");

        var wsA = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-PUB-A1", "THUMB-PUB-A1", "AST-PUB-A1");
        var wsB = await EnrollDeviceAsync(factory, adminAll, "site-b", "WS-PUB-B1", "THUMB-PUB-B1", "AST-PUB-B1");
        await AssignDeviceAsync(adminAll, wsA.DeviceId, "AST-PUB-A1", "S-1-5-21-examiner-a", 1);
        await AssignDeviceAsync(adminAll, wsB.DeviceId, "AST-PUB-B1", "S-1-5-21-examiner-b", 1);

        using var anon = factory.CreateClient();

        // 1. Missing key -> 401
        var missingKeyResp = await anon.PostAsJsonAsync(
            "/api/v1/publishers/notifications",
            new PublisherPublishRequest(
                "CriticalCondition",
                "High",
                "Missing Key",
                "Should fail",
                "Site",
                "site-a"));
        Assert.Equal(HttpStatusCode.Unauthorized, missingKeyResp.StatusCode);

        // 2. Bad key -> 401
        using var badKeyReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "CriticalCondition",
                "High",
                "Bad Key",
                "Should fail",
                "Site",
                "site-a"))
        };
        badKeyReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, "wrong-publisher-key-999");
        using var badKeyResp = await anon.SendAsync(badKeyReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badKeyResp.StatusCode);

        // 3. Disabled publisher key -> 401
        using var disabledKeyReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "Informational",
                "Normal",
                "Disabled Pub",
                "Should fail",
                "Site",
                "site-a"))
        };
        disabledKeyReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, DisabledPublisherKey);
        using var disabledKeyResp = await anon.SendAsync(disabledKeyReq);
        Assert.Equal(HttpStatusCode.Unauthorized, disabledKeyResp.StatusCode);

        // 4. Invalid type / priority -> 400
        using var badTypeReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "NotARealType",
                "High",
                "Bad Type",
                "Should fail validation",
                "Site",
                "site-a"))
        };
        badTypeReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, CordonAlertKey);
        using var badTypeResp = await anon.SendAsync(badTypeReq);
        Assert.Equal(HttpStatusCode.BadRequest, badTypeResp.StatusCode);

        // 5. Unauthorized type (SoftwareUpdate from cordon-alert) -> 403
        using var forbiddenTypeReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "SoftwareUpdate",
                "High",
                "Unauthorized Software Update",
                "Should be forbidden",
                "Site",
                "site-a"))
        };
        forbiddenTypeReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, CordonAlertKey);
        using var forbiddenTypeResp = await anon.SendAsync(forbiddenTypeReq);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenTypeResp.StatusCode);

        // 6. Cross-site target (site-b and device in site-b) -> 403
        using var crossSiteReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "CriticalCondition",
                "Critical",
                "Cross-Site Alert",
                "Should be forbidden",
                "Site",
                "site-b"))
        };
        crossSiteReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, CordonAlertKey);
        using var crossSiteResp = await anon.SendAsync(crossSiteReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResp.StatusCode);

        using var crossSiteDeviceReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "CriticalCondition",
                "Critical",
                "Cross-Site Device Alert",
                "Should be forbidden",
                "Device",
                wsB.DeviceId.ToString("D")))
        };
        crossSiteDeviceReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, CordonAlertKey);
        using var crossSiteDeviceResp = await anon.SendAsync(crossSiteDeviceReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteDeviceResp.StatusCode);

        // 7. Authorized publish -> 201 with server-derived SourceId and sanitized SafeSummary visible in /api/v1/me/notifications
        using var validReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/publishers/notifications")
        {
            Content = JsonContent.Create(new PublisherPublishRequest(
                "CriticalCondition",
                "Critical",
                "Imaging Job Alert",
                @"Verification mismatch on C:\Evidence\Case01\disk.E01 and \\nas01\cases\image.dd during acquisition.",
                "Device",
                wsA.DeviceId.ToString("D"),
                CorrelationId: "cordon-corr-001"))
        };
        validReq.Headers.Add(ExtensionsEndpoints.PublisherApiKeyHeader, CordonAlertKey);
        using var validResp = await anon.SendAsync(validReq);
        Assert.Equal(HttpStatusCode.Created, validResp.StatusCode);

        var published = await validResp.Content.ReadFromJsonAsync<PublisherPublishResponse>();
        Assert.NotNull(published);
        Assert.Equal("cordon-alert", published.SourceId);

        // Assigned examiner in site-a sees the sanitized notification in /api/v1/me/notifications (V12)
        var syncA = await examinerSiteA.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        Assert.NotNull(syncA);
        var item = Assert.Single(syncA.Items, i => i.NotificationId == published.NotificationId);
        Assert.Equal("cordon-alert", item.SourceId);
        Assert.Equal("CriticalCondition", item.Type);
        Assert.DoesNotContain(@"C:\Evidence", item.SafeSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\nas01\cases", item.SafeSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "Verification mismatch on [redacted-path] and [redacted-path] during acquisition.",
            item.SafeSummary);

        // Examiner in site-b does not see site-a notification
        var syncB = await examinerSiteB.GetFromJsonAsync<NotificationSyncResponse>("/api/v1/me/notifications");
        Assert.NotNull(syncB);
        Assert.Empty(syncB.Items);

        // Verify audit trail records auth failures, denials, and publish without leaking raw keys
        var auditResp = await auditor.GetAsync("/api/v1/audit?page=1&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);
        var rawAuditJson = await auditResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(CordonAlertKey, rawAuditJson, StringComparison.Ordinal);
        Assert.DoesNotContain(DisabledPublisherKey, rawAuditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-publisher-key-999", rawAuditJson, StringComparison.Ordinal);

        var auditPage = await auditResp.Content.ReadFromJsonAsync<PagedResponse<AuditEventDto>>();
        Assert.NotNull(auditPage);
        Assert.Contains(auditPage.Items, e => e.Action == "PublisherAuthFailed" && e.Result == "Denied");
        Assert.Contains(auditPage.Items, e => e.Action == "PublisherPublishDenied" && e.Result == "Denied");
        Assert.Contains(auditPage.Items, e =>
            e.Action == "PublisherNotificationPublished" &&
            e.Result == "Success" &&
            e.ObjectId == published.NotificationId.ToString("D"));
    }

    [Fact]
    public async Task ListPublishers_HidesKeyHashes_AndDeniesExaminer()
    {
        await using var baseFactory = new HiveServerFactory();
        await using var factory = CreateFactoryWithPublishers(baseFactory);

        using var admin = CreateUserClient(factory, "S-1-5-21-admin", "Administrator", "*");
        using var supervisor = CreateUserClient(factory, "S-1-5-21-sup", "Supervisor", "site-a");
        using var auditor = CreateUserClient(factory, "S-1-5-21-auditor", "Auditor", "*");
        using var examiner = CreateUserClient(factory, "S-1-5-21-examiner", "Examiner", "site-a");

        var examinerResp = await examiner.GetAsync("/api/v1/publishers");
        Assert.Equal(HttpStatusCode.Forbidden, examinerResp.StatusCode);

        var cordonHash = NotificationPublisherValidator.ComputeApiKeyHashSha256(CordonAlertKey);
        var disabledHash = NotificationPublisherValidator.ComputeApiKeyHashSha256(DisabledPublisherKey);

        foreach (var client in new[] { admin, supervisor, auditor })
        {
            var resp = await client.GetAsync("/api/v1/publishers");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var rawBody = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(cordonHash, rawBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(disabledHash, rawBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(CordonAlertKey, rawBody, StringComparison.Ordinal);
            Assert.DoesNotContain(DisabledPublisherKey, rawBody, StringComparison.Ordinal);

            var publishers = await resp.Content.ReadFromJsonAsync<List<RegisteredPublisherDto>>();
            Assert.NotNull(publishers);
            Assert.Equal(2, publishers.Count);

            var cordon = Assert.Single(publishers, p => p.SourceId == "cordon-alert");
            Assert.Equal("Cordon Alert Suite", cordon.DisplayName);
            Assert.True(cordon.IsEnabled);
            Assert.False(cordon.AllSitesAccess);
            Assert.Contains("site-a", cordon.AllowedSiteIds);
            Assert.Contains("CriticalCondition", cordon.AllowedTypes);

            var disabled = Assert.Single(publishers, p => p.SourceId == "disabled-pub");
            Assert.False(disabled.IsEnabled);
            Assert.True(disabled.AllSitesAccess);
        }
    }

    [Fact]
    public async Task GetWorkstationHistory_AggregatesBucketsPreservingNulls_IncludesAuditTrail_AndEnforcesScope()
    {
        await using var factory = new HiveServerFactory();
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supSiteA = factory.CreateUserClient("S-1-5-21-sup-a", "Supervisor", "site-a");
        using var supSiteB = factory.CreateUserClient("S-1-5-21-sup-b", "Supervisor", "site-b");
        using var assignedExaminer = factory.CreateUserClient("S-1-5-21-ex-assigned", "Examiner", "site-a");
        using var otherExaminer = factory.CreateUserClient("S-1-5-21-ex-other", "Examiner", "site-a");

        var ws = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-HIST-01", "THUMB-HIST-01", "AST-HIST-01");
        await AssignDeviceAsync(supSiteA, ws.DeviceId, "AST-HIST-01", "S-1-5-21-ex-assigned", 1);

        using var deviceClient = factory.CreateDeviceClient("THUMB-HIST-01");
        var bootId = Guid.NewGuid();
        var now = factory.Clock.GetUtcNow();

        // Bucket -2h: CPU 20 & 40 (avg 30, max 40), Memory 50 & null (avg 50, max 50), Disk null & null (avg null)
        // Bucket -1h: CPU null, Memory 80, Disk 12.5
        var samples = new[]
        {
            new MetricSampleDto(bootId, 1, now.AddMinutes(-100), 20.0, 50.0, 5_000_000_000, 10_000_000_000, null, null),
            new MetricSampleDto(bootId, 2, now.AddMinutes(-80), 40.0, null, null, null, null, null),
            new MetricSampleDto(bootId, 3, now.AddMinutes(-20), null, 80.0, 8_000_000_000, 10_000_000_000, null, 12.5)
        };

        var ingestResp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/metrics",
            new MetricsBatchRequest(samples, null, null));
        Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);

        // Authorized: same-site supervisor and assigned examiner
        foreach (var client in new[] { supSiteA, assignedExaminer })
        {
            var resp = await client.GetAsync($"/api/v1/workstations/{ws.DeviceId}/history?hours=24&bucketMinutes=60");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var history = await resp.Content.ReadFromJsonAsync<WorkstationHistoryResponse>();
            Assert.NotNull(history);
            Assert.Equal(ws.DeviceId, history.DeviceId);
            Assert.Equal("WS-HIST-01", history.Hostname);
            Assert.Equal(24, history.RangeHours);
            Assert.Equal(60, history.BucketMinutes);

            Assert.Equal(2, history.TelemetryBuckets.Count);

            var olderBucket = history.TelemetryBuckets[0];
            Assert.Equal(2, olderBucket.SampleCount);
            Assert.Equal(30.0, olderBucket.AvgCpuPercent);
            Assert.Equal(40.0, olderBucket.MaxCpuPercent);
            Assert.Equal(50.0, olderBucket.AvgMemoryUsedPercent);
            Assert.Equal(50.0, olderBucket.MaxMemoryUsedPercent);
            Assert.Null(olderBucket.AvgDiskActivePercent);

            var newerBucket = history.TelemetryBuckets[1];
            Assert.Equal(1, newerBucket.SampleCount);
            Assert.Null(newerBucket.AvgCpuPercent);
            Assert.Null(newerBucket.MaxCpuPercent);
            Assert.Equal(80.0, newerBucket.AvgMemoryUsedPercent);
            Assert.Equal(80.0, newerBucket.MaxMemoryUsedPercent);
            Assert.Equal(12.5, newerBucket.AvgDiskActivePercent);

            Assert.Contains(history.RecentAuditEvents, e => e.Action == "DeviceEnrolled" && e.ObjectId == ws.DeviceId.ToString("D"));
            Assert.Contains(history.RecentAuditEvents, e => e.Action == "WorkstationAssignmentUpdated" && e.ObjectId == ws.DeviceId.ToString("D"));
            Assert.All(history.RecentAuditEvents, e => Assert.Equal(ws.DeviceId.ToString("D"), e.ObjectId));
        }

        // Cross-site supervisor -> 403
        var supBResp = await supSiteB.GetAsync($"/api/v1/workstations/{ws.DeviceId}/history");
        Assert.Equal(HttpStatusCode.Forbidden, supBResp.StatusCode);

        // Unassigned examiner -> 403
        var otherExResp = await otherExaminer.GetAsync($"/api/v1/workstations/{ws.DeviceId}/history");
        Assert.Equal(HttpStatusCode.Forbidden, otherExResp.StatusCode);

        // Missing workstation -> 404
        var missingResp = await supSiteA.GetAsync($"/api/v1/workstations/{Guid.NewGuid()}/history");
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
    }

    [Fact]
    public async Task RequestRemoteAssistance_EnforcesConsentProtectedModeActiveSessionAndAudits()
    {
        await using var factory = new HiveServerFactory();
        using var adminAll = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var remoteAccessA = factory.CreateUserClient("S-1-5-21-ra-a", "RemoteAccess", "site-a");
        using var remoteAccessB = factory.CreateUserClient("S-1-5-21-ra-b", "RemoteAccess", "site-b");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex-a", "Examiner", "site-a");
        using var auditor = factory.CreateUserClient("S-1-5-21-auditor", "Auditor", "*");

        var ws = await EnrollDeviceAsync(factory, adminAll, "site-a", "WS-MSRA-01", "THUMB-MSRA-01", "AST-MSRA-01");
        using var deviceClient = factory.CreateDeviceClient("THUMB-MSRA-01");
        var bootId = Guid.NewGuid();

        // Examiner -> 403
        var examinerResp = await examiner.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest("Unauthorized offer"));
        Assert.Equal(HttpStatusCode.Forbidden, examinerResp.StatusCode);

        // Cross-site RemoteAccess -> 403
        var crossSiteResp = await remoteAccessB.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest("Cross-site offer"));
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResp.StatusCode);

        // Empty reason -> 400
        var emptyReasonResp = await remoteAccessA.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest("   "));
        Assert.Equal(HttpStatusCode.BadRequest, emptyReasonResp.StatusCode);

        // Heartbeat: online, no protected mode, NO active user session (Disconnected only)
        await SendHeartbeatAsync(
            deviceClient,
            bootId,
            "WS-MSRA-01",
            protectedModeActive: false,
            new[] { new ObservedSessionDto(1, "S-1-5-21-ex-a", "Disconnected", factory.Clock.GetUtcNow()) });

        var noSessionResp = await remoteAccessA.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest("Check workstation without active session", RequireUserConsent: true));
        Assert.Equal(HttpStatusCode.OK, noSessionResp.StatusCode);
        var noSessionOffer = await noSessionResp.Content.ReadFromJsonAsync<RemoteAssistanceOfferResponse>();
        Assert.NotNull(noSessionOffer);
        Assert.False(noSessionOffer.Allowed);
        Assert.Equal("no_active_user_session", noSessionOffer.DenyReason);
        Assert.Null(noSessionOffer.InvitationCommand);

        // Heartbeat: online, active session, ProtectedModeActive = true -> denied
        factory.Clock.Advance(TimeSpan.FromSeconds(10));
        await SendHeartbeatAsync(
            deviceClient,
            bootId,
            "WS-MSRA-01",
            protectedModeActive: true,
            new[] { new ObservedSessionDto(2, "S-1-5-21-ex-a", "Active", factory.Clock.GetUtcNow()) });

        var protectedResp = await remoteAccessA.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest("Assist during protected work", RequireUserConsent: true));
        Assert.Equal(HttpStatusCode.OK, protectedResp.StatusCode);
        var protectedOffer = await protectedResp.Content.ReadFromJsonAsync<RemoteAssistanceOfferResponse>();
        Assert.NotNull(protectedOffer);
        Assert.False(protectedOffer.Allowed);
        Assert.Equal("protected_work_mode_active", protectedOffer.DenyReason);
        Assert.Null(protectedOffer.InvitationCommand);

        // Heartbeat: online, active session, ProtectedModeActive = false
        factory.Clock.Advance(TimeSpan.FromSeconds(10));
        await SendHeartbeatAsync(
            deviceClient,
            bootId,
            "WS-MSRA-01",
            protectedModeActive: false,
            new[] { new ObservedSessionDto(2, "S-1-5-21-ex-a", "Active", factory.Clock.GetUtcNow()) });

        // RequireUserConsent = false -> denied
        var noConsentResp = await remoteAccessA.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest("Attempt unattended remote assistance", RequireUserConsent: false));
        Assert.Equal(HttpStatusCode.OK, noConsentResp.StatusCode);
        var noConsentOffer = await noConsentResp.Content.ReadFromJsonAsync<RemoteAssistanceOfferResponse>();
        Assert.NotNull(noConsentOffer);
        Assert.False(noConsentOffer.Allowed);
        Assert.Equal("user_consent_required", noConsentOffer.DenyReason);
        Assert.Null(noConsentOffer.InvitationCommand);

        // Online + active session + unprotected + consented -> allowed with msra.exe command
        const string allowedReason = "Collaborative troubleshooting of AXIOM plugin configuration";
        var allowedResp = await remoteAccessA.PostAsJsonAsync(
            $"/api/v1/workstations/{ws.DeviceId}/remote-assistance",
            new RemoteAssistanceOfferRequest(allowedReason, RequireUserConsent: true));
        Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);
        var allowedOffer = await allowedResp.Content.ReadFromJsonAsync<RemoteAssistanceOfferResponse>();
        Assert.NotNull(allowedOffer);
        Assert.True(allowedOffer.Allowed);
        Assert.Null(allowedOffer.DenyReason);
        Assert.Equal("UserConsentedMsra", allowedOffer.Mode);
        Assert.Equal("WS-MSRA-01", allowedOffer.Hostname);
        Assert.Equal("msra.exe /offerra WS-MSRA-01", allowedOffer.InvitationCommand);
        Assert.True(allowedOffer.ExpiresAtUtc > factory.Clock.GetUtcNow());
        Assert.NotEmpty(allowedOffer.Warnings);

        // Audit verification
        var auditPage = await auditor.GetFromJsonAsync<PagedResponse<AuditEventDto>>("/api/v1/audit?page=1&pageSize=100");
        Assert.NotNull(auditPage);
        var raAudits = auditPage.Items
            .Where(e => e.Action == "RemoteAssistanceRequested" && e.ObjectId == ws.DeviceId.ToString("D"))
            .ToArray();
        Assert.Equal(4, raAudits.Length);
        Assert.Contains(raAudits, e => e.Result == "Allowed" && (e.SummaryJson?.Contains(allowedReason, StringComparison.Ordinal) ?? false));
        Assert.Equal(3, raAudits.Count(e => e.Result == "Denied"));
    }

    private static WebApplicationFactory<Program> CreateFactoryWithPublishers(HiveServerFactory baseFactory)
    {
        var publisherSettings = new Dictionary<string, string?>
        {
            ["NotificationPublishers:Publishers:0:SourceId"] = "cordon-alert",
            ["NotificationPublishers:Publishers:0:DisplayName"] = "Cordon Alert Suite",
            ["NotificationPublishers:Publishers:0:ApiKeyHashSha256"] =
                NotificationPublisherValidator.ComputeApiKeyHashSha256(CordonAlertKey),
            ["NotificationPublishers:Publishers:0:AllowedTypes:0"] = "CriticalCondition",
            ["NotificationPublishers:Publishers:0:AllowedTypes:1"] = "RequiredAction",
            ["NotificationPublishers:Publishers:0:AllowedTypes:2"] = "Informational",
            ["NotificationPublishers:Publishers:0:AllowedSiteIds:0"] = "site-a",
            ["NotificationPublishers:Publishers:0:AllSitesAccess"] = "false",
            ["NotificationPublishers:Publishers:0:IsEnabled"] = "true",

            ["NotificationPublishers:Publishers:1:SourceId"] = "disabled-pub",
            ["NotificationPublishers:Publishers:1:DisplayName"] = "Disabled Publisher",
            ["NotificationPublishers:Publishers:1:ApiKeyHashSha256"] =
                NotificationPublisherValidator.ComputeApiKeyHashSha256(DisabledPublisherKey),
            ["NotificationPublishers:Publishers:1:AllowedTypes:0"] = "Informational",
            ["NotificationPublishers:Publishers:1:AllSitesAccess"] = "true",
            ["NotificationPublishers:Publishers:1:IsEnabled"] = "false",

            // Malformed entry (missing ApiKeyHashSha256) should be ignored gracefully
            ["NotificationPublishers:Publishers:2:SourceId"] = "malformed-pub",
            ["NotificationPublishers:Publishers:2:DisplayName"] = "Malformed Publisher",
            ["NotificationPublishers:Publishers:2:ApiKeyHashSha256"] = "not-a-valid-sha256"
        };

        return baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(publisherSettings)));
    }

    private static HttpClient CreateUserClient(
        WebApplicationFactory<Program> factory,
        string userSid,
        string roles,
        string sites)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.UserSidHeader, userSid);
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.UserNameHeader, userSid);
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.RolesHeader, roles);
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.SitesHeader, sites);
        return client;
    }

    private static async Task<EnrollDeviceResponse> EnrollDeviceAsync(
        WebApplicationFactory<Program> factory,
        HttpClient adminClient,
        string siteId,
        string hostname,
        string thumbprint,
        string? assetNumber)
    {
        var tokenResp = await adminClient.PostAsJsonAsync(
            "/api/v1/enrollment-tokens",
            new CreateEnrollmentTokenRequest(siteId, 30));
        tokenResp.EnsureSuccessStatusCode();
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;

        using var anon = factory.CreateClient();
        var enrollResp = await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, hostname, thumbprint, assetNumber, "1.2.3"));
        enrollResp.EnsureSuccessStatusCode();
        return (await enrollResp.Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
    }

    private static async Task AssignDeviceAsync(
        HttpClient adminClient,
        Guid deviceId,
        string? assetNumber,
        string? assignedUserSid,
        long expectedRowVersion)
    {
        var resp = await adminClient.PatchAsJsonAsync(
            $"/api/v1/workstations/{deviceId}/assignment",
            new UpdateAssignmentRequest(assetNumber, assignedUserSid, expectedRowVersion));
        resp.EnsureSuccessStatusCode();
    }

    private static async Task SendHeartbeatAsync(
        HttpClient deviceClient,
        Guid bootId,
        string hostname,
        bool protectedModeActive,
        ObservedSessionDto[] sessions)
    {
        var resp = await deviceClient.PostAsJsonAsync(
            "/api/v1/agent/heartbeat",
            new HeartbeatRequest(
                bootId,
                "1.2.3",
                new[] { "telemetry" },
                sessions,
                hostname,
                ProtectedModeActive: protectedModeActive,
                ProtectedModeReason: protectedModeActive ? "Active forensic imaging" : null));
        resp.EnsureSuccessStatusCode();
    }
}
