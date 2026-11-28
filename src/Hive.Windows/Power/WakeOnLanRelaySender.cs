using System.Net;
using System.Net.Sockets;
using Hive.Contracts;
using Hive.Domain.Power;

namespace Hive.Windows.Power;

public interface IUdpBroadcastTransport
{
    Task SendAsync(byte[] packet, string broadcastIpAddress, int udpPort, CancellationToken cancellationToken = default);
}

/// <summary>
/// Sends 102-byte Wake-on-LAN magic packets over UDP to an RFC1918 private directed broadcast IPv4 address.
/// Never sends to global broadcast (255.255.255.255) or non-private IPv4 addresses.
/// </summary>
public sealed class WindowsUdpBroadcastTransport : IUdpBroadcastTransport
{
    public async Task SendAsync(
        byte[] packet,
        string broadcastIpAddress,
        int udpPort,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.Length != WakeNetworkValidator.MagicPacketLengthBytes)
        {
            throw new ArgumentException(
                $"Wake-on-LAN magic packet must be exactly {WakeNetworkValidator.MagicPacketLengthBytes} bytes.",
                nameof(packet));
        }

        if (udpPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(udpPort), udpPort, "UDP port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(broadcastIpAddress) ||
            !IPAddress.TryParse(broadcastIpAddress.Trim(), out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("Broadcast address must be a valid IPv4 address.", nameof(broadcastIpAddress));
        }

        if (ip.Equals(IPAddress.Broadcast))
        {
            throw new ArgumentException(
                "Global broadcast address 255.255.255.255 is forbidden; use a directed private subnet broadcast.",
                nameof(broadcastIpAddress));
        }

        var bytes = ip.GetAddressBytes();
        var isPrivateIpv4 =
            bytes[0] == 10 ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168);

        if (!isPrivateIpv4)
        {
            throw new ArgumentException(
                "Broadcast address must be an RFC1918 private IPv4 directed broadcast address.",
                nameof(broadcastIpAddress));
        }

        using var client = new UdpClient();
        client.EnableBroadcast = true;
        await client.SendAsync(packet, new IPEndPoint(ip, udpPort), cancellationToken).ConfigureAwait(false);
    }
}

public sealed record WakeRelayExecutionResult(
    bool Sent,
    string ReasonCode,
    string Message,
    int BytesSent);

/// <summary>
/// Verifies signed one-target Wake-on-LAN relay permits, enforces local subnet allowlists and
/// network safety rules, builds the 102-byte magic packet, and transmits it once via <see cref="IUdpBroadcastTransport"/>.
/// </summary>
public sealed class WakeOnLanRelayExecutor
{
    private readonly IUdpBroadcastTransport _transport;

    public WakeOnLanRelayExecutor(IUdpBroadcastTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public async Task<WakeRelayExecutionResult> ExecuteAsync(
        bool relayEnabled,
        IReadOnlyCollection<string> allowedSubnets,
        Guid localRelayDeviceId,
        WakeRelayPermitDto permit,
        string signingPublicKeyPem,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        if (!relayEnabled)
        {
            return new WakeRelayExecutionResult(
                Sent: false,
                ReasonCode: "wake_relay_disabled",
                Message: "Wake relay is disabled on this agent.",
                BytesSent: 0);
        }

        if (!WakePermitCrypto.Verify(permit, signingPublicKeyPem, localRelayDeviceId, utcNow, out var sigReason))
        {
            return new WakeRelayExecutionResult(
                Sent: false,
                ReasonCode: sigReason,
                Message: $"Wake permit verification failed ({sigReason}).",
                BytesSent: 0);
        }

        if (allowedSubnets is null ||
            !allowedSubnets.Any(s =>
                !string.IsNullOrWhiteSpace(s) &&
                string.Equals(s.Trim(), permit.ApprovedSubnetCidr.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return new WakeRelayExecutionResult(
                Sent: false,
                ReasonCode: "relay_subnet_not_locally_allowed",
                Message: $"Approved subnet '{permit.ApprovedSubnetCidr}' is not in AllowedWakeRelaySubnets.",
                BytesSent: 0);
        }

        if (!WakeNetworkValidator.TryNormalizeMacAddress(permit.TargetMacAddress, out _, out var macBytes))
        {
            return new WakeRelayExecutionResult(
                Sent: false,
                ReasonCode: "permit_mac_invalid",
                Message: "Target MAC address in permit is invalid or non-unicast.",
                BytesSent: 0);
        }

        if (!WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(
                permit.ApprovedSubnetCidr,
                permit.ApprovedBroadcastAddress,
                out var netReason))
        {
            return new WakeRelayExecutionResult(
                Sent: false,
                ReasonCode: netReason,
                Message: $"Subnet or broadcast validation failed ({netReason}).",
                BytesSent: 0);
        }

        var packet = WakeNetworkValidator.BuildMagicPacket(macBytes);
        var broadcastIp = permit.ApprovedBroadcastAddress.Trim();

        try
        {
            await _transport.SendAsync(packet, broadcastIp, permit.UdpPort, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new WakeRelayExecutionResult(
                Sent: false,
                ReasonCode: "udp_send_failed",
                Message: $"UDP magic packet send failed: {ex.Message}",
                BytesSent: 0);
        }

        return new WakeRelayExecutionResult(
            Sent: true,
            ReasonCode: "magic_packet_sent",
            Message: $"Sent {packet.Length}-byte magic packet to {broadcastIp}:{permit.UdpPort}.",
            BytesSent: packet.Length);
    }
}
