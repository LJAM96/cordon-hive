using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Resilience;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class ResilienceAndPeerCacheDomainTests
{
    private static LocalQueueHealthDto HealthyQueue(DateTimeOffset nowUtc) =>
        new(
            TotalPendingCount: 2,
            CriticalPendingCount: 1,
            RoutinePendingCount: 1,
            TotalPendingBytes: 1024,
            MaxQueueBytes: 1024 * 1024,
            DroppedRoutineCount: 0,
            DroppedExpiredCount: 0,
            CoalescedCount: 0,
            CriticalPersistenceDegraded: false,
            DegradedReason: null,
            LastSuccessfulSyncUtc: nowUtc.AddMinutes(-1),
            OldestPendingOccurredUtc: nowUtc.AddMinutes(-2),
            CapturedAtUtc: nowUtc);

    [Fact]
    public void OfflineQueueQuotaPolicy_ValidatesPositiveAndReservedBounds()
    {
        var valid = new OfflineQueueQuotaPolicy(100, 1024 * 1024, 256 * 1024);
        Assert.True(valid.Validate().Valid);

        var badReserve = new OfflineQueueQuotaPolicy(100, 1024, 2048);
        Assert.False(badReserve.Validate().Valid);

        var badItems = new OfflineQueueQuotaPolicy(0, 1024, 256);
        Assert.False(badItems.Validate().Valid);
    }

    [Fact]
    public void QueueHealthEvaluator_FailsClosedOnDegradedCriticalPersistence_OrMissingServerOrStaleProtection()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var healthy = HealthyQueue(now);

        Assert.True(QueueHealthEvaluator.EvaluatePrivilegedWorkEligibility(healthy, true, true).Allowed);

        var degraded = healthy with { CriticalPersistenceDegraded = true, DegradedReason = "Critical journal full" };
        var resDegraded = QueueHealthEvaluator.EvaluatePrivilegedWorkEligibility(degraded, true, true);
        Assert.False(resDegraded.Allowed);
        Assert.Equal("critical_persistence_degraded", resDegraded.ReasonCode);

        var resOffline = QueueHealthEvaluator.EvaluatePrivilegedWorkEligibility(healthy, false, true);
        Assert.False(resOffline.Allowed);
        Assert.Equal("central_authority_unavailable", resOffline.ReasonCode);

        var resStaleProt = QueueHealthEvaluator.EvaluatePrivilegedWorkEligibility(healthy, true, false);
        Assert.False(resStaleProt.Allowed);
        Assert.Equal("protection_state_stale", resStaleProt.ReasonCode);
    }

    [Fact]
    public void DeviceOutageStatusEvaluator_NeverInfersPoweredOffHealthyOrCompliantDuringOutage()
    {
        var (status, explanation) = DeviceOutageStatusEvaluator.EvaluateDisplayState(
            isCentralDatabaseOrApiAvailable: false,
            isHeartbeatFresh: false);

        Assert.Equal("Unknown", status);
        Assert.Contains("never inferred as powered off", explanation, StringComparison.OrdinalIgnoreCase);

        var (staleStatus, _) = DeviceOutageStatusEvaluator.EvaluateDisplayState(true, false);
        Assert.Equal("Stale", staleStatus);

        var (onlineStatus, _) = DeviceOutageStatusEvaluator.EvaluateDisplayState(true, true);
        Assert.Equal("Online", onlineStatus);
    }

    [Fact]
    public void ResilientEventValidator_RejectsSpoofedDevice_Secrets_SecurityLog_AndEvidencePaths()
    {
        var deviceId = Guid.NewGuid();
        var bootId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        ResilientEventEnvelopeDto Make(string itemType, string payloadJson, Guid? overrideDevice = null) =>
            new(Guid.NewGuid(), overrideDevice ?? deviceId, bootId, 1, itemType, "agent", 1, true, now, null, payloadJson);

        Assert.True(ResilientEventValidator.Validate(Make("telemetry_batch", "{\"cpu\":12.5}"), deviceId).Valid);
        Assert.Equal("device_identity_mismatch", ResilientEventValidator.Validate(Make("telemetry_batch", "{}", Guid.NewGuid()), deviceId).ReasonCode);
        Assert.Equal("item_type_not_allowed", ResilientEventValidator.Validate(Make("arbitrary_shell", "{}"), deviceId).ReasonCode);
        Assert.Equal("forbidden_recovery_key", ResilientEventValidator.Validate(Make("health_event", "{\"key\":\"123456-123456-123456-123456-123456-123456-123456-123456\"}"), deviceId).ReasonCode);
        Assert.Equal("forbidden_credential_data", ResilientEventValidator.Validate(Make("health_event", "{\"password\":\"hunter2\"}"), deviceId).ReasonCode);
        Assert.Equal("forbidden_credential_data", ResilientEventValidator.Validate(Make("health_event", "{\"hdr\":\"Bearer abc.def.ghi\"}"), deviceId).ReasonCode);
        Assert.Equal("forbidden_security_log", ResilientEventValidator.Validate(Make("health_event", "{\"log\":\"Security.evtx\"}"), deviceId).ReasonCode);
        Assert.Equal("forbidden_evidence_path", ResilientEventValidator.Validate(Make("health_event", "{\"path\":\"D:\\\\Evidence\\\\case1.e01\"}"), deviceId).ReasonCode);
    }

    [Fact]
    public void UserIntentReconciler_RequiresExplicitUserReviewOnVersionConflict_AndRejectsRevokedActors()
    {
        var now = DateTimeOffset.UtcNow;
        var intent = new UserIntentSubmissionDto("i-1", "S-1-5-21-user1", "support_ticket", Guid.NewGuid(), ExpectedVersion: 3, "idem-1", now);

        Assert.True(UserIntentReconciler.Evaluate(intent, "S-1-5-21-user1", true, true, 3).Eligible);

        var conflict = UserIntentReconciler.Evaluate(intent, "S-1-5-21-user1", true, true, 4);
        Assert.False(conflict.Eligible);
        Assert.Equal("version_conflict", conflict.Conflict!.ReasonCode);
        Assert.True(conflict.Conflict.RequiresUserReview);

        Assert.Equal("user_inactive", UserIntentReconciler.Evaluate(intent, "S-1-5-21-user1", false, true, 3).Conflict!.ReasonCode);
        Assert.Equal("user_subject_mismatch", UserIntentReconciler.Evaluate(intent, "S-1-5-21-other", true, true, 3).Conflict!.ReasonCode);
        Assert.Equal("permission_revoked", UserIntentReconciler.Evaluate(intent, "S-1-5-21-user1", true, false, 3).Conflict!.ReasonCode);
    }

    [Fact]
    public void ReconnectStormController_AndCapacityProjection_EnforceQuotasAndCalculateRates()
    {
        var controller = new ReconnectStormController(maxPerMinuteFleet: 3, maxPerMinutePerDevice: 2);
        var now = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        var devA = Guid.NewGuid();
        var devB = Guid.NewGuid();

        Assert.True(controller.TryAcquire(devA, now, out _, out _));
        Assert.True(controller.TryAcquire(devA, now.AddSeconds(5), out _, out _));
        Assert.False(controller.TryAcquire(devA, now.AddSeconds(10), out var retryA, out _));
        Assert.True(retryA > 0);

        Assert.True(controller.TryAcquire(devB, now.AddSeconds(12), out _, out var fleetCount));
        Assert.Equal(3, fleetCount);
        Assert.False(controller.TryAcquire(Guid.NewGuid(), now.AddSeconds(15), out var retryFleet, out _));
        Assert.True(retryFleet > 0);

        // Window slides after 61s
        Assert.True(controller.TryAcquire(devA, now.AddSeconds(65), out _, out _));

        var backoff = ReconnectStormController.ComputeJitteredBackoff(3, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 0.2, seed: 42);
        Assert.InRange(backoff.TotalSeconds, 16.0, 24.0);

        Assert.Equal(864_000, CapacityProjectionCalculator.EstimateDailyLogicalSamples(100, 10));
        Assert.Equal(4_320_000, CapacityProjectionCalculator.EstimateDailyLogicalSamples(500, 10));
    }

    [Fact]
    public void PeerCacheNetworkValidator_RejectsPublicIp_TailnetCgnat_Http_TokensInUrl_EvidenceZones_AndPathTraversal()
    {
        Assert.True(PeerCacheNetworkValidator.IsValidSha256Hex(new string('a', 64)));
        Assert.False(PeerCacheNetworkValidator.IsValidSha256Hex("../../etc/passwd"));
        Assert.False(PeerCacheNetworkValidator.IsValidSha256Hex("abc"));

        Assert.True(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://10.20.30.40:8443", out var norm, out _));
        Assert.Equal("https://10.20.30.40:8443", norm);
        Assert.True(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://192.168.1.50:9443", out _, out _));

        Assert.False(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("http://10.20.30.40:8080", out _, out _));
        Assert.False(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://8.8.8.8:8443", out _, out _));
        Assert.False(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://100.64.0.10:8443", out _, out _));
        Assert.False(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://255.255.255.255:8443", out _, out _));
        Assert.False(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://10.20.30.40:8443?token=secret", out _, out _));
        Assert.False(PeerCacheNetworkValidator.TryValidateCacheEndpointUri("https://user:pass@10.20.30.40:8443", out _, out _));

        Assert.True(PeerCacheNetworkValidator.TryValidateSecurityZone("lab-imaging", out var zone, out _));
        Assert.Equal("lab-imaging", zone);
        Assert.False(PeerCacheNetworkValidator.TryValidateSecurityZone("evidence", out _, out _));
        Assert.False(PeerCacheNetworkValidator.TryValidateSecurityZone("airgapped", out _, out _));
    }

    [Fact]
    public void TransferGrantCrypto_AndChunkManifest_SignVerify_AndDetectTampering()
    {
        var (priv, pub, keyId) = TransferGrantCrypto.CreateSigningKeyPair();
        var now = DateTimeOffset.UtcNow;
        var digest = new string('b', 64);

        var unsigned = new PackageTransferGrantDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "https://10.10.0.5:8443",
            "THUMB-SRC",
            Guid.NewGuid(),
            "site-a",
            "lab-general",
            Guid.NewGuid(),
            digest,
            4096,
            "nonce-123",
            12,
            now,
            now.AddMinutes(10),
            string.Empty,
            keyId);

        var signed = TransferGrantCrypto.Sign(unsigned, priv, pub);
        Assert.True(TransferGrantCrypto.Verify(signed, pub, out _));
        Assert.False(TransferGrantCrypto.Verify(signed with { ReceiverDeviceId = Guid.NewGuid() }, pub, out _));
        Assert.False(TransferGrantCrypto.Verify(signed with { MaxBytes = 999999 }, pub, out _));

        var chunkBytes = "CHUNK-ZERO"u8.ToArray();
        var chunkHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunkBytes)).ToLowerInvariant();
        var chunkManifest = SignedChunkManifestValidator.Sign(digest, 1024, [chunkHash], priv, pub);
        Assert.True(SignedChunkManifestValidator.VerifyManifest(chunkManifest, pub, digest, out _));
        Assert.True(SignedChunkManifestValidator.VerifyChunkBytes(chunkManifest, 0, chunkBytes));
        Assert.False(SignedChunkManifestValidator.VerifyChunkBytes(chunkManifest, 0, "TAMPERED!"u8));
    }

    [Fact]
    public void PeerTransferPolicyEvaluator_EnforcesAllZoneSiteProtectedKillSwitchAndScopeGuards()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var (priv, pub, keyId) = TransferGrantCrypto.CreateSigningKeyPair();
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var pkgId = Guid.NewGuid();
        var sha = new string('c', 64);

        var host = new CacheHostDto(srcId, "WS-CACHE", "site-a", "lab-general", "https://10.1.1.10:8443", "eth0", 10_000_000, 100, "LIC-1", "admin", now, "Active", false, null, null, now);
        var ad = new CacheAdvertisementDto(Guid.NewGuid(), srcId, "site-a", pkgId, sha, 4096, null, now, now.AddHours(1), true);

        Assert.True(PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, false, false, false, true, true, dstId, "site-a", "lab-general", host, true, false, true, ad, pkgId, sha, now).Eligible);
        Assert.Equal("peer_cache_disabled", PeerTransferPolicyEvaluator.EvaluateGrantRequest(false, false, false, false, true, true, dstId, "site-a", "lab-general", host, true, false, true, ad, pkgId, sha, now).ReasonCode);
        Assert.Equal("peer_cache_kill_switch_active", PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, true, false, false, true, true, dstId, "site-a", "lab-general", host, true, false, true, ad, pkgId, sha, now).ReasonCode);
        Assert.Equal("metered_connection_disallowed", PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, false, false, true, true, true, dstId, "site-a", "lab-general", host, true, false, true, ad, pkgId, sha, now).ReasonCode);
        Assert.Equal("cross_site_disallowed", PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, false, false, false, true, true, dstId, "site-b", "lab-general", host, true, false, true, ad, pkgId, sha, now).ReasonCode);
        Assert.Equal("security_zone_mismatch", PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, false, false, false, true, true, dstId, "site-a", "lab-other", host, true, false, true, ad, pkgId, sha, now).ReasonCode);
        Assert.Equal("source_busy_or_stale", PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, false, false, false, true, true, dstId, "site-a", "lab-general", host, true, true, true, ad, pkgId, sha, now).ReasonCode);
        Assert.Equal("source_quarantined", PeerTransferPolicyEvaluator.EvaluateGrantRequest(true, false, false, false, true, true, dstId, "site-a", "lab-general", host with { IsQuarantined = true }, true, false, true, ad, pkgId, sha, now).ReasonCode);

        var grant = TransferGrantCrypto.Sign(
            new PackageTransferGrantDto(Guid.NewGuid(), srcId, "https://10.1.1.10:8443", "THUMB", dstId, "site-a", "lab-general", pkgId, sha, 4096, "n1", 1, now, now.AddMinutes(5), string.Empty, keyId),
            priv,
            pub);

        Assert.True(PeerTransferPolicyEvaluator.VerifyGrantForServing(grant, pub, srcId, dstId, sha, 4095, false, false, now).Eligible);
        Assert.Equal("protected_workload_active", PeerTransferPolicyEvaluator.VerifyGrantForServing(grant, pub, srcId, dstId, sha, 4095, true, false, now).ReasonCode);
        Assert.Equal("grant_nonce_replayed", PeerTransferPolicyEvaluator.VerifyGrantForServing(grant, pub, srcId, dstId, sha, 4095, false, true, now).ReasonCode);
        Assert.Equal("grant_byte_limit_exceeded", PeerTransferPolicyEvaluator.VerifyGrantForServing(grant, pub, srcId, dstId, sha, 4096, false, false, now).ReasonCode);
        Assert.Equal("grant_wrong_receiver", PeerTransferPolicyEvaluator.VerifyGrantForServing(grant, pub, srcId, Guid.NewGuid(), sha, 4095, false, false, now).ReasonCode);

        Assert.True(ScopeAuthorizationService.CanManagePeerCache(new ActorIdentity("a", "Admin", new HashSet<HiveRole> { HiveRole.Administrator }, new HashSet<string> { "site-a" }, false), "site-a"));
        Assert.False(ScopeAuthorizationService.CanManagePeerCache(new ActorIdentity("s", "Sup", new HashSet<HiveRole> { HiveRole.Supervisor }, new HashSet<string> { "site-a" }, false), "site-a"));
    }
}
