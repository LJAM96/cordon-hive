using Hive.Contracts;
using Hive.Domain.Assets;

namespace Hive.Windows.Assets;

public sealed record AssetQrLabelContent(
    string AssetNumber,
    string SiteId,
    string Category,
    string OpaqueUri,
    bool QrLabelRevoked);

/// <summary>
/// Formats and parses asset QR label payloads using strictly opaque internal URIs
/// with zero serial numbers, usernames/SIDs, or credentials (FR21, V30).
/// </summary>
public static class AssetQrLabelFormatter
{
    private const int FormattedGuidLength = 36;

    public static AssetQrLabelContent BuildLabel(AssetSummaryDto asset)
    {
        ArgumentNullException.ThrowIfNull(asset);

        if (asset.QrLabelRevoked)
        {
            throw new InvalidOperationException(
                $"Cannot build QR label for asset '{asset.AssetNumber}' ({asset.AssetId}) because its QR label has been revoked.");
        }

        var opaqueUri = AssetQrPayloadFormatter.FormatOpaqueUri(asset.AssetId);
        AssertOpaqueUriOnly(opaqueUri, asset);

        return new AssetQrLabelContent(
            AssetNumber: asset.AssetNumber,
            SiteId: asset.SiteId,
            Category: asset.Category,
            OpaqueUri: opaqueUri,
            QrLabelRevoked: asset.QrLabelRevoked);
    }

    public static bool TryParseScannedPayload(string? scannedText, out Guid assetId) =>
        AssetQrPayloadFormatter.TryParseOpaqueUri(scannedText, out assetId);

    private static void AssertOpaqueUriOnly(string opaqueUri, AssetSummaryDto asset)
    {
        var expectedLength = AssetQrPayloadFormatter.SchemePrefix.Length + FormattedGuidLength;
        if (opaqueUri.Length != expectedLength ||
            !AssetQrPayloadFormatter.TryParseOpaqueUri(opaqueUri, out var parsedId) ||
            parsedId != asset.AssetId ||
            opaqueUri.IndexOfAny(['?', '#', '&', '=', '@']) >= 0)
        {
            throw new InvalidOperationException("QR payload must contain strictly the opaque asset URI.");
        }

        if (!string.IsNullOrWhiteSpace(asset.SerialNumber) &&
            asset.SerialNumber.Trim().Length >= 4 &&
            opaqueUri.Contains(asset.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("QR payload must never contain an asset serial number.");
        }

        if (!string.IsNullOrWhiteSpace(asset.AllocatedUserSid) &&
            opaqueUri.Contains(asset.AllocatedUserSid.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("QR payload must never contain a user SID or identity.");
        }
    }
}
