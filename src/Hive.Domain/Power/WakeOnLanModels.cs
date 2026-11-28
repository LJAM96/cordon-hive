using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.RemoteAccess;

namespace Hive.Domain.Power;

public enum WakeRequestState
{
    Requested,
    Queued,
    Sent,
    AwaitingHeartbeat,
    Confirmed,
    Timeout,
    Failed,
    Cancelled
}

/// <summary>
/// Enforces legal Wake-on-LAN request transitions; packet transmission never implies power-on confirmation.
/// </summary>
public static class WakeRequestStateMachine
{
    private static readonly IReadOnlyDictionary<WakeRequestState, WakeRequestState[]> AllowedTransitions =
        new Dictionary<WakeRequestState, WakeRequestState[]>
        {
            [WakeRequestState.Requested] = [WakeRequestState.Queued, WakeRequestState.Cancelled, WakeRequestState.Failed],
            [WakeRequestState.Queued] = [WakeRequestState.Sent, WakeRequestState.AwaitingHeartbeat, WakeRequestState.Cancelled, WakeRequestState.Timeout, WakeRequestState.Failed],
            [WakeRequestState.Sent] = [WakeRequestState.AwaitingHeartbeat, WakeRequestState.Confirmed, WakeRequestState.Timeout, WakeRequestState.Failed],
            [WakeRequestState.AwaitingHeartbeat] = [WakeRequestState.Confirmed, WakeRequestState.Timeout, WakeRequestState.Failed],
            [WakeRequestState.Confirmed] = [],
            [WakeRequestState.Timeout] = [],
            [WakeRequestState.Failed] = [],
            [WakeRequestState.Cancelled] = []
        };

    public static bool CanTransition(WakeRequestState from, WakeRequestState to) =>
        AllowedTransitions.TryGetValue(from, out var next) && next.Contains(to);

    public static WakeRequestState Transition(WakeRequestState from, WakeRequestState to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Illegal wake request transition from {from} to {to}.");
        }

        return to;
    }
}

/// <summary>
/// Validates MAC addresses, RFC1918 private LAN subnets, directed broadcasts, relay eligibility,
/// and 102-byte magic packet structure (FR18, V29).
/// </summary>
public static class WakeNetworkValidator
{
    public const int MagicPacketLengthBytes = 102;

    public static bool TryNormalizeMacAddress(string? raw, out string normalizedMac, out byte[] macBytes)
    {
        normalizedMac = string.Empty;
        macBytes = [];

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = new string(raw.Trim().Where(static c => c is not ':' and not '-' and not '.').ToArray());
        if (cleaned.Length != 12)
        {
            return false;
        }

        var parsed = new byte[6];
        for (var i = 0; i < 6; i++)
        {
            if (!byte.TryParse(cleaned.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed[i]))
            {
                return false;
            }
        }

        if (parsed.All(static b => b == 0x00) || parsed.All(static b => b == 0xFF))
        {
            return false;
        }

        // Reject multicast MAC addresses (least-significant bit of first octet == 1).
        if ((parsed[0] & 0x01) != 0)
        {
            return false;
        }

        macBytes = parsed;
        normalizedMac = string.Join(':', parsed.Select(static b => b.ToString("X2", CultureInfo.InvariantCulture)));
        return true;
    }

    public static bool TryValidatePrivateSubnetAndBroadcast(
        string? subnetCidr,
        string? broadcastAddress,
        out string reasonCode)
    {
        if (string.IsNullOrWhiteSpace(subnetCidr) || string.IsNullOrWhiteSpace(broadcastAddress))
        {
            reasonCode = "subnet_or_broadcast_missing";
            return false;
        }

        var parts = subnetCidr.Trim().Split('/', StringSplitOptions.None);
        if (parts.Length != 2 ||
            !IPAddress.TryParse(parts[0], out var networkIp) ||
            networkIp.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefixLength) ||
            prefixLength is < 16 or > 30)
        {
            reasonCode = "subnet_cidr_invalid";
            return false;
        }

        if (!IPAddress.TryParse(broadcastAddress.Trim(), out var bcastIp) ||
            bcastIp.AddressFamily != AddressFamily.InterNetwork)
        {
            reasonCode = "broadcast_ip_invalid";
            return false;
        }

        if (bcastIp.Equals(IPAddress.Broadcast))
        {
            reasonCode = "global_broadcast_disallowed";
            return false;
        }

        var netBytes = networkIp.GetAddressBytes();
        if (!IsRfc1918PrivateIpv4(netBytes))
        {
            reasonCode = "non_private_subnet_disallowed";
            return false;
        }

        var mask = ~0u << (32 - prefixLength);
        var rawNet = BinaryPrimitives.ReadUInt32BigEndian(netBytes);
        var maskedNet = rawNet & mask;
        if (rawNet != maskedNet)
        {
            reasonCode = "subnet_not_network_aligned";
            return false;
        }

        var expectedBroadcast = maskedNet | (~mask);
        var providedBroadcast = BinaryPrimitives.ReadUInt32BigEndian(bcastIp.GetAddressBytes());
        if (providedBroadcast != expectedBroadcast)
        {
            reasonCode = "broadcast_subnet_mismatch";
            return false;
        }

        reasonCode = "subnet_valid";
        return true;
    }

    public static byte[] BuildMagicPacket(byte[] macBytes)
    {
        ArgumentNullException.ThrowIfNull(macBytes);
        if (macBytes.Length != 6)
        {
            throw new ArgumentException("MAC address must be exactly 6 bytes.", nameof(macBytes));
        }

        if (macBytes.All(static b => b == 0x00) ||
            macBytes.All(static b => b == 0xFF) ||
            (macBytes[0] & 0x01) != 0)
        {
            throw new ArgumentException("MAC address must be a valid unicast address.", nameof(macBytes));
        }

        var packet = new byte[MagicPacketLengthBytes];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (var i = 0; i < 16; i++)
        {
            Buffer.BlockCopy(macBytes, 0, packet, 6 + (i * 6), 6);
        }

        return packet;
    }

    public static bool IsRelayEligibleForTarget(
        WakeCapabilityDto relayCap,
        Device relayDevice,
        WakeCapabilityDto targetCap,
        Device targetDevice,
        DateTimeOffset utcNow,
        out string reasonCode)
    {
        ArgumentNullException.ThrowIfNull(relayCap);
        ArgumentNullException.ThrowIfNull(relayDevice);
        ArgumentNullException.ThrowIfNull(targetCap);
        ArgumentNullException.ThrowIfNull(targetDevice);

        if (relayDevice.DeviceId == targetDevice.DeviceId)
        {
            reasonCode = "relay_cannot_wake_self";
            return false;
        }

        if (!string.Equals(relayDevice.SiteId, targetDevice.SiteId, StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "relay_site_mismatch";
            return false;
        }

        if (relayDevice.EnrollmentState != EnrollmentState.Active)
        {
            reasonCode = "relay_not_active";
            return false;
        }

        if (DeviceConnectivityEvaluator.Evaluate(relayDevice.LastSeenUtc, utcNow) != ConnectivityState.Online)
        {
            reasonCode = "relay_not_online";
            return false;
        }

        if (!relayCap.IsApproved || !relayCap.IsApprovedRelay || !targetCap.IsApproved)
        {
            reasonCode = "capability_not_approved";
            return false;
        }

        if (!relayCap.IsWiredEthernet)
        {
            reasonCode = "relay_must_be_wired_ethernet";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(relayCap.RelayZoneTag) &&
            relayCap.RelayZoneTag.Contains("evidence", StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "evidence_network_relay_forbidden";
            return false;
        }

        if (!TryValidatePrivateSubnetAndBroadcast(relayCap.SubnetCidr, relayCap.BroadcastAddress, out _))
        {
            reasonCode = "relay_subnet_invalid";
            return false;
        }

        if (!string.Equals(relayCap.SubnetCidr.Trim(), targetCap.SubnetCidr.Trim(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(relayCap.BroadcastAddress.Trim(), targetCap.BroadcastAddress.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "relay_broadcast_domain_mismatch";
            return false;
        }

        reasonCode = "relay_eligible";
        return true;
    }

    private static bool IsRfc1918PrivateIpv4(byte[] bytes) =>
        bytes[0] == 10 ||
        (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
        (bytes[0] == 192 && bytes[1] == 168);
}

/// <summary>
/// Signs and verifies short-lived one-target WoL relay permits using ECDSA P-256 + SHA-256.
/// </summary>
public static class WakePermitCrypto
{
    private static readonly JsonSerializerOptions CanonicalOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record CanonicalPermitPayload(
        Guid PermitId,
        Guid WakeRequestId,
        Guid RelayDeviceId,
        Guid TargetDeviceId,
        string TargetMacAddress,
        string ApprovedSubnetCidr,
        string ApprovedBroadcastAddress,
        int UdpPort,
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

    public static string Canonicalize(WakeRelayPermitDto permit)
    {
        ArgumentNullException.ThrowIfNull(permit);
        var payload = new CanonicalPermitPayload(
            permit.PermitId,
            permit.WakeRequestId,
            permit.RelayDeviceId,
            permit.TargetDeviceId,
            permit.TargetMacAddress,
            permit.ApprovedSubnetCidr,
            permit.ApprovedBroadcastAddress,
            permit.UdpPort,
            permit.IssuedAtUtc,
            permit.ExpiresAtUtc,
            permit.KeyId);
        return JsonSerializer.Serialize(payload, CanonicalOptions);
    }

    public static WakeRelayPermitDto Sign(
        WakeRelayPermitDto unsignedPermit,
        string privateKeyPem,
        string publicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(unsignedPermit);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPem);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);

        var keyId = ComputeKeyId(publicKeyPem);
        var withKey = unsignedPermit with { KeyId = keyId };
        var canonical = Canonicalize(withKey);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256);
        return withKey with { SignatureBase64 = Convert.ToBase64String(signature) };
    }

    public static bool Verify(
        WakeRelayPermitDto? permit,
        string? trustedPublicKeyPem,
        Guid expectedRelayDeviceId,
        DateTimeOffset utcNow,
        out string reasonCode)
    {
        if (permit is null || string.IsNullOrWhiteSpace(trustedPublicKeyPem))
        {
            reasonCode = "permit_or_key_missing";
            return false;
        }

        if (permit.RelayDeviceId != expectedRelayDeviceId)
        {
            reasonCode = "permit_wrong_relay";
            return false;
        }

        if (permit.ExpiresAtUtc <= utcNow)
        {
            reasonCode = "permit_expired";
            return false;
        }

        if (permit.UdpPort is < 1 or > 65535)
        {
            reasonCode = "permit_port_invalid";
            return false;
        }

        if (!WakeNetworkValidator.TryNormalizeMacAddress(permit.TargetMacAddress, out _, out _))
        {
            reasonCode = "permit_mac_invalid";
            return false;
        }

        if (!WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(
                permit.ApprovedSubnetCidr,
                permit.ApprovedBroadcastAddress,
                out var netReason))
        {
            reasonCode = netReason;
            return false;
        }

        var expectedKeyId = ComputeKeyId(trustedPublicKeyPem);
        if (!string.Equals(permit.KeyId, expectedKeyId, StringComparison.OrdinalIgnoreCase))
        {
            reasonCode = "permit_key_id_mismatch";
            return false;
        }

        try
        {
            var sigBytes = Convert.FromBase64String(permit.SignatureBase64);
            var canonical = Canonicalize(permit);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(trustedPublicKeyPem);
            var ok = ecdsa.VerifyData(Encoding.UTF8.GetBytes(canonical), sigBytes, HashAlgorithmName.SHA256);
            reasonCode = ok ? "permit_valid" : "permit_invalid_signature";
            return ok;
        }
        catch (Exception)
        {
            reasonCode = "permit_invalid_signature";
            return false;
        }
    }
}

public sealed record PostWakeRdpCheckResult(
    bool Allowed,
    string ReasonCode,
    string Message);

/// <summary>
/// Ensures Wake-and-RDP never auto-launches before an authenticated heartbeat confirms wake
/// and all existing P6 RDP/protection checks pass.
/// </summary>
public static class WakeAndRdpCoordinator
{
    public static PostWakeRdpCheckResult EvaluatePostWakeRdp(
        WakeRequestDto wake,
        Device targetDevice,
        IReadOnlyList<DeviceSession> sessions,
        DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(wake);
        ArgumentNullException.ThrowIfNull(targetDevice);
        ArgumentNullException.ThrowIfNull(sessions);

        if (!string.Equals(wake.State, nameof(WakeRequestState.Confirmed), StringComparison.OrdinalIgnoreCase) ||
            !wake.ConfirmedAtUtc.HasValue)
        {
            return new PostWakeRdpCheckResult(
                false,
                "wake_not_confirmed_by_heartbeat",
                $"Wake request '{wake.WakeRequestId:D}' is in state '{wake.State}'; RDP requires confirmed heartbeat first.");
        }

        if (!targetDevice.LastSeenUtc.HasValue || targetDevice.LastSeenUtc.Value < wake.ConfirmedAtUtc.Value)
        {
            return new PostWakeRdpCheckResult(
                false,
                "heartbeat_not_fresher_than_wake",
                "Target workstation heartbeat is older than wake confirmation.");
        }

        var rdpPolicy = RdpPolicyEvaluator.Evaluate(targetDevice, sessions, utcNow);
        if (!rdpPolicy.Allowed)
        {
            return new PostWakeRdpCheckResult(
                false,
                "rdp_policy_denied",
                rdpPolicy.BlockedReason ?? "Workstation is blocked by RDP protection policy.");
        }

        return new PostWakeRdpCheckResult(
            true,
            "post_wake_rdp_allowed",
            "Authenticated heartbeat confirmed target wake and RDP policy checks passed.");
    }
}
