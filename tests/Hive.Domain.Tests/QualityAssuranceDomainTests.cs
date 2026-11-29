using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Software;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class QualityAssuranceDomainTests
{
    private static readonly DateTimeOffset NowUtc = new(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);

    private static ValidationRecord CreateApprovedRecord(Guid? configProfileId = null) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            RevisionNumber: 1,
            SupersedesRecordId: null,
            Modules:
            [
                new ValidationModuleSpecDto("core.dll", "4.2.1", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
            ],
            IntendedUse: "Forensic image acquisition",
            ValidationScope: "Imaging Lab Suite A",
            TestedOsBuild: 26100,
            ConfigProfileId: configProfileId,
            ReportReference: "QA-2026-042",
            ReportSha256: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            MethodLimitations: "Validated for fixed NTFS imaging only.",
            Status: ValidationRecordStatus.Approved,
            SubmittedBySid: "S-1-5-21-submitter",
            ApprovedBySid: "S-1-5-21-approver",
            EffectiveFromUtc: NowUtc.AddDays(-10),
            ReviewDueUtc: NowUtc.AddDays(30),
            CreatedAtUtc: NowUtc.AddDays(-11),
            ApprovedAtUtc: NowUtc.AddDays(-10),
            RevokedAtUtc: null,
            RevokedReason: null);

    [Fact]
    public void IndependentApproval_BlocksSubmitterSelfApprovalAndUnauthorizedExaminer()
    {
        var siteA = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "site-a" };
        var approver = new ActorIdentity("S-1-5-21-qa", "QA Lead", new HashSet<HiveRole> { HiveRole.SoftwareApprover }, siteA, false);
        var admin = new ActorIdentity("S-1-5-21-adm", "Admin", new HashSet<HiveRole> { HiveRole.Administrator }, siteA, false);
        var examiner = new ActorIdentity("S-1-5-21-ex", "Examiner", new HashSet<HiveRole> { HiveRole.Examiner }, siteA, false);

        Assert.False(ScopeAuthorizationService.CanApproveValidationRecord(approver, "S-1-5-21-qa"));
        Assert.False(ScopeAuthorizationService.CanApproveValidationRecord(admin, "S-1-5-21-adm"));
        Assert.True(ScopeAuthorizationService.CanApproveValidationRecord(approver, "S-1-5-21-other"));
        Assert.False(ScopeAuthorizationService.CanManageValidationExceptions(approver, "site-a", "S-1-5-21-qa"));
        Assert.True(ScopeAuthorizationService.CanManageValidationExceptions(approver, "site-a", "S-1-5-21-ex"));
        Assert.False(ScopeAuthorizationService.CanViewQualityRegister(examiner));
        Assert.False(ScopeAuthorizationService.CanExportQualityReport(examiner));
    }

    [Fact]
    public void ConfigProfileAndReportReference_RejectSecretsCasePathsAndExternalUrls()
    {
        Assert.False(ApprovedConfigProfileValidator.ValidateAndComputeDigest(
            new Dictionary<string, string> { ["ApiKey"] = "secret-123" }).IsValid);
        Assert.False(ApprovedConfigProfileValidator.ValidateAndComputeDigest(
            new Dictionary<string, string> { ["Scratch"] = @"C:\Cases\Case01" }).IsValid);

        var ok1 = ApprovedConfigProfileValidator.ValidateAndComputeDigest(
            new Dictionary<string, string> { ["Mode"] = "ReadOnly", ["Hash"] = "SHA256" });
        var ok2 = ApprovedConfigProfileValidator.ValidateAndComputeDigest(
            new Dictionary<string, string> { ["Hash"] = "SHA256", ["Mode"] = "ReadOnly" });
        Assert.True(ok1.IsValid);
        Assert.Equal(ok1.CanonicalSha256, ok2.CanonicalSha256);

        Assert.False(ValidationReportReferenceValidator.Validate("https://external.example/report.pdf").IsValid);
        Assert.False(ValidationReportReferenceValidator.Validate("../../secret.txt").IsValid);
        Assert.True(ValidationReportReferenceValidator.Validate("internal://reports/QA-2026-042").IsValid);
        Assert.True(ValidationReportReferenceValidator.Validate("QA-2026-042").IsValid);
    }

    [Fact]
    public void ComplianceEvaluator_DetectsModuleHashConfigOsReviewExpiryWithdrawnAndNonOverridableIntegrity()
    {
        var profileId = Guid.NewGuid();
        var record = CreateApprovedRecord(profileId);
        var profile = new ApprovedConfigProfile(
            profileId,
            record.ProductId,
            "Standard Config",
            new Dictionary<string, string> { ["Mode"] = "ReadOnly" },
            "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
            "S-1-5-21-submitter",
            NowUtc.AddDays(-12));

        var deviceId = Guid.NewGuid();
        var validObs = new ModuleIntegrityObservationRecord(
            Guid.NewGuid(),
            deviceId,
            record.ProductId,
            record.ReleaseId,
            [new ObservedModuleDto("core.dll", "4.2.1", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null, "ControlledModuleRead", NowUtc.AddHours(-2))],
            profile.CanonicalSha256,
            26100,
            NowUtc.AddHours(-2),
            NowUtc.AddHours(-2));

        var compliant = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", record, profile, validObs, [], NowUtc);
        Assert.Equal(QualityComplianceStatus.Compliant, compliant.Status);
        Assert.Equal(2.0, compliant.ObservationGapHours);

        // Hash mismatch => IntegrityFailure; scoped exception MUST NOT waive IntegrityFailure
        var tamperedObs = validObs with
        {
            Modules = [new ObservedModuleDto("core.dll", "4.2.1", "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", null, "ControlledModuleRead", NowUtc.AddHours(-1))]
        };
        var activeException = new ValidationException(
            Guid.NewGuid(), "site-a", deviceId, record.ProductId, record.ReleaseId,
            "Temporary waiver", "S-1-5-21-req", "S-1-5-21-qa", NowUtc.AddDays(-1), NowUtc.AddDays(7), null, null);

        var integrity = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", record, profile, tamperedObs, [activeException], NowUtc);
        Assert.Equal(QualityComplianceStatus.IntegrityFailure, integrity.Status);
        Assert.Null(integrity.ActiveExceptionId);

        // Version mismatch can be temporarily exempted by valid scoped exception
        var versionMismatchObs = validObs with
        {
            Modules = [new ObservedModuleDto("core.dll", "4.2.0", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null, "ControlledModuleRead", NowUtc.AddHours(-1))]
        };
        var nonCompliant = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", record, profile, versionMismatchObs, [], NowUtc);
        Assert.Equal(QualityComplianceStatus.NonCompliant, nonCompliant.Status);
        var exempt = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", record, profile, versionMismatchObs, [activeException], NowUtc);
        Assert.Equal(QualityComplianceStatus.Exempt, exempt.Status);
        Assert.Equal(activeException.ExceptionId, exempt.ActiveExceptionId);

        // Missing observation -> Unknown
        var unknown = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", record, profile, null, [], NowUtc);
        Assert.Equal(QualityComplianceStatus.Unknown, unknown.Status);

        // Review expiry -> ReviewExpired
        var expiredEval = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", record, profile, validObs, [], NowUtc.AddDays(45));
        Assert.Equal(QualityComplianceStatus.ReviewExpired, expiredEval.Status);

        // Withdrawn release overrides compliance
        var withdrawnRecord = record with { Status = ValidationRecordStatus.Withdrawn, RevokedAtUtc = NowUtc.AddMinutes(-5), RevokedReason = "Defect found" };
        var withdrawnEval = ValidationComplianceEvaluator.Evaluate(deviceId, "site-a", withdrawnRecord, profile, validObs, [activeException], NowUtc);
        Assert.Equal(QualityComplianceStatus.Withdrawn, withdrawnEval.Status);
    }

    [Fact]
    public void ReportExporter_NeutralizesCsvFormulaInjectionAndIncludesStandardCaveats()
    {
        var report = new AsOfComplianceReportDto(
            NowUtc,
            NowUtc,
            "Site:site-a",
            QualityReportExporter.StandardPolicyCaveat,
            [
                new AsOfDeviceComplianceItemDto(
                    Guid.NewGuid(),
                    "=CMD|'/C calc'!A0",
                    "site-a",
                    Guid.NewGuid(),
                    "+MaliciousProduct",
                    Guid.NewGuid(),
                    "NonCompliant",
                    "module_missing",
                    "@SUM(1+1)",
                    NowUtc.AddHours(-3),
                    3.0,
                    "Point-in-time snapshot only.",
                    null)
            ]);

        var csv = QualityReportExporter.ExportCsv(report);
        Assert.Contains("'=CMD", csv, StringComparison.Ordinal);
        Assert.Contains("'+MaliciousProduct", csv, StringComparison.Ordinal);
        Assert.Contains("'@SUM(1+1)", csv, StringComparison.Ordinal);
        Assert.Contains("does not confer ISO/IEC 17025 or FSR compliance", csv, StringComparison.Ordinal);

        var jsonl = QualityReportExporter.ExportJsonLines(report);
        Assert.Contains("\"recordType\":\"header\"", jsonl, StringComparison.Ordinal);
        Assert.Contains("\"recordType\":\"item\"", jsonl, StringComparison.Ordinal);
    }
}
