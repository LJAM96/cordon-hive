using System.Security.Cryptography;
using Hive.Domain.Resilience;

namespace Hive.Windows.Deployments;

public sealed record SoftwareCentreCachedArtifact(
    string Sha256,
    long SizeBytes,
    string FilePath,
    bool IsPinned,
    DateTimeOffset LastAccessedUtc);

public sealed record CacheOperationResult(
    bool Succeeded,
    string ReasonCode,
    string Message,
    SoftwareCentreCachedArtifact? Artifact = null);

/// <summary>
/// Content-addressed immutable local cache for Software Centre packages on managed scratch space (FR24, V33).
/// Enforces SHA-256 verification on staging and prior to every install, LRU eviction excluding active/pinned
/// artifacts, disk headroom guards, and strict opt-in peer sharing (disabled by default).
/// </summary>
public sealed class SoftwareCentreCacheManager
{
    private const int BufferSize = 81920;
    public const long DefaultMaxCacheBytes = 10L * 1024L * 1024L * 1024L;
    public const long DefaultMinFreeDiskBytes = 2L * 1024L * 1024L * 1024L;

    private readonly string _rootDirectory;
    private readonly long _maxCacheBytes;
    private readonly long _minFreeDiskBytes;
    private readonly bool _peerSharingAllowed;
    private readonly object _syncRoot = new();
    private readonly HashSet<string> _pinnedDigests = new(StringComparer.OrdinalIgnoreCase);

    public SoftwareCentreCacheManager(
        string rootDirectory,
        long maxCacheBytes = DefaultMaxCacheBytes,
        long minFreeDiskBytes = DefaultMinFreeDiskBytes,
        bool peerSharingAllowed = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (maxCacheBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCacheBytes), "MaxCacheBytes must be positive.");
        }

        if (minFreeDiskBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minFreeDiskBytes), "MinFreeDiskBytes cannot be negative.");
        }

        _rootDirectory = Path.GetFullPath(rootDirectory);
        _maxCacheBytes = maxCacheBytes;
        _minFreeDiskBytes = minFreeDiskBytes;
        _peerSharingAllowed = peerSharingAllowed;
        Directory.CreateDirectory(_rootDirectory);
    }

    public string RootDirectory => _rootDirectory;
    public long MaxCacheBytes => _maxCacheBytes;
    public long MinFreeDiskBytes => _minFreeDiskBytes;
    public bool PeerSharingAllowed => _peerSharingAllowed;

    public void Pin(string sha256)
    {
        if (!PeerCacheNetworkValidator.IsValidSha256Hex(sha256))
        {
            throw new ArgumentException("Invalid SHA-256 digest.", nameof(sha256));
        }

        var normalized = PeerCacheNetworkValidator.NormalizeSha256Hex(sha256);
        lock (_syncRoot)
        {
            _pinnedDigests.Add(normalized);
        }
    }

    public void Unpin(string sha256)
    {
        if (!PeerCacheNetworkValidator.IsValidSha256Hex(sha256))
        {
            return;
        }

        var normalized = PeerCacheNetworkValidator.NormalizeSha256Hex(sha256);
        lock (_syncRoot)
        {
            _pinnedDigests.Remove(normalized);
        }
    }

    public async Task<CacheOperationResult> StageVerifiedAsync(
        Stream sourceStream,
        string expectedSha256,
        long? availableFreeDiskBytesOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);

        if (!PeerCacheNetworkValidator.IsValidSha256Hex(expectedSha256))
        {
            return new CacheOperationResult(false, "invalid_sha256_digest", "Expected SHA-256 digest is malformed.");
        }

        var normalized = PeerCacheNetworkValidator.NormalizeSha256Hex(expectedSha256);
        Directory.CreateDirectory(_rootDirectory);

        var freeBytes = availableFreeDiskBytesOverride ?? TryGetVolumeAvailableFreeBytes(_rootDirectory);
        if (freeBytes.HasValue && freeBytes.Value < _minFreeDiskBytes)
        {
            return new CacheOperationResult(
                false,
                "insufficient_disk_space",
                $"Free space ({freeBytes.Value} bytes) is below minimum floor ({_minFreeDiskBytes} bytes).");
        }

        var tempPath = Path.Combine(_rootDirectory, $"{normalized}.{Guid.NewGuid():N}.part");
        var finalPath = GetDigestFilePath(normalized);

        try
        {
            long totalBytes = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];

            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                useAsync: true))
            {
                int read;
                while ((read = await sourceStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (totalBytes + read > _maxCacheBytes)
                    {
                        fs.Close();
                        TryDeleteFile(tempPath);
                        return new CacheOperationResult(
                            false,
                            "cache_quota_exceeded",
                            $"Artifact exceeds cache quota ({_maxCacheBytes} bytes).");
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    totalBytes += read;
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (totalBytes <= 0)
            {
                TryDeleteFile(tempPath);
                return new CacheOperationResult(false, "empty_package_rejected", "Empty package streams are rejected.");
            }

            if (freeBytes.HasValue && freeBytes.Value - totalBytes < _minFreeDiskBytes)
            {
                TryDeleteFile(tempPath);
                return new CacheOperationResult(
                    false,
                    "insufficient_disk_space",
                    $"Staging {totalBytes} bytes would breach minimum free disk space floor ({_minFreeDiskBytes} bytes).");
            }

            var actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualSha, normalized, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(tempPath);
                return new CacheOperationResult(
                    false,
                    "sha256_mismatch",
                    $"Expected SHA-256 '{normalized}', observed '{actualSha}'.");
            }

            lock (_syncRoot)
            {
                if (!TryEnsureQuotaHeadroomLocked(totalBytes, normalized, out var evictionReason))
                {
                    TryDeleteFile(tempPath);
                    return new CacheOperationResult(
                        false,
                        evictionReason,
                        "Unable to reclaim cache headroom without evicting active or pinned artifacts.");
                }

                File.Move(tempPath, finalPath, overwrite: true);
                var now = DateTime.UtcNow;
                File.SetLastAccessTimeUtc(finalPath, now);
                var artifact = new SoftwareCentreCachedArtifact(
                    normalized,
                    totalBytes,
                    finalPath,
                    _pinnedDigests.Contains(normalized),
                    new DateTimeOffset(now, TimeSpan.Zero));
                return new CacheOperationResult(true, "cached_verified", "Artifact verified and cached.", artifact);
            }
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public async Task<CacheOperationResult> VerifyBeforeInstallAsync(
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        if (!PeerCacheNetworkValidator.IsValidSha256Hex(expectedSha256))
        {
            return new CacheOperationResult(false, "invalid_sha256_digest", "Expected SHA-256 digest is malformed.");
        }

        var normalized = PeerCacheNetworkValidator.NormalizeSha256Hex(expectedSha256);
        var path = GetDigestFilePath(normalized);
        if (!File.Exists(path))
        {
            return new CacheOperationResult(false, "cache_miss", $"Cached artifact '{normalized}' was not found.");
        }

        long length;
        string actualSha;
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true))
        {
            length = fs.Length;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];
            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
            }

            actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        if (!string.Equals(actualSha, normalized, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteFile(path);
            return new CacheOperationResult(
                false,
                "cache_integrity_mismatch",
                $"Cached artifact failed pre-install integrity verification (expected '{normalized}', got '{actualSha}') and was purged.");
        }

        var now = DateTime.UtcNow;
        File.SetLastAccessTimeUtc(path, now);
        bool pinned;
        lock (_syncRoot)
        {
            pinned = _pinnedDigests.Contains(normalized);
        }

        return new CacheOperationResult(
            true,
            "cache_integrity_verified",
            "Cached artifact integrity verified for install.",
            new SoftwareCentreCachedArtifact(normalized, length, path, pinned, new DateTimeOffset(now, TimeSpan.Zero)));
    }

    public IReadOnlyList<SoftwareCentreCachedArtifact> ListArtifacts()
    {
        lock (_syncRoot)
        {
            if (!Directory.Exists(_rootDirectory))
            {
                return Array.Empty<SoftwareCentreCachedArtifact>();
            }

            var results = new List<SoftwareCentreCachedArtifact>();
            foreach (var file in new DirectoryInfo(_rootDirectory).EnumerateFiles("*.pkg", SearchOption.TopDirectoryOnly))
            {
                var sha = Path.GetFileNameWithoutExtension(file.Name);
                results.Add(new SoftwareCentreCachedArtifact(
                    sha,
                    file.Length,
                    file.FullName,
                    _pinnedDigests.Contains(sha),
                    new DateTimeOffset(file.LastAccessTimeUtc, TimeSpan.Zero)));
            }

            return results.OrderBy(a => a.LastAccessedUtc).ToList();
        }
    }

    private string GetDigestFilePath(string normalizedSha256)
    {
        var candidate = Path.GetFullPath(Path.Combine(_rootDirectory, $"{normalizedSha256}.pkg"));
        var rootWithSep = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved cache path escapes root directory.");
        }

        return candidate;
    }

    private bool TryEnsureQuotaHeadroomLocked(long incomingBytes, string excludeSha, out string reasonCode)
    {
        var files = new DirectoryInfo(_rootDirectory)
            .EnumerateFiles("*.pkg", SearchOption.TopDirectoryOnly)
            .Where(f => !string.Equals(Path.GetFileNameWithoutExtension(f.Name), excludeSha, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.LastAccessTimeUtc)
            .ToList();

        var totalBytes = files.Sum(f => f.Length);
        if (totalBytes + incomingBytes <= _maxCacheBytes)
        {
            reasonCode = "ok";
            return true;
        }

        foreach (var candidate in files)
        {
            var sha = Path.GetFileNameWithoutExtension(candidate.Name);
            if (_pinnedDigests.Contains(sha))
            {
                continue;
            }

            var freed = candidate.Length;
            TryDeleteFile(candidate.FullName);
            totalBytes -= freed;
            if (totalBytes + incomingBytes <= _maxCacheBytes)
            {
                reasonCode = "ok";
                return true;
            }
        }

        reasonCode = "cache_quota_exceeded_pinned";
        return false;
    }

    private static long? TryGetVolumeAvailableFreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temp or tampered files.
        }
    }
}
