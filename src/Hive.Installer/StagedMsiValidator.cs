using System.Security.Cryptography;

namespace Hive.Installer;

internal sealed record StagedMsiValidationFailure(string ReasonCode, string Message);

internal static class StagedMsiValidator
{
    public static StagedMsiValidationFailure? Validate(
        string stagedPackagePath,
        long expectedSizeBytes,
        string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(stagedPackagePath) ||
            !stagedPackagePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return new StagedMsiValidationFailure(
                "staged_package_invalid_extension",
                "Staged installer package must be a valid .msi file path.");
        }

        if (!File.Exists(stagedPackagePath))
        {
            return new StagedMsiValidationFailure(
                "staged_package_missing",
                "Staged MSI package does not exist on disk.");
        }

        var fileInfo = new FileInfo(stagedPackagePath);
        if (fileInfo.Length != expectedSizeBytes)
        {
            return new StagedMsiValidationFailure(
                "staged_package_size_mismatch",
                $"Staged MSI size ({fileInfo.Length} bytes) does not match manifest size ({expectedSizeBytes} bytes).");
        }

        string actualSha256;
        using (var stream = new FileStream(stagedPackagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var hashBytes = SHA256.HashData(stream);
            actualSha256 = Convert.ToHexString(hashBytes).ToLowerInvariant();
        }

        if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new StagedMsiValidationFailure(
                "staged_package_sha256_mismatch",
                $"Staged MSI SHA-256 '{actualSha256}' does not match manifest '{expectedSha256}'.");
        }

        return null;
    }
}
