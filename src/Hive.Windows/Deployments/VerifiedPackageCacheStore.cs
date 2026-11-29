using System.Security.Cryptography;
using Hive.Domain.Resilience;

namespace Hive.Windows.Deployments;

public sealed record VerifiedCachedPackageInfo(
    string Sha256,
    long SizeBytes,
    string FilePath,
    DateTimeOffset LastAccessedUtc);

/// <summary>
/// Digest-keyed immutable local cache store for optional E12 peer-assisted package delivery.
/// Only stores and serves whole-file SHA-256 verified bytes under {root}/{sha256}.pkg;
/// never accepts arbitrary paths, enforces strict byte quotas, and supports instant purge (V40).
/// </summary>
public sealed class VerifiedPackageCacheStore
{
    private const int BufferSize = 81920;
    private readonly string _rootDirectory;
    private readonly long _maxCacheBytes;
    private readonly object _syncRoot = new();

    public VerifiedPackageCacheStore(string rootDirectory, long maxCacheBytes = 20L * 1024L * 1024L * 1024L)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (maxCacheBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCacheBytes), "MaxCacheBytes must be positive.");
        }

        _rootDirectory = Path.GetFullPath(rootDirectory);
        _maxCacheBytes = maxCacheBytes;
        Directory.CreateDirectory(_rootDirectory);
    }

    public string RootDirectory => _rootDirectory;

    public long MaxCacheBytes => _maxCacheBytes;

    public async Task<(bool Stored, string ReasonCode, VerifiedCachedPackageInfo? Info)> StageAndVerifyAsync(
        Stream sourceStream,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);

        if (!PeerCacheNetworkValidator.IsValidSha256Hex(expectedSha256))
        {
            return (false, "invalid_sha256_digest", null);
        }

        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(expectedSha256);
        Directory.CreateDirectory(_rootDirectory);

        var tempPath = Path.Combine(_rootDirectory, $"{normalizedSha}.{Guid.NewGuid():N}.part");
        var finalPath = GetSafeDigestFilePath(normalizedSha);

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
                        return (false, "cache_quota_exceeded", null);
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
                return (false, "empty_package_rejected", null);
            }

            var actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualSha, normalizedSha, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(tempPath);
                return (false, "sha256_mismatch", null);
            }

            lock (_syncRoot)
            {
                EnsureQuotaHeadroomLocked(totalBytes, excludeFileName: Path.GetFileName(finalPath));
                File.Move(tempPath, finalPath, overwrite: true);
                var now = DateTime.UtcNow;
                File.SetLastAccessTimeUtc(finalPath, now);
                return (true, "cached_verified", new VerifiedCachedPackageInfo(normalizedSha, totalBytes, finalPath, new DateTimeOffset(now, TimeSpan.Zero)));
            }
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public bool TryGetInfo(string sha256, out VerifiedCachedPackageInfo? info)
    {
        info = null;
        if (!PeerCacheNetworkValidator.IsValidSha256Hex(sha256))
        {
            return false;
        }

        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(sha256);
        var path = GetSafeDigestFilePath(normalizedSha);

        lock (_syncRoot)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var fi = new FileInfo(path);
            info = new VerifiedCachedPackageInfo(
                normalizedSha,
                fi.Length,
                path,
                new DateTimeOffset(fi.LastAccessTimeUtc, TimeSpan.Zero));
            return true;
        }
    }

    public Stream? OpenReadRange(string sha256, long startOffset, long length)
    {
        if (startOffset < 0 || length < 0 || !PeerCacheNetworkValidator.IsValidSha256Hex(sha256))
        {
            return null;
        }

        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(sha256);
        var path = GetSafeDigestFilePath(normalizedSha);

        lock (_syncRoot)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var fi = new FileInfo(path);
            if (startOffset >= fi.Length)
            {
                return null;
            }

            var boundedLength = Math.Min(length, fi.Length - startOffset);
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
            try
            {
                fs.Seek(startOffset, SeekOrigin.Begin);
                return new BoundedReadStream(fs, boundedLength);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }
    }

    public long GetTotalCachedBytes()
    {
        lock (_syncRoot)
        {
            if (!Directory.Exists(_rootDirectory))
            {
                return 0;
            }

            return Directory.EnumerateFiles(_rootDirectory, "*.pkg")
                .Sum(p => new FileInfo(p).Length);
        }
    }

    public int PurgeAll()
    {
        lock (_syncRoot)
        {
            if (!Directory.Exists(_rootDirectory))
            {
                return 0;
            }

            var count = 0;
            foreach (var file in Directory.EnumerateFiles(_rootDirectory))
            {
                TryDeleteFile(file);
                count++;
            }

            return count;
        }
    }

    private string GetSafeDigestFilePath(string normalizedSha256)
    {
        var candidate = Path.GetFullPath(Path.Combine(_rootDirectory, $"{normalizedSha256}.pkg"));
        var rootWithSep = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved cache path escapes configured cache root.");
        }

        return candidate;
    }

    private void EnsureQuotaHeadroomLocked(long incomingBytes, string excludeFileName)
    {
        if (!Directory.Exists(_rootDirectory))
        {
            return;
        }

        var files = Directory.EnumerateFiles(_rootDirectory, "*.pkg")
            .Select(p => new FileInfo(p))
            .Where(fi => !string.Equals(fi.Name, excludeFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(fi => fi.LastAccessTimeUtc)
            .ThenBy(fi => fi.CreationTimeUtc)
            .ToList();

        var totalBytes = files.Sum(fi => fi.Length);
        foreach (var fi in files)
        {
            if (totalBytes + incomingBytes <= _maxCacheBytes)
            {
                break;
            }

            totalBytes -= fi.Length;
            TryDeleteFile(fi.FullName);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp/evicted cache entry.
        }
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public BoundedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0 || count <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(count, _remaining);
            var read = _inner.Read(buffer, offset, toRead);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0 || buffer.Length == 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, _remaining);
            var read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
