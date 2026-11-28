using System.Security.Cryptography;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Domain.Lifecycle;
using Hive.Installer;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class SignedLifecycleWindowsTests : IDisposable
{
    private readonly string _tempDir;

    public SignedLifecycleWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CordonHive.E2Tests.{Guid.NewGuid():N}");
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
    public async Task V28_SignedComponentUpdater_DisabledBroker_FailsClosed()
    {
        var fixture = CreateFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var updater = new SignedComponentUpdater(
            new BrokerOptions { Enabled = false, MaintenanceMutexName = UniqueMutexName() },
            new StubAuthenticodeTrustVerifier(true, "authenticode_trusted", fixture.ExpectedThumbprint),
            runner);

        var result = await updater.ExecuteAsync(
            fixture.AttemptId,
            fixture.DeviceId,
            fixture.Envelope,
            fixture.TrustBundle,
            fixture.StagedMsiPath,
            fixture.JournalPath,
            fixture.SafetyInput,
            currentInstalledSequence: 1,
            currentOsBuild: 22631,
            serverProtocolVersion: "1.0.0");

        Assert.False(result.Accepted);
        Assert.Equal(ComponentUpdateState.Deferred, result.ResultingState);
        Assert.Equal("broker_disabled", result.ReasonCode);
        Assert.True(result.LocalSafetyStatePreserved);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task V28_SignedComponentUpdater_RejectsTamperedUntrustedRevokedAndExpiredTrustBundle()
    {
        var fixture = CreateFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var updater = CreateUpdater(fixture.ExpectedThumbprint, runner);

        // Tampered manifest canonical JSON vs manifest DTO
        var tamperedManifest = fixture.Envelope with
        {
            Manifest = fixture.Envelope.Manifest with { Version = "9.9.9" }
        };
        var tamperedManifestRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, tamperedManifest, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(tamperedManifestRes.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, tamperedManifestRes.ResultingState);
        Assert.Equal("manifest_canonical_mismatch", tamperedManifestRes.ReasonCode);

        // Tampered signature
        var tamperedSig = fixture.Envelope with { SignatureBase64 = Convert.ToBase64String(new byte[64]) };
        var tamperedSigRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, tamperedSig, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(tamperedSigRes.Accepted);
        Assert.Equal("manifest_invalid_signature", tamperedSigRes.ReasonCode);

        // Untrusted key
        var (otherPriv, otherPub, _) = ComponentManifestCrypto.CreateSigningKeyPair();
        var untrustedEnvelope = ComponentManifestCrypto.Sign(fixture.Envelope.Manifest, otherPriv, otherPub);
        var untrustedRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, untrustedEnvelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(untrustedRes.Accepted);
        Assert.Equal("signing_key_untrusted", untrustedRes.ReasonCode);

        // Revoked key
        var revokedBundle = fixture.TrustBundle with
        {
            RevokedKeyIds = [fixture.Envelope.Manifest.KeyId]
        };
        var revokedRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, revokedBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(revokedRes.Accepted);
        Assert.Equal("signing_key_revoked", revokedRes.ReasonCode);

        // Expired trust bundle
        var expiredBundle = fixture.TrustBundle with
        {
            ExpiresAtUtc = fixture.Now.AddMinutes(-1)
        };
        var expiredBundleRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, expiredBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(expiredBundleRes.Accepted);
        Assert.Equal("trust_bundle_expired", expiredBundleRes.ReasonCode);

        // Incompatible OS build and server protocol version
        var lowOsBuildRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 17763, "1.0.0");
        Assert.False(lowOsBuildRes.Accepted);
        Assert.Equal("os_build_incompatible", lowOsBuildRes.ReasonCode);

        var badProtocolRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "2.0.0");
        Assert.False(badProtocolRes.Accepted);
        Assert.Equal("protocol_incompatible", badProtocolRes.ReasonCode);

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task V28_SignedComponentUpdater_RejectsReplayAndUnauthorizedDowngrade_AllowsApprovedRollbackPermit()
    {
        var fixture = CreateFixture(sequence: 5);
        var runner = new RecordingMsiProcessRunner(0);
        var updater = CreateUpdater(fixture.ExpectedThumbprint, runner);

        // Replay same sequence
        var replayRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            currentInstalledSequence: 5, currentOsBuild: 22631, serverProtocolVersion: "1.0.0");
        Assert.False(replayRes.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, replayRes.ResultingState);
        Assert.Equal("replay_same_sequence_rejected", replayRes.ReasonCode);

        // Unauthorized downgrade (current=8 -> target=5, no permit)
        var downgradeBlockedRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            currentInstalledSequence: 8, currentOsBuild: 22631, serverProtocolVersion: "1.0.0");
        Assert.False(downgradeBlockedRes.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, downgradeBlockedRes.ResultingState);
        Assert.Equal("downgrade_blocked_without_permit", downgradeBlockedRes.ReasonCode);
        Assert.Empty(runner.Invocations);

        // Approved rollback permit allows recovery from 8 -> 5
        var permit = new ComponentRollbackPermitDto(
            PermitId: Guid.NewGuid(),
            TargetDeviceId: fixture.DeviceId,
            TargetReleaseId: fixture.Envelope.Manifest.ReleaseId,
            Component: fixture.Envelope.Manifest.Component,
            FromSequence: 8,
            ToSequence: 5,
            Reason: "Known-good recovery after regression",
            ApprovedBySid: "S-1-5-21-100-200-300-1001",
            IssuedAtUtc: fixture.Now.AddHours(-1),
            ExpiresAtUtc: fixture.Now.AddHours(6));

        var rollbackAllowedRes = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            currentInstalledSequence: 8, currentOsBuild: 22631, serverProtocolVersion: "1.0.0",
            rollbackPermit: permit);

        Assert.True(rollbackAllowedRes.Accepted);
        Assert.Equal(ComponentUpdateState.Verifying, rollbackAllowedRes.ResultingState);
        Assert.Equal("component_msi_exit_success", rollbackAllowedRes.ReasonCode);
        Assert.Single(runner.Invocations);
    }

    [Fact]
    public async Task V28_SignedComponentUpdater_RequiresBrokerPrivilegedValidation_AndDefersWhenSafetyStateCannotSurviveRestart()
    {
        var fixture = CreateFixture(component: "Broker", sequence: 3);
        var runner = new RecordingMsiProcessRunner(0);
        var updater = CreateUpdater(fixture.ExpectedThumbprint, runner);

        var unvalidatedBroker = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            currentInstalledSequence: 2, currentOsBuild: 22631, serverProtocolVersion: "1.0.0",
            brokerPrivilegedValidated: false);
        Assert.False(unvalidatedBroker.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, unvalidatedBroker.ResultingState);
        Assert.Equal("broker_privileged_validation_required", unvalidatedBroker.ReasonCode);

        var cannotSurviveRestart = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            currentInstalledSequence: 2, currentOsBuild: 22631, serverProtocolVersion: "1.0.0",
            brokerPrivilegedValidated: true,
            localSafetyStateCanSurviveRestart: false);
        Assert.False(cannotSurviveRestart.Accepted);
        Assert.Equal(ComponentUpdateState.Deferred, cannotSurviveRestart.ResultingState);
        Assert.Equal("safety_state_cannot_survive_restart", cannotSurviveRestart.ReasonCode);
        Assert.True(cannotSurviveRestart.LocalSafetyStatePreserved);
        Assert.Empty(runner.Invocations);

        var validatedBroker = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            currentInstalledSequence: 2, currentOsBuild: 22631, serverProtocolVersion: "1.0.0",
            brokerPrivilegedValidated: true,
            localSafetyStateCanSurviveRestart: true);
        Assert.True(validatedBroker.Accepted);
        Assert.Equal(ComponentUpdateState.Verifying, validatedBroker.ResultingState);
        Assert.Single(runner.Invocations);
    }

    [Fact]
    public async Task V28_SignedComponentUpdater_DefersForProtectedForensicWorkload_AndMaintenanceMutexBusy()
    {
        var mutexName = UniqueMutexName();
        var fixture = CreateFixture();
        var runner = new RecordingMsiProcessRunner(0);
        var updater = new SignedComponentUpdater(
            new BrokerOptions { Enabled = true, MaintenanceMutexName = mutexName },
            new StubAuthenticodeTrustVerifier(true, "authenticode_trusted", fixture.ExpectedThumbprint),
            runner);

        var forensicInput = fixture.SafetyInput with
        {
            RunningProcessNames = ["explorer.exe", "ftk.exe"]
        };

        var workloadDeferred = await updater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, forensicInput,
            1, 22631, "1.0.0");
        Assert.False(workloadDeferred.Accepted);
        Assert.Equal(ComponentUpdateState.Deferred, workloadDeferred.ResultingState);
        Assert.Equal("protected_workload_active", workloadDeferred.ReasonCode);
        Assert.True(workloadDeferred.LocalSafetyStatePreserved);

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
            var mutexBusy = await updater.ExecuteAsync(
                fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
                fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
                1, 22631, "1.0.0");
            Assert.False(mutexBusy.Accepted);
            Assert.Equal(ComponentUpdateState.Deferred, mutexBusy.ResultingState);
            Assert.Equal("maintenance_mutex_busy", mutexBusy.ReasonCode);
        }
        finally
        {
            releaseSignal.Set();
            await holderTask;
        }

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task V28_SignedComponentUpdater_FailsClosedOnSha256Mismatch_AndAuthenticodeUntrustedOrThumbprintMismatch()
    {
        var fixture = CreateFixture();
        var runner = new RecordingMsiProcessRunner(0);

        // Authenticode untrusted
        var untrustedUpdater = new SignedComponentUpdater(
            new BrokerOptions { Enabled = true, MaintenanceMutexName = UniqueMutexName() },
            new StubAuthenticodeTrustVerifier(false, "authenticode_unsigned", null),
            runner);
        var untrustedResult = await untrustedUpdater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(untrustedResult.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, untrustedResult.ResultingState);
        Assert.Equal("authenticode_unsigned", untrustedResult.ReasonCode);

        // Authenticode thumbprint mismatch
        var mismatchUpdater = new SignedComponentUpdater(
            new BrokerOptions { Enabled = true, MaintenanceMutexName = UniqueMutexName() },
            new StubAuthenticodeTrustVerifier(false, "authenticode_thumbprint_mismatch", "DEADBEEF"),
            runner);
        var mismatchResult = await mismatchUpdater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(mismatchResult.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, mismatchResult.ResultingState);
        Assert.Equal("authenticode_thumbprint_mismatch", mismatchResult.ReasonCode);

        // Disk SHA-256 mismatch (same length, altered byte)
        var originalBytes = await File.ReadAllBytesAsync(fixture.StagedMsiPath);
        originalBytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(fixture.StagedMsiPath, originalBytes);

        var validAuthUpdater = CreateUpdater(fixture.ExpectedThumbprint, runner);
        var shaMismatchResult = await validAuthUpdater.ExecuteAsync(
            fixture.AttemptId, fixture.DeviceId, fixture.Envelope, fixture.TrustBundle,
            fixture.StagedMsiPath, fixture.JournalPath, fixture.SafetyInput,
            1, 22631, "1.0.0");
        Assert.False(shaMismatchResult.Accepted);
        Assert.Equal(ComponentUpdateState.Failed, shaMismatchResult.ResultingState);
        Assert.Equal("staged_package_sha256_mismatch", shaMismatchResult.ReasonCode);

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public void V28_WindowsAuthenticodeTrustVerifier_RejectsUnsignedTempFileAndMissingFileOnRealWindows()
    {
        var verifier = new WindowsAuthenticodeTrustVerifier();

        var missing = verifier.Verify(Path.Combine(_tempDir, "does-not-exist.msi"), expectedThumbprint: null);
        Assert.False(missing.Trusted);
        Assert.Equal("authenticode_file_missing", missing.ReasonCode);
        Assert.Null(missing.SignerThumbprint);

        var unsignedTempMsi = Path.Combine(_tempDir, "unsigned-temp.msi");
        File.WriteAllBytes(unsignedTempMsi, "NOT-A-SIGNED-MSI-BINARY"u8.ToArray());

        var unsigned = verifier.Verify(unsignedTempMsi, expectedThumbprint: "AABBCCDD");
        Assert.False(unsigned.Trusted);
        Assert.Equal("authenticode_unsigned", unsigned.ReasonCode);
    }

    [Theory]
    [InlineData(0, true, ComponentUpdateState.Verifying, "component_msi_exit_success")]
    [InlineData(3010, true, ComponentUpdateState.PendingReboot, "component_msi_exit_pending_reboot")]
    [InlineData(1641, false, ComponentUpdateState.Failed, "component_msi_unexpected_reboot_initiated")]
    [InlineData(1603, false, ComponentUpdateState.Failed, "component_msi_exit_1603")]
    public async Task V28_SignedComponentUpdater_PersistsJournalBeforeMsiAndMapsExitCodes(
        int exitCode,
        bool expectedAccepted,
        ComponentUpdateState expectedState,
        string expectedReasonCode)
    {
        var fixture = CreateFixture();
        ComponentUpdateJournalEntry? observedPreRunJournal = null;
        var runner = new RecordingMsiProcessRunner(exitCode, _ =>
        {
            observedPreRunJournal = ComponentUpdateJournal.Load(fixture.JournalPath);
        });
        var updater = CreateUpdater(fixture.ExpectedThumbprint, runner);

        var result = await updater.ExecuteAsync(
            fixture.AttemptId,
            fixture.DeviceId,
            fixture.Envelope,
            fixture.TrustBundle,
            fixture.StagedMsiPath,
            fixture.JournalPath,
            fixture.SafetyInput,
            currentInstalledSequence: 1,
            currentOsBuild: 22631,
            serverProtocolVersion: "1.0.0");

        Assert.Equal(expectedAccepted, result.Accepted);
        Assert.Equal(expectedState, result.ResultingState);
        Assert.Equal(expectedReasonCode, result.ReasonCode);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.True(result.LocalSafetyStatePreserved);

        Assert.NotNull(observedPreRunJournal);
        Assert.Equal(ComponentUpdateState.Installing, observedPreRunJournal!.State);
        Assert.Equal(fixture.AttemptId, observedPreRunJournal.AttemptId);
        Assert.Equal(1, observedPreRunJournal.FromSequence);
        Assert.Equal(fixture.Envelope.Manifest.MonotonicSequence, observedPreRunJournal.ToSequence);

        var finalJournal = ComponentUpdateJournal.Load(fixture.JournalPath);
        Assert.NotNull(finalJournal);
        Assert.Equal(expectedState, finalJournal!.State);
    }

    [Theory]
    [InlineData(ComponentUpdateState.Downloading)]
    [InlineData(ComponentUpdateState.Installing)]
    [InlineData(ComponentUpdateState.Verifying)]
    public void V28_ComponentUpdateJournal_RecoverAfterUnexpectedRestart_TransitionsInterruptedStatesToUnknownAndPreservesLock(
        ComponentUpdateState interruptedState)
    {
        var journalPath = Path.Combine(_tempDir, "nested", "component-journal.json");
        var initialTime = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var recoveryTime = initialTime.AddMinutes(5);
        var attemptId = Guid.NewGuid();

        var entry = new ComponentUpdateJournalEntry(
            AttemptId: attemptId,
            Component: "Agent",
            FromSequence: 4,
            ToSequence: 5,
            State: interruptedState,
            PreservedProtectionLockActive: true,
            RecoveryReference: "release-seq-4-msi",
            UpdatedAtUtc: initialTime);

        ComponentUpdateJournal.Save(journalPath, entry);

        var recovered = ComponentUpdateJournal.RecoverAfterUnexpectedRestart(journalPath, recoveryTime);
        Assert.NotNull(recovered);
        Assert.Equal(ComponentUpdateState.Unknown, recovered!.State);
        Assert.True(recovered.PreservedProtectionLockActive);
        Assert.Equal("release-seq-4-msi", recovered.RecoveryReference);
        Assert.Equal(attemptId, recovered.AttemptId);
        Assert.Equal(recoveryTime, recovered.UpdatedAtUtc);

        // Persisted on disk and not cleared
        var reloaded = ComponentUpdateJournal.Load(journalPath);
        Assert.NotNull(reloaded);
        Assert.Equal(ComponentUpdateState.Unknown, reloaded!.State);
        Assert.True(reloaded.PreservedProtectionLockActive);
    }

    [Fact]
    public void V28_ComponentUpdateJournal_RecoverAfterUnexpectedRestart_LeavesTerminalEntryIntactAndSupportsClear()
    {
        var journalPath = Path.Combine(_tempDir, "terminal-journal.json");
        var entry = new ComponentUpdateJournalEntry(
            AttemptId: Guid.NewGuid(),
            Component: "Agent",
            FromSequence: 4,
            ToSequence: 5,
            State: ComponentUpdateState.Verified,
            PreservedProtectionLockActive: true,
            RecoveryReference: "release-seq-4-msi",
            UpdatedAtUtc: new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

        ComponentUpdateJournal.Save(journalPath, entry);
        var recovered = ComponentUpdateJournal.RecoverAfterUnexpectedRestart(
            journalPath,
            entry.UpdatedAtUtc.AddMinutes(10));

        Assert.Equal(entry, recovered);

        ComponentUpdateJournal.Clear(journalPath);
        Assert.Null(ComponentUpdateJournal.Load(journalPath));
    }

    private SignedComponentUpdater CreateUpdater(string expectedThumbprint, RecordingMsiProcessRunner runner) =>
        new(
            new BrokerOptions { Enabled = true, MaintenanceMutexName = UniqueMutexName() },
            new StubAuthenticodeTrustVerifier(true, "authenticode_trusted", expectedThumbprint),
            runner);

    private TestFixture CreateFixture(string component = "Agent", long sequence = 2)
    {
        var now = new DateTimeOffset(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);
        var msiBytes = Encoding.UTF8.GetBytes($"SIGNED-COMPONENT-MSI-{component}-{sequence}-{Guid.NewGuid():N}");
        var stagedPath = Path.Combine(_tempDir, $"component-{Guid.NewGuid():N}.msi");
        File.WriteAllBytes(stagedPath, msiBytes);
        var sha256 = Convert.ToHexString(SHA256.HashData(msiBytes)).ToLowerInvariant();
        var thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";

        var (privPem, pubPem, keyId) = ComponentManifestCrypto.CreateSigningKeyPair();
        var manifest = new ComponentReleaseManifestDto(
            ReleaseId: Guid.NewGuid(),
            Component: component,
            Version: $"1.{sequence}.0",
            Architecture: "x64",
            MonotonicSequence: sequence,
            MinOsBuild: 19041,
            MinServerProtocolVersion: "1.0.0",
            MaxServerProtocolVersion: "1.9.0",
            MinIpcVersion: 1,
            PackageId: Guid.NewGuid(),
            PackageSha256: sha256,
            PackageSizeBytes: msiBytes.LongLength,
            InstallProfile: "validated-msi-no-restart",
            ExpectedAuthenticodeThumbprint: thumbprint,
            Dependencies: [],
            RecoveryReference: $"recovery-{component}-seq-{sequence - 1}",
            KeyId: keyId,
            IssuedUtc: now.AddHours(-1),
            ExpiresUtc: now.AddDays(30));

        var envelope = ComponentManifestCrypto.Sign(manifest, privPem, pubPem);
        var trustBundle = new OfflineTrustBundleDto(
            BundleVersion: "2026.11.1",
            IssuedAtUtc: now.AddDays(-1),
            ExpiresAtUtc: now.AddDays(60),
            TrustedPublicKeyPems: [pubPem],
            RevokedKeyIds: []);

        var safetyInput = new SafetyEvaluationInput(
            ProtectionStateKnown: true,
            ManualProtectedModeActive: false,
            RunningProcessNames: ["explorer.exe", "svchost.exe"],
            ProtectedProcessNames: ["ftk.exe", "encase.exe"],
            FreeBytesOnSystemDrive: 10L * 1024L * 1024L * 1024L,
            PackageSizeBytes: msiBytes.LongLength,
            LeaseActive: true,
            LeaseExpiresUtc: now.AddMinutes(15),
            UtcNow: now);

        return new TestFixture(
            AttemptId: Guid.NewGuid(),
            DeviceId: Guid.NewGuid(),
            Envelope: envelope,
            TrustBundle: trustBundle,
            StagedMsiPath: stagedPath,
            JournalPath: Path.Combine(_tempDir, "journal.json"),
            SafetyInput: safetyInput,
            ExpectedThumbprint: thumbprint,
            Now: now);
    }

    private static string UniqueMutexName() => $"Local\\CordonHive.E2Test.{Guid.NewGuid():N}";

    private sealed record TestFixture(
        Guid AttemptId,
        Guid DeviceId,
        SignedComponentManifestEnvelopeDto Envelope,
        OfflineTrustBundleDto TrustBundle,
        string StagedMsiPath,
        string JournalPath,
        SafetyEvaluationInput SafetyInput,
        string ExpectedThumbprint,
        DateTimeOffset Now);

    private sealed class StubAuthenticodeTrustVerifier(
        bool trusted,
        string reasonCode,
        string? signerThumbprint) : IAuthenticodeTrustVerifier
    {
        public AuthenticodeVerificationResult Verify(string filePath, string? expectedThumbprint) =>
            new(trusted, reasonCode, signerThumbprint, $"Stub Authenticode result ({reasonCode}).");
    }

    private sealed class RecordingMsiProcessRunner(
        int exitCode,
        Action<string>? beforeReturn = null) : IMsiProcessRunner
    {
        public List<string> Invocations { get; } = [];

        public Task<int> RunMsiAsync(string stagedMsiPath, CancellationToken cancellationToken = default)
        {
            beforeReturn?.Invoke(stagedMsiPath);
            Invocations.Add(stagedMsiPath);
            return Task.FromResult(exitCode);
        }
    }
}
