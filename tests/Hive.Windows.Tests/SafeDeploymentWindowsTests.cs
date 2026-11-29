using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Installer;
using Hive.Windows.Deployments;
using Hive.Windows.Ipc;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class SafeDeploymentWindowsTests : IDisposable
{
    private readonly string _tempDir;

    public SafeDeploymentWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CordonHive.SafeDeployTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task ResumablePackageDownloader_ResumesWithHttpRange206_AndVerifiesSha256()
    {
        var fullPayload = Encoding.UTF8.GetBytes("HEADER-0123456789-PAYLOAD-ABCDEFGHIJKLMNOPQRSTUVWXYZ-FOOTER");
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(fullPayload)).ToLowerInvariant();
        var splitOffset = 18;

        var destinationPath = Path.Combine(_tempDir, "pkg-resume.msi");
        var partPath = $"{destinationPath}.part";
        await File.WriteAllBytesAsync(partPath, fullPayload[..splitOffset]);

        RangeHeaderValue? observedRange = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            observedRange = request.Headers.Range;
            Assert.NotNull(observedRange);
            var rangeItem = Assert.Single(observedRange.Ranges);
            Assert.Equal(splitOffset, rangeItem.From);
            Assert.Null(rangeItem.To);

            var remaining = fullPayload[splitOffset..];
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(remaining)
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                splitOffset,
                fullPayload.Length - 1,
                fullPayload.Length);
            return response;
        });

        using var httpClient = new HttpClient(handler);
        var downloader = new ResumablePackageDownloader(httpClient);

        var result = await downloader.DownloadAsync(
            new Uri("https://hive.local/packages/test.msi"),
            destinationPath,
            expectedSha256);

        Assert.True(result.Success);
        Assert.Equal("download_verified", result.ReasonCode);
        Assert.Equal(destinationPath, result.DestinationPath);
        Assert.Equal(fullPayload.Length, result.BytesOnDisk);
        Assert.Equal(expectedSha256, result.ActualSha256);
        Assert.True(File.Exists(destinationPath));
        Assert.False(File.Exists(partPath));
        Assert.Equal(fullPayload, await File.ReadAllBytesAsync(destinationPath));
    }

    [Fact]
    public async Task ResumablePackageDownloader_RestartsFromByteZero_WhenServerReturns200Ok()
    {
        var fullPayload = Encoding.UTF8.GetBytes("FRESH-COMPLETE-MSI-CONTENT-1234567890");
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(fullPayload)).ToLowerInvariant();

        var destinationPath = Path.Combine(_tempDir, "pkg-restart.msi");
        var partPath = $"{destinationPath}.part";
        await File.WriteAllBytesAsync(partPath, "STALE-CORRUPT-PREFIX"u8.ToArray());

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(fullPayload)
        });

        using var httpClient = new HttpClient(handler);
        var downloader = new ResumablePackageDownloader(httpClient);

        var result = await downloader.DownloadAsync(
            new Uri("https://hive.local/packages/restart.msi"),
            destinationPath,
            expectedSha256);

        Assert.True(result.Success);
        Assert.Equal("download_verified", result.ReasonCode);
        Assert.Equal(fullPayload, await File.ReadAllBytesAsync(destinationPath));
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task ResumablePackageDownloader_DeletesCorruptOutputAndFailsClosed_OnSha256Mismatch()
    {
        var payload = Encoding.UTF8.GetBytes("corrupt-or-tampered-bytes");
        var wrongSha256 = new string('a', 64);

        var destinationPath = Path.Combine(_tempDir, "pkg-corrupt.msi");
        var partPath = $"{destinationPath}.part";
        await File.WriteAllBytesAsync(destinationPath, "old-file"u8.ToArray());

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });

        using var httpClient = new HttpClient(handler);
        var downloader = new ResumablePackageDownloader(httpClient);

        var result = await downloader.DownloadAsync(
            new Uri("https://hive.local/packages/corrupt.msi"),
            destinationPath,
            wrongSha256);

        Assert.False(result.Success);
        Assert.Equal("sha256_mismatch", result.ReasonCode);
        Assert.False(File.Exists(partPath));
        Assert.False(File.Exists(destinationPath));
    }

    [Fact]
    public async Task SafeMsiBrokerExecutor_DisabledByDefault_FailsClosed()
    {
        var (envelope, stagedPath, request, safetyInput, _) = CreateSignedTestFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var options = new BrokerOptions
        {
            MaintenanceMutexName = UniqueMutexName()
        };
        Assert.False(options.Enabled);

        var executor = new SafeMsiBrokerExecutor(options, runner);
        var result = await executor.ExecuteAsync(request, envelope, stagedPath, safetyInput);

        Assert.False(result.Accepted);
        Assert.Equal(DeploymentState.Deferred, result.ResultingState);
        Assert.Equal("broker_disabled", result.ReasonCode);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task SafeMsiBrokerExecutor_RejectsTamperedUntrustedAndExpiredManifests()
    {
        var (envelope, stagedPath, request, safetyInput, publicKeyPem) = CreateSignedTestFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var executor = new SafeMsiBrokerExecutor(new BrokerOptions
        {
            Enabled = true,
            MaintenanceMutexName = UniqueMutexName(),
            TrustedSigningPublicKeyPem = publicKeyPem
        }, runner);

        // Tampered signature
        var tamperedSig = envelope with { SignatureBase64 = Convert.ToBase64String(new byte[64]) };
        var tamperedResult = await executor.ExecuteAsync(request, tamperedSig, stagedPath, safetyInput);
        Assert.False(tamperedResult.Accepted);
        Assert.Equal(DeploymentState.Failed, tamperedResult.ResultingState);
        Assert.Equal("manifest_invalid_signature", tamperedResult.ReasonCode);

        // Untrusted key
        var (otherPriv, otherPub, otherKeyId) = ReleaseManifestCrypto.CreateSigningKeyPair();
        var otherSigned = ReleaseManifestCrypto.Sign(
            envelope.Manifest with { KeyId = otherKeyId },
            otherPriv,
            otherPub);
        var untrustedResult = await executor.ExecuteAsync(request, otherSigned, stagedPath, safetyInput);
        Assert.False(untrustedResult.Accepted);
        Assert.Equal(DeploymentState.Failed, untrustedResult.ResultingState);
        Assert.Equal("manifest_untrusted_key", untrustedResult.ReasonCode);

        // Expired manifest
        var expiredSafety = safetyInput with { UtcNow = envelope.Manifest.ExpiresUtc.AddMinutes(1) };
        var expiredResult = await executor.ExecuteAsync(request, envelope, stagedPath, expiredSafety);
        Assert.False(expiredResult.Accepted);
        Assert.Equal(DeploymentState.Failed, expiredResult.ResultingState);
        Assert.Equal("manifest_expired", expiredResult.ReasonCode);

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task SafeMsiBrokerExecutor_BlocksProtectedForensicProcess_WithoutTerminating()
    {
        var (envelope, stagedPath, request, safetyInput, publicKeyPem) = CreateSignedTestFixture(
            protectedProcesses: ["ftk.exe", "encase.exe"]);
        var runner = new RecordingMsiProcessRunner(0);
        var executor = new SafeMsiBrokerExecutor(new BrokerOptions
        {
            Enabled = true,
            MaintenanceMutexName = UniqueMutexName(),
            TrustedSigningPublicKeyPem = publicKeyPem
        }, runner);

        var activeWorkloadInput = safetyInput with
        {
            RunningProcessNames = ["explorer.exe", "ftk.exe"]
        };

        var result = await executor.ExecuteAsync(request, envelope, stagedPath, activeWorkloadInput);

        Assert.False(result.Accepted);
        Assert.Equal(DeploymentState.Deferred, result.ResultingState);
        Assert.Equal("protected_workload_active", result.ReasonCode);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task SafeMsiBrokerExecutor_BlocksManualLockUnknownStateAndInsufficientDisk()
    {
        var (envelope, stagedPath, request, safetyInput, publicKeyPem) = CreateSignedTestFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var executor = new SafeMsiBrokerExecutor(new BrokerOptions
        {
            Enabled = true,
            MaintenanceMutexName = UniqueMutexName(),
            TrustedSigningPublicKeyPem = publicKeyPem
        }, runner);

        var manualLockResult = await executor.ExecuteAsync(
            request,
            envelope,
            stagedPath,
            safetyInput with { ManualProtectedModeActive = true });
        Assert.False(manualLockResult.Accepted);
        Assert.Equal(DeploymentState.Deferred, manualLockResult.ResultingState);
        Assert.Equal("manual_protection_lock_active", manualLockResult.ReasonCode);

        var unknownStateResult = await executor.ExecuteAsync(
            request,
            envelope,
            stagedPath,
            safetyInput with { ProtectionStateKnown = false });
        Assert.False(unknownStateResult.Accepted);
        Assert.Equal(DeploymentState.Deferred, unknownStateResult.ResultingState);
        Assert.Equal("protection_state_unknown", unknownStateResult.ReasonCode);

        var lowDiskResult = await executor.ExecuteAsync(
            request,
            envelope,
            stagedPath,
            safetyInput with { FreeBytesOnSystemDrive = 512L * 1024L * 1024L });
        Assert.False(lowDiskResult.Accepted);
        Assert.Equal(DeploymentState.Deferred, lowDiskResult.ResultingState);
        Assert.Equal("insufficient_disk_space", lowDiskResult.ReasonCode);

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task SafeMsiBrokerExecutor_RejectsConcurrentExecution_WhenMaintenanceMutexHeld()
    {
        var mutexName = UniqueMutexName();
        var (envelope, stagedPath, request, safetyInput, publicKeyPem) = CreateSignedTestFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var executor = new SafeMsiBrokerExecutor(new BrokerOptions
        {
            Enabled = true,
            MaintenanceMutexName = mutexName,
            TrustedSigningPublicKeyPem = publicKeyPem
        }, runner);

        using var acquiredSignal = new ManualResetEventSlim(false);
        using var releaseSignal = new ManualResetEventSlim(false);
        var holderTask = Task.Factory.StartNew(() =>
        {
            using var heldMutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
            Assert.True(createdNew);
            try
            {
                acquiredSignal.Set();
                releaseSignal.Wait();
            }
            finally
            {
                heldMutex.ReleaseMutex();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        acquiredSignal.Wait();
        try
        {
            var result = await executor.ExecuteAsync(request, envelope, stagedPath, safetyInput);

            Assert.False(result.Accepted);
            Assert.Equal(DeploymentState.Deferred, result.ResultingState);
            Assert.Equal("maintenance_mutex_busy", result.ReasonCode);
            Assert.Empty(runner.Invocations);
        }
        finally
        {
            releaseSignal.Set();
            await holderTask;
        }
    }

    [Fact]
    public void WindowsMsiProcessRunner_UsesStructuredNoRebootArgumentsWithoutShellConcatenation()
    {
        var stagedPath = Path.Combine(_tempDir, "sample installer.msi");
        var startInfo = WindowsMsiProcessRunner.BuildStartInfo("msiexec.exe", stagedPath);

        Assert.Equal("msiexec.exe", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.True(string.IsNullOrEmpty(startInfo.Arguments));
        Assert.Equal(
            new[] { "/i", stagedPath, "/qn", "/norestart", "REBOOT=ReallySuppress" },
            startInfo.ArgumentList);
    }

    [Theory]
    [InlineData(0, true, DeploymentState.Verifying, "msi_exit_success")]
    [InlineData(3010, true, DeploymentState.PendingReboot, "msi_exit_pending_reboot")]
    [InlineData(1641, false, DeploymentState.Failed, "msi_unexpected_reboot_initiated")]
    [InlineData(1603, false, DeploymentState.Failed, "msi_exit_1603")]
    public async Task SafeMsiBrokerExecutor_MapsMsiExitCodesCorrectly(
        int exitCode,
        bool expectedAccepted,
        DeploymentState expectedState,
        string expectedReasonCode)
    {
        var (envelope, stagedPath, request, safetyInput, publicKeyPem) = CreateSignedTestFixture();
        var runner = new RecordingMsiProcessRunner(exitCode);
        var executor = new SafeMsiBrokerExecutor(new BrokerOptions
        {
            Enabled = true,
            MaintenanceMutexName = UniqueMutexName(),
            TrustedSigningPublicKeyPem = publicKeyPem
        }, runner);

        var result = await executor.ExecuteAsync(request, envelope, stagedPath, safetyInput);

        Assert.Equal(expectedAccepted, result.Accepted);
        Assert.Equal(expectedState, result.ResultingState);
        Assert.Equal(expectedReasonCode, result.ReasonCode);
        Assert.Equal(exitCode, result.ExitCode);
        var invokedPath = Assert.Single(runner.Invocations);
        Assert.Equal(stagedPath, invokedPath);
    }

    private (
        SignedManifestEnvelope Envelope,
        string StagedPath,
        BrokerInstallRequest Request,
        SafetyEvaluationInput SafetyInput,
        string PublicKeyPem) CreateSignedTestFixture(IReadOnlyList<string>? protectedProcesses = null)
    {
        var msiBytes = Encoding.UTF8.GetBytes("FAKE-MSI-PACKAGE-BYTES-FOR-BROKER-TESTING");
        var stagedPath = Path.Combine(_tempDir, $"pkg-{Guid.NewGuid():N}.msi");
        File.WriteAllBytes(stagedPath, msiBytes);
        var sha256 = Convert.ToHexString(SHA256.HashData(msiBytes)).ToLowerInvariant();

        var (privPem, pubPem, keyId) = ReleaseManifestCrypto.CreateSigningKeyPair();
        var now = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        var releaseId = Guid.NewGuid();
        var manifest = new SignedReleaseManifest(
            ReleaseId: releaseId,
            ProductId: Guid.NewGuid(),
            ProductName: "ForensicToolkit",
            Version: "2.1.0",
            InstallerType: "msi",
            PackageSha256: sha256,
            PackageSizeBytes: msiBytes.LongLength,
            DownloadRelativeUrl: $"/api/v1/packages/{releaseId}",
            SilentArgs: "/qn /norestart REBOOT=ReallySuppress",
            VerificationType: "msi_product_code",
            VerificationTarget: "{11111111-1111-1111-1111-111111111111}",
            ExpectedVersion: "2.1.0",
            ProtectedProcesses: protectedProcesses ?? ["ftk.exe"],
            RebootAllowed: false,
            InstallProfile: "validated-msi-no-restart",
            IssuedUtc: now.AddHours(-1),
            ExpiresUtc: now.AddDays(30),
            KeyId: keyId);

        var envelope = ReleaseManifestCrypto.Sign(manifest, privPem, pubPem);
        var manifestDigest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(envelope.ManifestCanonicalJson))).ToLowerInvariant();

        var request = new BrokerInstallRequest(
            TargetId: Guid.NewGuid(),
            ReleaseId: releaseId,
            ManifestDigest: manifestDigest,
            LeaseId: Guid.NewGuid());

        var safetyInput = new SafetyEvaluationInput(
            ProtectionStateKnown: true,
            ManualProtectedModeActive: false,
            RunningProcessNames: ["explorer.exe", "svchost.exe"],
            ProtectedProcessNames: manifest.ProtectedProcesses,
            FreeBytesOnSystemDrive: 10L * 1024L * 1024L * 1024L,
            PackageSizeBytes: msiBytes.LongLength,
            LeaseActive: true,
            LeaseExpiresUtc: now.AddMinutes(15),
            UtcNow: now);

        return (envelope, stagedPath, request, safetyInput, pubPem);
    }

    private static string UniqueMutexName() => $"Local\\CordonHive.Test.{Guid.NewGuid():N}";

    private sealed class RecordingMsiProcessRunner(int exitCode) : IMsiProcessRunner
    {
        public List<string> Invocations { get; } = [];

        public Task<int> RunMsiAsync(string stagedMsiPath, CancellationToken cancellationToken = default)
        {
            Invocations.Add(stagedMsiPath);
            return Task.FromResult(exitCode);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
