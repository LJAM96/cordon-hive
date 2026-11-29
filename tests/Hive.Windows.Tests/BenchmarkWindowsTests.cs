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
            SyntheticBenchmarkDataset.ComputeExpectedSha256(16384),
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

    [Fact]
    public async Task SyntheticRunner_MaterializesFullDatasetOver64KiB_RejectsUnsupportedKindsAndDigestMismatch_EnforcesLiveThermalAndSpaceLimits_AndCleansOnIoError()
    {
        Directory.CreateDirectory(_scratchRoot);
        var (privPem, pubPem, _) = BenchmarkProfileCrypto.CreateSigningKeyPair();
        var nowUtc = DateTimeOffset.UtcNow;
        var runner = new SyntheticBenchmarkRunner();

        BenchmarkProfileDto MakeProfile(string workloadKind, long datasetBytes = 196608, string? overrideSha = null) =>
            new(
                Guid.NewGuid(),
                $"Profile-{workloadKind}",
                "1.0",
                workloadKind,
                "hive-bench-1.0",
                datasetBytes,
                overrideSha ?? SyntheticBenchmarkDataset.ComputeExpectedSha256(Math.Clamp(datasetBytes, SyntheticBenchmarkDataset.MinDatasetBytes, SyntheticBenchmarkDataset.MaxDatasetBytes)),
                RepeatCount: 2,
                MaxTempCelsius: 80.0,
                MinFreeSpaceBytes: 1_000_000,
                nowUtc.AddMinutes(-5),
                nowUtc.AddDays(1),
                BenchmarkProfileCrypto.ComputeKeyId(pubPem));

        // 1. >64 KiB dataset on SequentialStorage & RandomStorage processes full 192 KiB per sample and cleans scratch
        var seqEnv = BenchmarkProfileCrypto.Sign(MakeProfile(nameof(BenchmarkWorkloadKind.SequentialStorage), 196608), privPem, pubPem);
        var seqRes = await runner.RunAsync(seqEnv, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.True(seqRes.Succeeded);
        Assert.Equal("Completed", seqRes.OutcomeStatus);
        Assert.True(seqRes.ScratchCleaned);
        Assert.Equal(2, seqRes.Samples.Count);
        Assert.All(seqRes.Samples, s => Assert.Equal(196608, s.BytesProcessed));
        Assert.Empty(Directory.GetDirectories(_scratchRoot));

        var randEnv = BenchmarkProfileCrypto.Sign(MakeProfile(nameof(BenchmarkWorkloadKind.RandomStorage), 131072), privPem, pubPem);
        var randRes = await runner.RunAsync(randEnv, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.True(randRes.Succeeded);
        Assert.All(randRes.Samples, s => Assert.Equal(131072, s.BytesProcessed));
        Assert.Empty(Directory.GetDirectories(_scratchRoot));

        // 2. Unsupported workload kinds (e.g. GpuCompute, ControlledNetwork) are rejected rather than falsely faking disk hashing
        var gpuEnv = BenchmarkProfileCrypto.Sign(MakeProfile(nameof(BenchmarkWorkloadKind.GpuCompute), 16384), privPem, pubPem);
        var gpuRes = await runner.RunAsync(gpuEnv, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.False(gpuRes.Succeeded);
        Assert.Equal("Failed", gpuRes.OutcomeStatus);
        Assert.Equal("benchmark_unsupported_workload_kind", gpuRes.ReasonCode);

        // 3. Digest mismatch and out-of-bounds dataset size are rejected fail-closed
        var badDigestEnv = BenchmarkProfileCrypto.Sign(MakeProfile(nameof(BenchmarkWorkloadKind.CpuHashing), 16384, new string('f', 64)), privPem, pubPem);
        var badDigestRes = await runner.RunAsync(badDigestEnv, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.False(badDigestRes.Succeeded);
        Assert.Equal("benchmark_dataset_digest_mismatch", badDigestRes.ReasonCode);

        var hugeSizeEnv = BenchmarkProfileCrypto.Sign(MakeProfile(nameof(BenchmarkWorkloadKind.CpuHashing), 128L * 1024L * 1024L), privPem, pubPem);
        var hugeSizeRes = await runner.RunAsync(hugeSizeEnv, _scratchRoot, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.False(hugeSizeRes.Succeeded);
        Assert.Equal("benchmark_dataset_size_unsupported", hugeSizeRes.ReasonCode);

        // 4. Mid-run thermal exceedance aborts with AbortedThermalOrSpaceLimit & cleans scratch
        var tempSamples = 0;
        var hotRes = await runner.RunAsync(
            seqEnv,
            _scratchRoot,
            [_scratchRoot],
            () => false,
            pubPem,
            nowUtc,
            readCurrentTempCelsius: () => ++tempSamples >= 3 ? 91.5 : 55.0);
        Assert.False(hotRes.Succeeded);
        Assert.Equal("AbortedThermalOrSpaceLimit", hotRes.OutcomeStatus);
        Assert.Equal("benchmark_aborted_thermal_limit", hotRes.ReasonCode);
        Assert.True(hotRes.ScratchCleaned);
        Assert.Empty(Directory.GetDirectories(_scratchRoot));

        // 5. Low disk space aborts with AbortedThermalOrSpaceLimit
        var lowSpaceRes = await runner.RunAsync(
            seqEnv,
            _scratchRoot,
            [_scratchRoot],
            () => false,
            pubPem,
            nowUtc,
            readCurrentTempCelsius: () => 55.0,
            readAvailableFreeSpaceBytes: _ => 512L);
        Assert.False(lowSpaceRes.Succeeded);
        Assert.Equal("AbortedThermalOrSpaceLimit", lowSpaceRes.OutcomeStatus);
        Assert.Equal("benchmark_aborted_space_limit", lowSpaceRes.ReasonCode);

        // 6. Non-cancellation IO failure triggers unconditional finally cleanup and returns Failed outcome
        var fileBlockingDir = Path.Combine(_scratchRoot, "not-a-directory.txt");
        await File.WriteAllTextAsync(fileBlockingDir, "occupy");
        var ioErrRes = await runner.RunAsync(seqEnv, fileBlockingDir, [_scratchRoot], () => false, pubPem, nowUtc);
        Assert.False(ioErrRes.Succeeded);
        Assert.Equal("Failed", ioErrRes.OutcomeStatus);
        Assert.Equal("benchmark_scratch_io_error", ioErrRes.ReasonCode);
    }
}
