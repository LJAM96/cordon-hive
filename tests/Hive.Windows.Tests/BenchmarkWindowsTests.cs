using System.Security.Cryptography;
using Hive.Contracts;
using Hive.Domain.Benchmarks;
using Hive.Windows.Benchmarks;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class BenchmarkWindowsTests : IDisposable
{
    private readonly string _scratchRoot = Path.Combine(Path.GetTempPath(), $"hive-bench-scratch-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratchRoot))
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task SyntheticRunner_ExecutesCleanlyVerifiesSignatureCleansScratchAndCancelsOnProtection()
    {
        Directory.CreateDirectory(_scratchRoot);
        var (privPem, pubPem, _) = BenchmarkProfileCrypto.CreateSigningKeyPair();
        var nowUtc = DateTimeOffset.UtcNow;

        var profile = new BenchmarkProfileDto(
            Guid.NewGuid(),
            "Synthetic Scratch Hash",
            "1.0",
            nameof(BenchmarkWorkloadKind.CpuHashing),
            "hive-bench-1.0",
            16384,
            new string('a', 64),
            RepeatCount: 3,
            MaxTempCelsius: 90.0,
            MinFreeSpaceBytes: 1024,
            nowUtc.AddMinutes(-5),
            nowUtc.AddDays(1),
            BenchmarkProfileCrypto.ComputeKeyId(pubPem));

        var envelope = BenchmarkProfileCrypto.Sign(profile, privPem, pubPem);
        var runner = new SyntheticBenchmarkRunner();

        // Untrusted key rejected fail-closed
        var (_, wrongPubPem, _) = BenchmarkProfileCrypto.CreateSigningKeyPair();
        var badKeyRes = await runner.RunAsync(envelope, _scratchRoot, [_scratchRoot], () => false, wrongPubPem, nowUtc);
        Assert.False(badKeyRes.Succeeded);
        Assert.Equal("benchmark_untrusted_key", badKeyRes.ReasonCode);

        // Evidence path rejected fail-closed
        var badPathRes = await runner.RunAsync(envelope, @"C:\Evidence\Scratch", [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.False(badPathRes.Succeeded);
        Assert.Equal("scratch_evidence_path_rejected", badPathRes.ReasonCode);

        // Valid execution completes 3 samples and leaves scratch directory empty of run subdirs
        var okRes = await runner.RunAsync(envelope, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.True(okRes.Succeeded);
        Assert.Equal("Completed", okRes.OutcomeStatus);
        Assert.True(okRes.ScratchCleaned);
        Assert.Equal(3, okRes.Samples.Count);
        Assert.Empty(Directory.GetDirectories(_scratchRoot));

        // Protection lock triggers cancellation + full scratch cleanup
        var protectedRes = await runner.RunAsync(envelope, _scratchRoot, [_scratchRoot], () => true, pubPem, nowUtc);
        Assert.False(protectedRes.Succeeded);
        Assert.Equal("CancelledProtectedWorkload", protectedRes.OutcomeStatus);
        Assert.True(protectedRes.ScratchCleaned);
        Assert.Empty(Directory.GetDirectories(_scratchRoot));

        // Pre-cancelled CancellationToken marks run InvalidInterrupted and leaves zero scratch files
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var interruptedRes = await runner.RunAsync(envelope, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc, cts.Token);
        Assert.False(interruptedRes.Succeeded);
        Assert.Equal("InvalidInterrupted", interruptedRes.OutcomeStatus);
        Assert.True(interruptedRes.ScratchCleaned);
    }
}
