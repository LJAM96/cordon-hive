using System.Security.Cryptography;
using Hive.Contracts;
using Hive.Domain.Power;
using Microsoft.Extensions.Options;

namespace Hive.Server.Services;

public sealed class WakePermitSigningOptions
{
    public const string SectionName = "WakePermitSigning";

    public string? PrivateKeyPem { get; set; }

    public string? PublicKeyPem { get; set; }

    public int UdpPort { get; set; } = 9;

    public int PermitTtlMinutes { get; set; } = 5;
}

/// <summary>
/// Signs short-lived, single-target Wake-on-LAN relay permits with an ECDSA P-256 + SHA-256 keypair.
/// </summary>
public sealed class WakePermitSigningService
{
    private readonly string _privateKeyPem;

    public WakePermitSigningService(IOptions<WakePermitSigningOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Value;

        if (!string.IsNullOrWhiteSpace(opts.PrivateKeyPem))
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(opts.PrivateKeyPem);
            _privateKeyPem = opts.PrivateKeyPem.Trim();
            PublicKeyPem = (!string.IsNullOrWhiteSpace(opts.PublicKeyPem)
                ? opts.PublicKeyPem
                : ecdsa.ExportSubjectPublicKeyInfoPem()).Trim();
            KeyId = WakePermitCrypto.ComputeKeyId(PublicKeyPem);
        }
        else
        {
            var (privatePem, publicPem, keyId) = WakePermitCrypto.CreateSigningKeyPair();
            _privateKeyPem = privatePem;
            PublicKeyPem = publicPem.Trim();
            KeyId = keyId;
        }

        UdpPort = opts.UdpPort is >= 1 and <= 65535 ? opts.UdpPort : 9;
        PermitTtlMinutes = Math.Clamp(opts.PermitTtlMinutes, 1, 60);
    }

    public string KeyId { get; }

    public string PublicKeyPem { get; }

    public int UdpPort { get; }

    public int PermitTtlMinutes { get; }

    public WakeRelayPermitDto SignPermit(
        Guid wakeRequestId,
        Guid relayDeviceId,
        Guid targetDeviceId,
        string targetMacAddress,
        string approvedSubnetCidr,
        string approvedBroadcastAddress,
        DateTimeOffset issuedAtUtc,
        DateTimeOffset requestExpiresAtUtc)
    {
        var maxPermitExpiry = issuedAtUtc.AddMinutes(PermitTtlMinutes);
        var expiresAtUtc = requestExpiresAtUtc < maxPermitExpiry ? requestExpiresAtUtc : maxPermitExpiry;

        var unsignedPermit = new WakeRelayPermitDto(
            PermitId: Guid.NewGuid(),
            WakeRequestId: wakeRequestId,
            RelayDeviceId: relayDeviceId,
            TargetDeviceId: targetDeviceId,
            TargetMacAddress: targetMacAddress,
            ApprovedSubnetCidr: approvedSubnetCidr,
            ApprovedBroadcastAddress: approvedBroadcastAddress,
            UdpPort: UdpPort,
            IssuedAtUtc: issuedAtUtc,
            ExpiresAtUtc: expiresAtUtc,
            SignatureBase64: string.Empty,
            KeyId: KeyId);

        return WakePermitCrypto.Sign(unsignedPermit, _privateKeyPem, PublicKeyPem);
    }

    public WakeRelayPermitDto SignPermit(WakeRelayPermitDto unsignedPermit)
    {
        ArgumentNullException.ThrowIfNull(unsignedPermit);
        return WakePermitCrypto.Sign(unsignedPermit, _privateKeyPem, PublicKeyPem);
    }
}
