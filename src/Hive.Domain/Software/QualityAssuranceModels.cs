using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Software;

public enum ValidationRecordStatus
{
    Draft,
    UnderReview,
    Approved,
    Rejected,
    Superseded,
    Withdrawn,
    ExpiredReview
}

public enum QualityComplianceStatus
{
    Compliant,
    NonCompliant,
    IntegrityFailure,
    ReviewExpired,
    Withdrawn,
    Exempt,
    Unknown
}

public sealed record ApprovedConfigProfile(
    Guid ProfileId,
    Guid ProductId,
    string Name,
    IReadOnlyDictionary<string, string> AllowlistedSettings,
    string CanonicalSha256,
    string CreatedBySid,
    DateTimeOffset CreatedAtUtc);

public sealed record ValidationRecord(
    Guid ValidationRecordId,
    Guid ProductId,
    Guid ReleaseId,
    int RevisionNumber,
    Guid? SupersedesRecordId,
    IReadOnlyList<ValidationModuleSpecDto> Modules,
    string IntendedUse,
    string ValidationScope,
    int? TestedOsBuild,
    Guid? ConfigProfileId,
    string? ReportReference,
    string? ReportSha256,
    string MethodLimitations,
    ValidationRecordStatus Status,
    string SubmittedBySid,
    string? ApprovedBySid,
    DateTimeOffset EffectiveFromUtc,
    DateTimeOffset ReviewDueUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedReason);

public sealed record ValidationException(
    Guid ExceptionId,
    string SiteId,
    Guid? DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string Reason,
    string RequestedBySid,
    string ApprovedBySid,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedReason)
{
    public bool IsActiveAt(DateTimeOffset asOfUtc) =>
        RevokedAtUtc is null &&
        asOfUtc >= StartsAtUtc &&
        asOfUtc < ExpiresAtUtc;
}

public sealed record ModuleIntegrityObservationRecord(
    Guid ObservationId,
    Guid DeviceId,
    Guid ProductId,
    Guid? ReleaseId,
    IReadOnlyList<ObservedModuleDto> Modules,
    string? ObservedConfigSha256,
    int? ObservedOsBuild,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset RecordedAtUtc);

public sealed record ValidationComplianceEvaluation(
    QualityComplianceStatus Status,
    string ReasonCode,
    string Reason,
    double? ObservationGapHours,
    string CoverageCaveat,
    Guid? ActiveExceptionId);

/// <summary>
/// Validates approved configuration profiles (blocking secrets and case paths) and computes deterministic SHA-256 digests (V34).
/// </summary>
public static partial class ApprovedConfigProfileValidator
{
    public const int MaxSettingsCount = 200;

    [GeneratedRegex(@"(password|secret|token|apikey|api_key|privatekey|private_key|casepath|evidence|\\\\|c:\\users\\|c:\\cases\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ForbiddenKeyOrValueRegex();

    public static (bool IsValid, string CanonicalSha256, string ReasonCode, string Message) ValidateAndComputeDigest(
        IReadOnlyDictionary<string, string>? settings)
    {
        if (settings is null || settings.Count == 0)
        {
            return (false, string.Empty, "config_profile_empty", "AllowlistedSettings must contain at least one entry.");
        }

        if (settings.Count > MaxSettingsCount)
        {
            return (false, string.Empty, "config_profile_too_large", $"AllowlistedSettings cannot exceed {MaxSettingsCount} entries.");
        }

        var canonicalMap = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in settings)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                return (false, string.Empty, "config_profile_blank_key", "Setting keys cannot be empty.");
            }

            var key = rawKey.Trim();
            var value = (rawValue ?? string.Empty).Trim();

            if (ForbiddenKeyOrValueRegex().IsMatch(key) || ForbiddenKeyOrValueRegex().IsMatch(value))
            {
                return (false, string.Empty, "config_profile_forbidden_content", $"Setting '{key}' contains forbidden secret or case-location content.");
            }

            canonicalMap[key] = value;
        }

        var json = JsonSerializer.Serialize(canonicalMap);
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        return (true, sha, "config_profile_valid", "Approved configuration profile validated.");
    }
}

/// <summary>
/// Allowlists internal QA validation report references, blocking external HTTP/file/script links and path traversal (V34).
/// </summary>
public static partial class ValidationReportReferenceValidator
{
    [GeneratedRegex(@"^((internal://|hive-report://|/reports/)[A-Za-z0-9][A-Za-z0-9._/\-]{0,127}|[A-Za-z0-9][A-Za-z0-9._/\-]{1,127})$", RegexOptions.Compiled)]
    private static partial Regex AllowlistedReferenceRegex();

    [GeneratedRegex(@"(https?://|file://|javascript:|vbscript:|<script)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ForbiddenReferenceRegex();

    public static (bool IsValid, string? NormalizedRef, string ReasonCode, string Message) Validate(string? rawReference)
    {
        if (string.IsNullOrWhiteSpace(rawReference))
        {
            return (true, null, "report_ref_empty", "No report reference specified.");
        }

        var trimmed = rawReference.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            ForbiddenReferenceRegex().IsMatch(trimmed) ||
            !AllowlistedReferenceRegex().IsMatch(trimmed))
        {
            return (false, null, "report_ref_rejected", "ReportReference must use an internal QA identifier, /reports/, hive-report://, or internal:// URI.");
        }

        return (true, trimmed, "report_ref_valid", "Report reference allowed.");
    }
}

/// <summary>
/// Evaluates historical or current QA validation compliance from immutable validation revisions,
/// module/config integrity observations, review due dates, and scoped exceptions (FR25, V34).
/// </summary>
public static class ValidationComplianceEvaluator
{
    public static ValidationComplianceEvaluation Evaluate(
        Guid deviceId,
        string siteId,
        ValidationRecord record,
        ApprovedConfigProfile? expectedProfile,
        ModuleIntegrityObservationRecord? latestObservationAsOf,
        IReadOnlyList<ValidationException> exceptions,
        DateTimeOffset asOfUtc)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(exceptions);

        if (record.Status == ValidationRecordStatus.Withdrawn ||
            (record.RevokedAtUtc.HasValue && record.RevokedAtUtc.Value <= asOfUtc))
        {
            return new ValidationComplianceEvaluation(
                QualityComplianceStatus.Withdrawn,
                "validation_withdrawn",
                string.IsNullOrWhiteSpace(record.RevokedReason)
                    ? "Validation record has been withdrawn."
                    : $"Validation record withdrawn: {record.RevokedReason}",
                ComputeGapHours(asOfUtc, latestObservationAsOf),
                BuildCoverageCaveat(asOfUtc, latestObservationAsOf),
                null);
        }

        if (record.Status != ValidationRecordStatus.Approved ||
            asOfUtc < record.EffectiveFromUtc)
        {
            return new ValidationComplianceEvaluation(
                QualityComplianceStatus.NonCompliant,
                "validation_not_approved",
                $"Validation revision {record.RevisionNumber} is '{record.Status}' (effective {record.EffectiveFromUtc:u}).",
                ComputeGapHours(asOfUtc, latestObservationAsOf),
                BuildCoverageCaveat(asOfUtc, latestObservationAsOf),
                null);
        }

        var gapHours = ComputeGapHours(asOfUtc, latestObservationAsOf);
        var caveat = BuildCoverageCaveat(asOfUtc, latestObservationAsOf);

        if (latestObservationAsOf is null)
        {
            return new ValidationComplianceEvaluation(
                QualityComplianceStatus.Unknown,
                "observation_missing",
                $"No module integrity observation recorded on or before {asOfUtc:u}.",
                null,
                caveat,
                null);
        }

        var observedModules = latestObservationAsOf.Modules
            .ToDictionary(m => m.ModuleName.Trim(), StringComparer.OrdinalIgnoreCase);

        foreach (var expectedModule in record.Modules)
        {
            var key = expectedModule.ModuleName.Trim();
            if (!observedModules.TryGetValue(key, out var observed))
            {
                return ApplyExceptionIfAllowed(
                    deviceId,
                    siteId,
                    record,
                    QualityComplianceStatus.NonCompliant,
                    "module_missing",
                    $"Required module '{expectedModule.ModuleName}' was not observed.",
                    gapHours,
                    caveat,
                    exceptions,
                    asOfUtc);
            }

            if (!string.IsNullOrWhiteSpace(expectedModule.ExpectedSha256))
            {
                if (string.IsNullOrWhiteSpace(observed.ObservedSha256) ||
                    !string.Equals(observed.ObservedSha256.Trim(), expectedModule.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    // Integrity failures are NEVER overridable by scoped exceptions (V34).
                    return new ValidationComplianceEvaluation(
                        QualityComplianceStatus.IntegrityFailure,
                        "module_hash_mismatch",
                        $"SHA-256 mismatch for module '{expectedModule.ModuleName}' (integrity failure cannot be waived by exception).",
                        gapHours,
                        caveat,
                        null);
                }
            }

            if (!string.Equals(
                    observed.ObservedVersion?.Trim(),
                    expectedModule.ExpectedVersion.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return ApplyExceptionIfAllowed(
                    deviceId,
                    siteId,
                    record,
                    QualityComplianceStatus.NonCompliant,
                    "module_version_mismatch",
                    $"Module '{expectedModule.ModuleName}' observed version '{observed.ObservedVersion ?? "Unknown"}' does not match validated '{expectedModule.ExpectedVersion}'.",
                    gapHours,
                    caveat,
                    exceptions,
                    asOfUtc);
            }
        }

        if (record.ConfigProfileId.HasValue)
        {
            if (expectedProfile is null ||
                string.IsNullOrWhiteSpace(latestObservationAsOf.ObservedConfigSha256) ||
                !string.Equals(
                    latestObservationAsOf.ObservedConfigSha256.Trim(),
                    expectedProfile.CanonicalSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                return ApplyExceptionIfAllowed(
                    deviceId,
                    siteId,
                    record,
                    QualityComplianceStatus.NonCompliant,
                    "config_digest_mismatch",
                    "Observed configuration profile digest does not match approved configuration baseline.",
                    gapHours,
                    caveat,
                    exceptions,
                    asOfUtc);
            }
        }

        if (record.TestedOsBuild.HasValue &&
            latestObservationAsOf.ObservedOsBuild.HasValue &&
            latestObservationAsOf.ObservedOsBuild.Value != record.TestedOsBuild.Value)
        {
            return ApplyExceptionIfAllowed(
                deviceId,
                siteId,
                record,
                QualityComplianceStatus.NonCompliant,
                "os_build_mismatch",
                $"Observed OS build {latestObservationAsOf.ObservedOsBuild.Value} differs from validated build {record.TestedOsBuild.Value}.",
                gapHours,
                caveat,
                exceptions,
                asOfUtc);
        }

        if (asOfUtc >= record.ReviewDueUtc)
        {
            return ApplyExceptionIfAllowed(
                deviceId,
                siteId,
                record,
                QualityComplianceStatus.ReviewExpired,
                "validation_review_expired",
                $"Validation review expired at {record.ReviewDueUtc:u}; review reminder does not silently extend approval.",
                gapHours,
                caveat,
                exceptions,
                asOfUtc);
        }

        return new ValidationComplianceEvaluation(
            QualityComplianceStatus.Compliant,
            "validation_compliant",
            $"All validated modules, hashes, and scope checks match revision {record.RevisionNumber}.",
            gapHours,
            caveat,
            null);
    }

    private static ValidationComplianceEvaluation ApplyExceptionIfAllowed(
        Guid deviceId,
        string siteId,
        ValidationRecord record,
        QualityComplianceStatus baseStatus,
        string baseReasonCode,
        string baseReason,
        double? gapHours,
        string caveat,
        IReadOnlyList<ValidationException> exceptions,
        DateTimeOffset asOfUtc)
    {
        var active = exceptions
            .Where(e => e.ProductId == record.ProductId &&
                        e.ReleaseId == record.ReleaseId &&
                        (string.Equals(e.SiteId, "*", StringComparison.Ordinal) ||
                         string.Equals(e.SiteId, siteId, StringComparison.OrdinalIgnoreCase)) &&
                        (e.DeviceId is null || e.DeviceId == deviceId) &&
                        e.IsActiveAt(asOfUtc))
            .OrderByDescending(e => e.DeviceId.HasValue)
            .ThenByDescending(e => e.ExpiresAtUtc)
            .FirstOrDefault();

        if (active is not null)
        {
            return new ValidationComplianceEvaluation(
                QualityComplianceStatus.Exempt,
                "validation_exception_active",
                $"Scoped exception active until {active.ExpiresAtUtc:u}: {active.Reason} (underlying: {baseReasonCode})",
                gapHours,
                caveat,
                active.ExceptionId);
        }

        return new ValidationComplianceEvaluation(baseStatus, baseReasonCode, baseReason, gapHours, caveat, null);
    }

    private static double? ComputeGapHours(DateTimeOffset asOfUtc, ModuleIntegrityObservationRecord? observation) =>
        observation is null ? null : Math.Round(Math.Max(0.0, (asOfUtc - observation.ObservedAtUtc).TotalHours), 2);

    private static string BuildCoverageCaveat(DateTimeOffset asOfUtc, ModuleIntegrityObservationRecord? observation) =>
        observation is null
            ? $"No observation captured on or before {asOfUtc:u}; state unverified."
            : $"Point-in-time snapshot observed {observation.ObservedAtUtc:u} (recorded {observation.RecordedAtUtc:u}); does not establish continuous runtime proof.";
}

/// <summary>
/// Exports QA as-of compliance reports as formula-safe CSV or JSON Lines with mandatory caveats (FR25, V34).
/// </summary>
public static class QualityReportExporter
{
    public const string StandardPolicyCaveat = "Supports quality workflows; does not confer ISO/IEC 17025 or FSR compliance.";

    private static readonly JsonSerializerOptions JsonLineOptions = new(JsonSerializerDefaults.Web);

    public static string NeutralizeCsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        var normalized = value.Replace("\r\n", " ", StringComparison.Ordinal)
                              .Replace('\r', ' ')
                              .Replace('\n', ' ');

        var first = normalized[0];
        if (first is '=' or '+' or '-' or '@' or '\t')
        {
            normalized = "'" + normalized;
        }

        var escaped = normalized.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    public static string ExportCsv(AsOfComplianceReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine($"# as_of_utc={report.AsOfUtc:O};generated_at_utc={report.GeneratedAtUtc:O};scope={report.ScopeSummary};caveat={report.PolicyCaveat}");
        sb.AppendLine("DeviceId,Hostname,SiteId,ProductId,ProductName,ValidationRecordId,Status,ReasonCode,Reason,LastObservedAtUtc,ObservationGapHours,CoverageCaveat,ActiveExceptionId");

        foreach (var item in report.Items)
        {
            sb.Append(NeutralizeCsvCell(item.DeviceId.ToString("D"))).Append(',');
            sb.Append(NeutralizeCsvCell(item.Hostname)).Append(',');
            sb.Append(NeutralizeCsvCell(item.SiteId)).Append(',');
            sb.Append(NeutralizeCsvCell(item.ProductId.ToString("D"))).Append(',');
            sb.Append(NeutralizeCsvCell(item.ProductName)).Append(',');
            sb.Append(NeutralizeCsvCell(item.ValidationRecordId?.ToString("D"))).Append(',');
            sb.Append(NeutralizeCsvCell(item.Status)).Append(',');
            sb.Append(NeutralizeCsvCell(item.ReasonCode)).Append(',');
            sb.Append(NeutralizeCsvCell(item.Reason)).Append(',');
            sb.Append(NeutralizeCsvCell(item.LastObservedAtUtc?.ToString("O"))).Append(',');
            sb.Append(NeutralizeCsvCell(item.ObservationGapHours?.ToString("F2"))).Append(',');
            sb.Append(NeutralizeCsvCell(item.CoverageCaveat)).Append(',');
            sb.AppendLine(NeutralizeCsvCell(item.ActiveExceptionId?.ToString("D")));
        }

        return sb.ToString();
    }

    public static string ExportJsonLines(AsOfComplianceReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine(JsonSerializer.Serialize(
            new
            {
                recordType = "header",
                report.AsOfUtc,
                report.GeneratedAtUtc,
                report.ScopeSummary,
                report.PolicyCaveat,
                itemCount = report.Items.Count
            },
            JsonLineOptions));

        foreach (var item in report.Items)
        {
            sb.AppendLine(JsonSerializer.Serialize(new { recordType = "item", item }, JsonLineOptions));
        }

        return sb.ToString();
    }
}
