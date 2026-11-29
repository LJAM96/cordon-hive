using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hive.Contracts;
using Hive.Domain.Enrollment;
using Hive.Domain.Power;
using Hive.Domain.Resilience;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Freezes canonical payload formats and public cryptographic verification vectors (no private keys checked in) (R0 / V43).
/// </summary>
public sealed class AgentSigningVectorTests
{
    private static readonly DateTimeOffset FixedUtc = ProtocolFixture.FixedUtc;

    private sealed record CanonicalChallengeCase(
        string TokenHash,
        string Hostname,
        string Thumbprint,
        string ExpectedCanonicalChallenge);

    private sealed record EnrollmentPopVector(
        string Algorithm,
        string TokenHash,
        string Hostname,
        string Thumbprint,
        string CertificateDerBase64,
        DateTimeOffset VerifyAtUtc,
        string CanonicalChallenge,
        string SignatureBase64);

    private sealed record WakePermitVector(
        string Algorithm,
        string SignatureEncoding,
        string PublicKeyPem,
        string KeyId,
        string CanonicalJson,
        string CanonicalUtf8Hex,
        WakeRelayPermitDto SignedPermit);

    private sealed record TransferGrantVector(
        string Algorithm,
        string SignatureEncoding,
        string PublicKeyPem,
        string KeyId,
        string CanonicalJson,
        string CanonicalUtf8Hex,
        PackageTransferGrantDto SignedGrant);

    private static bool IsUpdatingFixtures =>
        string.Equals(Environment.GetEnvironmentVariable("HIVE_UPDATE_FIXTURES"), "1", StringComparison.Ordinal);

    [Fact]
    public void EnrollmentProofOfPossession_CanonicalChallengeVectorsMatch()
    {
        var cases = new[]
        {
            new CanonicalChallengeCase(
                TokenHash: "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789",
                Hostname: "SYNTH-LAB-01",
                Thumbprint: "0123456789abcdef0123456789abcdef01234567",
                ExpectedCanonicalChallenge: EnrollmentProofOfPossession.BuildCanonicalChallenge(
                    "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789",
                    "SYNTH-LAB-01",
                    "0123456789abcdef0123456789abcdef01234567")),
            new CanonicalChallengeCase(
                TokenHash: "  AAbbCCdd00112233  ",
                Hostname: "  SYNTH-LAB-02  ",
                Thumbprint: "  ffeeddccbbaa99887766554433221100  ",
                ExpectedCanonicalChallenge: EnrollmentProofOfPossession.BuildCanonicalChallenge(
                    "  AAbbCCdd00112233  ",
                    "  SYNTH-LAB-02  ",
                    "  ffeeddccbbaa99887766554433221100  "))
        };

        ProtocolFixture.AssertMatches("signing/enrollment-pop-canonical.json", ProtocolFixture.SerializePretty(cases));

        var reloaded = ProtocolFixture.Deserialize<CanonicalChallengeCase[]>(
            ProtocolFixture.ReadFixtureText("signing/enrollment-pop-canonical.json"));

        foreach (var item in reloaded)
        {
            Assert.Equal(
                item.ExpectedCanonicalChallenge,
                EnrollmentProofOfPossession.BuildCanonicalChallenge(item.TokenHash, item.Hostname, item.Thumbprint));
        }
    }

    [Fact]
    public void EnrollmentProofOfPossession_RsaVector_VerifiesAndFailsOnTamper()
    {
        const string relativePath = "signing/enrollment-pop-rsa.json";
        if (IsUpdatingFixtures)
        {
            var generated = CreateRsaVector();
            ProtocolFixture.AssertMatches(relativePath, ProtocolFixture.SerializePretty(generated));
        }

        var vector = ProtocolFixture.Deserialize<EnrollmentPopVector>(ProtocolFixture.ReadFixtureText(relativePath));
        VerifyEnrollmentVectorAndTamper(vector);
    }

    [Fact]
    public void EnrollmentProofOfPossession_EcdsaP256Vector_VerifiesAndFailsOnTamper()
    {
        const string relativePath = "signing/enrollment-pop-ecdsa.json";
        if (IsUpdatingFixtures)
        {
            var generated = CreateEcdsaVector();
            ProtocolFixture.AssertMatches(relativePath, ProtocolFixture.SerializePretty(generated));
        }

        var vector = ProtocolFixture.Deserialize<EnrollmentPopVector>(ProtocolFixture.ReadFixtureText(relativePath));
        VerifyEnrollmentVectorAndTamper(vector);
    }

    [Fact]
    public void WakePermitCrypto_Vector_VerifiesAndFailsOnFieldTamperAndExpiry()
    {
        const string relativePath = "signing/wake-permit-vector.json";
        if (IsUpdatingFixtures)
        {
            var generated = CreateWakePermitVector();
            ProtocolFixture.AssertMatches(relativePath, ProtocolFixture.SerializePretty(generated));
        }

        var vector = ProtocolFixture.Deserialize<WakePermitVector>(ProtocolFixture.ReadFixtureText(relativePath));
        Assert.Equal("ECDSA-P256-SHA256", vector.Algorithm);
        Assert.Equal("IEEE-P1363 r||s (64 bytes, base64)", vector.SignatureEncoding);
        Assert.Equal(vector.KeyId, WakePermitCrypto.ComputeKeyId(vector.PublicKeyPem));
        Assert.Equal(vector.CanonicalJson, WakePermitCrypto.Canonicalize(vector.SignedPermit));
        Assert.Equal(
            vector.CanonicalUtf8Hex,
            Convert.ToHexString(Encoding.UTF8.GetBytes(vector.CanonicalJson)).ToLowerInvariant());

        var sigBytes = Convert.FromBase64String(vector.SignedPermit.SignatureBase64);
        Assert.Equal(64, sigBytes.Length);

        var permit = vector.SignedPermit;
        Assert.True(WakePermitCrypto.Verify(permit, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var validReason));
        Assert.Equal("permit_valid", validReason);

        // Expiry check (ExpiresAtUtc <= utcNow)
        Assert.False(WakePermitCrypto.Verify(permit, vector.PublicKeyPem, permit.RelayDeviceId, permit.ExpiresAtUtc, out var expiredReason));
        Assert.Equal("permit_expired", expiredReason);

        // Tamper each signed field
        Assert.False(WakePermitCrypto.Verify(permit with { PermitId = Guid.Parse("ffffffff-1111-1111-1111-111111111111") }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r1));
        Assert.Equal("permit_invalid_signature", r1);

        Assert.False(WakePermitCrypto.Verify(permit with { WakeRequestId = Guid.Parse("ffffffff-2222-2222-2222-222222222222") }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r2));
        Assert.Equal("permit_invalid_signature", r2);

        Assert.False(WakePermitCrypto.Verify(permit with { RelayDeviceId = Guid.Parse("ffffffff-3333-3333-3333-333333333333") }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r3));
        Assert.Equal("permit_wrong_relay", r3);

        Assert.False(WakePermitCrypto.Verify(permit with { TargetDeviceId = Guid.Parse("ffffffff-4444-4444-4444-444444444444") }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r4));
        Assert.Equal("permit_invalid_signature", r4);

        Assert.False(WakePermitCrypto.Verify(permit with { TargetMacAddress = "02:00:00:00:00:99" }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r5));
        Assert.Equal("permit_invalid_signature", r5);

        Assert.False(WakePermitCrypto.Verify(permit with { ApprovedSubnetCidr = "10.21.0.0/24", ApprovedBroadcastAddress = "10.21.0.255" }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r6));
        Assert.Equal("permit_invalid_signature", r6);

        Assert.False(WakePermitCrypto.Verify(permit with { UdpPort = 7 }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r7));
        Assert.Equal("permit_invalid_signature", r7);

        Assert.False(WakePermitCrypto.Verify(permit with { IssuedAtUtc = permit.IssuedAtUtc.AddSeconds(1) }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r8));
        Assert.Equal("permit_invalid_signature", r8);

        Assert.False(WakePermitCrypto.Verify(permit with { ExpiresAtUtc = permit.ExpiresAtUtc.AddSeconds(1) }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r9));
        Assert.Equal("permit_invalid_signature", r9);

        Assert.False(WakePermitCrypto.Verify(permit with { KeyId = "0000000000000000" }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r10));
        Assert.Equal("permit_key_id_mismatch", r10);

        Assert.False(WakePermitCrypto.Verify(permit with { SignatureBase64 = FlipFirstSignatureByte(permit.SignatureBase64) }, vector.PublicKeyPem, permit.RelayDeviceId, FixedUtc.AddMinutes(1), out var r11));
        Assert.Equal("permit_invalid_signature", r11);
    }

    [Fact]
    public void TransferGrantCrypto_Vector_VerifiesAndFailsOnFieldTamper()
    {
        const string relativePath = "signing/transfer-grant-vector.json";
        if (IsUpdatingFixtures)
        {
            var generated = CreateTransferGrantVector();
            ProtocolFixture.AssertMatches(relativePath, ProtocolFixture.SerializePretty(generated));
        }

        var vector = ProtocolFixture.Deserialize<TransferGrantVector>(ProtocolFixture.ReadFixtureText(relativePath));
        Assert.Equal("ECDSA-P256-SHA256", vector.Algorithm);
        Assert.Equal("IEEE-P1363 r||s (64 bytes, base64)", vector.SignatureEncoding);
        Assert.Equal(vector.KeyId, TransferGrantCrypto.ComputeKeyId(vector.PublicKeyPem));
        Assert.Equal(vector.CanonicalJson, TransferGrantCrypto.Canonicalize(vector.SignedGrant));
        Assert.Equal(
            vector.CanonicalUtf8Hex,
            Convert.ToHexString(Encoding.UTF8.GetBytes(vector.CanonicalJson)).ToLowerInvariant());

        var sigBytes = Convert.FromBase64String(vector.SignedGrant.SignatureBase64);
        Assert.Equal(64, sigBytes.Length);

        var grant = vector.SignedGrant;
        Assert.True(TransferGrantCrypto.Verify(grant, vector.PublicKeyPem, out var validReason));
        Assert.Equal("grant_signature_valid", validReason);

        Assert.False(TransferGrantCrypto.Verify(grant with { GrantId = Guid.Parse("ffffffff-1111-1111-1111-111111111111") }, vector.PublicKeyPem, out var g1));
        Assert.Equal("grant_signature_invalid", g1);

        Assert.False(TransferGrantCrypto.Verify(grant with { SourceDeviceId = Guid.Parse("ffffffff-2222-2222-2222-222222222222") }, vector.PublicKeyPem, out var g2));
        Assert.Equal("grant_signature_invalid", g2);

        Assert.False(TransferGrantCrypto.Verify(grant with { SourceEndpointUri = "https://peer2.synth.local:8443" }, vector.PublicKeyPem, out var g3));
        Assert.Equal("grant_signature_invalid", g3);

        Assert.False(TransferGrantCrypto.Verify(grant with { SourceCertificateThumbprint = "0000000000000000000000000000000000000000" }, vector.PublicKeyPem, out var g4));
        Assert.Equal("grant_signature_invalid", g4);

        Assert.False(TransferGrantCrypto.Verify(grant with { ReceiverDeviceId = Guid.Parse("ffffffff-3333-3333-3333-333333333333") }, vector.PublicKeyPem, out var g5));
        Assert.Equal("grant_signature_invalid", g5);

        Assert.False(TransferGrantCrypto.Verify(grant with { SiteId = "lab-b" }, vector.PublicKeyPem, out var g6));
        Assert.Equal("grant_signature_invalid", g6);

        Assert.False(TransferGrantCrypto.Verify(grant with { SecurityZone = "quarantine" }, vector.PublicKeyPem, out var g7));
        Assert.Equal("grant_signature_invalid", g7);

        Assert.False(TransferGrantCrypto.Verify(grant with { PackageId = Guid.Parse("ffffffff-4444-4444-4444-444444444444") }, vector.PublicKeyPem, out var g8));
        Assert.Equal("grant_signature_invalid", g8);

        Assert.False(TransferGrantCrypto.Verify(grant with { PackageSha256 = new string('b', 64) }, vector.PublicKeyPem, out var g9));
        Assert.Equal("grant_signature_invalid", g9);

        Assert.False(TransferGrantCrypto.Verify(grant with { MaxBytes = grant.MaxBytes + 1 }, vector.PublicKeyPem, out var g10));
        Assert.Equal("grant_signature_invalid", g10);

        Assert.False(TransferGrantCrypto.Verify(grant with { Nonce = "tampered-nonce" }, vector.PublicKeyPem, out var g11));
        Assert.Equal("grant_signature_invalid", g11);

        Assert.False(TransferGrantCrypto.Verify(grant with { PolicyRevision = grant.PolicyRevision + 1 }, vector.PublicKeyPem, out var g12));
        Assert.Equal("grant_signature_invalid", g12);

        Assert.False(TransferGrantCrypto.Verify(grant with { IssuedAtUtc = grant.IssuedAtUtc.AddSeconds(1) }, vector.PublicKeyPem, out var g13));
        Assert.Equal("grant_signature_invalid", g13);

        Assert.False(TransferGrantCrypto.Verify(grant with { ExpiresAtUtc = grant.ExpiresAtUtc.AddSeconds(1) }, vector.PublicKeyPem, out var g14));
        Assert.Equal("grant_signature_invalid", g14);

        Assert.False(TransferGrantCrypto.Verify(grant with { KeyId = "0000000000000000" }, vector.PublicKeyPem, out var g15));
        Assert.Equal("grant_key_id_mismatch", g15);

        Assert.False(TransferGrantCrypto.Verify(grant with { SignatureBase64 = FlipFirstSignatureByte(grant.SignatureBase64) }, vector.PublicKeyPem, out var g16));
        Assert.Equal("grant_signature_invalid", g16);
    }

    private static void VerifyEnrollmentVectorAndTamper(EnrollmentPopVector vector)
    {
        var derBytes = Convert.FromBase64String(vector.CertificateDerBase64);
        var certPem = new string(PemEncoding.Write("CERTIFICATE", derBytes));

        Assert.Equal(
            vector.CanonicalChallenge,
            EnrollmentProofOfPossession.BuildCanonicalChallenge(vector.TokenHash, vector.Hostname, vector.Thumbprint));

        Assert.True(EnrollmentProofOfPossession.Verify(
            certPem,
            vector.SignatureBase64,
            vector.Thumbprint,
            vector.TokenHash,
            vector.Hostname,
            vector.VerifyAtUtc,
            out var validReason));
        Assert.Equal("proof_of_possession_valid", validReason);

        Assert.False(EnrollmentProofOfPossession.Verify(
            certPem,
            FlipFirstSignatureByte(vector.SignatureBase64),
            vector.Thumbprint,
            vector.TokenHash,
            vector.Hostname,
            vector.VerifyAtUtc,
            out var badSigReason));
        Assert.Equal("proof_of_possession_invalid", badSigReason);

        Assert.False(EnrollmentProofOfPossession.Verify(
            certPem,
            vector.SignatureBase64,
            vector.Thumbprint,
            vector.TokenHash,
            "SYNTH-WRONG-HOST",
            vector.VerifyAtUtc,
            out var wrongHostReason));
        Assert.Equal("proof_of_possession_invalid", wrongHostReason);

        Assert.False(EnrollmentProofOfPossession.Verify(
            certPem,
            vector.SignatureBase64,
            "0000000000000000000000000000000000000000",
            vector.TokenHash,
            vector.Hostname,
            vector.VerifyAtUtc,
            out var wrongThumbReason));
        Assert.Equal("certificate_thumbprint_mismatch", wrongThumbReason);

        Assert.False(EnrollmentProofOfPossession.Verify(
            certPem,
            vector.SignatureBase64,
            vector.Thumbprint,
            vector.TokenHash,
            vector.Hostname,
            vector.VerifyAtUtc.AddYears(20),
            out var expiredReason));
        Assert.Equal("certificate_expired_or_not_yet_valid", expiredReason);
    }

    private static EnrollmentPopVector CreateRsaVector()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            "CN=SYNTH-ENROLL-RSA",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(FixedUtc.AddYears(-1), FixedUtc.AddYears(10));

        const string tokenHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string hostname = "SYNTH-ENROLL-RSA";
        var signature = EnrollmentProofOfPossession.SignChallenge(cert, tokenHash, hostname);

        return new EnrollmentPopVector(
            Algorithm: "RSA-2048-PKCS1-SHA256",
            TokenHash: tokenHash,
            Hostname: hostname,
            Thumbprint: cert.Thumbprint,
            CertificateDerBase64: Convert.ToBase64String(cert.RawData),
            VerifyAtUtc: FixedUtc,
            CanonicalChallenge: EnrollmentProofOfPossession.BuildCanonicalChallenge(tokenHash, hostname, cert.Thumbprint),
            SignatureBase64: signature);
    }

    private static EnrollmentPopVector CreateEcdsaVector()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(
            "CN=SYNTH-ENROLL-ECDSA",
            ecdsa,
            HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(FixedUtc.AddYears(-1), FixedUtc.AddYears(10));

        const string tokenHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        const string hostname = "SYNTH-ENROLL-ECDSA";
        var signature = EnrollmentProofOfPossession.SignChallenge(cert, tokenHash, hostname);

        return new EnrollmentPopVector(
            Algorithm: "ECDSA-P256-IEEE-P1363-SHA256",
            TokenHash: tokenHash,
            Hostname: hostname,
            Thumbprint: cert.Thumbprint,
            CertificateDerBase64: Convert.ToBase64String(cert.RawData),
            VerifyAtUtc: FixedUtc,
            CanonicalChallenge: EnrollmentProofOfPossession.BuildCanonicalChallenge(tokenHash, hostname, cert.Thumbprint),
            SignatureBase64: signature);
    }

    private static WakePermitVector CreateWakePermitVector()
    {
        var (privatePem, publicPem, keyId) = WakePermitCrypto.CreateSigningKeyPair();
        var unsignedPermit = new WakeRelayPermitDto(
            PermitId: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            WakeRequestId: Guid.Parse("44444444-4444-4444-4444-444444444444"),
            RelayDeviceId: Guid.Parse("66666666-6666-6666-6666-666666666666"),
            TargetDeviceId: Guid.Parse("77777777-7777-7777-7777-777777777777"),
            TargetMacAddress: "02:00:00:00:00:02",
            ApprovedSubnetCidr: "10.20.0.0/24",
            ApprovedBroadcastAddress: "10.20.0.255",
            UdpPort: 9,
            IssuedAtUtc: FixedUtc,
            ExpiresAtUtc: FixedUtc.AddMinutes(15),
            SignatureBase64: string.Empty,
            KeyId: keyId);

        var signed = WakePermitCrypto.Sign(unsignedPermit, privatePem, publicPem);
        var canonical = WakePermitCrypto.Canonicalize(signed);

        return new WakePermitVector(
            Algorithm: "ECDSA-P256-SHA256",
            SignatureEncoding: "IEEE-P1363 r||s (64 bytes, base64)",
            PublicKeyPem: publicPem,
            KeyId: keyId,
            CanonicalJson: canonical,
            CanonicalUtf8Hex: Convert.ToHexString(Encoding.UTF8.GetBytes(canonical)).ToLowerInvariant(),
            SignedPermit: signed);
    }

    private static TransferGrantVector CreateTransferGrantVector()
    {
        var (privatePem, publicPem, keyId) = TransferGrantCrypto.CreateSigningKeyPair();
        var unsignedGrant = new PackageTransferGrantDto(
            GrantId: Guid.Parse("12121212-1212-1212-1212-121212121212"),
            SourceDeviceId: Guid.Parse("13131313-1313-1313-1313-131313131313"),
            SourceEndpointUri: "https://peer1.synth.local:8443",
            SourceCertificateThumbprint: "0123456789ABCDEF0123456789ABCDEF01234567",
            ReceiverDeviceId: Guid.Parse("14141414-1414-1414-1414-141414141414"),
            SiteId: "lab-a",
            SecurityZone: "lab-workstations",
            PackageId: Guid.Parse("15151515-1515-1515-1515-151515151515"),
            PackageSha256: new string('a', 64),
            MaxBytes: 104_857_600L,
            Nonce: "synth-nonce-0001",
            PolicyRevision: 3L,
            IssuedAtUtc: FixedUtc,
            ExpiresAtUtc: FixedUtc.AddMinutes(10),
            SignatureBase64: string.Empty,
            KeyId: keyId);

        var signed = TransferGrantCrypto.Sign(unsignedGrant, privatePem, publicPem);
        var canonical = TransferGrantCrypto.Canonicalize(signed);

        return new TransferGrantVector(
            Algorithm: "ECDSA-P256-SHA256",
            SignatureEncoding: "IEEE-P1363 r||s (64 bytes, base64)",
            PublicKeyPem: publicPem,
            KeyId: keyId,
            CanonicalJson: canonical,
            CanonicalUtf8Hex: Convert.ToHexString(Encoding.UTF8.GetBytes(canonical)).ToLowerInvariant(),
            SignedGrant: signed);
    }

    private static string FlipFirstSignatureByte(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        bytes[0] ^= 0xFF;
        return Convert.ToBase64String(bytes);
    }
}
