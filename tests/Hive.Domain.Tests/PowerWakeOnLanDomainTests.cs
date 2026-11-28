using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.Identity;
using Hive.Domain.Power;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class PowerWakeOnLanDomainTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static Device CreateDevice(
        Guid? deviceId = null,
        string siteId = "site-a",
        string hostname = "LAB-PC-01",
        EnrollmentState enrollmentState = EnrollmentState.Active,
        DateTimeOffset? lastSeenUtc = null,
        bool protectedModeActive = false,
        string? protectedModeReason = null) =>
        new(
            DeviceId: deviceId ?? Guid.NewGuid(),
            SiteId: siteId,
            Hostname: hostname,
            AssetNumber: "AST-1001",
            AssignedUserSid: "S-1-5-21-500",
            CertificateThumbprint: "AABBCCDD",
            EnrollmentState: enrollmentState,
            EnrolledAtUtc: BaseUtc.AddDays(-10),
            LastSeenUtc: lastSeenUtc,
            BootId: Guid.NewGuid(),
            AgentVersion: "1.0.0",
            PolicyRevision: 1,
            RowVersion: 1,
            ProtectedModeActive: protectedModeActive,
            ProtectedModeReason: protectedModeReason);

    private static WakeCapabilityDto CreateWakeCapability(
        Guid deviceId,
        string siteId = "site-a",
        string mac = "AA:BB:CC:DD:EE:01",
        string subnetCidr = "10.20.30.0/24",
        string broadcastAddress = "10.20.30.255",
        bool isWiredEthernet = true,
        bool isApproved = true,
        bool isApprovedRelay = true,
        string? relayZoneTag = "lab-lan") =>
        new(
            DeviceId: deviceId,
            SiteId: siteId,
            InterfaceName: "Ethernet",
            MacAddress: mac,
            SubnetCidr: subnetCidr,
            BroadcastAddress: broadcastAddress,
            SleepCapability: "Supported",
            HibernateCapability: "Supported",
            ShutdownCapability: "Supported",
            IsWiredEthernet: isWiredEthernet,
            IsApproved: isApproved,
            IsApprovedRelay: isApprovedRelay,
            RelayZoneTag: relayZoneTag,
            ApprovedBySid: isApproved ? "S-1-5-21-100" : null,
            UpdatedAtUtc: BaseUtc);

    private static WakeRelayPermitDto CreateUnsignedPermit(
        Guid relayDeviceId,
        Guid targetDeviceId,
        string targetMac = "AA:BB:CC:DD:EE:02",
        string subnetCidr = "10.20.30.0/24",
        string broadcastAddress = "10.20.30.255",
        int udpPort = 9,
        DateTimeOffset? expiresAtUtc = null) =>
        new(
            PermitId: Guid.NewGuid(),
            WakeRequestId: Guid.NewGuid(),
            RelayDeviceId: relayDeviceId,
            TargetDeviceId: targetDeviceId,
            TargetMacAddress: targetMac,
            ApprovedSubnetCidr: subnetCidr,
            ApprovedBroadcastAddress: broadcastAddress,
            UdpPort: udpPort,
            IssuedAtUtc: BaseUtc,
            ExpiresAtUtc: expiresAtUtc ?? BaseUtc.AddMinutes(5),
            SignatureBase64: string.Empty,
            KeyId: string.Empty);

    private static WakeRequestDto CreateWakeRequestDto(
        Guid targetDeviceId,
        string state,
        DateTimeOffset? sentAtUtc = null,
        DateTimeOffset? confirmedAtUtc = null) =>
        new(
            WakeRequestId: Guid.NewGuid(),
            TargetDeviceId: targetDeviceId,
            TargetHostname: "LAB-PC-01",
            SiteId: "site-a",
            State: state,
            Reason: "Morning imaging prep",
            RequestedBySid: "S-1-5-21-100",
            AssignedRelayDeviceId: Guid.NewGuid(),
            CreatedAtUtc: BaseUtc.AddMinutes(-5),
            ScheduledForUtc: null,
            ExpiresAtUtc: BaseUtc.AddMinutes(10),
            SentAtUtc: sentAtUtc,
            ConfirmedAtUtc: confirmedAtUtc,
            FollowUpRdpRequested: true,
            LastMessage: null);

    private static ActorIdentity CreateUser(
        HiveRole[] roles,
        string[]? allowedSites = null,
        bool allSitesAccess = false) =>
        new(
            UserSid: "S-1-5-21-1001",
            DisplayName: "Operator",
            Roles: new HashSet<HiveRole>(roles),
            AllowedSiteIds: new HashSet<string>(allowedSites ?? [], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: allSitesAccess,
            IsDevice: false,
            DeviceId: null);

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", "AA:BB:CC:DD:EE:FF", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF })]
    [InlineData("AA-BB-CC-DD-EE-FF", "AA:BB:CC:DD:EE:FF", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF })]
    [InlineData("aabb.ccdd.eeff", "AA:BB:CC:DD:EE:FF", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF })]
    [InlineData(" 02:11:22:33:44:55 ", "02:11:22:33:44:55", new byte[] { 0x02, 0x11, 0x22, 0x33, 0x44, 0x55 })]
    public void TryNormalizeMacAddress_ValidFormats_NormalizesToColonUppercase(
        string raw,
        string expectedNormalized,
        byte[] expectedBytes)
    {
        var ok = WakeNetworkValidator.TryNormalizeMacAddress(raw, out var normalized, out var macBytes);

        Assert.True(ok);
        Assert.Equal(expectedNormalized, normalized);
        Assert.Equal(expectedBytes, macBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("00:00:00:00:00:00")]
    [InlineData("00-00-00-00-00-00")]
    [InlineData("FF:FF:FF:FF:FF:FF")]
    [InlineData("ffff.ffff.ffff")]
    [InlineData("01:00:5E:00:00:01")]
    [InlineData("33:33:00:00:00:01")]
    [InlineData("03-11-22-33-44-55")]
    [InlineData("AA:BB:CC:DD:EE")]
    [InlineData("AA:BB:CC:DD:EE:FF:00")]
    [InlineData("GG:BB:CC:DD:EE:FF")]
    public void TryNormalizeMacAddress_ZeroBroadcastMulticastOrMalformed_Rejected(string? raw)
    {
        var ok = WakeNetworkValidator.TryNormalizeMacAddress(raw, out var normalized, out var macBytes);

        Assert.False(ok);
        Assert.Equal(string.Empty, normalized);
        Assert.Empty(macBytes);
    }

    [Theory]
    [InlineData("10.20.0.0/16", "10.20.255.255")]
    [InlineData("172.16.4.0/24", "172.16.4.255")]
    [InlineData("172.31.128.0/17", "172.31.255.255")]
    [InlineData("192.168.10.0/24", "192.168.10.255")]
    [InlineData("192.168.10.8/30", "192.168.10.11")]
    public void TryValidatePrivateSubnetAndBroadcast_Rfc1918ExactDirectedBroadcast_Valid(
        string subnetCidr,
        string broadcastAddress)
    {
        var ok = WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(subnetCidr, broadcastAddress, out var reasonCode);

        Assert.True(ok);
        Assert.Equal("subnet_valid", reasonCode);
    }

    [Theory]
    [InlineData("8.8.8.0/24", "8.8.8.255", "non_private_subnet_disallowed")]
    [InlineData("172.32.0.0/24", "172.32.0.255", "non_private_subnet_disallowed")]
    [InlineData("192.169.1.0/24", "192.169.1.255", "non_private_subnet_disallowed")]
    [InlineData("192.168.1.0/24", "255.255.255.255", "global_broadcast_disallowed")]
    [InlineData("192.168.1.0/24", "192.168.1.254", "broadcast_subnet_mismatch")]
    [InlineData("192.168.1.0/24", "192.168.2.255", "broadcast_subnet_mismatch")]
    [InlineData("192.168.1.5/24", "192.168.1.255", "subnet_not_network_aligned")]
    [InlineData("10.0.0.0/15", "10.1.255.255", "subnet_cidr_invalid")]
    [InlineData("192.168.1.0/31", "192.168.1.1", "subnet_cidr_invalid")]
    [InlineData("192.168.1.0/24", "not-an-ip", "broadcast_ip_invalid")]
    [InlineData("", "192.168.1.255", "subnet_or_broadcast_missing")]
    [InlineData("192.168.1.0/24", "", "subnet_or_broadcast_missing")]
    public void TryValidatePrivateSubnetAndBroadcast_DisallowedOrMismatched_Rejected(
        string subnetCidr,
        string broadcastAddress,
        string expectedReasonCode)
    {
        var ok = WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(subnetCidr, broadcastAddress, out var reasonCode);

        Assert.False(ok);
        Assert.Equal(expectedReasonCode, reasonCode);
    }

    [Fact]
    public void BuildMagicPacket_ValidUnicastMac_ProducesExact102ByteMagicPacket()
    {
        byte[] mac = [0x00, 0x1A, 0x2B, 0x3C, 0x4D, 0x5E];

        var packet = WakeNetworkValidator.BuildMagicPacket(mac);

        Assert.Equal(102, packet.Length);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(0xFF, packet[i]);
        }

        for (var rep = 0; rep < 16; rep++)
        {
            var offset = 6 + (rep * 6);
            Assert.Equal(mac, packet[offset..(offset + 6)]);
        }
    }

    [Fact]
    public void BuildMagicPacket_InvalidMacBytes_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => WakeNetworkValidator.BuildMagicPacket(null!));
        Assert.Throws<ArgumentException>(() => WakeNetworkValidator.BuildMagicPacket([0x00, 0x1A, 0x2B]));
        Assert.Throws<ArgumentException>(() => WakeNetworkValidator.BuildMagicPacket([0x00, 0x00, 0x00, 0x00, 0x00, 0x00]));
        Assert.Throws<ArgumentException>(() => WakeNetworkValidator.BuildMagicPacket([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]));
        Assert.Throws<ArgumentException>(() => WakeNetworkValidator.BuildMagicPacket([0x01, 0x1A, 0x2B, 0x3C, 0x4D, 0x5E]));
    }

    [Fact]
    public void IsRelayEligibleForTarget_ActiveOnlineWiredNonEvidenceSameSiteAndSubnet_ReturnsEligible()
    {
        var relayId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var relayDevice = CreateDevice(relayId, "site-a", "RELAY-01", EnrollmentState.Active, BaseUtc.AddSeconds(-15));
        var targetDevice = CreateDevice(targetId, "site-a", "TARGET-01", EnrollmentState.Active, BaseUtc.AddHours(-2));
        var relayCap = CreateWakeCapability(relayId, "site-a", "AA:BB:CC:DD:EE:01");
        var targetCap = CreateWakeCapability(targetId, "site-a", "AA:BB:CC:DD:EE:02", isApprovedRelay: false);

        var eligible = WakeNetworkValidator.IsRelayEligibleForTarget(
            relayCap,
            relayDevice,
            targetCap,
            targetDevice,
            BaseUtc,
            out var reasonCode);

        Assert.True(eligible);
        Assert.Equal("relay_eligible", reasonCode);
    }

    [Fact]
    public void IsRelayEligibleForTarget_RejectsSelfOfflineWirelessEvidenceCrossSubnetSiteAndUnapproved()
    {
        var relayId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var onlineTime = BaseUtc.AddSeconds(-10);

        var activeRelay = CreateDevice(relayId, "site-a", "RELAY-01", EnrollmentState.Active, onlineTime);
        var targetDevice = CreateDevice(targetId, "site-a", "TARGET-01", EnrollmentState.Active, BaseUtc.AddHours(-1));
        var validRelayCap = CreateWakeCapability(relayId, "site-a", "AA:BB:CC:DD:EE:01");
        var validTargetCap = CreateWakeCapability(targetId, "site-a", "AA:BB:CC:DD:EE:02", isApprovedRelay: false);

        // Self relay
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap, activeRelay, validRelayCap, activeRelay, BaseUtc, out var selfReason));
        Assert.Equal("relay_cannot_wake_self", selfReason);

        // Site mismatch
        var otherSiteRelay = activeRelay with { SiteId = "site-b" };
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { SiteId = "site-b" }, otherSiteRelay, validTargetCap, targetDevice, BaseUtc, out var siteReason));
        Assert.Equal("relay_site_mismatch", siteReason);

        // Non-active enrollment
        var revokedRelay = activeRelay with { EnrollmentState = EnrollmentState.Revoked };
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap, revokedRelay, validTargetCap, targetDevice, BaseUtc, out var activeReason));
        Assert.Equal("relay_not_active", activeReason);

        // Offline / stale relay
        var offlineRelay = activeRelay with { LastSeenUtc = BaseUtc.AddMinutes(-5) };
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap, offlineRelay, validTargetCap, targetDevice, BaseUtc, out var offlineReason));
        Assert.Equal("relay_not_online", offlineReason);

        var staleRelay = activeRelay with { LastSeenUtc = BaseUtc.AddSeconds(-60) };
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap, staleRelay, validTargetCap, targetDevice, BaseUtc, out var staleReason));
        Assert.Equal("relay_not_online", staleReason);

        // Unapproved relay or target
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { IsApproved = false }, activeRelay, validTargetCap, targetDevice, BaseUtc, out var unapprovedRelayReason));
        Assert.Equal("capability_not_approved", unapprovedRelayReason);

        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { IsApprovedRelay = false }, activeRelay, validTargetCap, targetDevice, BaseUtc, out var notRelayApprovedReason));
        Assert.Equal("capability_not_approved", notRelayApprovedReason);

        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap, activeRelay, validTargetCap with { IsApproved = false }, targetDevice, BaseUtc, out var unapprovedTargetReason));
        Assert.Equal("capability_not_approved", unapprovedTargetReason);

        // Wireless relay
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { IsWiredEthernet = false }, activeRelay, validTargetCap, targetDevice, BaseUtc, out var wirelessReason));
        Assert.Equal("relay_must_be_wired_ethernet", wirelessReason);

        // Evidence-zone relay
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { RelayZoneTag = "Evidence-VLAN" }, activeRelay, validTargetCap, targetDevice, BaseUtc, out var evidenceReason));
        Assert.Equal("evidence_network_relay_forbidden", evidenceReason);

        // Cross-subnet / broadcast mismatch
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { SubnetCidr = "10.20.31.0/24", BroadcastAddress = "10.20.31.255" },
            activeRelay,
            validTargetCap,
            targetDevice,
            BaseUtc,
            out var crossSubnetReason));
        Assert.Equal("relay_broadcast_domain_mismatch", crossSubnetReason);

        // Invalid relay subnet (public IPv4)
        Assert.False(WakeNetworkValidator.IsRelayEligibleForTarget(
            validRelayCap with { SubnetCidr = "8.8.8.0/24", BroadcastAddress = "8.8.8.255" },
            activeRelay,
            validTargetCap with { SubnetCidr = "8.8.8.0/24", BroadcastAddress = "8.8.8.255" },
            targetDevice,
            BaseUtc,
            out var invalidSubnetReason));
        Assert.Equal("relay_subnet_invalid", invalidSubnetReason);
    }

    [Theory]
    [InlineData(WakeRequestState.Requested, WakeRequestState.Queued)]
    [InlineData(WakeRequestState.Requested, WakeRequestState.Cancelled)]
    [InlineData(WakeRequestState.Requested, WakeRequestState.Failed)]
    [InlineData(WakeRequestState.Queued, WakeRequestState.Sent)]
    [InlineData(WakeRequestState.Queued, WakeRequestState.AwaitingHeartbeat)]
    [InlineData(WakeRequestState.Queued, WakeRequestState.Cancelled)]
    [InlineData(WakeRequestState.Queued, WakeRequestState.Timeout)]
    [InlineData(WakeRequestState.Queued, WakeRequestState.Failed)]
    [InlineData(WakeRequestState.Sent, WakeRequestState.AwaitingHeartbeat)]
    [InlineData(WakeRequestState.Sent, WakeRequestState.Confirmed)]
    [InlineData(WakeRequestState.Sent, WakeRequestState.Timeout)]
    [InlineData(WakeRequestState.Sent, WakeRequestState.Failed)]
    [InlineData(WakeRequestState.AwaitingHeartbeat, WakeRequestState.Confirmed)]
    [InlineData(WakeRequestState.AwaitingHeartbeat, WakeRequestState.Timeout)]
    [InlineData(WakeRequestState.AwaitingHeartbeat, WakeRequestState.Failed)]
    public void WakeRequestStateMachine_LegalTransitions_Succeed(WakeRequestState from, WakeRequestState to)
    {
        Assert.True(WakeRequestStateMachine.CanTransition(from, to));
        Assert.Equal(to, WakeRequestStateMachine.Transition(from, to));
    }

    [Fact]
    public void WakeRequestStateMachine_SentDoesNotEqualConfirmed_AndSkipsAreRejected()
    {
        Assert.NotEqual(WakeRequestState.Sent, WakeRequestState.Confirmed);
        Assert.False(WakeRequestStateMachine.CanTransition(WakeRequestState.Requested, WakeRequestState.Sent));
        Assert.False(WakeRequestStateMachine.CanTransition(WakeRequestState.Requested, WakeRequestState.Confirmed));
        Assert.False(WakeRequestStateMachine.CanTransition(WakeRequestState.Queued, WakeRequestState.Confirmed));
        Assert.False(WakeRequestStateMachine.CanTransition(WakeRequestState.Sent, WakeRequestState.Cancelled));
        Assert.Throws<InvalidOperationException>(() =>
            WakeRequestStateMachine.Transition(WakeRequestState.Queued, WakeRequestState.Confirmed));
    }

    [Theory]
    [InlineData(WakeRequestState.Confirmed)]
    [InlineData(WakeRequestState.Timeout)]
    [InlineData(WakeRequestState.Failed)]
    [InlineData(WakeRequestState.Cancelled)]
    public void WakeRequestStateMachine_TerminalStates_RejectAllTransitions(WakeRequestState terminalState)
    {
        foreach (var target in Enum.GetValues<WakeRequestState>())
        {
            Assert.False(WakeRequestStateMachine.CanTransition(terminalState, target));
            Assert.Throws<InvalidOperationException>(() => WakeRequestStateMachine.Transition(terminalState, target));
        }
    }

    [Fact]
    public void WakePermitCrypto_SignAndVerify_ValidPermitAccepted()
    {
        var (privatePem, publicPem, keyId) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var unsigned = CreateUnsignedPermit(relayId, targetId);

        var signed = WakePermitCrypto.Sign(unsigned, privatePem, publicPem);

        Assert.Equal(keyId, signed.KeyId);
        Assert.False(string.IsNullOrWhiteSpace(signed.SignatureBase64));

        var ok = WakePermitCrypto.Verify(signed, publicPem, relayId, BaseUtc.AddMinutes(1), out var reasonCode);

        Assert.True(ok);
        Assert.Equal("permit_valid", reasonCode);
    }

    [Fact]
    public void WakePermitCrypto_TamperedFieldsOrInvalidConditions_Rejected()
    {
        var (privatePem, publicPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var (_, otherPublicPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var signed = WakePermitCrypto.Sign(CreateUnsignedPermit(relayId, targetId), privatePem, publicPem);

        // Tampered MAC
        Assert.False(WakePermitCrypto.Verify(
            signed with { TargetMacAddress = "AA:BB:CC:DD:EE:99" },
            publicPem,
            relayId,
            BaseUtc.AddMinutes(1),
            out var macTamperReason));
        Assert.Equal("permit_invalid_signature", macTamperReason);

        // Tampered subnet (with matching tampered broadcast or mismatched)
        Assert.False(WakePermitCrypto.Verify(
            signed with { ApprovedSubnetCidr = "10.20.31.0/24", ApprovedBroadcastAddress = "10.20.31.255" },
            publicPem,
            relayId,
            BaseUtc.AddMinutes(1),
            out var subnetTamperReason));
        Assert.Equal("permit_invalid_signature", subnetTamperReason);

        // Tampered expiry
        Assert.False(WakePermitCrypto.Verify(
            signed with { ExpiresAtUtc = BaseUtc.AddHours(1) },
            publicPem,
            relayId,
            BaseUtc.AddMinutes(1),
            out var expiryTamperReason));
        Assert.Equal("permit_invalid_signature", expiryTamperReason);

        // Expired permit
        Assert.False(WakePermitCrypto.Verify(
            signed,
            publicPem,
            relayId,
            signed.ExpiresAtUtc,
            out var expiredReason));
        Assert.Equal("permit_expired", expiredReason);

        // Wrong relay ID
        Assert.False(WakePermitCrypto.Verify(
            signed,
            publicPem,
            Guid.NewGuid(),
            BaseUtc.AddMinutes(1),
            out var wrongRelayReason));
        Assert.Equal("permit_wrong_relay", wrongRelayReason);

        // Invalid port
        var badPortSigned = WakePermitCrypto.Sign(
            CreateUnsignedPermit(relayId, targetId, udpPort: 0),
            privatePem,
            publicPem);
        Assert.False(WakePermitCrypto.Verify(
            badPortSigned,
            publicPem,
            relayId,
            BaseUtc.AddMinutes(1),
            out var zeroPortReason));
        Assert.Equal("permit_port_invalid", zeroPortReason);

        var overPortSigned = WakePermitCrypto.Sign(
            CreateUnsignedPermit(relayId, targetId, udpPort: 65536),
            privatePem,
            publicPem);
        Assert.False(WakePermitCrypto.Verify(
            overPortSigned,
            publicPem,
            relayId,
            BaseUtc.AddMinutes(1),
            out var overPortReason));
        Assert.Equal("permit_port_invalid", overPortReason);

        // Wrong trusted public key
        Assert.False(WakePermitCrypto.Verify(
            signed,
            otherPublicPem,
            relayId,
            BaseUtc.AddMinutes(1),
            out var keyMismatchReason));
        Assert.Equal("permit_key_id_mismatch", keyMismatchReason);

        // Missing permit or key
        Assert.False(WakePermitCrypto.Verify(null, publicPem, relayId, BaseUtc, out var missingPermitReason));
        Assert.Equal("permit_or_key_missing", missingPermitReason);
        Assert.False(WakePermitCrypto.Verify(signed, " ", relayId, BaseUtc, out var missingKeyReason));
        Assert.Equal("permit_or_key_missing", missingKeyReason);
    }

    [Theory]
    [InlineData(nameof(WakeRequestState.Requested))]
    [InlineData(nameof(WakeRequestState.Queued))]
    [InlineData(nameof(WakeRequestState.Sent))]
    [InlineData(nameof(WakeRequestState.AwaitingHeartbeat))]
    [InlineData(nameof(WakeRequestState.Timeout))]
    [InlineData(nameof(WakeRequestState.Failed))]
    [InlineData(nameof(WakeRequestState.Cancelled))]
    public void WakeAndRdpCoordinator_NonConfirmedStates_RejectedWithWakeNotConfirmed(string state)
    {
        var deviceId = Guid.NewGuid();
        var device = CreateDevice(deviceId, lastSeenUtc: BaseUtc);
        var wake = CreateWakeRequestDto(deviceId, state, sentAtUtc: BaseUtc.AddSeconds(-30));

        var result = WakeAndRdpCoordinator.EvaluatePostWakeRdp(wake, device, [], BaseUtc);

        Assert.False(result.Allowed);
        Assert.Equal("wake_not_confirmed_by_heartbeat", result.ReasonCode);
    }

    [Fact]
    public void WakeAndRdpCoordinator_ConfirmedWithoutTimestampOrStaleHeartbeat_Rejected()
    {
        var deviceId = Guid.NewGuid();
        var confirmedAt = BaseUtc.AddSeconds(-15);

        // Confirmed state missing ConfirmedAtUtc
        var missingTimestampWake = CreateWakeRequestDto(deviceId, nameof(WakeRequestState.Confirmed), confirmedAtUtc: null);
        var onlineDevice = CreateDevice(deviceId, lastSeenUtc: BaseUtc);
        var missingTimestampResult = WakeAndRdpCoordinator.EvaluatePostWakeRdp(missingTimestampWake, onlineDevice, [], BaseUtc);
        Assert.False(missingTimestampResult.Allowed);
        Assert.Equal("wake_not_confirmed_by_heartbeat", missingTimestampResult.ReasonCode);

        // Stale heartbeat older than wake confirmation
        var confirmedWake = CreateWakeRequestDto(deviceId, nameof(WakeRequestState.Confirmed), confirmedAtUtc: confirmedAt);
        var staleDevice = CreateDevice(deviceId, lastSeenUtc: confirmedAt.AddSeconds(-5));
        var staleResult = WakeAndRdpCoordinator.EvaluatePostWakeRdp(confirmedWake, staleDevice, [], BaseUtc);
        Assert.False(staleResult.Allowed);
        Assert.Equal("heartbeat_not_fresher_than_wake", staleResult.ReasonCode);

        // Null LastSeenUtc
        var neverSeenDevice = CreateDevice(deviceId, lastSeenUtc: null);
        var neverSeenResult = WakeAndRdpCoordinator.EvaluatePostWakeRdp(confirmedWake, neverSeenDevice, [], BaseUtc);
        Assert.False(neverSeenResult.Allowed);
        Assert.Equal("heartbeat_not_fresher_than_wake", neverSeenResult.ReasonCode);
    }

    [Fact]
    public void WakeAndRdpCoordinator_ProtectedModeActive_DeniedByRdpPolicy()
    {
        var deviceId = Guid.NewGuid();
        var confirmedAt = BaseUtc.AddSeconds(-20);
        var confirmedWake = CreateWakeRequestDto(deviceId, nameof(WakeRequestState.Confirmed), confirmedAtUtc: confirmedAt);
        var protectedDevice = CreateDevice(
            deviceId,
            lastSeenUtc: BaseUtc.AddSeconds(-5),
            protectedModeActive: true,
            protectedModeReason: "Forensic imaging in progress");

        var result = WakeAndRdpCoordinator.EvaluatePostWakeRdp(confirmedWake, protectedDevice, [], BaseUtc);

        Assert.False(result.Allowed);
        Assert.Equal("rdp_policy_denied", result.ReasonCode);
        Assert.Contains("Protected Work Mode", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WakeAndRdpCoordinator_ConfirmedFreshHeartbeatAndPassingPolicy_Allowed()
    {
        var deviceId = Guid.NewGuid();
        var confirmedAt = BaseUtc.AddSeconds(-20);
        var confirmedWake = CreateWakeRequestDto(deviceId, nameof(WakeRequestState.Confirmed), confirmedAtUtc: confirmedAt);
        var readyDevice = CreateDevice(deviceId, lastSeenUtc: BaseUtc.AddSeconds(-5), protectedModeActive: false);

        var result = WakeAndRdpCoordinator.EvaluatePostWakeRdp(confirmedWake, readyDevice, [], BaseUtc);

        Assert.True(result.Allowed);
        Assert.Equal("post_wake_rdp_allowed", result.ReasonCode);
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true, true)]
    [InlineData(HiveRole.Supervisor, true, false)]
    [InlineData(HiveRole.RemoteAccess, true, false)]
    [InlineData(HiveRole.Examiner, false, false)]
    [InlineData(HiveRole.SoftwareAdmin, false, false)]
    [InlineData(HiveRole.SoftwareApprover, false, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false, false)]
    [InlineData(HiveRole.Auditor, false, false)]
    public void ScopeAuthorizationService_WakePermissions_EnforceRolesAndSiteScope(
        HiveRole role,
        bool expectedCanRequestWake,
        bool expectedCanApproveWake)
    {
        var siteScopedActor = CreateUser([role], allowedSites: ["site-a"], allSitesAccess: false);

        Assert.Equal(expectedCanRequestWake, ScopeAuthorizationService.CanRequestWake(siteScopedActor, "site-a"));
        Assert.Equal(expectedCanApproveWake, ScopeAuthorizationService.CanApproveWakeCapability(siteScopedActor, "site-a"));

        // Different site is always denied when AllSitesAccess is false
        Assert.False(ScopeAuthorizationService.CanRequestWake(siteScopedActor, "site-b"));
        Assert.False(ScopeAuthorizationService.CanApproveWakeCapability(siteScopedActor, "site-b"));

        // Blank site is always denied even with AllSitesAccess
        var allSitesActor = CreateUser([role], allSitesAccess: true);
        Assert.Equal(expectedCanRequestWake, ScopeAuthorizationService.CanRequestWake(allSitesActor, "site-z"));
        Assert.Equal(expectedCanApproveWake, ScopeAuthorizationService.CanApproveWakeCapability(allSitesActor, "site-z"));
        Assert.False(ScopeAuthorizationService.CanRequestWake(allSitesActor, " "));
        Assert.False(ScopeAuthorizationService.CanApproveWakeCapability(allSitesActor, ""));
    }

    [Fact]
    public void ScopeAuthorizationService_DeviceActor_CannotRequestWakeOrApproveCapability()
    {
        var deviceActor = new ActorIdentity(
            UserSid: "device",
            DisplayName: "LAB-PC-01",
            Roles: new HashSet<HiveRole>(Enum.GetValues<HiveRole>()),
            AllowedSiteIds: new HashSet<string>(["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: true,
            IsDevice: true,
            DeviceId: Guid.NewGuid());

        Assert.False(ScopeAuthorizationService.CanRequestWake(deviceActor, "site-a"));
        Assert.False(ScopeAuthorizationService.CanApproveWakeCapability(deviceActor, "site-a"));
    }
}
