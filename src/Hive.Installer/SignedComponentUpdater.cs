using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Domain.Lifecycle;
using Microsoft.Extensions.Options;

namespace Hive.Installer;

public sealed record ComponentUpdateExecutionResult(
    bool Accepted,
    ComponentUpdateState ResultingState,
    string ReasonCode,
    int? ExitCode,
    string Message,
    bool LocalSafetyStatePreserved);

/// <summary>
/// Fail-closed signed component updater (FR19, V28).
/// Enforces offline trust bundle verification, anti-downgrade and rollback permit policy,
/// restart-survival safety checks, maintenance mutex exclusion, forensic workload guards,
/// staged MSI SHA-256 + Windows Authenticode verification, and crash-safe journaling.
/// </summary>
public sealed class SignedComponentUpdater
{
    private readonly BrokerOptions _options;
    private readonly IAuthenticodeTrustVerifier _authenticodeVerifier;
    private readonly IMsiProcessRunner _processRunner;

    public SignedComponentUpdater(
        IOptions<BrokerOptions> options,
        IAuthenticodeTrustVerifier? authenticodeVerifier = null,
        IMsiProcessRunner? processRunner = null)
        : this(
            options?.Value ?? throw new ArgumentNullException(nameof(options)),
            authenticodeVerifier,
            processRunner)
    {
    }

    public SignedComponentUpdater(
        BrokerOptions options,
        IAuthenticodeTrustVerifier? authenticodeVerifier = null,
        IMsiProcessRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _authenticodeVerifier = authenticodeVerifier ?? new WindowsAuthenticodeTrustVerifier();
        _processRunner = processRunner ?? new WindowsMsiProcessRunner(_options.MsiExecPath);
    }

    public async Task<ComponentUpdateExecutionResult> ExecuteAsync(
        Guid attemptId,
        Guid deviceId,
        SignedComponentManifestEnvelopeDto? envelope,
        OfflineTrustBundleDto? trustBundle,
        string stagedMsiPath,
        string journalPath,
        SafetyEvaluationInput safetyInput,
        long currentInstalledSequence,
        int currentOsBuild,
        string serverProtocolVersion,
        bool brokerPrivilegedValidated = false,
        bool localSafetyStateCanSurviveRestart = true,
        ComponentRollbackPermitDto? rollbackPermit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(safetyInput);
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);

        if (!_options.Enabled)
        {
            return Denied(
                ComponentUpdateState.Deferred,
                "broker_disabled",
                "Installer broker is disabled by default configuration.");
        }

        if (!ComponentManifestCrypto.Verify(envelope, trustBundle, out var sigReason, safetyInput.UtcNow) ||
            envelope?.Manifest is null)
        {
            return Denied(
                ComponentUpdateState.Failed,
                sigReason,
                $"Signed component manifest verification failed ({sigReason}).");
        }

        var manifest = envelope.Manifest;

        if (string.IsNullOrWhiteSpace(manifest.InstallProfile) ||
            !_options.AllowedInstallProfiles.Contains(manifest.InstallProfile, StringComparer.OrdinalIgnoreCase))
        {
            return Denied(
                ComponentUpdateState.Failed,
                "disallowed_install_profile",
                "The specified install profile is not permitted by broker policy.");
        }

        var eligibility = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            manifest,
            deviceId,
            currentInstalledSequence,
            currentOsBuild,
            serverProtocolVersion,
            brokerPrivilegedValidated,
            rollbackPermit,
            safetyInput.UtcNow);

        if (!eligibility.Allowed)
        {
            return Denied(
                ComponentUpdateState.Failed,
                eligibility.ReasonCode,
                eligibility.Message);
        }

        if (!localSafetyStateCanSurviveRestart)
        {
            return Denied(
                ComponentUpdateState.Deferred,
                "safety_state_cannot_survive_restart",
                "Component update deferred fail-closed because local safety state cannot survive component restart.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Execute the Mutex-guarded critical section on a dedicated thread so Mutex thread affinity
        // holds across acquisition, journaling, execution, and ReleaseMutex().
        return await Task.Factory.StartNew(
            () => ExecuteUnderMutex(
                attemptId,
                manifest,
                stagedMsiPath,
                journalPath,
                safetyInput,
                currentInstalledSequence,
                cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
    }

    private ComponentUpdateExecutionResult ExecuteUnderMutex(
        Guid attemptId,
        ComponentReleaseManifestDto manifest,
        string stagedMsiPath,
        string journalPath,
        SafetyEvaluationInput safetyInput,
        long currentInstalledSequence,
        CancellationToken cancellationToken)
    {
        using var mutex = new Mutex(initiallyOwned: false, _options.MaintenanceMutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return Denied(
                    ComponentUpdateState.Deferred,
                    "maintenance_mutex_busy",
                    "Maintenance mutex is held by another installation or maintenance operation.");
            }

            var safetyEval = WorkloadSafetyGuard.Evaluate(safetyInput);
            if (!safetyEval.Allowed)
            {
                return Denied(
                    ComponentUpdateState.Deferred,
                    safetyEval.ReasonCode,
                    safetyEval.Message);
            }

            var stagedFailure = StagedMsiValidator.Validate(
                stagedMsiPath,
                manifest.PackageSizeBytes,
                manifest.PackageSha256);
            if (stagedFailure is not null)
            {
                return Denied(
                    ComponentUpdateState.Failed,
                    stagedFailure.ReasonCode,
                    stagedFailure.Message);
            }

            var authenticodeResult = _authenticodeVerifier.Verify(
                stagedMsiPath,
                manifest.ExpectedAuthenticodeThumbprint);
            if (!authenticodeResult.Trusted)
            {
                return Denied(
                    ComponentUpdateState.Failed,
                    authenticodeResult.ReasonCode,
                    authenticodeResult.Message);
            }

            var installingEntry = new ComponentUpdateJournalEntry(
                AttemptId: attemptId,
                Component: manifest.Component,
                FromSequence: currentInstalledSequence,
                ToSequence: manifest.MonotonicSequence,
                State: ComponentUpdateState.Installing,
                PreservedProtectionLockActive: safetyInput.ManualProtectedModeActive,
                RecoveryReference: manifest.RecoveryReference,
                UpdatedAtUtc: safetyInput.UtcNow);
            ComponentUpdateJournal.Save(journalPath, installingEntry);

            int exitCode;
            try
            {
                exitCode = _processRunner.RunMsiAsync(stagedMsiPath, cancellationToken).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                ComponentUpdateJournal.Save(journalPath, installingEntry with
                {
                    State = ComponentUpdateState.Unknown,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                throw;
            }
            catch (Exception ex)
            {
                ComponentUpdateJournal.Save(journalPath, installingEntry with
                {
                    State = ComponentUpdateState.Failed,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                return new ComponentUpdateExecutionResult(
                    Accepted: false,
                    ResultingState: ComponentUpdateState.Failed,
                    ReasonCode: "component_msi_launch_failed",
                    ExitCode: null,
                    Message: $"Component MSI execution failed: {ex.Message}",
                    LocalSafetyStatePreserved: true);
            }

            var result = MapExitCode(exitCode);
            ComponentUpdateJournal.Save(journalPath, installingEntry with
            {
                State = result.ResultingState,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });

            return result;
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private static ComponentUpdateExecutionResult MapExitCode(int exitCode) =>
        exitCode switch
        {
            0 => new ComponentUpdateExecutionResult(
                Accepted: true,
                ResultingState: ComponentUpdateState.Verifying,
                ReasonCode: "component_msi_exit_success",
                ExitCode: 0,
                Message: "Component MSI installation completed with exit code 0; awaiting verification.",
                LocalSafetyStatePreserved: true),
            3010 => new ComponentUpdateExecutionResult(
                Accepted: true,
                ResultingState: ComponentUpdateState.PendingReboot,
                ReasonCode: "component_msi_exit_pending_reboot",
                ExitCode: 3010,
                Message: "Component MSI installation succeeded with exit code 3010 (reboot required); automatic reboot suppressed.",
                LocalSafetyStatePreserved: true),
            1641 => new ComponentUpdateExecutionResult(
                Accepted: false,
                ResultingState: ComponentUpdateState.Failed,
                ReasonCode: "component_msi_unexpected_reboot_initiated",
                ExitCode: 1641,
                Message: "Component MSI installer reported exit code 1641 (unexpected reboot initiated).",
                LocalSafetyStatePreserved: true),
            _ => new ComponentUpdateExecutionResult(
                Accepted: false,
                ResultingState: ComponentUpdateState.Failed,
                ReasonCode: $"component_msi_exit_{exitCode}",
                ExitCode: exitCode,
                Message: $"Component MSI installer failed with exit code {exitCode}.",
                LocalSafetyStatePreserved: true)
        };

    private static ComponentUpdateExecutionResult Denied(
        ComponentUpdateState state,
        string reasonCode,
        string message) =>
        new(
            Accepted: false,
            ResultingState: state,
            ReasonCode: reasonCode,
            ExitCode: null,
            Message: message,
            LocalSafetyStatePreserved: true);
}
