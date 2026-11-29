using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Support;

public enum SupportTicketType
{
    Incident,
    FaultReport,
    EquipmentRequest,
    AccessOrAccount,
    Maintenance,
    SoftwareRequest
}

public enum SupportTicketSeverity
{
    Low,
    Medium,
    High,
    Critical
}

public enum SupportTicketStatus
{
    New,
    Triaged,
    AwaitingApproval,
    Approved,
    InProgress,
    Fulfilled,
    Resolved,
    Closed,
    Rejected
}

public enum TicketApprovalState
{
    NotRequired,
    Pending,
    Approved,
    Rejected
}

public enum AttachmentQuarantineStatus
{
    PendingScan,
    Clean,
    Quarantined,
    Rejected
}

public static class SupportTicketStateMachine
{
    private static readonly IReadOnlyDictionary<SupportTicketStatus, IReadOnlySet<SupportTicketStatus>> AllowedTransitions =
        new Dictionary<SupportTicketStatus, IReadOnlySet<SupportTicketStatus>>
        {
            [SupportTicketStatus.New] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.Triaged,
                SupportTicketStatus.AwaitingApproval,
                SupportTicketStatus.InProgress,
                SupportTicketStatus.Rejected,
                SupportTicketStatus.Closed
            },
            [SupportTicketStatus.Triaged] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.AwaitingApproval,
                SupportTicketStatus.InProgress,
                SupportTicketStatus.Resolved,
                SupportTicketStatus.Rejected,
                SupportTicketStatus.Closed
            },
            [SupportTicketStatus.AwaitingApproval] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.Approved,
                SupportTicketStatus.Rejected,
                SupportTicketStatus.Closed
            },
            [SupportTicketStatus.Approved] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.InProgress,
                SupportTicketStatus.Fulfilled,
                SupportTicketStatus.Resolved,
                SupportTicketStatus.Closed
            },
            [SupportTicketStatus.InProgress] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.AwaitingApproval,
                SupportTicketStatus.Fulfilled,
                SupportTicketStatus.Resolved,
                SupportTicketStatus.Closed
            },
            [SupportTicketStatus.Fulfilled] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.Resolved,
                SupportTicketStatus.Closed
            },
            [SupportTicketStatus.Resolved] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.Closed,
                SupportTicketStatus.InProgress
            },
            [SupportTicketStatus.Closed] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.InProgress
            },
            [SupportTicketStatus.Rejected] = new HashSet<SupportTicketStatus>
            {
                SupportTicketStatus.Closed
            }
        };

    public static bool TryParseType(string? raw, out SupportTicketType type) =>
        Enum.TryParse(raw, ignoreCase: true, out type) && Enum.IsDefined(type);

    public static bool TryParseSeverity(string? raw, out SupportTicketSeverity severity) =>
        Enum.TryParse(raw, ignoreCase: true, out severity) && Enum.IsDefined(severity);

    public static bool TryParseStatus(string? raw, out SupportTicketStatus status) =>
        Enum.TryParse(raw, ignoreCase: true, out status) && Enum.IsDefined(status);

    public static bool TryParseApprovalState(string? raw, out TicketApprovalState state) =>
        Enum.TryParse(raw, ignoreCase: true, out state) && Enum.IsDefined(state);

    public static bool RequiresApproval(SupportTicketType type) =>
        type is SupportTicketType.EquipmentRequest or SupportTicketType.AccessOrAccount or SupportTicketType.SoftwareRequest;

    public static (SupportTicketStatus InitialStatus, TicketApprovalState InitialApprovalState) GetInitialWorkflowState(
        SupportTicketType type) =>
        RequiresApproval(type)
            ? (SupportTicketStatus.AwaitingApproval, TicketApprovalState.Pending)
            : (SupportTicketStatus.New, TicketApprovalState.NotRequired);

    public static bool CanTransition(
        SupportTicketStatus from,
        SupportTicketStatus to,
        SupportTicketType type,
        TicketApprovalState approvalState)
    {
        if (!AllowedTransitions.TryGetValue(from, out var targets) || !targets.Contains(to))
        {
            return false;
        }

        if (RequiresApproval(type) &&
            to is SupportTicketStatus.Approved or SupportTicketStatus.InProgress or SupportTicketStatus.Fulfilled or SupportTicketStatus.Resolved &&
            approvalState != TicketApprovalState.Approved)
        {
            return false;
        }

        return true;
    }
}

public static partial class DiagnosticBundleSanitizer
{
    public const int MaxFieldLength = 2048;

    private static readonly IReadOnlySet<string> AllowedFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DeviceId",
        "Hostname",
        "OsVersion",
        "AgentVersion",
        "RedactedUserSid",
        "NetworkSummary",
        "HealthSummary",
        "RecentEventSummary"
    };

    [GeneratedRegex(@"[A-Za-z]:\\Users\\[^\\\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"(?i)(bearer\s+[A-Za-z0-9\-._~+/]+=*|password\s*[:=]\s*[^\s,;]+|secret\s*[:=]\s*[^\s,;]+|token\s*[:=]\s*[^\s,;]+|sig=[A-Za-z0-9%+/=]+)")]
    private static partial Regex CredentialLeakRegex();

    [GeneratedRegex(@"\\\\[A-Za-z0-9._-]+\\[^\s""']+")]
    private static partial Regex UncPathRegex();

    [GeneratedRegex(@"\b(?:evidence|exhibit|casefiles?)[\\/][^\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex EvidencePathRegex();

    public static string? SanitizeText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = WindowsUserPathRegex().Replace(raw.Trim(), @"C:\Users\<redacted>");
        cleaned = UncPathRegex().Replace(cleaned, @"\\<redacted-host>\<redacted-share>");
        cleaned = EvidencePathRegex().Replace(cleaned, "<redacted-evidence-path>");
        cleaned = CredentialLeakRegex().Replace(cleaned, "<redacted-secret>");

        return cleaned.Length <= MaxFieldLength
            ? cleaned
            : cleaned[..MaxFieldLength];
    }

    public static string? RedactSid(string? userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid))
        {
            return null;
        }

        var trimmed = userSid.Trim();
        var lastDash = trimmed.LastIndexOf('-');
        if (lastDash > 0 && lastDash < trimmed.Length - 1)
        {
            var tail = trimmed[(lastDash + 1)..];
            return $"S-1-***-{tail}";
        }

        return trimmed.Length <= 4 ? "***" : $"***{trimmed[^4..]}";
    }

    /// <summary>
    /// Enforces opt-in field removal and strips credential, UNC, user-profile, and evidence path leaks.
    /// </summary>
    public static DiagnosticBundlePreviewDto Sanitize(
        DiagnosticBundlePreviewDto preview,
        IReadOnlyCollection<string>? optOutFields = null)
    {
        ArgumentNullException.ThrowIfNull(preview);

        var removed = new HashSet<string>(preview.RemovedFields ?? [], StringComparer.OrdinalIgnoreCase);
        if (optOutFields is not null)
        {
            foreach (var field in optOutFields)
            {
                if (!string.IsNullOrWhiteSpace(field))
                {
                    removed.Add(field.Trim());
                }
            }
        }

        var candidateIncluded = preview.IncludedFields is { Count: > 0 }
            ? preview.IncludedFields
            : [.. AllowedFieldNames];

        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in candidateIncluded)
        {
            if (AllowedFieldNames.Contains(field) && !removed.Contains(field))
            {
                included.Add(field);
            }
        }

        bool IsIncluded(string fieldName) => included.Contains(fieldName) && !removed.Contains(fieldName);

        return new DiagnosticBundlePreviewDto(
            BundleId: string.IsNullOrWhiteSpace(preview.BundleId) ? Guid.NewGuid().ToString("N") : preview.BundleId.Trim(),
            DeviceId: IsIncluded("DeviceId") ? preview.DeviceId : null,
            Hostname: IsIncluded("Hostname") ? SanitizeText(preview.Hostname) : null,
            OsVersion: IsIncluded("OsVersion") ? SanitizeText(preview.OsVersion) : null,
            AgentVersion: IsIncluded("AgentVersion") ? SanitizeText(preview.AgentVersion) : null,
            CapturedAtUtc: preview.CapturedAtUtc,
            RedactedUserSid: IsIncluded("RedactedUserSid") ? RedactSid(preview.RedactedUserSid) : null,
            NetworkSummary: IsIncluded("NetworkSummary") ? SanitizeText(preview.NetworkSummary) : null,
            HealthSummary: IsIncluded("HealthSummary") ? SanitizeText(preview.HealthSummary) : null,
            RecentEventSummary: IsIncluded("RecentEventSummary") ? SanitizeText(preview.RecentEventSummary) : null,
            IncludedFields: included.OrderBy(static x => x, StringComparer.Ordinal).ToArray(),
            RemovedFields: removed.OrderBy(static x => x, StringComparer.Ordinal).ToArray());
    }
}

public sealed record AttachmentValidationResult(
    bool IsAllowed,
    string SanitizedFileName,
    string NormalizedContentType,
    string Sha256Hex,
    string? RejectionReason);

public static class TicketAttachmentValidator
{
    public const int MaxAttachmentBytes = 5 * 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, string> AllowedExtensionContentTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".txt"] = "text/plain; charset=utf-8",
            [".log"] = "text/plain; charset=utf-8",
            [".json"] = "application/json; charset=utf-8"
        };

    private static readonly IReadOnlySet<string> BlockedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".js", ".jse",
        ".msi", ".scr", ".hta", ".svg", ".html", ".htm", ".com", ".pif", ".zip"
    };

    public static AttachmentValidationResult Validate(string? fileName, ReadOnlySpan<byte> payload)
    {
        var safeName = SanitizeFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            return Rejected(safeName, string.Empty, payload, "Attachment filename is invalid.");
        }

        if (payload.IsEmpty || payload.Length > MaxAttachmentBytes)
        {
            return Rejected(safeName, string.Empty, payload, $"Attachment size must be between 1 byte and {MaxAttachmentBytes} bytes.");
        }

        var extension = Path.GetExtension(safeName);
        if (BlockedExtensions.Contains(extension) ||
            !AllowedExtensionContentTypes.TryGetValue(extension, out var normalizedContentType))
        {
            return Rejected(safeName, string.Empty, payload, $"Attachment extension '{extension}' is not permitted.");
        }

        if (HasExecutableOrScriptSignature(payload))
        {
            return Rejected(safeName, normalizedContentType, payload, "Attachment matches a blocked executable or active script signature.");
        }

        var signatureOk = extension.ToLowerInvariant() switch
        {
            ".png" => IsPngSignature(payload),
            ".jpg" or ".jpeg" => IsJpegSignature(payload),
            ".txt" or ".log" or ".json" => IsSafeUtf8Text(payload),
            _ => false
        };

        if (!signatureOk)
        {
            return Rejected(safeName, normalizedContentType, payload, $"Attachment content does not match expected format for '{extension}'.");
        }

        return new AttachmentValidationResult(
            IsAllowed: true,
            SanitizedFileName: safeName,
            NormalizedContentType: normalizedContentType,
            Sha256Hex: ComputeSha256Hex(payload),
            RejectionReason: null);
    }

    public static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        var baseName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(baseName) || baseName.Contains("..", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            if (!char.IsControl(ch) && !invalidChars.Contains(ch))
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim();
        return cleaned.Length <= 128 ? cleaned : cleaned[..128];
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(payload, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static AttachmentValidationResult Rejected(
        string safeName,
        string contentType,
        ReadOnlySpan<byte> payload,
        string reason) =>
        new(
            IsAllowed: false,
            SanitizedFileName: safeName,
            NormalizedContentType: contentType,
            Sha256Hex: payload.IsEmpty ? string.Empty : ComputeSha256Hex(payload),
            RejectionReason: reason);

    private static bool IsPngSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private static bool IsJpegSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 &&
        bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static bool IsSafeUtf8Text(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b == 0x00)
            {
                return false;
            }
        }

        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            _ = utf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool HasExecutableOrScriptSignature(ReadOnlySpan<byte> bytes)
    {
        // PE/MZ executable, ELF, Mach-O, ZIP/Office archive, or shebang script
        if ((bytes.Length >= 2 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z') ||
            (bytes.Length >= 4 && bytes[0] == 0x7F && bytes[1] == (byte)'E' && bytes[2] == (byte)'L' && bytes[3] == (byte)'F') ||
            (bytes.Length >= 2 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K') ||
            (bytes.Length >= 2 && bytes[0] == (byte)'#' && bytes[1] == (byte)'!'))
        {
            return true;
        }

        var prefixLen = Math.Min(bytes.Length, 512);
        var asciiPrefix = Encoding.ASCII.GetString(bytes[..prefixLen]).TrimStart();
        return asciiPrefix.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
               asciiPrefix.StartsWith("<script", StringComparison.OrdinalIgnoreCase) ||
               asciiPrefix.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
               asciiPrefix.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record EquipmentFulfilmentPlan(
    bool IsValid,
    int NewFulfilledQuantity,
    SupportTicketStatus ResultingTicketStatus,
    string? ValidationError);

public static class SupportPolicyEvaluator
{
    /// <summary>
    /// Fault reports must never auto-retire or write off an asset without explicit supervisor/custodian review.
    /// </summary>
    public static bool ShouldAutoRetireAssetOnFaultReport(SupportTicketType ticketType) => false;

    public static EquipmentFulfilmentPlan EvaluateEquipmentFulfilment(
        SupportTicketType ticketType,
        SupportTicketStatus currentStatus,
        TicketApprovalState approvalState,
        int requestedQuantity,
        int currentFulfilledQuantity,
        IReadOnlyList<Guid> assetIds,
        IReadOnlyList<long> expectedAssetRowVersions)
    {
        if (ticketType != SupportTicketType.EquipmentRequest)
        {
            return new EquipmentFulfilmentPlan(false, currentFulfilledQuantity, currentStatus, "Ticket is not an equipment request.");
        }

        if (approvalState != TicketApprovalState.Approved)
        {
            return new EquipmentFulfilmentPlan(false, currentFulfilledQuantity, currentStatus, "Equipment request has not been approved.");
        }

        if (currentStatus is SupportTicketStatus.Closed or SupportTicketStatus.Rejected or SupportTicketStatus.Fulfilled)
        {
            return new EquipmentFulfilmentPlan(false, currentFulfilledQuantity, currentStatus, $"Ticket in status '{currentStatus}' cannot be fulfilled.");
        }

        if (requestedQuantity <= 0)
        {
            return new EquipmentFulfilmentPlan(false, currentFulfilledQuantity, currentStatus, "Requested quantity must be positive.");
        }

        if (assetIds.Count == 0 || assetIds.Count != expectedAssetRowVersions.Count)
        {
            return new EquipmentFulfilmentPlan(false, currentFulfilledQuantity, currentStatus, "Asset IDs and expected row versions must match and be non-empty.");
        }

        if (assetIds.Distinct().Count() != assetIds.Count)
        {
            return new EquipmentFulfilmentPlan(false, currentFulfilledQuantity, currentStatus, "Duplicate asset IDs are not allowed in a single fulfilment batch.");
        }

        var nextFulfilled = currentFulfilledQuantity + assetIds.Count;
        if (nextFulfilled > requestedQuantity)
        {
            return new EquipmentFulfilmentPlan(
                false,
                currentFulfilledQuantity,
                currentStatus,
                $"Fulfilling {assetIds.Count} asset(s) would exceed requested quantity ({currentFulfilledQuantity}/{requestedQuantity}).");
        }

        var nextStatus = nextFulfilled == requestedQuantity
            ? SupportTicketStatus.Fulfilled
            : SupportTicketStatus.InProgress;

        return new EquipmentFulfilmentPlan(true, nextFulfilled, nextStatus, null);
    }
}
