using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Support;
using Hive.Infrastructure.Migrations;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class ServiceDeskIntegrationTests
{
    private static readonly byte[] MinimalPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52
    ];

    [Fact]
    public void MigrationResources_EmbedServiceDeskMigrationAfterAssetManagement()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var serviceDeskResource = sqlResources.SingleOrDefault(r => r.EndsWith("0012_ServiceDesk.sql", StringComparison.Ordinal));
        Assert.NotNull(serviceDeskResource);

        var assetIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0011_AssetManagement.sql", StringComparison.Ordinal));
        var serviceDeskIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0012_ServiceDesk.sql", StringComparison.Ordinal));
        Assert.True(assetIdx >= 0 && serviceDeskIdx > assetIdx);

        using var stream = assembly.GetManifestResourceStream(serviceDeskResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS support_tickets", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS support_ticket_comments", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS support_ticket_events", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS support_ticket_attachments", sql, StringComparison.Ordinal);
        Assert.Contains("ux_support_tickets_client_draft", sql, StringComparison.Ordinal);
        Assert.Contains("payload_bytes BYTEA", sql, StringComparison.Ordinal);
        Assert.Contains("sha256_hex", sql, StringComparison.Ordinal);
        Assert.Contains("quarantine_status", sql, StringComparison.Ordinal);
        Assert.Contains("scanner_engine", sql, StringComparison.Ordinal);
        Assert.Contains("row_version BIGINT NOT NULL DEFAULT 1", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateTicket_EnforcesClientDraftIdempotency_SanitizesBundle_AndDoesNotAutoRetireFaultAsset()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a");
        using var examiner = factory.CreateUserClient("S-1-5-21-1000-1001", "Examiner", "site-a", "Examiner One");

        // Create and allocate an asset linked to examiner
        var asset = await CreateAndMakeAvailableAsync(admin, "WB-FAULT-01", nameof(AssetCategory.ForensicWriteBlocker), "site-a");
        var transferResp = await admin.PostAsJsonAsync(
            $"/api/v1/assets/{asset.AssetId:D}/transfer",
            new TransferAssetRequest("S-1-5-21-1000-1001", null, "Bench-04", "Issued to examiner", asset.RowVersion));
        transferResp.EnsureSuccessStatusCode();
        var allocatedAsset = (await transferResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
        Assert.Equal("Allocated", allocatedAsset.Status);

        var bundle = new DiagnosticBundlePreviewDto(
            BundleId: "bundle-01",
            DeviceId: null,
            Hostname: @"WS-LAB-01 from C:\Users\jdoe\Desktop",
            OsVersion: "Windows 11 24H2",
            AgentVersion: "1.4.0",
            CapturedAtUtc: factory.Clock.GetUtcNow(),
            RedactedUserSid: "S-1-5-21-999-1001",
            NetworkSummary: @"Mapped \\fileserver\restricted_share with Bearer abcdef123456",
            HealthSummary: @"Read error at evidence\case-2026\disk.e01",
            RecentEventSummary: "password=SuperSecretValue123",
            IncludedFields: ["Hostname", "OsVersion", "AgentVersion", "RedactedUserSid", "NetworkSummary", "HealthSummary", "RecentEventSummary"],
            RemovedFields: ["RecentEventSummary"]);

        var request = new CreateSupportTicketRequest(
            SiteId: "site-a",
            TicketType: nameof(SupportTicketType.FaultReport),
            Severity: nameof(SupportTicketSeverity.High),
            Title: "Write blocker intermittent disconnect",
            Description: "USB-C port drops link under load.",
            AssetId: allocatedAsset.AssetId,
            DiagnosticBundle: bundle,
            ClientDraftId: "draft-fault-001");

        var createResp1 = await examiner.PostAsJsonAsync("/api/v1/support/tickets", request);
        Assert.Equal(HttpStatusCode.Created, createResp1.StatusCode);
        var created1 = (await createResp1.Content.ReadFromJsonAsync<SupportTicketDto>())!;

        Assert.Equal("New", created1.Status);
        Assert.Equal("NotRequired", created1.ApprovalState);
        Assert.NotNull(created1.DiagnosticBundle);
        Assert.DoesNotContain("jdoe", created1.DiagnosticBundle!.Hostname!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\<redacted>", created1.DiagnosticBundle.Hostname!, StringComparison.Ordinal);
        Assert.DoesNotContain("fileserver", created1.DiagnosticBundle.NetworkSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abcdef123456", created1.DiagnosticBundle.NetworkSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<redacted-secret>", created1.DiagnosticBundle.NetworkSummary!, StringComparison.Ordinal);
        Assert.Contains("<redacted-evidence-path>", created1.DiagnosticBundle.HealthSummary!, StringComparison.Ordinal);
        Assert.Equal("S-1-***-1001", created1.DiagnosticBundle.RedactedUserSid);
        Assert.Null(created1.DiagnosticBundle.RecentEventSummary);

        // Idempotent replay with same ClientDraftId returns same ticket and does not create a duplicate
        var createResp2 = await examiner.PostAsJsonAsync("/api/v1/support/tickets", request);
        Assert.Equal(HttpStatusCode.OK, createResp2.StatusCode);
        var created2 = (await createResp2.Content.ReadFromJsonAsync<SupportTicketDto>())!;
        Assert.Equal(created1.TicketId, created2.TicketId);
        Assert.Equal(created1.TicketNumber, created2.TicketNumber);

        var list = await examiner.GetFromJsonAsync<SupportTicketDto[]>("/api/v1/support/tickets");
        Assert.NotNull(list);
        Assert.Single(list);

        // Fault ticket MUST NOT auto-retire or mutate linked asset
        var assetAfter = await admin.GetFromJsonAsync<AssetDetailDto>($"/api/v1/assets/{allocatedAsset.AssetId:D}");
        Assert.NotNull(assetAfter);
        Assert.Equal("Allocated", assetAfter.Status);
        Assert.Equal(allocatedAsset.RowVersion, assetAfter.RowVersion);
    }

    [Fact]
    public async Task Comments_HideInternalNotesFromExaminer_AndBlockExaminerFromCreatingInternalNotes()
    {
        await using var factory = new HiveServerFactory();
        using var examiner1 = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a", "Examiner 1");
        using var examiner2 = factory.CreateUserClient("S-1-5-21-ex2", "Examiner", "site-a", "Examiner 2");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a", "Supervisor");

        var createResp = await examiner1.PostAsJsonAsync(
            "/api/v1/support/tickets",
            new CreateSupportTicketRequest(
                "site-a",
                nameof(SupportTicketType.Incident),
                nameof(SupportTicketSeverity.Medium),
                "Forensic tool licence expired",
                "Cannot launch imaging tool."));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var ticket = (await createResp.Content.ReadFromJsonAsync<SupportTicketDto>())!;

        // Examiner cannot create internal note -> 403
        var forbiddenInternalResp = await examiner1.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/comments",
            new AddTicketCommentRequest("Internal triage note attempt", IsInternalNote: true));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenInternalResp.StatusCode);

        // Examiner CAN create public comment -> 201
        var publicCommentResp = await examiner1.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/comments",
            new AddTicketCommentRequest("Occurs on Bench-02.", IsInternalNote: false));
        Assert.Equal(HttpStatusCode.Created, publicCommentResp.StatusCode);

        // Supervisor CAN create internal note -> 201
        var internalNoteResp = await supervisor.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/comments",
            new AddTicketCommentRequest("SECRET INTERNAL TRIAGE: dongle firmware mismatch", IsInternalNote: true));
        Assert.Equal(HttpStatusCode.Created, internalNoteResp.StatusCode);

        // Examiner detail & list see ONLY public comment (internal note hidden)
        var examinerDetail = await examiner1.GetFromJsonAsync<SupportTicketDto>($"/api/v1/support/tickets/{ticket.TicketId:D}");
        Assert.NotNull(examinerDetail);
        var examinerComment = Assert.Single(examinerDetail.Comments);
        Assert.False(examinerComment.IsInternalNote);
        Assert.DoesNotContain(examinerDetail.Comments, c => c.Body.Contains("SECRET INTERNAL TRIAGE", StringComparison.Ordinal));

        var examinerList = await examiner1.GetFromJsonAsync<SupportTicketDto[]>("/api/v1/support/tickets");
        Assert.NotNull(examinerList);
        Assert.Single(Assert.Single(examinerList).Comments);

        // Other examiner cannot view ticket -> 403
        var otherExaminerResp = await examiner2.GetAsync($"/api/v1/support/tickets/{ticket.TicketId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, otherExaminerResp.StatusCode);

        // Supervisor sees BOTH public and internal comments
        var supDetail = await supervisor.GetFromJsonAsync<SupportTicketDto>($"/api/v1/support/tickets/{ticket.TicketId:D}");
        Assert.NotNull(supDetail);
        Assert.Equal(2, supDetail.Comments.Count);
        Assert.Contains(supDetail.Comments, c => c.IsInternalNote && c.Body.Contains("SECRET INTERNAL TRIAGE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EquipmentRequest_DeniesSelfApproval_SupportsDualControlApproval_PartialAndFullFulfilment_AndDetectsStaleRowVersions()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "site-a", "Admin");
        using var supervisorReporter = factory.CreateUserClient("S-1-5-21-sup-req", "Supervisor", "site-a", "Supervisor Requester");
        using var supervisorApprover = factory.CreateUserClient("S-1-5-21-sup-app", "Supervisor", "site-a", "Supervisor Approver");

        var asset1 = await CreateAndMakeAvailableAsync(admin, "DONGLE-REQ-01", nameof(AssetCategory.LicenceDongle), "site-a");
        var asset2 = await CreateAndMakeAvailableAsync(admin, "DONGLE-REQ-02", nameof(AssetCategory.LicenceDongle), "site-a");

        // Supervisor submits their own EquipmentRequest for 2 dongles
        var createResp = await supervisorReporter.PostAsJsonAsync(
            "/api/v1/support/tickets",
            new CreateSupportTicketRequest(
                SiteId: "site-a",
                TicketType: nameof(SupportTicketType.EquipmentRequest),
                Severity: nameof(SupportTicketSeverity.Medium),
                Title: "Request 2 UFED dongles",
                Description: "Needed for mobile extraction team.",
                RequestedAssetCategory: nameof(AssetCategory.LicenceDongle),
                RequestedQuantity: 2));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var ticket = (await createResp.Content.ReadFromJsonAsync<SupportTicketDto>())!;
        Assert.Equal("AwaitingApproval", ticket.Status);
        Assert.Equal("Pending", ticket.ApprovalState);

        // Reporter CANNOT self-approve own EquipmentRequest -> 403 Forbidden
        var selfApproveResp = await supervisorReporter.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/approve",
            new ApproveTicketRequest(true, "Self approving", ticket.RowVersion));
        Assert.Equal(HttpStatusCode.Forbidden, selfApproveResp.StatusCode);

        // Cannot bypass approval via workflow transition -> 409 Conflict
        var bypassResp = await supervisorApprover.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/workflow",
            new UpdateTicketWorkflowRequest(nameof(SupportTicketStatus.InProgress), null, "Skip approval", ticket.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, bypassResp.StatusCode);

        // Cannot fulfill before approval -> 409 Conflict
        var unapprovedFulfillResp = await admin.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/fulfill-equipment",
            new FulfillEquipmentRequest([asset1.AssetId], [asset1.RowVersion], "S-1-5-21-sup-req", null, "Bench-10", "Unapproved", ticket.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, unapprovedFulfillResp.StatusCode);

        // Stale RowVersion on approve -> 409 Conflict
        var staleApproveResp = await supervisorApprover.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/approve",
            new ApproveTicketRequest(true, "Stale version", ticket.RowVersion + 99));
        Assert.Equal(HttpStatusCode.Conflict, staleApproveResp.StatusCode);

        // Different Supervisor approves -> 200 OK
        var approveResp = await supervisorApprover.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/approve",
            new ApproveTicketRequest(true, "Operational need verified", ticket.RowVersion));
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        ticket = (await approveResp.Content.ReadFromJsonAsync<SupportTicketDto>())!;
        Assert.Equal("Approved", ticket.Status);
        Assert.Equal("Approved", ticket.ApprovalState);
        Assert.Equal("S-1-5-21-sup-app", ticket.ApprovedByUserSid);

        // Partial fulfilment (1 of 2) -> InProgress, asset1 Allocated
        var partialResp = await admin.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/fulfill-equipment",
            new FulfillEquipmentRequest(
                [asset1.AssetId],
                [asset1.RowVersion],
                "S-1-5-21-sup-req",
                null,
                "Lab-Bench-10",
                "Partial issue 1/2",
                ticket.RowVersion));
        Assert.Equal(HttpStatusCode.OK, partialResp.StatusCode);
        var partialTicket = (await partialResp.Content.ReadFromJsonAsync<SupportTicketDto>())!;
        Assert.Equal("InProgress", partialTicket.Status);
        Assert.Equal(1, partialTicket.FulfilledQuantity);

        var asset1After = await admin.GetFromJsonAsync<AssetDetailDto>($"/api/v1/assets/{asset1.AssetId:D}");
        Assert.NotNull(asset1After);
        Assert.Equal("Allocated", asset1After.Status);
        Assert.Equal("S-1-5-21-sup-req", asset1After.AllocatedUserSid);
        Assert.Equal("Lab-Bench-10", asset1After.LocationLabel);

        // Stale ticket RowVersion on fulfill -> 409 Conflict
        var staleTicketFulfill = await admin.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/fulfill-equipment",
            new FulfillEquipmentRequest(
                [asset2.AssetId],
                [asset2.RowVersion],
                "S-1-5-21-sup-req",
                null,
                "Lab-Bench-10",
                "Stale ticket version",
                ticket.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, staleTicketFulfill.StatusCode);

        // Stale asset RowVersion on fulfill -> 409 Conflict
        var staleAssetFulfill = await admin.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/fulfill-equipment",
            new FulfillEquipmentRequest(
                [asset2.AssetId],
                [asset2.RowVersion + 5],
                "S-1-5-21-sup-req",
                null,
                "Lab-Bench-10",
                "Stale asset version",
                partialTicket.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, staleAssetFulfill.StatusCode);

        // Complete fulfilment (2 of 2) -> Fulfilled, asset2 Allocated
        var fullResp = await admin.PostAsJsonAsync(
            $"/api/v1/support/tickets/{ticket.TicketId:D}/fulfill-equipment",
            new FulfillEquipmentRequest(
                [asset2.AssetId],
                [asset2.RowVersion],
                "S-1-5-21-sup-req",
                null,
                "Lab-Bench-10",
                "Final issue 2/2",
                partialTicket.RowVersion));
        Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
        var fullTicket = (await fullResp.Content.ReadFromJsonAsync<SupportTicketDto>())!;
        Assert.Equal("Fulfilled", fullTicket.Status);
        Assert.Equal(2, fullTicket.FulfilledQuantity);

        var asset2After = await admin.GetFromJsonAsync<AssetDetailDto>($"/api/v1/assets/{asset2.AssetId:D}");
        Assert.NotNull(asset2After);
        Assert.Equal("Allocated", asset2After.Status);
        Assert.Equal("S-1-5-21-sup-req", asset2After.AllocatedUserSid);
    }

    [Fact]
    public async Task Attachments_RejectExecutables_FailClosedWhenScannerUnavailable_BlockQuarantined_AndSetSecurityHeadersWhenClean()
    {
        // 1. Default factory uses UnavailableMalwareScanner (fail-closed -> 503)
        await using (var defaultFactory = new HiveServerFactory())
        {
            using var examiner = defaultFactory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");
            var ticket = await CreateBasicTicketAsync(examiner, "site-a");

            // Blocked .exe extension -> 400
            var exeResp = await UploadFileAsync(examiner, ticket.TicketId, "payload.exe", "application/octet-stream", [(byte)'M', (byte)'Z', 0x90, 0x00]);
            Assert.Equal(HttpStatusCode.BadRequest, exeResp.StatusCode);

            // Disguised .png with MZ executable header -> 400
            var disguisedResp = await UploadFileAsync(examiner, ticket.TicketId, "screenshot.png", "image/png", [(byte)'M', (byte)'Z', 0x90, 0x00, 0x01, 0x02, 0x03, 0x04]);
            Assert.Equal(HttpStatusCode.BadRequest, disguisedResp.StatusCode);

            // Valid PNG with default UnavailableMalwareScanner -> 503 Service Unavailable
            var unavailableResp = await UploadFileAsync(examiner, ticket.TicketId, "screenshot.png", "image/png", MinimalPngBytes);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailableResp.StatusCode);
        }

        // 2. Test scanner that quarantines files named "infected.*" and marks others Clean
        await using var scannedFactory = new HiveServerFactoryWithScanner(new StubMalwareScanner());
        using var user = scannedFactory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");
        var scannedTicket = await CreateBasicTicketAsync(user, "site-a");

        // Quarantined upload -> persisted as Quarantined, upload returns 422, download blocked with 409
        var quarantinedUpload = await UploadFileAsync(
            user,
            scannedTicket.TicketId,
            "infected.log",
            "text/plain",
            Encoding.UTF8.GetBytes("suspicious diagnostic signature"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, quarantinedUpload.StatusCode);

        var ticketWithQuarantined = await user.GetFromJsonAsync<SupportTicketDto>($"/api/v1/support/tickets/{scannedTicket.TicketId:D}");
        Assert.NotNull(ticketWithQuarantined);
        var quarantinedAttachment = Assert.Single(ticketWithQuarantined.Attachments);
        Assert.Equal("Quarantined", quarantinedAttachment.QuarantineStatus);
        Assert.Equal("StubTestAV", quarantinedAttachment.ScannerEngine);

        var blockedDownload = await user.GetAsync(
            $"/api/v1/support/tickets/{scannedTicket.TicketId:D}/attachments/{quarantinedAttachment.AttachmentId:D}/content");
        Assert.Equal(HttpStatusCode.Conflict, blockedDownload.StatusCode);

        // Clean upload -> 201 Created, download succeeds with Cache-Control: no-store and X-Content-Type-Options: nosniff
        var cleanUpload = await UploadFileAsync(
            user,
            scannedTicket.TicketId,
            "bench-photo.png",
            "image/png",
            MinimalPngBytes);
        Assert.Equal(HttpStatusCode.Created, cleanUpload.StatusCode);
        var cleanAttachment = (await cleanUpload.Content.ReadFromJsonAsync<TicketAttachmentDto>())!;
        Assert.Equal("Clean", cleanAttachment.QuarantineStatus);
        Assert.Equal("StubTestAV", cleanAttachment.ScannerEngine);

        var downloadResp = await user.GetAsync(
            $"/api/v1/support/tickets/{scannedTicket.TicketId:D}/attachments/{cleanAttachment.AttachmentId:D}/content");
        Assert.Equal(HttpStatusCode.OK, downloadResp.StatusCode);
        Assert.True(downloadResp.Headers.CacheControl?.NoStore ?? false);
        Assert.True(downloadResp.Headers.TryGetValues("X-Content-Type-Options", out var nosniffValues));
        Assert.Contains("nosniff", nosniffValues, StringComparer.OrdinalIgnoreCase);

        var downloadedBytes = await downloadResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(MinimalPngBytes, downloadedBytes);
    }

    private static async Task<SupportTicketDto> CreateBasicTicketAsync(HttpClient client, string siteId)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/v1/support/tickets",
            new CreateSupportTicketRequest(
                siteId,
                nameof(SupportTicketType.Incident),
                nameof(SupportTicketSeverity.Low),
                "Test attachment ticket",
                "Testing attachment handling."));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SupportTicketDto>())!;
    }

    private static async Task<HttpResponseMessage> UploadFileAsync(
        HttpClient client,
        Guid ticketId,
        string fileName,
        string contentType,
        byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "file", fileName);
        return await client.PostAsync($"/api/v1/support/tickets/{ticketId:D}/attachments", form);
    }

    private static async Task<AssetDetailDto> CreateAndMakeAvailableAsync(
        HttpClient client,
        string assetNumber,
        string category,
        string siteId)
    {
        var createResp = await client.PostAsJsonAsync(
            "/api/v1/assets",
            new CreateAssetRequest(assetNumber, category, siteId, "Cellebrite", "UFED", $"SN-{assetNumber}"));
        createResp.EnsureSuccessStatusCode();
        var created = (await createResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;

        var transitionResp = await client.PostAsJsonAsync(
            $"/api/v1/assets/{created.AssetId:D}/transition",
            new TransitionAssetStatusRequest(nameof(AssetStatus.Available), "Commissioned", created.RowVersion));
        transitionResp.EnsureSuccessStatusCode();
        return (await transitionResp.Content.ReadFromJsonAsync<AssetDetailDto>())!;
    }

    private sealed class StubMalwareScanner : IAttachmentMalwareScanner
    {
        public Task<(bool ScannerAvailable, bool IsClean, string ScannerEngine, string? Detail)> ScanAsync(
            string fileName,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default)
        {
            var isInfected = fileName.StartsWith("infected", StringComparison.OrdinalIgnoreCase);
            return Task.FromResult<(bool, bool, string, string?)>((
                true,
                !isInfected,
                "StubTestAV",
                isInfected ? "Test malware signature detected." : null));
        }
    }

    private sealed class HiveServerFactoryWithScanner : WebApplicationFactory<Program>
    {
        private readonly IAttachmentMalwareScanner _scanner;

        public HiveServerFactoryWithScanner(IAttachmentMalwareScanner scanner)
        {
            _scanner = scanner;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Storage:Provider", "InMemory");
            builder.UseSetting("Authentication:EnableTestingHeaderAuth", "true");
            builder.UseSetting("EscrowVault:MasterKey", "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAttachmentMalwareScanner>();
                services.AddSingleton(_scanner);
            });
        }

        public HttpClient CreateUserClient(string userSid, string roles, string sites)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.UserSidHeader, userSid);
            client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.UserNameHeader, userSid);
            client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.RolesHeader, roles);
            client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.SitesHeader, sites);
            return client;
        }
    }
}
