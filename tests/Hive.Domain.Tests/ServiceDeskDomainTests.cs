using System.Text;
using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Support;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class ServiceDeskDomainTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static ActorIdentity CreateUser(
        string sid = "S-1-5-21-1001",
        IEnumerable<HiveRole>? roles = null,
        IEnumerable<string>? sites = null,
        bool allSites = false) =>
        new(
            UserSid: sid,
            DisplayName: "Operator",
            Roles: new HashSet<HiveRole>(roles ?? []),
            AllowedSiteIds: new HashSet<string>(sites ?? [], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: allSites,
            IsDevice: false,
            DeviceId: null);

    private static ActorIdentity CreateDevice(Guid? deviceId = null, params HiveRole[] roles) =>
        new(
            UserSid: "device",
            DisplayName: "LAB-PC-01",
            Roles: new HashSet<HiveRole>(roles),
            AllowedSiteIds: new HashSet<string>(["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: true,
            IsDevice: true,
            DeviceId: deviceId ?? Guid.NewGuid());

    // -------------------------------------------------------------------------
    // 1. SupportTicketStateMachine
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(SupportTicketType.Incident, false, SupportTicketStatus.New, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketType.FaultReport, false, SupportTicketStatus.New, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketType.Maintenance, false, SupportTicketStatus.New, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketType.EquipmentRequest, true, SupportTicketStatus.AwaitingApproval, TicketApprovalState.Pending)]
    [InlineData(SupportTicketType.AccessOrAccount, true, SupportTicketStatus.AwaitingApproval, TicketApprovalState.Pending)]
    public void StateMachine_ApprovalRequirementsAndInitialState_MatchTicketType(
        SupportTicketType type,
        bool expectedRequiresApproval,
        SupportTicketStatus expectedInitialStatus,
        TicketApprovalState expectedInitialApproval)
    {
        Assert.Equal(expectedRequiresApproval, SupportTicketStateMachine.RequiresApproval(type));

        var (status, approval) = SupportTicketStateMachine.GetInitialWorkflowState(type);
        Assert.Equal(expectedInitialStatus, status);
        Assert.Equal(expectedInitialApproval, approval);
    }

    [Theory]
    [InlineData(SupportTicketStatus.New, SupportTicketStatus.Triaged, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.New, SupportTicketStatus.InProgress, SupportTicketType.FaultReport, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.Triaged, SupportTicketStatus.InProgress, SupportTicketType.Maintenance, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.InProgress, SupportTicketStatus.Resolved, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.Resolved, SupportTicketStatus.Closed, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.Resolved, SupportTicketStatus.InProgress, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.Closed, SupportTicketStatus.InProgress, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.AwaitingApproval, SupportTicketStatus.Approved, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.Approved, SupportTicketStatus.InProgress, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.Approved, SupportTicketStatus.Fulfilled, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.InProgress, SupportTicketStatus.Fulfilled, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.Fulfilled, SupportTicketStatus.Resolved, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.AwaitingApproval, SupportTicketStatus.Rejected, SupportTicketType.EquipmentRequest, TicketApprovalState.Rejected)]
    [InlineData(SupportTicketStatus.Rejected, SupportTicketStatus.Closed, SupportTicketType.AccessOrAccount, TicketApprovalState.Rejected)]
    public void StateMachine_ValidTransitions_AreAllowed(
        SupportTicketStatus from,
        SupportTicketStatus to,
        SupportTicketType type,
        TicketApprovalState approvalState)
    {
        Assert.True(SupportTicketStateMachine.CanTransition(from, to, type, approvalState));
    }

    [Theory]
    [InlineData(SupportTicketStatus.New, SupportTicketStatus.Resolved, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.New, SupportTicketStatus.Fulfilled, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.Closed, SupportTicketStatus.Resolved, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.Rejected, SupportTicketStatus.Approved, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.Rejected, SupportTicketStatus.InProgress, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketStatus.Fulfilled, SupportTicketStatus.InProgress, SupportTicketType.EquipmentRequest, TicketApprovalState.Approved)]
    [InlineData(SupportTicketStatus.New, SupportTicketStatus.New, SupportTicketType.Incident, TicketApprovalState.NotRequired)]
    public void StateMachine_DisallowedGraphTransitions_AreRejected(
        SupportTicketStatus from,
        SupportTicketStatus to,
        SupportTicketType type,
        TicketApprovalState approvalState)
    {
        Assert.False(SupportTicketStateMachine.CanTransition(from, to, type, approvalState));
    }

    [Theory]
    [InlineData(SupportTicketType.EquipmentRequest, SupportTicketStatus.AwaitingApproval, SupportTicketStatus.Approved, TicketApprovalState.Pending)]
    [InlineData(SupportTicketType.EquipmentRequest, SupportTicketStatus.AwaitingApproval, SupportTicketStatus.Approved, TicketApprovalState.Rejected)]
    [InlineData(SupportTicketType.EquipmentRequest, SupportTicketStatus.Approved, SupportTicketStatus.InProgress, TicketApprovalState.Pending)]
    [InlineData(SupportTicketType.EquipmentRequest, SupportTicketStatus.Approved, SupportTicketStatus.Fulfilled, TicketApprovalState.NotRequired)]
    [InlineData(SupportTicketType.AccessOrAccount, SupportTicketStatus.New, SupportTicketStatus.InProgress, TicketApprovalState.Pending)]
    [InlineData(SupportTicketType.AccessOrAccount, SupportTicketStatus.Triaged, SupportTicketStatus.Resolved, TicketApprovalState.Rejected)]
    public void StateMachine_ApprovalRequiredTypes_BlockExecutionWithoutApprovedState(
        SupportTicketType type,
        SupportTicketStatus from,
        SupportTicketStatus to,
        TicketApprovalState approvalState)
    {
        Assert.False(SupportTicketStateMachine.CanTransition(from, to, type, approvalState));
    }

    // -------------------------------------------------------------------------
    // 2. DiagnosticBundleSanitizer
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("S-1-5-21-3623811015-3361044348-30300820-1013", "S-1-***-1013")]
    [InlineData(" S-1-5-18 ", "S-1-***-18")]
    [InlineData("abcdef1234", "***1234")]
    [InlineData("abc", "***")]
    public void Sanitizer_RedactSid_MasksAuthorityAndRetainsTail(string? rawSid, string? expected)
    {
        Assert.Equal(expected, DiagnosticBundleSanitizer.RedactSid(rawSid));
    }

    [Fact]
    public void Sanitizer_SanitizeText_RedactsSecretsUncUserAndEvidencePaths()
    {
        var raw =
            @"User C:\Users\jdoe\AppData\Local\temp.log read \\nas01\forensic-share\case1\image.dd, " +
            @"evidence/2026-001/disk.e01 and exhibit\phone.bin using Bearer abc.def-123 password=SuperSecret! token:tok_999 sig=AABBCC==";

        var sanitized = DiagnosticBundleSanitizer.SanitizeText(raw);

        Assert.NotNull(sanitized);
        Assert.DoesNotContain("jdoe", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nas01", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("forensic-share", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2026-001", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("phone.bin", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc.def-123", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SuperSecret!", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tok_999", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AABBCC==", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\<redacted>", sanitized, StringComparison.Ordinal);
        Assert.Contains(@"\\<redacted-host>\<redacted-share>", sanitized, StringComparison.Ordinal);
        Assert.Contains("<redacted-evidence-path>", sanitized, StringComparison.Ordinal);
        Assert.Contains("<redacted-secret>", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitizer_SanitizeText_TruncatesToMaxFieldLength()
    {
        var oversized = new string('A', DiagnosticBundleSanitizer.MaxFieldLength + 500);

        var sanitized = DiagnosticBundleSanitizer.SanitizeText(oversized);

        Assert.NotNull(sanitized);
        Assert.Equal(DiagnosticBundleSanitizer.MaxFieldLength, sanitized.Length);
    }

    [Fact]
    public void Sanitizer_SanitizePreview_EnforcesOptOutFieldRemovalAndRedactsRemainingFields()
    {
        var deviceId = Guid.NewGuid();
        var preview = new DiagnosticBundlePreviewDto(
            BundleId: "  bundle-01  ",
            DeviceId: deviceId,
            Hostname: "LAB-EXAMINER-04",
            OsVersion: "Windows 11 24H2",
            AgentVersion: "1.4.0",
            CapturedAtUtc: BaseUtc,
            RedactedUserSid: "S-1-5-21-1111-2222-3333-4444",
            NetworkSummary: @"Connected to \\dc01\netlogon with token=xyz123",
            HealthSummary: @"Profile C:\Users\alice\ntuser.dat healthy",
            RecentEventSummary: "Opened casefiles/999/notes.txt",
            IncludedFields:
            [
                "DeviceId",
                "Hostname",
                "OsVersion",
                "AgentVersion",
                "RedactedUserSid",
                "NetworkSummary",
                "HealthSummary",
                "RecentEventSummary",
                "UnknownSecretField"
            ],
            RemovedFields: ["OsVersion"]);

        var sanitized = DiagnosticBundleSanitizer.Sanitize(
            preview,
            optOutFields: ["NetworkSummary", "RecentEventSummary"]);

        Assert.Equal("bundle-01", sanitized.BundleId);
        Assert.Equal(deviceId, sanitized.DeviceId);
        Assert.Equal("LAB-EXAMINER-04", sanitized.Hostname);
        Assert.Null(sanitized.OsVersion);
        Assert.Equal("1.4.0", sanitized.AgentVersion);
        Assert.Equal("S-1-***-4444", sanitized.RedactedUserSid);
        Assert.Null(sanitized.NetworkSummary);
        Assert.Equal(@"Profile C:\Users\<redacted>\ntuser.dat healthy", sanitized.HealthSummary);
        Assert.Null(sanitized.RecentEventSummary);

        Assert.DoesNotContain("OsVersion", sanitized.IncludedFields);
        Assert.DoesNotContain("NetworkSummary", sanitized.IncludedFields);
        Assert.DoesNotContain("RecentEventSummary", sanitized.IncludedFields);
        Assert.DoesNotContain("UnknownSecretField", sanitized.IncludedFields);
        Assert.Contains("Hostname", sanitized.IncludedFields);
        Assert.Contains("HealthSummary", sanitized.IncludedFields);

        Assert.Contains("OsVersion", sanitized.RemovedFields);
        Assert.Contains("NetworkSummary", sanitized.RemovedFields);
        Assert.Contains("RecentEventSummary", sanitized.RemovedFields);
    }

    // -------------------------------------------------------------------------
    // 3. TicketAttachmentValidator
    // -------------------------------------------------------------------------

    [Fact]
    public void AttachmentValidator_AllowsPngJpegTxtLogAndJsonWithMatchingSignatures()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01 };
        var jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        var txt = Encoding.UTF8.GetBytes("Diagnostic output line 1\nLine 2");
        var log = Encoding.UTF8.GetBytes("[2026-11-28] Agent heartbeat ok");
        var json = Encoding.UTF8.GetBytes("""{"status":"ok","count":2}""");

        var pngRes = TicketAttachmentValidator.Validate(@"C:\temp\screenshot.png", png);
        var jpgRes = TicketAttachmentValidator.Validate("photo.jpeg", jpg);
        var txtRes = TicketAttachmentValidator.Validate("notes.txt", txt);
        var logRes = TicketAttachmentValidator.Validate("agent.log", log);
        var jsonRes = TicketAttachmentValidator.Validate("bundle.json", json);

        Assert.True(pngRes.IsAllowed);
        Assert.Equal("screenshot.png", pngRes.SanitizedFileName);
        Assert.Equal("image/png", pngRes.NormalizedContentType);
        Assert.Equal(64, pngRes.Sha256Hex.Length);

        Assert.True(jpgRes.IsAllowed);
        Assert.Equal("image/jpeg", jpgRes.NormalizedContentType);

        Assert.True(txtRes.IsAllowed);
        Assert.Equal("text/plain; charset=utf-8", txtRes.NormalizedContentType);

        Assert.True(logRes.IsAllowed);
        Assert.Equal("text/plain; charset=utf-8", logRes.NormalizedContentType);

        Assert.True(jsonRes.IsAllowed);
        Assert.Equal("application/json; charset=utf-8", jsonRes.NormalizedContentType);
    }

    [Theory]
    [InlineData("malware.exe")]
    [InlineData("collect.ps1")]
    [InlineData("diagram.svg")]
    [InlineData("archive.zip")]
    [InlineData("page.html")]
    [InlineData("script.js")]
    [InlineData("library.dll")]
    public void AttachmentValidator_BlocksDangerousExtensions(string fileName)
    {
        var payload = Encoding.UTF8.GetBytes("harmless-looking text");

        var result = TicketAttachmentValidator.Validate(fileName, payload);

        Assert.False(result.IsAllowed);
        Assert.NotNull(result.RejectionReason);
    }

    [Fact]
    public void AttachmentValidator_BlocksDisguisedExecutableAndScriptPayloads()
    {
        var mzPayload = new byte[] { (byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00 };
        var scriptPayload = Encoding.UTF8.GetBytes("   <script>alert(1)</script>");
        var svgPayload = Encoding.UTF8.GetBytes("  <svg xmlns=\"http://www.w3.org/2000/svg\"></svg>");
        var shebangPayload = Encoding.UTF8.GetBytes("#!/bin/sh\nrm -rf /");
        var mismatchedPng = Encoding.UTF8.GetBytes("not actually a png header");

        Assert.False(TicketAttachmentValidator.Validate("capture.png", mzPayload).IsAllowed);
        Assert.False(TicketAttachmentValidator.Validate("report.txt", mzPayload).IsAllowed);
        Assert.False(TicketAttachmentValidator.Validate("notes.txt", scriptPayload).IsAllowed);
        Assert.False(TicketAttachmentValidator.Validate("notes.txt", svgPayload).IsAllowed);
        Assert.False(TicketAttachmentValidator.Validate("notes.log", shebangPayload).IsAllowed);
        Assert.False(TicketAttachmentValidator.Validate("fake.png", mismatchedPng).IsAllowed);
    }

    [Fact]
    public void AttachmentValidator_BlocksOversizedEmptyAndTraversalPayloads()
    {
        var oversized = new byte[TicketAttachmentValidator.MaxAttachmentBytes + 1];
        oversized[0] = (byte)'A';
        Array.Fill(oversized, (byte)'A');

        var oversizedRes = TicketAttachmentValidator.Validate("large.txt", oversized);
        var emptyRes = TicketAttachmentValidator.Validate("empty.txt", ReadOnlySpan<byte>.Empty);
        var traversalRes = TicketAttachmentValidator.Validate("..secret.txt", Encoding.UTF8.GetBytes("hi"));

        Assert.False(oversizedRes.IsAllowed);
        Assert.False(emptyRes.IsAllowed);
        Assert.False(traversalRes.IsAllowed);
    }

    // -------------------------------------------------------------------------
    // 4. SupportPolicyEvaluator
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(SupportTicketType.Incident)]
    [InlineData(SupportTicketType.FaultReport)]
    [InlineData(SupportTicketType.EquipmentRequest)]
    [InlineData(SupportTicketType.AccessOrAccount)]
    [InlineData(SupportTicketType.Maintenance)]
    public void PolicyEvaluator_NeverAutoRetiresAssetsOnFaultReport(SupportTicketType ticketType)
    {
        Assert.False(SupportPolicyEvaluator.ShouldAutoRetireAssetOnFaultReport(ticketType));
    }

    [Fact]
    public void PolicyEvaluator_EquipmentFulfilment_SupportsPartialAndFullFulfilment()
    {
        var asset1 = Guid.NewGuid();
        var asset2 = Guid.NewGuid();
        var asset3 = Guid.NewGuid();

        var partialPlan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            SupportTicketType.EquipmentRequest,
            SupportTicketStatus.Approved,
            TicketApprovalState.Approved,
            requestedQuantity: 3,
            currentFulfilledQuantity: 0,
            assetIds: [asset1, asset2],
            expectedAssetRowVersions: [1, 4]);

        Assert.True(partialPlan.IsValid);
        Assert.Equal(2, partialPlan.NewFulfilledQuantity);
        Assert.Equal(SupportTicketStatus.InProgress, partialPlan.ResultingTicketStatus);
        Assert.Null(partialPlan.ValidationError);

        var finalPlan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            SupportTicketType.EquipmentRequest,
            SupportTicketStatus.InProgress,
            TicketApprovalState.Approved,
            requestedQuantity: 3,
            currentFulfilledQuantity: partialPlan.NewFulfilledQuantity,
            assetIds: [asset3],
            expectedAssetRowVersions: [2]);

        Assert.True(finalPlan.IsValid);
        Assert.Equal(3, finalPlan.NewFulfilledQuantity);
        Assert.Equal(SupportTicketStatus.Fulfilled, finalPlan.ResultingTicketStatus);
        Assert.Null(finalPlan.ValidationError);
    }

    [Fact]
    public void PolicyEvaluator_EquipmentFulfilment_RejectsDuplicatesMismatchedVersionsAndOverFulfilment()
    {
        var duplicateId = Guid.NewGuid();

        var duplicatePlan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            SupportTicketType.EquipmentRequest,
            SupportTicketStatus.Approved,
            TicketApprovalState.Approved,
            requestedQuantity: 2,
            currentFulfilledQuantity: 0,
            assetIds: [duplicateId, duplicateId],
            expectedAssetRowVersions: [1, 1]);

        Assert.False(duplicatePlan.IsValid);
        Assert.Contains("Duplicate", duplicatePlan.ValidationError, StringComparison.OrdinalIgnoreCase);

        var mismatchPlan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            SupportTicketType.EquipmentRequest,
            SupportTicketStatus.Approved,
            TicketApprovalState.Approved,
            requestedQuantity: 2,
            currentFulfilledQuantity: 0,
            assetIds: [Guid.NewGuid(), Guid.NewGuid()],
            expectedAssetRowVersions: [1]);

        Assert.False(mismatchPlan.IsValid);
        Assert.Contains("row versions", mismatchPlan.ValidationError, StringComparison.OrdinalIgnoreCase);

        var overFulfillPlan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            SupportTicketType.EquipmentRequest,
            SupportTicketStatus.InProgress,
            TicketApprovalState.Approved,
            requestedQuantity: 2,
            currentFulfilledQuantity: 1,
            assetIds: [Guid.NewGuid(), Guid.NewGuid()],
            expectedAssetRowVersions: [1, 2]);

        Assert.False(overFulfillPlan.IsValid);
        Assert.Contains("exceed", overFulfillPlan.ValidationError, StringComparison.OrdinalIgnoreCase);

        var unapprovedPlan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            SupportTicketType.EquipmentRequest,
            SupportTicketStatus.AwaitingApproval,
            TicketApprovalState.Pending,
            requestedQuantity: 1,
            currentFulfilledQuantity: 0,
            assetIds: [Guid.NewGuid()],
            expectedAssetRowVersions: [1]);

        Assert.False(unapprovedPlan.IsValid);
        Assert.Contains("approved", unapprovedPlan.ValidationError, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 5. ScopeAuthorizationService (Support Desk)
    // -------------------------------------------------------------------------

    [Fact]
    public void ScopeAuthorization_CanViewTicket_EnforcesOwnershipAndPrivilegedSiteScope()
    {
        var examiner = CreateUser(sid: "S-1-5-21-2001", roles: [HiveRole.Examiner], sites: ["site-a"]);
        var supervisor = CreateUser(sid: "S-1-5-21-3001", roles: [HiveRole.Supervisor], sites: ["site-a"]);
        var auditor = CreateUser(sid: "S-1-5-21-4001", roles: [HiveRole.Auditor], sites: ["site-a"]);
        var adminAllSites = CreateUser(sid: "S-1-5-21-5001", roles: [HiveRole.Administrator], allSites: true);

        Assert.True(ScopeAuthorizationService.CanViewTicket(examiner, "site-a", "s-1-5-21-2001"));
        Assert.False(ScopeAuthorizationService.CanViewTicket(examiner, "site-a", "S-1-5-21-2002"));
        Assert.False(ScopeAuthorizationService.CanViewTicket(examiner, "site-b", "S-1-5-21-2001"));

        Assert.True(ScopeAuthorizationService.CanViewTicket(supervisor, "site-a", "S-1-5-21-9999"));
        Assert.False(ScopeAuthorizationService.CanViewTicket(supervisor, "site-b", "S-1-5-21-9999"));
        Assert.True(ScopeAuthorizationService.CanViewTicket(auditor, "site-a", "S-1-5-21-9999"));
        Assert.True(ScopeAuthorizationService.CanViewTicket(adminAllSites, "site-b", "S-1-5-21-9999"));
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.Supervisor, true)]
    [InlineData(HiveRole.Auditor, false)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.SoftwareAdmin, false)]
    [InlineData(HiveRole.SoftwareApprover, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorization_CanManageSupportQueue_RestrictsToSupervisorAndAdminInSite(
        HiveRole role,
        bool expectedAllowedInSite)
    {
        var actor = CreateUser(roles: [role], sites: ["site-a"]);

        Assert.Equal(expectedAllowedInSite, ScopeAuthorizationService.CanManageSupportQueue(actor, "site-a"));
        Assert.False(ScopeAuthorizationService.CanManageSupportQueue(actor, "site-b"));
        Assert.False(ScopeAuthorizationService.CanManageSupportQueue(actor, " "));
    }

    [Fact]
    public void ScopeAuthorization_CanApproveSupportRequest_RejectsSelfApprovalAndEnforcesRoleAndSite()
    {
        var supervisor = CreateUser(sid: "S-1-5-21-3001", roles: [HiveRole.Supervisor], sites: ["site-a"]);
        var admin = CreateUser(sid: "S-1-5-21-5001", roles: [HiveRole.Administrator], sites: ["site-a"]);
        var auditor = CreateUser(sid: "S-1-5-21-4001", roles: [HiveRole.Auditor], sites: ["site-a"]);
        var examiner = CreateUser(sid: "S-1-5-21-2001", roles: [HiveRole.Examiner], sites: ["site-a"]);

        // Dual-control: cannot approve own request (case-insensitive SID check)
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(supervisor, "site-a", "S-1-5-21-3001"));
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(admin, "site-a", "s-1-5-21-5001"));
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(admin, "site-a", " "));

        // Valid approval of another user's request within allowed site
        Assert.True(ScopeAuthorizationService.CanApproveSupportRequest(supervisor, "site-a", "S-1-5-21-2001"));
        Assert.True(ScopeAuthorizationService.CanApproveSupportRequest(admin, "site-a", "S-1-5-21-2001"));

        // Wrong site or non-approver role
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(supervisor, "site-b", "S-1-5-21-2001"));
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(auditor, "site-a", "S-1-5-21-2001"));
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(examiner, "site-a", "S-1-5-21-3001"));
    }

    [Fact]
    public void ScopeAuthorization_DeviceAndRolelessActors_AreDeniedSupportCapabilities()
    {
        var device = CreateDevice(roles: Enum.GetValues<HiveRole>());
        var roleless = CreateUser(roles: [], sites: ["site-a"], allSites: true);

        Assert.False(ScopeAuthorizationService.CanViewTicket(device, "site-a", "device"));
        Assert.False(ScopeAuthorizationService.CanManageSupportQueue(device, "site-a"));
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(device, "site-a", "S-1-5-21-2001"));

        Assert.False(ScopeAuthorizationService.CanViewTicket(roleless, "site-a", "S-1-5-21-2001"));
        Assert.False(ScopeAuthorizationService.CanManageSupportQueue(roleless, "site-a"));
        Assert.False(ScopeAuthorizationService.CanApproveSupportRequest(roleless, "site-a", "S-1-5-21-2001"));
    }
}
