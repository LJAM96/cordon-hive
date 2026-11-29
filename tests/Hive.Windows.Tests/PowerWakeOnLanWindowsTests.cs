using Hive.Contracts;
using Hive.Domain.Power;
using Hive.Windows.Power;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class PowerWakeOnLanWindowsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public PowerWakeOnLanWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CordonHiveWakeOnLanTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "agent-wol-test.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_WhenDisabled_FailsWithWakeRelayDisabledAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, now);

        var result = await executor.ExecuteAsync(
            relayEnabled: false,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("wake_relay_disabled", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_TamperedPermit_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var signed = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, now);
        var tampered = signed with { TargetMacAddress = "AA:BB:CC:DD:EE:02" };

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: tampered,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("permit_invalid_signature", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_ExpiredPermit_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var issuedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            issuedAt,
            expiresAtUtc: issuedAt.AddMinutes(5));

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: DateTimeOffset.UtcNow);

        Assert.False(result.Sent);
        Assert.Equal("permit_expired", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_WrongRelayPermit_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var permitRelayId = Guid.NewGuid();
        var localRelayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(permitRelayId, privateKeyPem, publicKeyPem, now);

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: localRelayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("permit_wrong_relay", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_UnallowedLocalSubnet_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, now, subnetCidr: "192.168.50.0/24", broadcastIp: "192.168.50.255");

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["10.10.20.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("relay_subnet_not_locally_allowed", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_AndTransport_RejectGlobalBroadcast255()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            subnetCidr: "192.168.50.0/24",
            broadcastIp: "255.255.255.255");

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("global_broadcast_disallowed", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);

        var windowsTransport = new WindowsUdpBroadcastTransport();
        var validPacket = WakeNetworkValidator.BuildMagicPacket([0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x01]);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            windowsTransport.SendAsync(validPacket, "255.255.255.255", 9));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            windowsTransport.SendAsync(validPacket, "8.8.8.255", 9));
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_MulticastMac_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            macAddress: "01:00:5E:00:00:01");

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("permit_mac_invalid", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task FR18_WakeOnLanRelayExecutor_ValidPermit_SendsExact102ByteMagicPacketToDirectedBroadcastAndPort()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            macAddress: "00-11-22-33-44-55",
            subnetCidr: "10.20.30.0/24",
            broadcastIp: "10.20.30.255",
            udpPort: 9);

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: [" 10.20.30.0/24 "],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.True(result.Sent);
        Assert.Equal("magic_packet_sent", result.ReasonCode);
        Assert.Equal(102, result.BytesSent);

        var sent = Assert.Single(transport.SentPackets);
        Assert.Equal("10.20.30.255", sent.BroadcastIpAddress);
        Assert.Equal(9, sent.UdpPort);
        AssertMagicPacketBytes(sent.Packet, [0x00, 0x11, 0x22, 0x33, 0x44, 0x55]);
    }

    private static WakeRelayPermitDto CreateSignedPermit(
        Guid relayDeviceId,
        string privateKeyPem,
        string publicKeyPem,
        DateTimeOffset issuedAtUtc,
        DateTimeOffset? expiresAtUtc = null,
        string macAddress = "AA:BB:CC:DD:EE:01",
        string subnetCidr = "192.168.50.0/24",
        string broadcastIp = "192.168.50.255",
        int udpPort = 9)
    {
        var unsigned = new WakeRelayPermitDto(
            PermitId: Guid.NewGuid(),
            WakeRequestId: Guid.NewGuid(),
            RelayDeviceId: relayDeviceId,
            TargetDeviceId: Guid.NewGuid(),
            TargetMacAddress: macAddress,
            ApprovedSubnetCidr: subnetCidr,
            ApprovedBroadcastAddress: broadcastIp,
            UdpPort: udpPort,
            IssuedAtUtc: issuedAtUtc,
            ExpiresAtUtc: expiresAtUtc ?? issuedAtUtc.AddMinutes(5),
            SignatureBase64: string.Empty,
            KeyId: string.Empty);

        return WakePermitCrypto.Sign(unsigned, privateKeyPem, publicKeyPem);
    }

    private static void AssertMagicPacketBytes(byte[] packet, byte[] expectedMac)
    {
        Assert.Equal(102, packet.Length);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(0xFF, packet[i]);
        }

        for (var rep = 0; rep < 16; rep++)
        {
            var offset = 6 + (rep * 6);
            for (var b = 0; b < 6; b++)
            {
                Assert.Equal(expectedMac[b], packet[offset + b]);
            }
        }
    }

    private sealed class FakeUdpBroadcastTransport : IUdpBroadcastTransport
    {
        public List<(byte[] Packet, string BroadcastIpAddress, int UdpPort)> SentPackets { get; } = [];

        public Task SendAsync(byte[] packet, string broadcastIpAddress, int udpPort, CancellationToken cancellationToken = default)
        {
            SentPackets.Add(([.. packet], broadcastIpAddress, udpPort));
            return Task.CompletedTask;
        }
    }
}
