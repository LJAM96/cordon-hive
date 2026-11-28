using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Lifecycle;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class SignedLifecycleDomainTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static ComponentReleaseManifestDto CreateManifest(
        Guid? releaseId = null,
        string component = "Agent",
        string version = "1.4.0",
        string architecture = "x64",
        long monotonicSequence = 10,
        int minOsBuild = 22631,
        string minServerProtocolVersion = "1.0.0",
        string maxServerProtocolVersion = "1.5.0",
        int minIpcVersion = 1,
        string keyId = "0000000000000000",
        DateTimeOffset? issuedUtc = null,
        DateTimeOffset? expiresUtc = null) =>
        new(
            ReleaseId: releaseId ?? Guid.NewGuid(),
            Component: component,
            Version: version,
            Architecture: architecture,
            MonotonicSequence: monotonicSequence,
            MinOsBuild: minOsBuild,
            MinServerProtocolVersion: minServerProtocolVersion,
            MaxServerProtocolVersion: maxServerProtocolVersion,
            MinIpcVersion: minIpcVersion,
            PackageId: Guid.NewGuid(),
            PackageSha256: new string('a', 64),
            PackageSizeBytes: 12_582_912L,
            InstallProfile: "SilentServiceUpgrade",
            ExpectedAuthenticodeThumbprint: "ABCDEF0123456789",
            Dependencies: ["dotnet-runtime-8"],
            RecoveryReference: "recovery-1.3.0",
            KeyId: keyId,
            IssuedUtc: issuedUtc ?? BaseUtc.AddDays(-1),
            ExpiresUtc: expiresUtc ?? BaseUtc.AddDays(89));

    private static OfflineTrustBundleDto CreateTrustBundle(
        string publicKeyPem,
        IReadOnlyList<string>? revokedKeyIds = null,
        DateTimeOffset? expiresAtUtc = null) =>
        new(
            BundleVersion: "2026.11.28.1",
            IssuedAtUtc: BaseUtc.AddDays(-2),
            ExpiresAtUtc: expiresAtUtc ?? BaseUtc.AddDays(30),
            TrustedPublicKeyPems: [publicKeyPem],
            RevokedKeyIds: revokedKeyIds ?? []);

    private static ActorIdentity CreateUser(
        string sid,
        HiveRole[] roles,
        string[]? sites = null,
        bool allSites = false,
        bool isDevice = false,
        Guid? deviceId = null) =>
        new(
            UserSid: sid,
            DisplayName: "Lifecycle Operator",
            Roles: new HashSet<HiveRole>(roles),
            AllowedSiteIds: new HashSet<string>(sites ?? ["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: allSites,
            IsDevice: isDevice,
            DeviceId: deviceId);

    [Fact]
    public void ComponentManifestCrypto_KeyGenerationAndKeyId_AreDeterministicAndFormatted()
    {
        var (privateKeyPem, publicKeyPem, keyId) = ComponentManifestCrypto.CreateSigningKeyPair();

        Assert.Contains("BEGIN EC PRIVATE KEY", privateKeyPem, StringComparison.Ordinal);
        Assert.Contains("BEGIN PUBLIC KEY", publicKeyPem, StringComparison.Ordinal);
        Assert.Equal(16, keyId.Length);
        Assert.Equal(keyId, keyId.ToLowerInvariant());
        Assert.Equal(keyId, ComponentManifestCrypto.ComputeKeyId($"\n  {publicKeyPem}  \r\n"));

        var (_, otherPublicPem, otherKeyId) = ComponentManifestCrypto.CreateSigningKeyPair();
        Assert.NotEqual(keyId, otherKeyId);
        Assert.NotEqual(publicKeyPem, otherPublicPem);
    }

    [Fact]
    public void ComponentManifestCrypto_CanonicalJson_IsStableAndVerifiesWithValidTrustBundle()
    {
        var (privateKeyPem, publicKeyPem, keyId) = ComponentManifestCrypto.CreateSigningKeyPair();
        var manifest = CreateManifest(keyId: "placeholder");

        var envelope = ComponentManifestCrypto.Sign(manifest, privateKeyPem, publicKeyPem);

        Assert.Equal(ComponentManifestCrypto.SupportedAlgorithm, envelope.Algorithm);
        Assert.Equal(keyId, envelope.Manifest.KeyId);
        Assert.Equal(
            ComponentManifestCrypto.Canonicalize(envelope.Manifest),
            envelope.ManifestCanonicalJson);
        Assert.DoesNotContain("\n", envelope.ManifestCanonicalJson, StringComparison.Ordinal);
        Assert.Contains("\"monotonicSequence\":10", envelope.ManifestCanonicalJson, StringComparison.Ordinal);

        var trustBundle = CreateTrustBundle(publicKeyPem);
        var valid = ComponentManifestCrypto.Verify(envelope, trustBundle, out var reasonCode, BaseUtc);

        Assert.True(valid);
        Assert.Equal("manifest_valid", reasonCode);
    }

    [Theory]
    [InlineData("Version")]
    [InlineData("MonotonicSequence")]
    [InlineData("PackageSha256")]
    public void ComponentManifestCrypto_TamperedManifestFields_FailVerification(string tamperedField)
    {
        var (privateKeyPem, publicKeyPem, _) = ComponentManifestCrypto.CreateSigningKeyPair();
        var envelope = ComponentManifestCrypto.Sign(CreateManifest(), privateKeyPem, publicKeyPem);
        var trustBundle = CreateTrustBundle(publicKeyPem);

        var tamperedManifest = tamperedField switch
        {
            "Version" => envelope.Manifest with { Version = "9.9.9" },
            "MonotonicSequence" => envelope.Manifest with { MonotonicSequence = 999 },
            "PackageSha256" => envelope.Manifest with { PackageSha256 = new string('f', 64) },
            _ => throw new ArgumentOutOfRangeException(nameof(tamperedField))
        };

        // Tampering Manifest alone triggers canonical mismatch.
        var canonicalMismatchEnvelope = envelope with { Manifest = tamperedManifest };
        Assert.False(ComponentManifestCrypto.Verify(canonicalMismatchEnvelope, trustBundle, out var mismatchCode, BaseUtc));
        Assert.Equal("manifest_canonical_mismatch", mismatchCode);

        // Updating ManifestCanonicalJson without a valid signature triggers invalid signature.
        var reserializedEnvelope = canonicalMismatchEnvelope with
        {
            ManifestCanonicalJson = ComponentManifestCrypto.Canonicalize(tamperedManifest)
        };
        Assert.False(ComponentManifestCrypto.Verify(reserializedEnvelope, trustBundle, out var sigCode, BaseUtc));
        Assert.Equal("manifest_invalid_signature", sigCode);
    }

    [Fact]
    public void ComponentManifestCrypto_TrustBundleAndExpiryAndSignatureFailures_ReturnExpectedReasonCodes()
    {
        var (privateKeyPem, publicKeyPem, keyId) = ComponentManifestCrypto.CreateSigningKeyPair();
        var (_, untrustedPublicPem, _) = ComponentManifestCrypto.CreateSigningKeyPair();

        var manifest = CreateManifest(expiresUtc: BaseUtc.AddDays(10));
        var envelope = ComponentManifestCrypto.Sign(manifest, privateKeyPem, publicKeyPem);
        var validBundle = CreateTrustBundle(publicKeyPem);

        // Expired trust bundle (at exact boundary and past expiry).
        var expiredBundleAtBoundary = validBundle with { ExpiresAtUtc = BaseUtc };
        Assert.False(ComponentManifestCrypto.Verify(envelope, expiredBundleAtBoundary, out var expiredBundleCode, BaseUtc));
        Assert.Equal("trust_bundle_expired", expiredBundleCode);

        // Revoked key ID (case-insensitive match).
        var revokedBundle = validBundle with { RevokedKeyIds = [keyId.ToUpperInvariant()] };
        Assert.False(ComponentManifestCrypto.Verify(envelope, revokedBundle, out var revokedCode, BaseUtc));
        Assert.Equal("signing_key_revoked", revokedCode);

        // Untrusted key PEM.
        var untrustedBundle = validBundle with { TrustedPublicKeyPems = [untrustedPublicPem] };
        Assert.False(ComponentManifestCrypto.Verify(envelope, untrustedBundle, out var untrustedCode, BaseUtc));
        Assert.Equal("signing_key_untrusted", untrustedCode);

        // Expired manifest.
        var expiredManifest = manifest with { ExpiresUtc = BaseUtc };
        var expiredManifestEnvelope = ComponentManifestCrypto.Sign(expiredManifest, privateKeyPem, publicKeyPem);
        Assert.False(ComponentManifestCrypto.Verify(expiredManifestEnvelope, validBundle, out var expiredManifestCode, BaseUtc));
        Assert.Equal("manifest_expired", expiredManifestCode);

        // Invalid signature bytes and malformed base64.
        var badSigEnvelope = envelope with { SignatureBase64 = Convert.ToBase64String(new byte[64]) };
        Assert.False(ComponentManifestCrypto.Verify(badSigEnvelope, validBundle, out var badSigCode, BaseUtc));
        Assert.Equal("manifest_invalid_signature", badSigCode);

        var malformedSigEnvelope = envelope with { SignatureBase64 = "!!!not-base64!!!" };
        Assert.False(ComponentManifestCrypto.Verify(malformedSigEnvelope, validBundle, out var malformedCode, BaseUtc));
        Assert.Equal("manifest_invalid_signature", malformedCode);

        // Unsupported algorithm.
        var badAlgEnvelope = envelope with { Algorithm = "RSA-PSS-SHA256" };
        Assert.False(ComponentManifestCrypto.Verify(badAlgEnvelope, validBundle, out var badAlgCode, BaseUtc));
        Assert.Equal("manifest_unsupported_algorithm", badAlgCode);
    }

    [Fact]
    public void ComponentLifecyclePolicyEvaluator_AntiDowngradeReplayAndRollbackPermits_Enforced()
    {
        var deviceId = Guid.NewGuid();
        var releaseId = Guid.NewGuid();
        var manifest = CreateManifest(releaseId: releaseId, component: "Agent", monotonicSequence: 10);

        // Forward upgrade allowed.
        var upgrade = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            manifest,
            deviceId,
            currentInstalledSequence: 9,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.True(upgrade.Allowed);
        Assert.Equal("eligible", upgrade.ReasonCode);
        Assert.False(upgrade.IsApprovedRollback);

        // Same-sequence replay blocked.
        var replay = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            manifest,
            deviceId,
            currentInstalledSequence: 10,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.False(replay.Allowed);
        Assert.Equal("replay_same_sequence_rejected", replay.ReasonCode);
        Assert.False(replay.IsApprovedRollback);

        // Downgrade without permit blocked.
        var downgradeWithoutPermit = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            manifest,
            deviceId,
            currentInstalledSequence: 12,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.False(downgradeWithoutPermit.Allowed);
        Assert.Equal("downgrade_blocked_without_permit", downgradeWithoutPermit.ReasonCode);

        // Valid rollback permit allows recovery.
        var validPermit = new ComponentRollbackPermitDto(
            PermitId: Guid.NewGuid(),
            TargetDeviceId: deviceId,
            TargetReleaseId: releaseId,
            Component: "agent",
            FromSequence: 12,
            ToSequence: 10,
            Reason: "Recover from broken telemetry hook on lab rig 4",
            ApprovedBySid: "S-1-5-21-9001",
            IssuedAtUtc: BaseUtc.AddHours(-1),
            ExpiresAtUtc: BaseUtc.AddHours(12));

        var allowedRollback = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            manifest,
            deviceId,
            currentInstalledSequence: 12,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: validPermit,
            BaseUtc);
        Assert.True(allowedRollback.Allowed);
        Assert.Equal("eligible_approved_rollback", allowedRollback.ReasonCode);
        Assert.True(allowedRollback.IsApprovedRollback);

        // Expired, wrong-device, wrong-sequence, and blank-reason permits all blocked.
        ComponentRollbackPermitDto[] invalidPermits =
        [
            validPermit with { ExpiresAtUtc = BaseUtc },
            validPermit with { TargetDeviceId = Guid.NewGuid() },
            validPermit with { FromSequence = 11 },
            validPermit with { ToSequence = 9 },
            validPermit with { TargetReleaseId = Guid.NewGuid() },
            validPermit with { Reason = "   " }
        ];

        foreach (var badPermit in invalidPermits)
        {
            var result = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
                manifest,
                deviceId,
                currentInstalledSequence: 12,
                currentOsBuild: 26100,
                serverProtocolVersion: "1.2.0",
                brokerPrivilegedValidated: false,
                rollbackPermit: badPermit,
                BaseUtc);
            Assert.False(result.Allowed);
            Assert.Equal("downgrade_blocked_without_permit", result.ReasonCode);
            Assert.False(result.IsApprovedRollback);
        }
    }

    [Fact]
    public void ComponentLifecyclePolicyEvaluator_OsBuildProtocolAndBrokerValidation_Enforced()
    {
        var deviceId = Guid.NewGuid();
        var agentManifest = CreateManifest(
            component: "Agent",
            monotonicSequence: 20,
            minOsBuild: 26100,
            minServerProtocolVersion: "1.1.0",
            maxServerProtocolVersion: "1.4.0");

        // OS build too low blocked.
        var lowOs = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            agentManifest,
            deviceId,
            currentInstalledSequence: 10,
            currentOsBuild: 22631,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.False(lowOs.Allowed);
        Assert.Equal("os_build_incompatible", lowOs.ReasonCode);

        // Protocol below minimum or major mismatch blocked.
        var protocolTooLow = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            agentManifest,
            deviceId,
            currentInstalledSequence: 10,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.0.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.False(protocolTooLow.Allowed);
        Assert.Equal("protocol_incompatible", protocolTooLow.ReasonCode);

        var protocolMajorMismatch = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            agentManifest,
            deviceId,
            currentInstalledSequence: 10,
            currentOsBuild: 26100,
            serverProtocolVersion: "2.0.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.False(protocolMajorMismatch.Allowed);
        Assert.Equal("protocol_incompatible", protocolMajorMismatch.ReasonCode);

        // Broker component requires privileged validation.
        var brokerManifest = agentManifest with { Component = "Broker" };
        var brokerBlocked = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            brokerManifest,
            deviceId,
            currentInstalledSequence: 10,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: false,
            rollbackPermit: null,
            BaseUtc);
        Assert.False(brokerBlocked.Allowed);
        Assert.Equal("broker_privileged_validation_required", brokerBlocked.ReasonCode);

        var brokerAllowed = ComponentLifecyclePolicyEvaluator.EvaluateEligibility(
            brokerManifest,
            deviceId,
            currentInstalledSequence: 10,
            currentOsBuild: 26100,
            serverProtocolVersion: "1.2.0",
            brokerPrivilegedValidated: true,
            rollbackPermit: null,
            BaseUtc);
        Assert.True(brokerAllowed.Allowed);
        Assert.Equal("eligible", brokerAllowed.ReasonCode);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(3, 0, false)]
    [InlineData(2, -1, false)]
    [InlineData(0, 2, false)]
    [InlineData(1, 2, false)]
    [InlineData(2, 2, true)]
    [InlineData(5, 2, true)]
    public void ComponentLifecyclePolicyEvaluator_ShouldPauseRingOnFailure_ChecksThresholds(
        int failureCount,
        int failurePauseThreshold,
        bool expectedPause)
    {
        Assert.Equal(
            expectedPause,
            ComponentLifecyclePolicyEvaluator.ShouldPauseRingOnFailure(failureCount, failurePauseThreshold));
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.SoftwareAdmin, true)]
    [InlineData(HiveRole.SoftwareApprover, false)]
    [InlineData(HiveRole.Supervisor, false)]
    [InlineData(HiveRole.Auditor, false)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorizationService_CanPublishComponentRelease_EnforcesRoles(
        HiveRole role,
        bool expectedAllowed)
    {
        var actor = CreateUser("S-1-5-21-1001", [role], sites: ["site-a"]);
        Assert.Equal(expectedAllowed, ScopeAuthorizationService.CanPublishComponentRelease(actor));

        var deviceActor = CreateUser("device", [role], allSites: true, isDevice: true, deviceId: Guid.NewGuid());
        Assert.False(ScopeAuthorizationService.CanPublishComponentRelease(deviceActor));
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.SoftwareApprover, true)]
    [InlineData(HiveRole.SoftwareAdmin, false)]
    [InlineData(HiveRole.Supervisor, false)]
    [InlineData(HiveRole.Auditor, false)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorizationService_CanApproveComponentRelease_EnforcesRolesAndDeniesSelfApproval(
        HiveRole role,
        bool expectedAllowedForOtherCreator)
    {
        const string actorSid = "S-1-5-21-2001";
        const string otherSid = "S-1-5-21-9999";

        var actor = CreateUser(actorSid, [role], allSites: true);

        Assert.Equal(
            expectedAllowedForOtherCreator,
            ScopeAuthorizationService.CanApproveComponentRelease(actor, otherSid));

        // Dual-control separation: self-approval MUST be denied even for Administrator / SoftwareApprover.
        Assert.False(ScopeAuthorizationService.CanApproveComponentRelease(actor, actorSid));
        Assert.False(ScopeAuthorizationService.CanApproveComponentRelease(actor, actorSid.ToLowerInvariant()));
        Assert.False(ScopeAuthorizationService.CanApproveComponentRelease(actor, "   "));

        var deviceActor = CreateUser(otherSid, [role], allSites: true, isDevice: true, deviceId: Guid.NewGuid());
        Assert.False(ScopeAuthorizationService.CanApproveComponentRelease(deviceActor, actorSid));
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.SoftwareAdmin, true)]
    [InlineData(HiveRole.SoftwareApprover, false)]
    [InlineData(HiveRole.Supervisor, false)]
    [InlineData(HiveRole.Auditor, false)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorizationService_CanManageUpdateRings_EnforcesSiteIsolation(
        HiveRole role,
        bool expectedForAllowedSite)
    {
        var scopedActor = CreateUser("S-1-5-21-3001", [role], sites: ["site-a"], allSites: false);
        Assert.Equal(expectedForAllowedSite, ScopeAuthorizationService.CanManageUpdateRings(scopedActor, "site-a"));
        Assert.False(ScopeAuthorizationService.CanManageUpdateRings(scopedActor, "site-b"));
        Assert.False(ScopeAuthorizationService.CanManageUpdateRings(scopedActor, " "));

        var allSitesActor = CreateUser("S-1-5-21-3002", [role], sites: [], allSites: true);
        Assert.Equal(expectedForAllowedSite, ScopeAuthorizationService.CanManageUpdateRings(allSitesActor, "site-b"));

        var deviceActor = CreateUser("device", [role], sites: ["site-a"], allSites: true, isDevice: true, deviceId: Guid.NewGuid());
        Assert.False(ScopeAuthorizationService.CanManageUpdateRings(deviceActor, "site-a"));
    }
}
