using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Operations;

namespace Hive.Domain.Lifecycle;

public enum HiveComponentKind
{
    Agent,
    App,
    Widget,
    Broker
}

public enum ComponentReleaseApprovalState
{
    Draft,
    Approved,
    Revoked,
    Superseded
}

public enum UpdateRingStage
{
    LabPilot,
    Limited,
    Broader
}

public enum ComponentUpdateState
{
    Pending,
    Downloading,
    Staged,
    Deferred,
    Installing,
    Verifying,
    Verified,
    PendingReboot,
    RolledBack,
    Failed,
    Unknown,
    Cancelled
}

public sealed record ComponentEligibilityResult(
    bool Allowed,
    string ReasonCode,
    string Message,
    bool IsApprovedRollback);

/// <summary>
/// Independent ECDSA P-256 + SHA-256 canonical JSON signer and offline-enforced trust bundle verifier
/// for Hive component releases (FR19, V28).
/// </summary>
public static class ComponentManifestCrypto
{
    public const string SupportedAlgorithm = "ECDSA-P256-SHA256";

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static (string PrivateKeyPem, string PublicKeyPem, string KeyId) CreateSigningKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = ecdsa.ExportECPrivateKeyPem();
        var publicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        return (privateKeyPem, publicKeyPem, ComputeKeyId(publicKeyPem));
    }

    public static string ComputeKeyId(string publicKeyPem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(publicKeyPem.Trim()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static string Canonicalize(ComponentReleaseManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return JsonSerializer.Serialize(manifest, CanonicalJsonOptions);
    }

    public static SignedComponentManifestEnvelopeDto Sign(
        ComponentReleaseManifestDto manifest,
        string privateKeyPem,
        string publicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPem);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);

        var normalizedKeyId = ComputeKeyId(publicKeyPem);
        var manifestWithKey = string.Equals(manifest.KeyId, normalizedKeyId, StringComparison.OrdinalIgnoreCase)
            ? manifest
            : manifest with { KeyId = normalizedKeyId };

        var canonical = Canonicalize(manifestWithKey);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256);

        return new SignedComponentManifestEnvelopeDto(
            manifestWithKey,
            canonical,
            Convert.ToBase64String(signature),
            SupportedAlgorithm,
            publicKeyPem.Trim());
    }

    public static bool Verify(
        SignedComponentManifestEnvelopeDto? envelope,
        OfflineTrustBundleDto? trustBundle,
        out string reasonCode,
        DateTimeOffset? utcNow = null)
    {
        if (envelope is null || envelope.Manifest is null)
        {
            reasonCode = "manifest_missing";
            return false;
        }

        if (!string.Equals(envelope.Algorithm, SupportedAlgorithm, StringComparison.Ordinal))
        {
            reasonCode = "manifest_unsupported_algorithm";
            return false;
        }

        var expectedCanonical = Canonicalize(envelope.Manifest);
        if (!string.Equals(envelope.ManifestCanonicalJson, expectedCanonical, StringComparison.Ordinal))
        {
            reasonCode = "manifest_canonical_mismatch";
            return false;
        }

        if (trustBundle is null)
        {
            reasonCode = "trust_bundle_missing";
            return false;
        }

        var now = utcNow ?? DateTimeOffset.UtcNow;
        if (trustBundle.ExpiresAtUtc <= now)
        {
            reasonCode = "trust_bundle_expired";
            return false;
        }

        var trimmedPublicKey = envelope.PublicKeyPem?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedPublicKey))
        {
            reasonCode = "signing_key_untrusted";
            return false;
        }

        var computedKeyId = ComputeKeyId(trimmedPublicKey);
        if (!string.Equals(computedKeyId, envelope.Manifest.KeyId, StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "signing_key_id_mismatch";
            return false;
        }

        if (trustBundle.RevokedKeyIds.Any(id =>
                string.Equals(id?.Trim(), computedKeyId, StringComparison.OrdinalIgnoreCase)))
        {
            reasonCode = "signing_key_revoked";
            return false;
        }

        var isTrustedKey = trustBundle.TrustedPublicKeyPems.Any(k =>
            string.Equals(k?.Trim(), trimmedPublicKey, StringComparison.Ordinal));
        if (!isTrustedKey)
        {
            reasonCode = "signing_key_untrusted";
            return false;
        }

        if (envelope.Manifest.ExpiresUtc <= now)
        {
            reasonCode = "manifest_expired";
            return false;
        }

        try
        {
            var signatureBytes = Convert.FromBase64String(envelope.SignatureBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(trimmedPublicKey);
            var ok = ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(envelope.ManifestCanonicalJson),
                signatureBytes,
                HashAlgorithmName.SHA256);

            reasonCode = ok ? "manifest_valid" : "manifest_invalid_signature";
            return ok;
        }
        catch (Exception)
        {
            reasonCode = "manifest_invalid_signature";
            return false;
        }
    }
}

/// <summary>
/// Enforces anti-downgrade, rollback permit validation, OS/protocol compatibility,
/// broker validation gates, and ring auto-pause policy for Hive component updates (V28).
/// </summary>
public static class ComponentLifecyclePolicyEvaluator
{
    public static ComponentEligibilityResult EvaluateEligibility(
        ComponentReleaseManifestDto manifest,
        Guid targetDeviceId,
        long currentInstalledSequence,
        int currentOsBuild,
        string serverProtocolVersion,
        bool brokerPrivilegedValidated,
        ComponentRollbackPermitDto? rollbackPermit,
        DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (!Enum.TryParse<HiveComponentKind>(manifest.Component, ignoreCase: true, out var componentKind))
        {
            return new ComponentEligibilityResult(
                false,
                "unknown_component",
                $"Component '{manifest.Component}' is not a recognized Hive lifecycle component.",
                false);
        }

        if (componentKind == HiveComponentKind.Broker && !brokerPrivilegedValidated)
        {
            return new ComponentEligibilityResult(
                false,
                "broker_privileged_validation_required",
                "Broker component updates require separate privileged validation.",
                false);
        }

        if (currentOsBuild < manifest.MinOsBuild)
        {
            return new ComponentEligibilityResult(
                false,
                "os_build_incompatible",
                $"Workstation OS build {currentOsBuild} is below required minimum {manifest.MinOsBuild}.",
                false);
        }

        var compat = VersionCompatibilityEvaluator.Evaluate(
            serverProtocolVersion,
            manifest.MaxServerProtocolVersion,
            manifest.MinServerProtocolVersion);

        if (compat.Status == VersionCompatibilityStatus.Incompatible)
        {
            return new ComponentEligibilityResult(
                false,
                "protocol_incompatible",
                compat.Message,
                false);
        }

        if (manifest.MonotonicSequence == currentInstalledSequence)
        {
            return new ComponentEligibilityResult(
                false,
                "replay_same_sequence_rejected",
                $"Release sequence {manifest.MonotonicSequence} matches the currently installed component sequence; replay blocked.",
                false);
        }

        if (manifest.MonotonicSequence < currentInstalledSequence)
        {
            if (rollbackPermit is null ||
                rollbackPermit.TargetDeviceId != targetDeviceId ||
                rollbackPermit.TargetReleaseId != manifest.ReleaseId ||
                !string.Equals(rollbackPermit.Component, manifest.Component, StringComparison.OrdinalIgnoreCase) ||
                rollbackPermit.FromSequence != currentInstalledSequence ||
                rollbackPermit.ToSequence != manifest.MonotonicSequence ||
                rollbackPermit.ExpiresAtUtc <= utcNow ||
                string.IsNullOrWhiteSpace(rollbackPermit.Reason))
            {
                return new ComponentEligibilityResult(
                    false,
                    "downgrade_blocked_without_permit",
                    $"Downgrade from sequence {currentInstalledSequence} to {manifest.MonotonicSequence} requires an active approved rollback permit.",
                    false);
            }

            return new ComponentEligibilityResult(
                true,
                "eligible_approved_rollback",
                $"Approved rollback permit '{rollbackPermit.PermitId:D}' authorizes recovery to sequence {manifest.MonotonicSequence}.",
                true);
        }

        return new ComponentEligibilityResult(
            true,
            "eligible",
            $"Component '{manifest.Component}' v{manifest.Version} (seq {manifest.MonotonicSequence}) is eligible.",
            false);
    }

    public static bool ShouldPauseRingOnFailure(int failureCount, int failurePauseThreshold) =>
        failurePauseThreshold > 0 && failureCount >= failurePauseThreshold;
}
