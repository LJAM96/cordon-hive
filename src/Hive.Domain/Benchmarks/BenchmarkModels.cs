using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;

namespace Hive.Domain.Benchmarks;

public enum BenchmarkWorkloadKind
{
    CpuHashing,
    MemoryBandwidth,
    SequentialStorage,
    RandomStorage,
    Compression,
    GpuCompute,
    ControlledNetwork
}

public enum BenchmarkRunStatus
{
    Running,
    Completed,
    CancelledProtectedWorkload,
    AbortedThermalOrSpaceLimit,
    InvalidInterrupted,
    Failed
}

public sealed record BenchmarkRunRecord(
    Guid RunId,
    Guid DeviceId,
    string SiteId,
    Guid ProfileId,
    string ProfileVersion,
    string WorkloadKind,
    string DatasetSha256,
    string ScratchRootPath,
    BenchmarkRunStatus Status,
    string ReasonCode,
    bool IsValidForComparison,
    bool ScratchCleaned,
    double? MedianValue,
    double? VarianceValue,
    string Units,
    string? EnvironmentSummary,
    string? PowerPlan,
    double? PeakTempCelsius,
    string RequestedBySid,
    IReadOnlyList<BenchmarkSampleDto> Samples,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc);

/// <summary>
/// ECDSA P-256 + SHA-256 canonical JSON signer & verifier for synthetic benchmark profiles (FR20, V36).
/// Rejects arbitrary scripts, unsigned profiles, expired profiles, and untrusted keys.
/// </summary>
public static class BenchmarkProfileCrypto
{
    public const string SupportedAlgorithm = "ECDSA-P256-SHA256";

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static (string PrivateKeyPem, string PublicKeyPem, string KeyId) CreateSigningKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = ecdsa.ExportECPrivateKeyPem();
        var publicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        return (privateKeyPem, publicKeyPem, ComputeKeyId(publicKeyPem));
    }

    public static string ComputeKeyId(string publicKeyPem)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(publicKeyPem.Trim()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static DateTimeOffset TruncateToMicrosecondsUtc(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var truncatedTicks = utc.UtcTicks - (utc.UtcTicks % TimeSpan.TicksPerMicrosecond);
        return new DateTimeOffset(truncatedTicks, TimeSpan.Zero);
    }

    public static BenchmarkProfileDto? DeserializeCanonical(string? canonicalJson) =>
        string.IsNullOrWhiteSpace(canonicalJson)
            ? null
            : JsonSerializer.Deserialize<BenchmarkProfileDto>(canonicalJson, CanonicalJsonOptions);

    public static string Canonicalize(BenchmarkProfileDto profile) =>
        JsonSerializer.Serialize(profile, CanonicalJsonOptions);

    public static SignedBenchmarkProfileEnvelopeDto Sign(
        BenchmarkProfileDto profile,
        string privateKeyPem,
        string publicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var keyId = ComputeKeyId(publicKeyPem);
        var normalized = profile with
        {
            KeyId = keyId,
            IssuedUtc = TruncateToMicrosecondsUtc(profile.IssuedUtc),
            ExpiresUtc = TruncateToMicrosecondsUtc(profile.ExpiresUtc)
        };
        var canonical = Canonicalize(normalized);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256);

        return new SignedBenchmarkProfileEnvelopeDto(
            normalized,
            canonical,
            Convert.ToBase64String(signature),
            SupportedAlgorithm,
            publicKeyPem.Trim());
    }

    public static bool Verify(
        SignedBenchmarkProfileEnvelopeDto? envelope,
        out string reasonCode,
        string? trustedPublicKeyPem = null,
        DateTimeOffset? utcNow = null)
    {
        if (envelope is null || envelope.Profile is null)
        {
            reasonCode = "benchmark_profile_missing";
            return false;
        }

        if (!string.Equals(envelope.Algorithm, SupportedAlgorithm, StringComparison.Ordinal))
        {
            reasonCode = "benchmark_unsupported_algorithm";
            return false;
        }

        if (Canonicalize(envelope.Profile) != envelope.CanonicalJson)
        {
            reasonCode = "benchmark_canonical_mismatch";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(trustedPublicKeyPem) &&
            !string.Equals(envelope.PublicKeyPem.Trim(), trustedPublicKeyPem.Trim(), StringComparison.Ordinal))
        {
            reasonCode = "benchmark_untrusted_key";
            return false;
        }

        var now = utcNow ?? DateTimeOffset.UtcNow;
        if (envelope.Profile.ExpiresUtc <= now)
        {
            reasonCode = "benchmark_profile_expired";
            return false;
        }

        try
        {
            var sig = Convert.FromBase64String(envelope.SignatureBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(envelope.PublicKeyPem);
            var ok = ecdsa.VerifyData(Encoding.UTF8.GetBytes(envelope.CanonicalJson), sig, HashAlgorithmName.SHA256);
            reasonCode = ok ? "benchmark_profile_valid" : "benchmark_invalid_signature";
            return ok;
        }
        catch
        {
            reasonCode = "benchmark_invalid_signature";
            return false;
        }
    }
}

/// <summary>
/// Validates benchmark scratch directories against allowlisted non-evidential scratch roots,
/// blocking evidence/case/exhibit folders, raw PhysicalDrive handles, UNC paths, and removable media (V36).
/// </summary>
public static partial class BenchmarkScratchPathValidator
{
    [GeneratedRegex(@"(\b(evidence|exhibit|case|cases)\b|\\\\\.\\physicaldrive|\.\.)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ForbiddenPathSegmentRegex();

    public static (bool IsAllowed, string ReasonCode, string Message) Validate(
        string? scratchPath,
        IReadOnlyCollection<string> allowlistedRoots)
    {
        if (string.IsNullOrWhiteSpace(scratchPath))
        {
            return (false, "scratch_path_empty", "ScratchRootPath is required.");
        }

        var trimmed = scratchPath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return (false, "scratch_unc_or_device_rejected", "UNC or raw device paths are prohibited for benchmarks.");
        }

        if (ForbiddenPathSegmentRegex().IsMatch(trimmed))
        {
            return (false, "scratch_evidence_path_rejected", "Evidence, exhibit, case, raw disk, or traversal paths are prohibited.");
        }

        if (allowlistedRoots is null || allowlistedRoots.Count == 0)
        {
            return (false, "scratch_no_allowlisted_roots", "No allowlisted non-evidential scratch roots are configured.");
        }

        string candidateFull;
        try
        {
            candidateFull = Path.GetFullPath(trimmed);
            var rootDir = Path.GetPathRoot(candidateFull);
            if (!string.IsNullOrWhiteSpace(rootDir) && new DriveInfo(rootDir).DriveType == DriveType.Removable)
            {
                return (false, "scratch_removable_drive_rejected", "Removable drives cannot be used as benchmark scratch space.");
            }
        }
        catch
        {
            return (false, "scratch_path_invalid", "ScratchRootPath is invalid.");
        }

        foreach (var rawRoot in allowlistedRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
            {
                continue;
            }

            var rootFull = Path.GetFullPath(rawRoot.Trim());
            var rootSep = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
            var candSep = candidateFull.EndsWith(Path.DirectorySeparatorChar) ? candidateFull : candidateFull + Path.DirectorySeparatorChar;
            if (string.Equals(candSep, rootSep, StringComparison.OrdinalIgnoreCase) ||
                candSep.StartsWith(rootSep, StringComparison.OrdinalIgnoreCase))
            {
                return (true, "scratch_path_allowed", "Scratch root matches allowlisted non-evidential scratch space.");
            }
        }

        return (false, "scratch_not_in_allowlist", "ScratchRootPath must fall inside an allowlisted non-evidential scratch root.");
    }
}

public sealed record BenchmarkSafetyInput(
    bool ConsentConfirmed,
    bool ProtectedModeActive,
    bool HasActiveForensicOperationLock,
    bool HasActiveDeploymentLease,
    double MaxTempCelsius,
    long MinFreeSpaceBytes,
    double? CurrentTempCelsius,
    long? AvailableFreeSpaceBytes);

public sealed record BenchmarkSafetyDecision(
    bool Allowed,
    string ReasonCode,
    string Message);

/// <summary>
/// Fail-closed pre-flight & live-guard evaluator integrating E9 forensic locks, P5 deployment leases,
/// consent, thermal caps, and free disk space floors (FR20, V36).
/// </summary>
public static class BenchmarkSafetyEvaluator
{
    public static BenchmarkSafetyDecision Evaluate(BenchmarkSafetyInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!input.ConsentConfirmed)
        {
            return new BenchmarkSafetyDecision(false, "benchmark_consent_required", "Explicit user or maintenance consent is required.");
        }

        if (input.ProtectedModeActive || input.HasActiveForensicOperationLock)
        {
            return new BenchmarkSafetyDecision(false, "benchmark_cancelled_protection_active", "Protected forensic workload lock active; benchmark blocked/cancelled.");
        }

        if (input.HasActiveDeploymentLease)
        {
            return new BenchmarkSafetyDecision(false, "benchmark_concurrent_deployment_active", "Active maintenance/deployment lease in progress; benchmark deferred.");
        }

        if (input.CurrentTempCelsius.HasValue && input.CurrentTempCelsius.Value > input.MaxTempCelsius)
        {
            return new BenchmarkSafetyDecision(false, "benchmark_aborted_thermal_limit", $"Temperature {input.CurrentTempCelsius.Value:F1}C exceeds limit {input.MaxTempCelsius:F1}C.");
        }

        if (input.AvailableFreeSpaceBytes.HasValue && input.AvailableFreeSpaceBytes.Value < input.MinFreeSpaceBytes)
        {
            return new BenchmarkSafetyDecision(false, "benchmark_aborted_space_limit", $"Available scratch space ({input.AvailableFreeSpaceBytes.Value} B) below minimum {input.MinFreeSpaceBytes} B.");
        }

        return new BenchmarkSafetyDecision(true, "benchmark_safety_ok", "All safety, consent, protection, thermal, and space checks passed.");
    }
}

/// <summary>
/// Computes repeatable sample statistics (median/variance) and blocks invalid comparisons across differing
/// profile versions, datasets, or interrupted/uncleaned runs (FR20, V36).
/// </summary>
public static class BenchmarkComparisonEvaluator
{
    public static (double? Median, double? Variance) ComputeStats(IReadOnlyList<BenchmarkSampleDto> samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return (null, null);
        }

        var values = samples
            .Select(s => s.ThroughputMbPerSec ?? (s.DurationSeconds > 0 ? s.BytesProcessed / (1024.0 * 1024.0) / s.DurationSeconds : 0.0))
            .Where(v => !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0)
            .OrderBy(v => v)
            .ToArray();

        if (values.Length == 0)
        {
            return (null, null);
        }

        var median = values.Length % 2 == 1
            ? values[values.Length / 2]
            : (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2.0;

        var mean = values.Average();
        var variance = values.Sum(v => Math.Pow(v - mean, 2)) / values.Length;
        return (Math.Round(median, 3), Math.Round(variance, 4));
    }

    public static BenchmarkComparisonDto Compare(BenchmarkRunRecord a, BenchmarkRunRecord b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (!a.IsValidForComparison || !b.IsValidForComparison ||
            a.Status != BenchmarkRunStatus.Completed || b.Status != BenchmarkRunStatus.Completed)
        {
            return new BenchmarkComparisonDto(false, "invalid_or_incomplete_run", "Only completed, uninterrupted, scratch-cleaned runs can be compared.", a.RunId, b.RunId, a.MedianValue, b.MedianValue, null);
        }

        if (a.ProfileId != b.ProfileId ||
            !string.Equals(a.ProfileVersion, b.ProfileVersion, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(a.WorkloadKind, b.WorkloadKind, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(a.DatasetSha256, b.DatasetSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new BenchmarkComparisonDto(false, "incompatible_profile_or_dataset", "Benchmark comparison requires matching profile ID, profile version, workload kind, and dataset digest.", a.RunId, b.RunId, a.MedianValue, b.MedianValue, null);
        }

        double? delta = a.MedianValue is > 0 && b.MedianValue.HasValue
            ? Math.Round((b.MedianValue.Value - a.MedianValue.Value) / a.MedianValue.Value * 100.0, 2)
            : null;

        return new BenchmarkComparisonDto(true, "comparison_valid", "Matching profile versions compared cleanly.", a.RunId, b.RunId, a.MedianValue, b.MedianValue, delta);
    }
}

/// <summary>
/// Deterministic synthetic dataset generator and digest verifier for repeatable benchmarks (FR20, V36).
/// Produces a chunk-size-independent byte stream keyed by byte offset so full-dataset SHA-256 checks
/// match across streaming and repeated runs.
/// </summary>
public static class SyntheticBenchmarkDataset
{
    public const long MinDatasetBytes = 4096L;
    public const long MaxDatasetBytes = 64L * 1024L * 1024L;
    public const int ChunkSizeBytes = 65536;

    public static void FillDeterministicBytes(Span<byte> destination, long byteOffset = 0)
    {
        if (byteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset));
        }

        var index = 0;
        while (index < destination.Length)
        {
            var absolutePos = byteOffset + index;
            var wordIndex = (ulong)(absolutePos >> 3);
            var wordValue = SplitMix64(wordIndex);
            var byteInWord = (int)(absolutePos & 7);

            while (byteInWord < 8 && index < destination.Length)
            {
                destination[index++] = (byte)((wordValue >> (byteInWord * 8)) & 0xFF);
                byteInWord++;
            }
        }
    }

    public static string ComputeExpectedSha256(long byteCount)
    {
        if (byteCount is < MinDatasetBytes or > MaxDatasetBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount), $"Dataset size must be between {MinDatasetBytes} and {MaxDatasetBytes} bytes.");
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSizeBytes];
        long offset = 0;
        while (offset < byteCount)
        {
            var chunkLen = (int)Math.Min(ChunkSizeBytes, byteCount - offset);
            FillDeterministicBytes(buffer.AsSpan(0, chunkLen), offset);
            hasher.AppendData(buffer, 0, chunkLen);
            offset += chunkLen;
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static ulong SplitMix64(ulong x)
    {
        unchecked
        {
            var z = x + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}
