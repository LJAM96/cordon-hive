using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Infrastructure.Migrations;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class QualityAssuranceIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedQualityAssuranceMigrationAfterSoftwareCentre()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var qaResource = sqlResources.SingleOrDefault(r => r.EndsWith("0017_QualityAssurance.sql", StringComparison.Ordinal));
        Assert.NotNull(qaResource);

        var scIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0016_SoftwareCentre.sql", StringComparison.Ordinal));
        var qaIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0017_QualityAssurance.sql", StringComparison.Ordinal));
        Assert.True(scIdx >= 0 && qaIdx > scIdx);

        using var stream = assembly.GetManifestResourceStream(qaResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS qa_config_profiles", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS qa_validation_records", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS qa_validation_exceptions", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS qa_module_observations", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QualityRegister_IndependentApprovalAsOfDatesExceptionsWithdrawalAndExport_EndToEnd()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");
        using var approver = factory.CreateUserClient("S-1-5-21-qa-approver", "SoftwareApprover", "*");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex1", "Examiner", "site-a");
        using var auditor = factory.CreateUserClient("S-1-5-21-aud-b", "Auditor", "site-b");

        // Enroll workstation in site-a
        var tokenResp = await admin.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest("site-a", 30));
        tokenResp.EnsureSuccessStatusCode();
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;
        using var anon = factory.CreateClient();
        var enrollResp = await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "=EVIL-HOST", "THUMB-QA-01", null, "1.2.3"));
        enrollResp.EnsureSuccessStatusCode();
        var enrolled = (await enrollResp.Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
        using var devClient = factory.CreateDeviceClient("THUMB-QA-01");

        // Create product and release
        var product = (await (await swAdmin.PostAsJsonAsync(
            "/api/v1/software/products",
            new CreateSoftwareProductRequest("QA Forensic Suite", "Cordon", "SemVer", "QA Forensic Suite")))
            .Content.ReadFromJsonAsync<SoftwareProductDto>())!;
        var release = (await (await swAdmin.PostAsJsonAsync(
            "/api/v1/software/releases",
            new CreateSoftwareReleaseRequest(product.ProductId, "5.0.0", "QA-REF-1")))
            .Content.ReadFromJsonAsync<SoftwareReleaseDto>())!;

        // Config profile rejects secret key -> 400
        var badProfileResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/quality/config-profiles",
            new CreateApprovedConfigProfileRequest(product.ProductId, "Bad", new Dictionary<string, string> { ["SecretPassword"] = "1234" }));
        Assert.Equal(HttpStatusCode.BadRequest, badProfileResp.StatusCode);

        var profileResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/quality/config-profiles",
            new CreateApprovedConfigProfileRequest(product.ProductId, "Lab Standard", new Dictionary<string, string> { ["VerifyMode"] = "Strict" }));
        Assert.Equal(HttpStatusCode.Created, profileResp.StatusCode);
        var profile = (await profileResp.Content.ReadFromJsonAsync<ApprovedConfigProfileDto>())!;

        // External report URL rejected -> 400
        var t0 = factory.Clock.GetUtcNow();
        var badRecordResp = await swAdmin.PostAsJsonAsync(
            "/api/v1/quality/validations",
            new CreateValidationRecordRequest(
                product.ProductId,
                release.ReleaseId,
                null,
                [new ValidationModuleSpecDto("engine.dll", "5.0.0", new string('a', 64))],
                "Acquisition",
                "Site-A",
                26100,
                profile.ProfileId,
                "https://evil.example/report.pdf",
                null,
                "NTFS only",
                t0,
                t0.AddDays(30)));
        Assert.Equal(HttpStatusCode.BadRequest, badRecordResp.StatusCode);

        // Submit validation record revision 1
        var rev1Resp = await swAdmin.PostAsJsonAsync(
            "/api/v1/quality/validations",
            new CreateValidationRecordRequest(
                product.ProductId,
                release.ReleaseId,
                null,
                [new ValidationModuleSpecDto("engine.dll", "5.0.0", new string('a', 64))],
                "Acquisition",
                "Site-A",
                26100,
                profile.ProfileId,
                "internal://reports/QA-2026-001",
                new string('b', 64),
                "NTFS only",
                t0,
                t0.AddDays(30)));
        Assert.Equal(HttpStatusCode.Created, rev1Resp.StatusCode);
        var rev1 = (await rev1Resp.Content.ReadFromJsonAsync<ValidationRecordDto>())!;
        Assert.Equal(1, rev1.RevisionNumber);
        Assert.Equal("UnderReview", rev1.Status);

        // Self-approval denied -> 403
        var selfApproveResp = await swAdmin.PostAsJsonAsync(
            $"/api/v1/quality/validations/{rev1.ValidationRecordId:D}/review",
            new ReviewValidationRecordRequest(Approve: true));
        Assert.Equal(HttpStatusCode.Forbidden, selfApproveResp.StatusCode);

        // Independent SoftwareApprover approves -> 200
        var approveResp = await approver.PostAsJsonAsync(
            $"/api/v1/quality/validations/{rev1.ValidationRecordId:D}/review",
            new ReviewValidationRecordRequest(Approve: true, "Verified in non-evidential suite"));
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        var approvedRev1 = (await approveResp.Content.ReadFromJsonAsync<ValidationRecordDto>())!;
        Assert.Equal("Approved", approvedRev1.Status);

        // Agent submits clean module & config observation at t0 + 1h
        factory.Clock.Advance(TimeSpan.FromHours(1));
        var tObsClean = factory.Clock.GetUtcNow();
        var cleanObsResp = await devClient.PostAsJsonAsync(
            "/api/v1/agent/quality/observations",
            new ModuleIntegrityObservationRequest(
                product.ProductId,
                release.ReleaseId,
                [new ObservedModuleDto("engine.dll", "5.0.0", new string('a', 64), "Cordon QA", "ControlledModuleRead", tObsClean)],
                profile.CanonicalSha256,
                26100,
                tObsClean));
        cleanObsResp.EnsureSuccessStatusCode();

        // Advance clock and record tampered hash observation at t0 + 3h
        factory.Clock.Advance(TimeSpan.FromHours(2));
        var tObsTampered = factory.Clock.GetUtcNow();
        var tamperedObsResp = await devClient.PostAsJsonAsync(
            "/api/v1/agent/quality/observations",
            new ModuleIntegrityObservationRequest(
                product.ProductId,
                release.ReleaseId,
                [new ObservedModuleDto("engine.dll", "5.0.0", new string('f', 64), null, "ControlledModuleRead", tObsTampered)],
                profile.CanonicalSha256,
                26100,
                tObsTampered));
        tamperedObsResp.EnsureSuccessStatusCode();

        // As-of query at tObsClean + 30m shows Compliant!
        var historicalReport = await approver.GetFromJsonAsync<AsOfComplianceReportDto>(
            $"/api/v1/quality/reports/as-of?asOfUtc={Uri.EscapeDataString(tObsClean.AddMinutes(30).ToString("O"))}");
        Assert.NotNull(historicalReport);
        Assert.Contains(historicalReport.Items, i => i.DeviceId == enrolled.DeviceId && i.Status == "Compliant" && i.ObservationGapHours == 0.5);

        // Current as-of query shows IntegrityFailure even if a scoped exception is added!
        await approver.PostAsJsonAsync(
            "/api/v1/quality/exceptions",
            new CreateValidationExceptionRequest("site-a", enrolled.DeviceId, product.ProductId, release.ReleaseId, "Temp test", "S-1-5-21-sw-admin", t0, t0.AddDays(5)));

        var currentReport = await approver.GetFromJsonAsync<AsOfComplianceReportDto>(
            $"/api/v1/quality/reports/as-of?asOfUtc={Uri.EscapeDataString(tObsTampered.ToString("O"))}");
        Assert.Contains(currentReport!.Items, i => i.DeviceId == enrolled.DeviceId && i.Status == "IntegrityFailure");

        // Site scope & role checks on export: Examiner -> 403, Site-B Auditor -> 403 for site-a
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.GetAsync("/api/v1/quality/reports/as-of/export?format=csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.GetAsync("/api/v1/quality/reports/as-of/export?format=csv&siteId=site-a")).StatusCode);

        // Approver CSV export includes no-store, nosniff, formula neutralization, and caveat
        var exportResp = await approver.GetAsync(
            $"/api/v1/quality/reports/as-of/export?format=csv&siteId=site-a&asOfUtc={Uri.EscapeDataString(tObsTampered.ToString("O"))}");
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        Assert.True(exportResp.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", exportResp.Headers.GetValues("X-Content-Type-Options").FirstOrDefault());
        var csv = await exportResp.Content.ReadAsStringAsync();
        Assert.Contains("'=EVIL-HOST", csv, StringComparison.Ordinal);
        Assert.Contains("does not confer ISO/IEC 17025 or FSR compliance", csv, StringComparison.Ordinal);

        // Withdrawal moves status to Withdrawn
        var withdrawResp = await approver.PostAsJsonAsync(
            $"/api/v1/quality/validations/{rev1.ValidationRecordId:D}/withdraw",
            new WithdrawValidationRecordRequest("Vendor advisory defect"));
        Assert.Equal(HttpStatusCode.OK, withdrawResp.StatusCode);
        var afterWithdraw = await approver.GetFromJsonAsync<AsOfComplianceReportDto>(
            $"/api/v1/quality/reports/as-of?asOfUtc={Uri.EscapeDataString(tObsTampered.AddMinutes(1).ToString("O"))}");
        Assert.Contains(afterWithdraw!.Items, i => i.DeviceId == enrolled.DeviceId && i.Status == "Withdrawn");
    }
}
