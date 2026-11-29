using System.Diagnostics;
using System.Security.Cryptography;
using Hive.Contracts;
using Hive.Domain.Benchmarks;

namespace Hive.Windows.Benchmarks;

public sealed record BenchmarkExecutionResult(
    bool Succeeded,
    string OutcomeStatus,
    string ReasonCode,
    bool ScratchCleaned,
    IReadOnlyList<BenchmarkSampleDto> Samples);

/// <summary>
/// Executes versioned, cryptographically signed synthetic benchmarks inside allowlisted non-evidential
/// scratch directories, cancelling on protection locks/tokens and guaranteeing cleanup on exit/interruption (FR20, V36).
/// </summary>
public sealed class SyntheticBenchmarkRunner
{
    public async Task<BenchmarkExecutionResult> RunAsync(
        SignedBenchmarkProfileEnvelopeDto envelope,
        string scratchRootPath,
        IReadOnlyCollection<string> allowlistedScratchRoots,
        Func<bool> isProtectedWorkloadActive,
        string? trustedPublicKeyPem = null,
        DateTimeOffset? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isProtectedWorkloadActive);

        if (!BenchmarkProfileCrypto.Verify(envelope, out var sigReason, trustedPublicKeyPem, utcNow))
        {
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.Failed),
                sigReason,
                ScratchCleaned: true,
                Array.Empty<BenchmarkSampleDto>());
        }

        var (pathOk, pathCode, _) = BenchmarkScratchPathValidator.Validate(scratchRootPath, allowlistedScratchRoots);
        if (!pathOk)
        {
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.Failed),
                pathCode,
                ScratchCleaned: true,
                Array.Empty<BenchmarkSampleDto>());
        }

        if (isProtectedWorkloadActive())
        {
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.CancelledProtectedWorkload),
                "benchmark_cancelled_protection_active",
                ScratchCleaned: true,
                Array.Empty<BenchmarkSampleDto>());
        }

        var runScratchDir = Path.Combine(Path.GetFullPath(scratchRootPath.Trim()), $"run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(runScratchDir);

        var samples = new List<BenchmarkSampleDto>(envelope.Profile.RepeatCount);
        var datasetBytes = Math.Clamp(envelope.Profile.SyntheticDatasetBytes, 4096L, 64L * 1024L * 1024L);
        var payload = new byte[Math.Min(datasetBytes, 65536)];
        RandomNumberGenerator.Fill(payload);

        try
        {
            for (var i = 1; i <= envelope.Profile.RepeatCount; i++)
            {
                if (cancellationToken.IsCancellationRequested || isProtectedWorkloadActive())
                {
                    var cleaned = CleanupScratchDirectory(runScratchDir);
                    return new BenchmarkExecutionResult(
                        false,
                        cancellationToken.IsCancellationRequested
                            ? nameof(BenchmarkRunStatus.InvalidInterrupted)
                            : nameof(BenchmarkRunStatus.CancelledProtectedWorkload),
                        cancellationToken.IsCancellationRequested
                            ? "benchmark_interrupted"
                            : "benchmark_cancelled_protection_active",
                        cleaned,
                        samples);
                }

                var sw = Stopwatch.StartNew();
                var filePath = Path.Combine(runScratchDir, $"synth-{i}.dat");
                await File.WriteAllBytesAsync(filePath, payload, cancellationToken).ConfigureAwait(false);
                _ = SHA256.HashData(await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false));
                sw.Stop();

                var seconds = Math.Max(0.0001, sw.Elapsed.TotalSeconds);
                var throughput = Math.Round(payload.Length / (1024.0 * 1024.0) / seconds, 3);
                samples.Add(new BenchmarkSampleDto(i, seconds, payload.Length, throughput, "MB/s"));
            }

            var finalClean = CleanupScratchDirectory(runScratchDir);
            return new BenchmarkExecutionResult(
                true,
                nameof(BenchmarkRunStatus.Completed),
                "benchmark_completed",
                finalClean,
                samples);
        }
        catch (OperationCanceledException)
        {
            var cleaned = CleanupScratchDirectory(runScratchDir);
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.InvalidInterrupted),
                "benchmark_interrupted",
                cleaned,
                samples);
        }
    }

    public static bool CleanupScratchDirectory(string runScratchDir)
    {
        try
        {
            if (Directory.Exists(runScratchDir))
            {
                Directory.Delete(runScratchDir, recursive: true);
            }

            return !Directory.Exists(runScratchDir);
        }
        catch
        {
            return false;
        }
    }
}
