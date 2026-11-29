using System.Security.Cryptography;
using Hive.Contracts;
using Hive.Domain.Resilience;
using Microsoft.Extensions.Options;

namespace Hive.Server.Services;

public sealed class PeerCacheOptions
{
    public const string SectionName = "PeerCache";

    /// <summary>
    /// Optional E12 peer-assisted package cache is strictly opt-in and disabled by default (ADR20).
    /// </summary>
    public bool Enabled { get; set; } = false;

    public int GrantTtlMinutes { get; set; } = 10;

    public int MaxAdvertisementTtlMinutes { get; set; } = 1440;

    public int MaxReconnectPerMinuteFleet { get; set; } = 120;

    public int MaxReconnectPerMinutePerDevice { get; set; } = 6;

    public string? PrivateKeyPem { get; set; }

    public string? PublicKeyPem { get; set; }
}

public sealed record PeerCacheControlSnapshot(
    bool KillSwitchActive,
    string? KillSwitchReason,
    DateTimeOffset? KillSwitchUpdatedUtc,
    string? UpdatedBySid);

/// <summary>
/// Thread-safe singleton tracking E12 peer cache kill switch state (V40).
/// </summary>
public sealed class PeerCacheControlState
{
    private readonly object _syncRoot = new();
    private bool _killSwitchActive;
    private string? _killSwitchReason;
    private DateTimeOffset? _killSwitchUpdatedUtc;
    private string? _updatedBySid;

    public bool KillSwitchActive
    {
        get
        {
            lock (_syncRoot)
            {
                return _killSwitchActive;
            }
        }
    }

    public PeerCacheControlSnapshot Update(bool enableKillSwitch, string? reason, string actorSid, DateTimeOffset utcNow)
    {
        lock (_syncRoot)
        {
            _killSwitchActive = enableKillSwitch;
            if (enableKillSwitch)
            {
                _killSwitchReason = string.IsNullOrWhiteSpace(reason) ? "Peer cache kill switch activated." : reason.Trim();
                _killSwitchUpdatedUtc = utcNow;
                _updatedBySid = actorSid;
            }
            else
            {
                _killSwitchReason = string.IsNullOrWhiteSpace(reason) ? "Peer cache kill switch cleared." : reason.Trim();
                _killSwitchUpdatedUtc = utcNow;
                _updatedBySid = actorSid;
            }

            return new PeerCacheControlSnapshot(_killSwitchActive, _killSwitchReason, _killSwitchUpdatedUtc, _updatedBySid);
        }
    }

    public PeerCacheControlSnapshot GetSnapshot()
    {
        lock (_syncRoot)
        {
            return new PeerCacheControlSnapshot(_killSwitchActive, _killSwitchReason, _killSwitchUpdatedUtc, _updatedBySid);
        }
    }
}

/// <summary>
/// Signs short-lived, receiver/source/digest/zone-bound E12 package transfer grants using ECDSA P-256 + SHA-256.
/// </summary>
public sealed class TransferGrantSigningService
{
    private readonly string _privateKeyPem;
    private readonly PeerCacheOptions _options;

    public TransferGrantSigningService(IOptions<PeerCacheOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;

        if (!string.IsNullOrWhiteSpace(_options.PrivateKeyPem))
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(_options.PrivateKeyPem);
            _privateKeyPem = _options.PrivateKeyPem.Trim();
            PublicKeyPem = (!string.IsNullOrWhiteSpace(_options.PublicKeyPem)
                ? _options.PublicKeyPem
                : ecdsa.ExportSubjectPublicKeyInfoPem()).Trim();
            KeyId = TransferGrantCrypto.ComputeKeyId(PublicKeyPem);
        }
        else
        {
            var (privatePem, publicPem, keyId) = TransferGrantCrypto.CreateSigningKeyPair();
            _privateKeyPem = privatePem;
            PublicKeyPem = publicPem.Trim();
            KeyId = keyId;
        }

        GrantTtlMinutes = Math.Clamp(_options.GrantTtlMinutes, 1, 60);
        MaxAdvertisementTtlMinutes = Math.Clamp(_options.MaxAdvertisementTtlMinutes, 5, 10080);
    }

    public bool IsEnabled => _options.Enabled;

    public string KeyId { get; }

    public string PublicKeyPem { get; }

    public int GrantTtlMinutes { get; }

    public int MaxAdvertisementTtlMinutes { get; }

    public PackageTransferGrantDto SignGrant(
        Guid sourceDeviceId,
        string sourceEndpointUri,
        string sourceCertificateThumbprint,
        Guid receiverDeviceId,
        string siteId,
        string securityZone,
        Guid packageId,
        string packageSha256,
        long maxBytes,
        long policyRevision,
        DateTimeOffset issuedAtUtc)
    {
        var unsigned = new PackageTransferGrantDto(
            GrantId: Guid.NewGuid(),
            SourceDeviceId: sourceDeviceId,
            SourceEndpointUri: sourceEndpointUri,
            SourceCertificateThumbprint: sourceCertificateThumbprint,
            ReceiverDeviceId: receiverDeviceId,
            SiteId: siteId,
            SecurityZone: securityZone,
            PackageId: packageId,
            PackageSha256: packageSha256,
            MaxBytes: maxBytes,
            Nonce: Guid.NewGuid().ToString("N"),
            PolicyRevision: policyRevision,
            IssuedAtUtc: issuedAtUtc,
            ExpiresAtUtc: issuedAtUtc.AddMinutes(GrantTtlMinutes),
            SignatureBase64: string.Empty,
            KeyId: KeyId);

        return TransferGrantCrypto.Sign(unsigned, _privateKeyPem, PublicKeyPem);
    }
}
