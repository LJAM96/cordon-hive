using System.Security.Cryptography;
using System.Text;
using Hive.Windows.Deployments;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class SoftwareCentreWindowsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hive-sc-cache-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static (byte[] Bytes, string Sha256) CreatePayload(string seed, int byteLength)
    {
        var payload = new byte[byteLength];
        var seedBytes = Encoding.UTF8.GetBytes(seed);
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = seedBytes[i % seedBytes.Length];
        }

        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        return (payload, sha);
    }

    [Fact]
    public async Task CacheManager_StagesVerifiesDetectsTamperingEnforcesPinnedLruAndDisablesPeerSharingByDefault()
    {
        // Quota allows 2 items of 1024 bytes (2200 bytes)
        var manager = new SoftwareCentreCacheManager(_tempRoot, maxCacheBytes: 2200, minFreeDiskBytes: 4096);
        Assert.False(manager.PeerSharingAllowed);

        var (bytes1, sha1) = CreatePayload("pkg-alpha", 1024);
        var (bytes2, sha2) = CreatePayload("pkg-beta", 1024);
        var (bytes3, sha3) = CreatePayload("pkg-gamma", 1024);

        // Wrong digest rejected on staging
        using (var wrongStream = new MemoryStream(bytes1))
        {
            var mismatch = await manager.StageVerifiedAsync(wrongStream, sha2, availableFreeDiskBytesOverride: 100_000);
            Assert.False(mismatch.Succeeded);
            Assert.Equal("sha256_mismatch", mismatch.ReasonCode);
        }

        // Insufficient disk space floor rejected
        using (var lowDiskStream = new MemoryStream(bytes1))
        {
            var lowDisk = await manager.StageVerifiedAsync(lowDiskStream, sha1, availableFreeDiskBytesOverride: 4500);
            Assert.False(lowDisk.Succeeded);
            Assert.Equal("insufficient_disk_space", lowDisk.ReasonCode);
        }

        // Stage pkg1 & pkg2 cleanly
        using (var s1 = new MemoryStream(bytes1))
        {
            Assert.True((await manager.StageVerifiedAsync(s1, sha1, availableFreeDiskBytesOverride: 100_000)).Succeeded);
        }

        using (var s2 = new MemoryStream(bytes2))
        {
            Assert.True((await manager.StageVerifiedAsync(s2, sha2, availableFreeDiskBytesOverride: 100_000)).Succeeded);
        }

        // Pin pkg1 and touch older/newer access timestamps so pkg1 stays protected during LRU eviction
        manager.Pin(sha1);
        File.SetLastAccessTimeUtc(Path.Combine(_tempRoot, $"{sha1}.pkg"), DateTime.UtcNow.AddHours(-5));
        File.SetLastAccessTimeUtc(Path.Combine(_tempRoot, $"{sha2}.pkg"), DateTime.UtcNow.AddHours(-1));

        // Staging pkg3 evicts unpinned pkg2 while retaining pinned pkg1
        using (var s3 = new MemoryStream(bytes3))
        {
            var staged3 = await manager.StageVerifiedAsync(s3, sha3, availableFreeDiskBytesOverride: 100_000);
            Assert.True(staged3.Succeeded);
        }

        var remaining = manager.ListArtifacts().Select(a => a.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(sha1, remaining);
        Assert.DoesNotContain(sha2, remaining);
        Assert.Contains(sha3, remaining);

        // Pin both pkg1 and pkg3 -> staging pkg2 fails closed rather than evicting pinned artifacts
        manager.Pin(sha3);
        using (var s2Retry = new MemoryStream(bytes2))
        {
            var pinnedBlocked = await manager.StageVerifiedAsync(s2Retry, sha2, availableFreeDiskBytesOverride: 100_000);
            Assert.False(pinnedBlocked.Succeeded);
            Assert.Equal("cache_quota_exceeded_pinned", pinnedBlocked.ReasonCode);
        }

        // Pre-install verification succeeds cleanly on intact artifact
        var verifyOk = await manager.VerifyBeforeInstallAsync(sha1);
        Assert.True(verifyOk.Succeeded);

        // Corrupt pkg1 on disk -> VerifyBeforeInstallAsync fails closed and purges tampered file
        var pkg1Path = Path.Combine(_tempRoot, $"{sha1}.pkg");
        var tampered = (byte[])bytes1.Clone();
        tampered[0] ^= 0xFF;
        await File.WriteAllBytesAsync(pkg1Path, tampered);

        var verifyTampered = await manager.VerifyBeforeInstallAsync(sha1);
        Assert.False(verifyTampered.Succeeded);
        Assert.Equal("cache_integrity_mismatch", verifyTampered.ReasonCode);
        Assert.False(File.Exists(pkg1Path));
    }
}
