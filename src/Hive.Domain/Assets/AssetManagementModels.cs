using Hive.Contracts;

namespace Hive.Domain.Assets;

public enum AssetCategory
{
    Workstation,
    Monitor,
    LabStorage,
    ForensicWriteBlocker,
    LicenceDongle,
    MobileExtractionEquipment,
    AdapterCable,
    SpareHardware
}

public enum AssetStatus
{
    Draft,
    Available,
    Allocated,
    Damaged,
    Missing,
    Quarantined,
    Repair,
    Retired
}

public enum AssetCondition
{
    Good,
    Fair,
    Degraded,
    Damaged,
    Unknown
}

public enum AssetSerialProvenance
{
    Manual,
    HardwareObservation,
    Reconciled
}

/// <summary>
/// Prevents forensic exhibits and evidential media from ever being imported into the asset catalogue (FR21, V30).
/// </summary>
public static class AssetEvidenceExclusionValidator
{
    private static readonly string[] ForbiddenTokens =
    [
        "exhibit",
        "evidence",
        "evidential",
        "case media",
        "casemedia",
        "seized",
        "suspect"
    ];

    public static bool IsExcludedAsExhibit(string? rawCategory, string? notes, out string reasonCode)
    {
        if (ContainsForbiddenToken(rawCategory))
        {
            reasonCode = "exhibit_category_forbidden";
            return true;
        }

        if (ContainsForbiddenToken(notes))
        {
            reasonCode = "exhibit_reference_forbidden";
            return true;
        }

        reasonCode = "permitted_lab_asset";
        return false;
    }

    private static bool ContainsForbiddenToken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var token in ForbiddenTokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Enforces authorized organizational asset lifecycle state transitions (no direct Allocated -> Retired disposal).
/// </summary>
public static class AssetLifecycleStateMachine
{
    private static readonly IReadOnlyDictionary<AssetStatus, AssetStatus[]> AllowedTransitions =
        new Dictionary<AssetStatus, AssetStatus[]>
        {
            [AssetStatus.Draft] = [AssetStatus.Available],
            [AssetStatus.Available] = [AssetStatus.Allocated, AssetStatus.Damaged, AssetStatus.Missing, AssetStatus.Quarantined, AssetStatus.Repair, AssetStatus.Retired],
            [AssetStatus.Allocated] = [AssetStatus.Available, AssetStatus.Damaged, AssetStatus.Missing, AssetStatus.Quarantined, AssetStatus.Repair],
            [AssetStatus.Damaged] = [AssetStatus.Available, AssetStatus.Repair, AssetStatus.Quarantined, AssetStatus.Retired],
            [AssetStatus.Missing] = [AssetStatus.Available, AssetStatus.Retired],
            [AssetStatus.Quarantined] = [AssetStatus.Available, AssetStatus.Repair, AssetStatus.Retired],
            [AssetStatus.Repair] = [AssetStatus.Available, AssetStatus.Damaged, AssetStatus.Quarantined, AssetStatus.Retired],
            [AssetStatus.Retired] = []
        };

    public static bool CanTransition(AssetStatus from, AssetStatus to) =>
        AllowedTransitions.TryGetValue(from, out var next) && next.Contains(to);

    public static AssetStatus Transition(AssetStatus from, AssetStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Illegal asset lifecycle transition from {from} to {to}.");
        }

        return to;
    }
}

/// <summary>
/// Evaluates E1 hardware observations against authoritative assets without silently merging duplicate,
/// blank/OEM, or replaced-motherboard serial records (V30).
/// </summary>
public static class AssetReconciliationEngine
{
    private static readonly HashSet<string> PlaceholderSerials = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "none",
        "n/a",
        "na",
        "unknown",
        "default string",
        "to be filled by o.e.m.",
        "system serial number",
        "00000000",
        "123456789"
    };

    public static AssetReconciliationCandidateDto EvaluateObservation(
        Guid deviceId,
        HardwareObservationRequest observation,
        IReadOnlyList<AssetSummaryDto> siteAssets)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(siteAssets);

        var observedModel = observation.SystemBoard?.Model;
        var observedSerial = observation.SystemBoard?.SerialNumber?.Trim();

        if (string.IsNullOrWhiteSpace(observedSerial) || PlaceholderSerials.Contains(observedSerial))
        {
            return new AssetReconciliationCandidateDto(
                "Conflict",
                "blank_serial_unmatchable",
                null,
                observedSerial,
                observedModel,
                RequiresManualReview: true);
        }

        var linkedAsset = siteAssets.FirstOrDefault(a =>
            a.LinkedDeviceId == deviceId &&
            !string.Equals(a.Status, nameof(AssetStatus.Retired), StringComparison.OrdinalIgnoreCase));

        if (linkedAsset is not null &&
            !string.IsNullOrWhiteSpace(linkedAsset.SerialNumber) &&
            !string.Equals(linkedAsset.SerialNumber.Trim(), observedSerial, StringComparison.OrdinalIgnoreCase))
        {
            return new AssetReconciliationCandidateDto(
                "Conflict",
                "board_serial_changed_review_required",
                linkedAsset.AssetId,
                observedSerial,
                observedModel,
                RequiresManualReview: true);
        }

        var serialMatches = siteAssets
            .Where(a => !string.IsNullOrWhiteSpace(a.SerialNumber) &&
                        string.Equals(a.SerialNumber.Trim(), observedSerial, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (serialMatches.Length > 1)
        {
            return new AssetReconciliationCandidateDto(
                "Conflict",
                "duplicate_serial_conflict",
                null,
                observedSerial,
                observedModel,
                RequiresManualReview: true);
        }

        if (serialMatches.Length == 1)
        {
            var match = serialMatches[0];
            if (match.LinkedDeviceId.HasValue && match.LinkedDeviceId.Value != deviceId)
            {
                return new AssetReconciliationCandidateDto(
                    "Conflict",
                    "serial_linked_to_other_device",
                    match.AssetId,
                    observedSerial,
                    observedModel,
                    RequiresManualReview: true);
            }

            return new AssetReconciliationCandidateDto(
                "Matched",
                "matched_single_asset",
                match.AssetId,
                observedSerial,
                observedModel,
                RequiresManualReview: false);
        }

        return new AssetReconciliationCandidateDto(
            "Unregistered",
            "no_registered_asset_match",
            null,
            observedSerial,
            observedModel,
            RequiresManualReview: true);
    }
}

/// <summary>
/// Produces opaque internal URIs for asset QR labels with zero PII, credentials, or serial numbers.
/// </summary>
public static class AssetQrPayloadFormatter
{
    public const string SchemePrefix = "cordon-hive://asset/";

    public static string FormatOpaqueUri(Guid assetId)
    {
        if (assetId == Guid.Empty)
        {
            throw new ArgumentException("Asset ID must be non-empty.", nameof(assetId));
        }

        return $"{SchemePrefix}{assetId:D}";
    }

    public static bool TryParseOpaqueUri(string? uri, out Guid assetId)
    {
        assetId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        var trimmed = uri.Trim();
        if (!trimmed.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var idPart = trimmed[SchemePrefix.Length..];
        return Guid.TryParseExact(idPart, "D", out assetId) && assetId != Guid.Empty;
    }
}
