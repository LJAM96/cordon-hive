using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Deployments;

namespace Hive.Domain.Resilience;

/// <summary>
/// Enforces LAN-only private HTTPS endpoints, strict SHA-256 digest naming (no path traversal),
/// and exclusion of evidence/isolated zones for optional E12 peer cache hosts (ADR20, V40).
/// </summary>
public static class PeerCacheNetworkValidator
{
    private static readonly IReadOnlySet<string> ForbiddenZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "evidence",
        "isolated",
        "airgap",
        "airgapped",
        "exhibit",
        "forensic-evidence"
    };

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            var isHex = (ch is >= '0' and <= '9') || (ch is >= 'a' and <= 'f') || (ch is >= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeSha256Hex(string value)
    {
        if (!IsValidSha256Hex(value))
        {
            throw new ArgumentException("Value must be a 64-character hexadecimal SHA-256 digest.", nameof(value));
        }

        return value.Trim().ToLowerInvariant();
    }

    public static bool TryValidateSecurityZone(string? rawZone, out string normalizedZone, out string reasonCode)
    {
        normalizedZone = string.Empty;
        if (string.IsNullOrWhiteSpace(rawZone))
        {
            reasonCode = "security_zone_required";
            return false;
        }

        var trimmed = rawZone.Trim();
        if (trimmed.Length > 64)
        {
            reasonCode = "security_zone_too_long";
            return false;
        }

        if (ForbiddenZones.Contains(trimmed))
        {
            reasonCode = "security_zone_evidence_forbidden";
            return false;
        }

        normalizedZone = trimmed.ToLowerInvariant();
        reasonCode = "security_zone_valid";
        return true;
    }

    public static bool TryValidateCacheEndpointUri(string? rawUri, out string normalizedUri, out string reasonCode)
    {
        normalizedUri = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            reasonCode = "endpoint_uri_required";
            return false;
        }

        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri))
        {
            reasonCode = "endpoint_uri_invalid";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "endpoint_https_required";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reasonCode = "endpoint_userinfo_forbidden";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            reasonCode = "endpoint_query_forbidden";
            return false;
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            reasonCode = "endpoint_host_missing";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                if (IsMulticastOrBroadcastOrUnspecified(bytes))
                {
                    reasonCode = "endpoint_non_unicast_ip_forbidden";
                    return false;
                }

                // Tailscale CGNAT range 100.64.0.0/10 is forbidden for LAN-only E12.
                if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
                {
                    reasonCode = "endpoint_tailnet_cgnat_forbidden";
                    return false;
                }

                if (!IsPrivateOrLoopbackIpv4(bytes))
                {
                    reasonCode = "endpoint_public_ip_forbidden";
                    return false;
                }
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (!IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal && !IsUniqueLocalIpv6(ip))
                {
                    reasonCode = "endpoint_public_ipv6_forbidden";
                    return false;
                }
            }
        }

        normalizedUri = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        reasonCode = "endpoint_uri_valid";
        return true;
    }

    private static bool IsPrivateOrLoopbackIpv4(byte[] bytes) =>
        bytes[0] == 10 ||
        (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
        (bytes[0] == 192 && bytes[1] == 168) ||
        bytes[0] == 127;

    private static bool IsMulticastOrBroadcastOrUnspecified(byte[] bytes) =>
        (bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0) ||
        (bytes[0] == 255 && bytes[1] == 255 && bytes[2] == 255 && bytes[3] == 255) ||
        bytes[0] >= 224;

    private static bool IsUniqueLocalIpv6(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return (bytes[0] & 0xFE) == 0xFC;
    }
}

/// <summary>
/// Signs and verifies short-lived single-transfer package grants (ECDSA P-256 + SHA-256)
/// bound to source, receiver, site, zone, package digest, byte limit, expiry, and nonce (V40).
/// </summary>
public static class TransferGrantCrypto
{
    private static readonly JsonSerializerOptions CanonicalOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record CanonicalGrantPayload(
        Guid GrantId,
        Guid SourceDeviceId,
        string SourceEndpointUri,
        string SourceCertificateThumbprint,
        Guid ReceiverDeviceId,
        string SiteId,
        string SecurityZone,
        Guid PackageId,
        string PackageSha256,
        long MaxBytes,
        string Nonce,
        long PolicyRevision,
        DateTimeOffset IssuedAtUtc,
        DateTimeOffset ExpiresAtUtc,
        string KeyId);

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

    public static string Canonicalize(PackageTransferGrantDto grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var payload = new CanonicalGrantPayload(
            grant.GrantId,
            grant.SourceDeviceId,
            grant.SourceEndpointUri,
            grant.SourceCertificateThumbprint,
            grant.ReceiverDeviceId,
            grant.SiteId,
            grant.SecurityZone,
            grant.PackageId,
            grant.PackageSha256,
            grant.MaxBytes,
            grant.Nonce,
            grant.PolicyRevision,
            grant.IssuedAtUtc,
            grant.ExpiresAtUtc,
            grant.KeyId);
        return JsonSerializer.Serialize(payload, CanonicalOptions);
    }

    public static PackageTransferGrantDto Sign(
        PackageTransferGrantDto unsignedGrant,
        string privateKeyPem,
        string publicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(unsignedGrant);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPem);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);

        var keyId = ComputeKeyId(publicKeyPem);
        var withKey = unsignedGrant with { KeyId = keyId };
        var canonical = Canonicalize(withKey);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256);
        return withKey with { SignatureBase64 = Convert.ToBase64String(signature) };
    }

    public static bool Verify(
        PackageTransferGrantDto? grant,
        string? trustedPublicKeyPem,
        out string reasonCode)
    {
        if (grant is null || string.IsNullOrWhiteSpace(trustedPublicKeyPem))
        {
            reasonCode = "grant_or_key_missing";
            return false;
        }

        if (!PeerCacheNetworkValidator.IsValidSha256Hex(grant.PackageSha256))
        {
            reasonCode = "grant_digest_invalid";
            return false;
        }

        var expectedKeyId = ComputeKeyId(trustedPublicKeyPem);
        if (!string.Equals(grant.KeyId, expectedKeyId, StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "grant_key_id_mismatch";
            return false;
        }

        try
        {
            var sigBytes = Convert.FromBase64String(grant.SignatureBase64);
            var canonical = Canonicalize(grant);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(trustedPublicKeyPem);
            var ok = ecdsa.VerifyData(Encoding.UTF8.GetBytes(canonical), sigBytes, HashAlgorithmName.SHA256);
            reasonCode = ok ? "grant_signature_valid" : "grant_signature_invalid";
            return ok;
        }
        catch (Exception)
        {
            reasonCode = "grant_signature_invalid";
            return false;
        }
    }
}

public sealed record SignedChunkManifestDto(
    string PackageSha256,
    int ChunkSizeBytes,
    IReadOnlyList<string> ChunkSha256Hashes,
    string KeyId,
    string SignatureBase64);

/// <summary>
/// Verifies optional signed chunk hashes; whole-file SHA-256 verification remains mandatory (V40).
/// </summary>
public static class SignedChunkManifestValidator
{
    private static readonly JsonSerializerOptions CanonicalOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record CanonicalChunkPayload(
        string PackageSha256,
        int ChunkSizeBytes,
        IReadOnlyList<string> ChunkSha256Hashes,
        string KeyId);

    public static SignedChunkManifestDto Sign(
        string packageSha256,
        int chunkSizeBytes,
        IReadOnlyList<string> chunkSha256Hashes,
        string privateKeyPem,
        string publicKeyPem)
    {
        var normalizedPackageSha = PeerCacheNetworkValidator.NormalizeSha256Hex(packageSha256);
        if (chunkSizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSizeBytes));
        }

        ArgumentNullException.ThrowIfNull(chunkSha256Hashes);
        var normalizedChunks = chunkSha256Hashes.Select(PeerCacheNetworkValidator.NormalizeSha256Hex).ToArray();
        var keyId = TransferGrantCrypto.ComputeKeyId(publicKeyPem);
        var canonical = JsonSerializer.Serialize(
            new CanonicalChunkPayload(normalizedPackageSha, chunkSizeBytes, normalizedChunks, keyId),
            CanonicalOptions);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256);

        return new SignedChunkManifestDto(
            normalizedPackageSha,
            chunkSizeBytes,
            normalizedChunks,
            keyId,
            Convert.ToBase64String(signature));
    }

    public static bool VerifyManifest(
        SignedChunkManifestDto? manifest,
        string? trustedPublicKeyPem,
        string expectedPackageSha256,
        out string reasonCode)
    {
        if (manifest is null || string.IsNullOrWhiteSpace(trustedPublicKeyPem))
        {
            reasonCode = "chunk_manifest_missing";
            return false;
        }

        if (!PeerCacheNetworkValidator.IsValidSha256Hex(expectedPackageSha256) ||
            !string.Equals(manifest.PackageSha256, expectedPackageSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "chunk_manifest_package_mismatch";
            return false;
        }

        if (manifest.ChunkSizeBytes <= 0 || manifest.ChunkSha256Hashes.Count == 0)
        {
            reasonCode = "chunk_manifest_empty";
            return false;
        }

        var expectedKeyId = TransferGrantCrypto.ComputeKeyId(trustedPublicKeyPem);
        if (!string.Equals(manifest.KeyId, expectedKeyId, StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "chunk_manifest_key_mismatch";
            return false;
        }

        try
        {
            var normalizedChunks = manifest.ChunkSha256Hashes.Select(PeerCacheNetworkValidator.NormalizeSha256Hex).ToArray();
            var canonical = JsonSerializer.Serialize(
                new CanonicalChunkPayload(manifest.PackageSha256.Trim().ToLowerInvariant(), manifest.ChunkSizeBytes, normalizedChunks, manifest.KeyId),
                CanonicalOptions);

            var sigBytes = Convert.FromBase64String(manifest.SignatureBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(trustedPublicKeyPem);
            var ok = ecdsa.VerifyData(Encoding.UTF8.GetBytes(canonical), sigBytes, HashAlgorithmName.SHA256);
            reasonCode = ok ? "chunk_manifest_valid" : "chunk_manifest_invalid_signature";
            return ok;
        }
        catch (Exception)
        {
            reasonCode = "chunk_manifest_invalid_signature";
            return false;
        }
    }

    public static bool VerifyChunkBytes(
        SignedChunkManifestDto manifest,
        int chunkIndex,
        ReadOnlySpan<byte> chunkBytes)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (chunkIndex < 0 || chunkIndex >= manifest.ChunkSha256Hashes.Count)
        {
            return false;
        }

        var actualHex = Convert.ToHexString(SHA256.HashData(chunkBytes)).ToLowerInvariant();
        return string.Equals(actualHex, manifest.ChunkSha256Hashes[chunkIndex], StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record PeerTransferEligibilityDecision(
    bool Eligible,
    string ReasonCode,
    string Message);

/// <summary>
/// Central policy evaluator for issuing and serving E12 peer-assisted package grants (ADR20, V40).
/// </summary>
public static class PeerTransferPolicyEvaluator
{
    public static PeerTransferEligibilityDecision EvaluateGrantRequest(
        bool peerCacheEnabled,
        bool killSwitchActive,
        bool deploymentsPaused,
        bool isMeteredConnection,
        bool receiverActive,
        bool packageApprovedAndSigned,
        Guid receiverDeviceId,
        string receiverSiteId,
        string receiverSecurityZone,
        CacheHostDto? candidateSourceHost,
        bool sourceDeviceActive,
        bool sourceProtectedModeActive,
        bool sourceHeartbeatFresh,
        CacheAdvertisementDto? advertisement,
        Guid requestedPackageId,
        string expectedSha256,
        DateTimeOffset nowUtc)
    {
        if (!peerCacheEnabled)
        {
            return new PeerTransferEligibilityDecision(false, "peer_cache_disabled", "Optional peer package cache is disabled; use central HTTPS.");
        }

        if (killSwitchActive)
        {
            return new PeerTransferEligibilityDecision(false, "peer_cache_kill_switch_active", "Peer package cache kill switch is active; use central HTTPS.");
        }

        if (deploymentsPaused)
        {
            return new PeerTransferEligibilityDecision(false, "deployments_paused", "Deployments are paused under emergency stop.");
        }

        if (isMeteredConnection)
        {
            return new PeerTransferEligibilityDecision(false, "metered_connection_disallowed", "Peer transfer is disallowed on metered connections; use central HTTPS.");
        }

        if (!receiverActive)
        {
            return new PeerTransferEligibilityDecision(false, "receiver_not_active", "Receiver workstation is not active.");
        }

        if (!packageApprovedAndSigned)
        {
            return new PeerTransferEligibilityDecision(false, "package_not_approved", "Requested package does not belong to an approved signed release.");
        }

        if (!PeerCacheNetworkValidator.TryValidateSecurityZone(receiverSecurityZone, out var normalizedReceiverZone, out var zoneReason))
        {
            return new PeerTransferEligibilityDecision(false, zoneReason, "Receiver security zone is invalid or forbidden for peer caching.");
        }

        if (candidateSourceHost is null || advertisement is null)
        {
            return new PeerTransferEligibilityDecision(false, "no_eligible_peer_source", "No eligible peer cache source advertises this verified digest; use central HTTPS.");
        }

        if (candidateSourceHost.DeviceId == receiverDeviceId)
        {
            return new PeerTransferEligibilityDecision(false, "self_transfer_disallowed", "Workstation cannot request a peer transfer from itself.");
        }

        if (!sourceDeviceActive || !string.Equals(candidateSourceHost.Status, "Active", StringComparison.OrdinalIgnoreCase))
        {
            return new PeerTransferEligibilityDecision(false, "source_not_active", "Candidate cache host is withdrawn or inactive.");
        }

        if (candidateSourceHost.IsQuarantined)
        {
            return new PeerTransferEligibilityDecision(false, "source_quarantined", "Candidate cache host is quarantined due to prior integrity failures.");
        }

        if (!string.Equals(candidateSourceHost.SiteId, receiverSiteId, StringComparison.OrdinalIgnoreCase))
        {
            return new PeerTransferEligibilityDecision(false, "cross_site_disallowed", "Peer cache transfers cannot cross site boundaries.");
        }

        if (!string.Equals(candidateSourceHost.SecurityZone, normalizedReceiverZone, StringComparison.OrdinalIgnoreCase))
        {
            return new PeerTransferEligibilityDecision(false, "security_zone_mismatch", "Peer cache transfers require identical approved security zones.");
        }

        if (sourceProtectedModeActive || !sourceHeartbeatFresh)
        {
            return new PeerTransferEligibilityDecision(false, "source_busy_or_stale", "Candidate cache host is protecting an active forensic workload or has a stale heartbeat.");
        }

        if (!advertisement.IsActive || advertisement.ExpiresAtUtc <= nowUtc)
        {
            return new PeerTransferEligibilityDecision(false, "advertisement_expired", "Cache advertisement is inactive or expired.");
        }

        if (advertisement.PackageId != requestedPackageId ||
            !string.Equals(advertisement.PackageSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new PeerTransferEligibilityDecision(false, "advertisement_digest_mismatch", "Cache advertisement does not match requested package digest.");
        }

        return new PeerTransferEligibilityDecision(true, "peer_grant_eligible", "Peer cache transfer is authorized; receiver must still verify whole-file SHA-256 and signed manifest.");
    }

    public static PeerTransferEligibilityDecision VerifyGrantForServing(
        PackageTransferGrantDto? grant,
        string? trustedPublicKeyPem,
        Guid localSourceDeviceId,
        Guid authenticatedReceiverDeviceId,
        string requestedSha256,
        long requestedEndByteInclusive,
        bool localProtectedModeActive,
        bool isNonceAlreadyUsed,
        DateTimeOffset nowUtc)
    {
        if (localProtectedModeActive)
        {
            return new PeerTransferEligibilityDecision(false, "protected_workload_active", "Local forensic workload protection is active; peer serving deferred.");
        }

        if (grant is null)
        {
            return new PeerTransferEligibilityDecision(false, "grant_or_key_missing", "Transfer grant signature is missing or invalid.");
        }

        if (!TransferGrantCrypto.Verify(grant, trustedPublicKeyPem, out var sigReason))
        {
            return new PeerTransferEligibilityDecision(false, sigReason, "Transfer grant signature is missing or invalid.");
        }

        if (grant.SourceDeviceId != localSourceDeviceId)
        {
            return new PeerTransferEligibilityDecision(false, "grant_wrong_source", "Transfer grant is not issued for this cache host.");
        }

        if (grant.ReceiverDeviceId != authenticatedReceiverDeviceId)
        {
            return new PeerTransferEligibilityDecision(false, "grant_wrong_receiver", "Transfer grant receiver does not match authenticated mTLS peer.");
        }

        if (grant.ExpiresAtUtc <= nowUtc)
        {
            return new PeerTransferEligibilityDecision(false, "grant_expired", "Transfer grant has expired.");
        }

        if (isNonceAlreadyUsed)
        {
            return new PeerTransferEligibilityDecision(false, "grant_nonce_replayed", "Transfer grant nonce has already been consumed.");
        }

        if (!PeerCacheNetworkValidator.IsValidSha256Hex(requestedSha256) ||
            !string.Equals(grant.PackageSha256, requestedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new PeerTransferEligibilityDecision(false, "grant_digest_mismatch", "Requested digest does not match transfer grant.");
        }

        if (requestedEndByteInclusive >= grant.MaxBytes)
        {
            return new PeerTransferEligibilityDecision(false, "grant_byte_limit_exceeded", "Requested byte range exceeds grant MaxBytes.");
        }

        return new PeerTransferEligibilityDecision(true, "grant_serving_authorized", "Transfer grant authorized for immutable digest byte stream.");
    }
}
