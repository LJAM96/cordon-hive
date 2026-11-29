using System.Diagnostics;
using System.IO.Compression;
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
/// scratch directories, cancelling on protection locks, thermal/space limit breaches, or tokens and
/// guaranteeing cleanup on exit/interruption/IO failure (FR20, V36).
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
        CancellationToken cancellationToken = default,
        Func<double?>? readCurrentTempCelsius = null,
        Func<string, long?>? readAvailableFreeSpaceBytes = null)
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

        if (!Enum.TryParse<BenchmarkWorkloadKind>(envelope.Profile.WorkloadKind?.Trim(), ignoreCase: true, out var workloadKind) ||
            !IsSupportedWorkloadKind(workloadKind))
        {
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.Failed),
                "benchmark_unsupported_workload_kind",
                ScratchCleaned: true,
                Array.Empty<BenchmarkSampleDto>());
        }

        var datasetBytes = envelope.Profile.SyntheticDatasetBytes;
        if (datasetBytes is < SyntheticBenchmarkDataset.MinDatasetBytes or > SyntheticBenchmarkDataset.MaxDatasetBytes)
        {
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.Failed),
                "benchmark_dataset_size_unsupported",
                ScratchCleaned: true,
                Array.Empty<BenchmarkSampleDto>());
        }

        var expectedDigest = SyntheticBenchmarkDataset.ComputeExpectedSha256(datasetBytes);
        if (!string.Equals(envelope.Profile.DatasetSha256?.Trim(), expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            return new BenchmarkExecutionResult(
                false,
                nameof(BenchmarkRunStatus.Failed),
                "benchmark_dataset_digest_mismatch",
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

        var spaceReader = readAvailableFreeSpaceBytes ?? ReadDriveAvailableFreeSpaceBytes;
        var initialSafety = EvaluateLiveSafety(
            envelope.Profile,
            scratchRootPath,
            isProtectedWorkloadActive,
            readCurrentTempCelsius,
            spaceReader,
            cancellationToken);
        if (!initialSafety.Allowed)
        {
            return new BenchmarkExecutionResult(
                false,
                initialSafety.OutcomeStatus,
                initialSafety.ReasonCode,
                ScratchCleaned: true,
                Array.Empty<BenchmarkSampleDto>());
        }

        var runScratchDir = Path.Combine(Path.GetFullPath(scratchRootPath.Trim()), $"run-{Guid.NewGuid():N}");
        var samples = new List<BenchmarkSampleDto>(envelope.Profile.RepeatCount);
        var succeeded = false;
        var outcomeStatus = nameof(BenchmarkRunStatus.Failed);
        var reasonCode = "benchmark_execution_error";

        try
        {
            Directory.CreateDirectory(runScratchDir);

            for (var i = 1; i <= envelope.Profile.RepeatCount; i++)
            {
                var guard = EvaluateLiveSafety(
                    envelope.Profile,
                    scratchRootPath,
                    isProtectedWorkloadActive,
                    readCurrentTempCelsius,
                    spaceReader,
                    cancellationToken);
                if (!guard.Allowed)
                {
                    outcomeStatus = guard.OutcomeStatus;
                    reasonCode = guard.ReasonCode;
                    return new BenchmarkExecutionResult(false, outcomeStatus, reasonCode, ScratchCleaned: true, samples);
                }

                var sw = Stopwatch.StartNew();
                await ExecuteWorkloadIterationAsync(
                    workloadKind,
                    runScratchDir,
                    i,
                    datasetBytes,
                    expectedDigest,
                    cancellationToken).ConfigureAwait(false);
                sw.Stop();

                var postGuard = EvaluateLiveSafety(
                    envelope.Profile,
                    scratchRootPath,
                    isProtectedWorkloadActive,
                    readCurrentTempCelsius,
                    spaceReader,
                    cancellationToken);
                if (!postGuard.Allowed)
                {
                    outcomeStatus = postGuard.OutcomeStatus;
                    reasonCode = postGuard.ReasonCode;
                    return new BenchmarkExecutionResult(false, outcomeStatus, reasonCode, ScratchCleaned: true, samples);
                }

                var seconds = Math.Max(0.0001, sw.Elapsed.TotalSeconds);
                var throughput = Math.Round(datasetBytes / (1024.0 * 1024.0) / seconds, 3);
                samples.Add(new BenchmarkSampleDto(i, seconds, datasetBytes, throughput, "MB/s"));
            }

            succeeded = true;
            outcomeStatus = nameof(BenchmarkRunStatus.Completed);
            reasonCode = "benchmark_completed";
        }
        catch (OperationCanceledException)
        {
            succeeded = false;
            outcomeStatus = nameof(BenchmarkRunStatus.InvalidInterrupted);
            reasonCode = "benchmark_interrupted";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            succeeded = false;
            outcomeStatus = nameof(BenchmarkRunStatus.Failed);
            reasonCode = "benchmark_scratch_io_error";
        }
        catch (Exception)
        {
            succeeded = false;
            outcomeStatus = nameof(BenchmarkRunStatus.Failed);
            reasonCode = "benchmark_execution_error";
        }
        finally
        {
            var cleaned = CleanupScratchDirectory(runScratchDir);
            if (!cleaned && succeeded)
            {
                succeeded = false;
                outcomeStatus = nameof(BenchmarkRunStatus.Failed);
                reasonCode = "benchmark_scratch_cleanup_failed";
            }
        }

        return new BenchmarkExecutionResult(
            succeeded,
            outcomeStatus,
            reasonCode,
            !Directory.Exists(runScratchDir),
            samples);
    }

    private static bool IsSupportedWorkloadKind(BenchmarkWorkloadKind kind) =>
        kind is BenchmarkWorkloadKind.CpuHashing
            or BenchmarkWorkloadKind.SequentialStorage
            or BenchmarkWorkloadKind.RandomStorage
            or BenchmarkWorkloadKind.MemoryBandwidth
            or BenchmarkWorkloadKind.Compression;

    private static (bool Allowed, string OutcomeStatus, string ReasonCode) EvaluateLiveSafety(
        BenchmarkProfileDto profile,
        string scratchRootPath,
        Func<bool> isProtectedWorkloadActive,
        Func<double?>? readCurrentTempCelsius,
        Func<string, long?> readAvailableFreeSpaceBytes,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return (false, nameof(BenchmarkRunStatus.InvalidInterrupted), "benchmark_interrupted");
        }

        var safety = BenchmarkSafetyEvaluator.Evaluate(new BenchmarkSafetyInput(
            ConsentConfirmed: true,
            ProtectedModeActive: isProtectedWorkloadActive(),
            HasActiveForensicOperationLock: false,
            HasActiveDeploymentLease: false,
            profile.MaxTempCelsius,
            profile.MinFreeSpaceBytes,
            readCurrentTempCelsius?.Invoke(),
            readAvailableFreeSpaceBytes(scratchRootPath)));

        if (safety.Allowed)
        {
            return (true, string.Empty, safety.ReasonCode);
        }

        var mappedStatus = safety.ReasonCode switch
        {
            "benchmark_cancelled_protection_active" => nameof(BenchmarkRunStatus.CancelledProtectedWorkload),
            "benchmark_aborted_thermal_limit" or "benchmark_aborted_space_limit" => nameof(BenchmarkRunStatus.AbortedThermalOrSpaceLimit),
            _ => nameof(BenchmarkRunStatus.Failed)
        };
        return (false, mappedStatus, safety.ReasonCode);
    }

    private static long? ReadDriveAvailableFreeSpaceBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path.Trim()));
            return string.IsNullOrWhiteSpace(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    private static async Task ExecuteWorkloadIterationAsync(
        BenchmarkWorkloadKind workloadKind,
        string runScratchDir,
        int iteration,
        long datasetBytes,
        string expectedDigest,
        CancellationToken cancellationToken)
    {
        switch (workloadKind)
        {
            case BenchmarkWorkloadKind.CpuHashing:
                RunCpuHashing(datasetBytes, expectedDigest, cancellationToken);
                break;

            case BenchmarkWorkloadKind.MemoryBandwidth:
                RunMemoryBandwidth(datasetBytes, cancellationToken);
                break;

            case BenchmarkWorkloadKind.Compression:
                RunCompression(datasetBytes, cancellationToken);
                break;

            case BenchmarkWorkloadKind.SequentialStorage:
                await RunSequentialStorageAsync(runScratchDir, iteration, datasetBytes, expectedDigest, cancellationToken).ConfigureAwait(false);
                break;

            case BenchmarkWorkloadKind.RandomStorage:
                await RunRandomStorageAsync(runScratchDir, iteration, datasetBytes, cancellationToken).ConfigureAwait(false);
                break;

            default:
                throw new NotSupportedException($"Unsupported workload kind '{workloadKind}'.");
        }
    }

    private static void RunCpuHashing(long datasetBytes, string expectedDigest, CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[SyntheticBenchmarkDataset.ChunkSizeBytes];
        long offset = 0;
        while (offset < datasetBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunkLen = (int)Math.Min(buffer.Length, datasetBytes - offset);
            SyntheticBenchmarkDataset.FillDeterministicBytes(buffer.AsSpan(0, chunkLen), offset);
            hasher.AppendData(buffer, 0, chunkLen);
            offset += chunkLen;
        }

        var actualDigest = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!string.Equals(actualDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Synthetic dataset digest verification failed.");
        }
    }

    private static void RunMemoryBandwidth(long datasetBytes, CancellationToken cancellationToken)
    {
        var chunkSize = (int)Math.Min(SyntheticBenchmarkDataset.ChunkSizeBytes, datasetBytes);
        var src = new byte[chunkSize];
        var dst = new byte[chunkSize];
        long offset = 0;
        while (offset < datasetBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var len = (int)Math.Min(chunkSize, datasetBytes - offset);
            SyntheticBenchmarkDataset.FillDeterministicBytes(src.AsSpan(0, len), offset);
            Buffer.BlockCopy(src, 0, dst, 0, len);
            offset += len;
        }
    }

    private static void RunCompression(long datasetBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[SyntheticBenchmarkDataset.ChunkSizeBytes];
        using var gzip = new GZipStream(Stream.Null, CompressionLevel.Fastest, leaveOpen: true);
        long offset = 0;
        while (offset < datasetBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var len = (int)Math.Min(buffer.Length, datasetBytes - offset);
            SyntheticBenchmarkDataset.FillDeterministicBytes(buffer.AsSpan(0, len), offset);
            gzip.Write(buffer, 0, len);
            offset += len;
        }
    }

    private static async Task RunSequentialStorageAsync(
        string runScratchDir,
        int iteration,
        long datasetBytes,
        string expectedDigest,
        CancellationToken cancellationToken)
    {
        var filePath = Path.Combine(runScratchDir, $"synth-seq-{iteration}.dat");
        var buffer = new byte[SyntheticBenchmarkDataset.ChunkSizeBytes];

        await using (var writeStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
        {
            long offset = 0;
            while (offset < datasetBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var len = (int)Math.Min(buffer.Length, datasetBytes - offset);
                SyntheticBenchmarkDataset.FillDeterministicBytes(buffer.AsSpan(0, len), offset);
                await writeStream.WriteAsync(buffer.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
                offset += len;
            }

            await writeStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var readStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true))
        {
            int read;
            while ((read = await readStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
            }
        }

        var actualDigest = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!string.Equals(actualDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Sequential storage verification digest mismatch.");
        }
    }

    private static async Task RunRandomStorageAsync(
        string runScratchDir,
        int iteration,
        long datasetBytes,
        CancellationToken cancellationToken)
    {
        var filePath = Path.Combine(runScratchDir, $"synth-rand-{iteration}.dat");
        var writeBuffer = new byte[SyntheticBenchmarkDataset.ChunkSizeBytes];

        await using (var writeStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, writeBuffer.Length, useAsync: true))
        {
            long offset = 0;
            while (offset < datasetBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var len = (int)Math.Min(writeBuffer.Length, datasetBytes - offset);
                SyntheticBenchmarkDataset.FillDeterministicBytes(writeBuffer.AsSpan(0, len), offset);
                await writeStream.WriteAsync(writeBuffer.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
                offset += len;
            }

            await writeStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        const int blockSize = 4096;
        var blockCount = (int)Math.Max(1, datasetBytes / blockSize);
        var readBuffer = new byte[blockSize];
        var rng = new Random(0x52414E44 ^ iteration);

        await using var readStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, blockSize, FileOptions.RandomAccess | FileOptions.Asynchronous);
        for (var b = 0; b < blockCount; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetOffset = (long)rng.Next(blockCount) * blockSize;
            readStream.Seek(targetOffset, SeekOrigin.Begin);
            await readStream.ReadExactlyAsync(readBuffer, cancellationToken).ConfigureAwait(false);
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
