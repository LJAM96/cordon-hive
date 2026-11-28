using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hive.Contracts;

namespace Hive.Domain.Laboratory;

public enum LocationKind
{
    Site,
    Building,
    Floor,
    Room,
    Zone
}

public sealed record FloorPlanImageValidationResult(
    bool IsValid,
    string NormalizedContentType,
    int WidthPx,
    int HeightPx,
    string Sha256Hex,
    string? RejectionReason);

public static class FloorPlanImageValidator
{
    public const int MaxImageBytes = 5 * 1024 * 1024;
    public const int MaxDimensionPx = 8192;

    public static FloorPlanImageValidationResult Validate(string? declaredContentType, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaxImageBytes)
        {
            return Invalid($"Floor plan background image must be between 1 byte and {MaxImageBytes} bytes.");
        }

        if (ContainsActiveContentSignature(bytes))
        {
            return Invalid("Floor plan images must not contain SVG markup, HTML, scripts, or executable headers.");
        }

        if (!string.IsNullOrWhiteSpace(declaredContentType) &&
            !declaredContentType.Equals("image/png", StringComparison.OrdinalIgnoreCase) &&
            !declaredContentType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) &&
            !declaredContentType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase) &&
            !declaredContentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return Invalid($"Unsupported floor plan image content type '{declaredContentType}'. Only PNG and JPEG are permitted.");
        }

        var sha256Hex = ComputeSha256Hex(bytes);

        if (TryParsePngDimensions(bytes, out var pngWidth, out var pngHeight))
        {
            if (pngWidth is < 1 or > MaxDimensionPx || pngHeight is < 1 or > MaxDimensionPx)
            {
                return Invalid($"PNG dimensions {pngWidth}x{pngHeight} exceed allowed bounds (1..{MaxDimensionPx} px).");
            }

            return new FloorPlanImageValidationResult(true, "image/png", pngWidth, pngHeight, sha256Hex, null);
        }

        if (TryParseJpegDimensions(bytes, out var jpegWidth, out var jpegHeight))
        {
            if (jpegWidth is < 1 or > MaxDimensionPx || jpegHeight is < 1 or > MaxDimensionPx)
            {
                return Invalid($"JPEG dimensions {jpegWidth}x{jpegHeight} exceed allowed bounds (1..{MaxDimensionPx} px).");
            }

            return new FloorPlanImageValidationResult(true, "image/jpeg", jpegWidth, jpegHeight, sha256Hex, null);
        }

        return Invalid("Floor plan background payload is not a valid PNG or JPEG image.");
    }

    private static FloorPlanImageValidationResult Invalid(string reason) =>
        new(false, string.Empty, 0, 0, string.Empty, reason);

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool ContainsActiveContentSignature(ReadOnlySpan<byte> bytes)
    {
        if ((bytes.Length >= 2 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z') ||
            (bytes.Length >= 4 && bytes[0] == 0x7F && bytes[1] == (byte)'E' && bytes[2] == (byte)'L' && bytes[3] == (byte)'F') ||
            (bytes.Length >= 2 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K'))
        {
            return true;
        }

        var prefixLen = Math.Min(bytes.Length, 512);
        var prefix = Encoding.ASCII.GetString(bytes[..prefixLen]);
        return prefix.Contains("<svg", StringComparison.OrdinalIgnoreCase) ||
               prefix.Contains("<script", StringComparison.OrdinalIgnoreCase) ||
               prefix.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
               prefix.Contains("<!doctype", StringComparison.OrdinalIgnoreCase) ||
               prefix.Contains("<?xml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParsePngDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;

        // PNG signature (8) + IHDR length (4) + "IHDR" (4) + width (4) + height (4) = 24 bytes minimum
        if (bytes.Length < 24 ||
            bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47 ||
            bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] == 0x00 || bytes[6] != 0x1A || bytes[7] != 0x0A)
        {
            return false;
        }

        if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return false;
        }

        var rawW = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var rawH = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (rawW == 0 || rawH == 0 || rawW > int.MaxValue || rawH > int.MaxValue)
        {
            return false;
        }

        width = (int)rawW;
        height = (int)rawH;
        return true;
    }

    private static bool TryParseJpegDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return false;
        }

        var pos = 2;
        while (pos + 3 < bytes.Length)
        {
            while (pos < bytes.Length && bytes[pos] != 0xFF)
            {
                pos++;
            }

            while (pos < bytes.Length && bytes[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= bytes.Length)
            {
                break;
            }

            var marker = bytes[pos++];
            if (marker is 0xD8 or 0xD9 or 0x00 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (pos + 1 >= bytes.Length)
            {
                break;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos, 2));
            if (segmentLength < 2 || pos + segmentLength > bytes.Length)
            {
                break;
            }

            // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
            var isSof = marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);
            if (isSof)
            {
                if (segmentLength < 7)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 5, 2));
                return width > 0 && height > 0;
            }

            pos += segmentLength;
        }

        return false;
    }
}

public static class PlacementCoordinateValidator
{
    public static bool TryValidatePlacement(AssetPlacementInputDto placement, out string? error)
    {
        ArgumentNullException.ThrowIfNull(placement);

        if (placement.AssetId == Guid.Empty)
        {
            error = "AssetId must be non-empty.";
            return false;
        }

        if (double.IsNaN(placement.NormalizedX) || double.IsInfinity(placement.NormalizedX) ||
            placement.NormalizedX < 0.0 || placement.NormalizedX > 1.0)
        {
            error = $"NormalizedX ({placement.NormalizedX}) must be within [0.0, 1.0].";
            return false;
        }

        if (double.IsNaN(placement.NormalizedY) || double.IsInfinity(placement.NormalizedY) ||
            placement.NormalizedY < 0.0 || placement.NormalizedY > 1.0)
        {
            error = $"NormalizedY ({placement.NormalizedY}) must be within [0.0, 1.0].";
            return false;
        }

        if (double.IsNaN(placement.RotationDegrees) || double.IsInfinity(placement.RotationDegrees) ||
            placement.RotationDegrees < -360.0 || placement.RotationDegrees > 360.0)
        {
            error = $"RotationDegrees ({placement.RotationDegrees}) must be within [-360, 360].";
            return false;
        }

        if (placement.PlacementLabel is { Length: > 128 })
        {
            error = "PlacementLabel must not exceed 128 characters.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateBatch(IReadOnlyList<AssetPlacementInputDto> placements, out string? error)
    {
        ArgumentNullException.ThrowIfNull(placements);

        var primaryAssetIds = new HashSet<Guid>();
        foreach (var placement in placements)
        {
            if (!TryValidatePlacement(placement, out error))
            {
                return false;
            }

            if (!placement.IsAlias && !primaryAssetIds.Add(placement.AssetId))
            {
                error = $"Asset '{placement.AssetId}' appears multiple times as a primary placement on the same floor plan without IsAlias=true.";
                return false;
            }
        }

        error = null;
        return true;
    }
}

public static class LocationHierarchyValidator
{
    public static bool TryParseKind(string? raw, out LocationKind kind) =>
        Enum.TryParse(raw, ignoreCase: true, out kind) && Enum.IsDefined(kind);

    public static bool IsValidParent(LocationKind childKind, LocationKind? parentKind, out string? error)
    {
        var valid = (childKind, parentKind) switch
        {
            (LocationKind.Site, null) => true,
            (LocationKind.Building, LocationKind.Site) => true,
            (LocationKind.Floor, LocationKind.Building) => true,
            (LocationKind.Room, LocationKind.Floor) => true,
            (LocationKind.Zone, LocationKind.Floor or LocationKind.Room) => true,
            _ => false
        };

        if (!valid)
        {
            error = $"Invalid location hierarchy: '{childKind}' cannot be placed under '{parentKind?.ToString() ?? "root"}'. Expected Site -> Building -> Floor -> Room/Zone.";
            return false;
        }

        error = null;
        return true;
    }
}
