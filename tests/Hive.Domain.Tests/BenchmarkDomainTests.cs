using Hive.Contracts;
using Hive.Domain.Benchmarks;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class BenchmarkDomainTests
{
    private static readonly DateTimeOffset NowUtc = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);

    private static BenchmarkProfileDto CreateSampleProfile(DateTimeOffset? expiresUtc = null) =>
        new(
            Guid.NewGuid(),
            "Synthetic SHA-256 + Scratch IO",
            "1.0.0",
            nameof(BenchmarkWorkloadKind.CpuHashing),
            "hive-bench-1.0",
            16 * 1024 * 1024,
            new string('c', 64),
            RepeatCount: 3,
            MaxTempCelsius: 85.0,
            MinFreeSpaceBytes: 1024 * 1024 * 1024L,
            NowUtc.AddDays(-1),
            expiresUtc ?? NowUtc.AddDays(30),
            "pending");

    [Fact]
    public void ProfileCrypto_VerifiesValidSignatureAndRejectsTamperWrongKeyAndExpiry()
    {
        var (privA, pubA, _) = BenchmarkProfileCrypto.CreateSigningKeyPair();
        var (_, pubB, _) = BenchmarkProfileCrypto.CreateSigningKeyPair();
        var signed = BenchmarkProfileCrypto.Sign(CreateSampleProfile(), privA, pubA);

        Assert.True(BenchmarkProfileCrypto.Verify(signed, out _, pubA, NowUtc));
        Assert.False(BenchmarkProfileCrypto.Verify(signed, out var wrongKeyReason, pubB, NowUtc));
        Assert.Equal("benchmark_untrusted_key", wrongKeyReason);

        var tampered = signed with { Profile = signed.Profile with { SyntheticDatasetBytes = 999999 } };
        Assert.False(BenchmarkProfileCrypto.Verify(tampered, out var tamperReason, pubA, NowUtc));
        Assert.Equal("benchmark_canonical_mismatch", tamperReason);

        var expired = BenchmarkProfileCrypto.Sign(CreateSampleProfile(NowUtc.AddMinutes(-1)), privA, pubA);
        Assert.False(BenchmarkProfileCrypto.Verify(expired, out var expReason, pubA, NowUtc));
        Assert.Equal("benchmark_profile_expired", expReason);
    }

    [Fact]
    public void ScratchValidatorAndSafetyEvaluator_RejectEvidencePathsAndCancelOnProtectionThermalOrSpaceLimits()
    {
        string[] roots = [@"C:\ProgramData\Cordon\Hive\BenchmarkScratch"];
        Assert.False(BenchmarkScratchPathValidator.Validate(@"C:\Evidence\Scratch", roots).IsAllowed);
        Assert.False(BenchmarkScratchPathValidator.Validate(@"\\.\PhysicalDrive0", roots).IsAllowed);
        Assert.False(BenchmarkScratchPathValidator.Validate(@"C:\Windows\Temp", roots).IsAllowed);
        Assert.True(BenchmarkScratchPathValidator.Validate(@"C:\ProgramData\Cordon\Hive\BenchmarkScratch\Run1", roots).IsAllowed);

        var baseInput = new BenchmarkSafetyInput(
            ConsentConfirmed: true,
            ProtectedModeActive: false,
            HasActiveForensicOperationLock: false,
            HasActiveDeploymentLease: false,
            MaxTempCelsius: 85.0,
            MinFreeSpaceBytes: 2_000_000_000,
            CurrentTempCelsius: 60.0,
            AvailableFreeSpaceBytes: 10_000_000_000);

        Assert.True(BenchmarkSafetyEvaluator.Evaluate(baseInput).Allowed);
        Assert.Equal("benchmark_consent_required", BenchmarkSafetyEvaluator.Evaluate(baseInput with { ConsentConfirmed = false }).ReasonCode);
        Assert.Equal("benchmark_cancelled_protection_active", BenchmarkSafetyEvaluator.Evaluate(baseInput with { HasActiveForensicOperationLock = true }).ReasonCode);
        Assert.Equal("benchmark_aborted_thermal_limit", BenchmarkSafetyEvaluator.Evaluate(baseInput with { CurrentTempCelsius = 92.0 }).ReasonCode);
        Assert.Equal("benchmark_aborted_space_limit", BenchmarkSafetyEvaluator.Evaluate(baseInput with { AvailableFreeSpaceBytes = 500_000_000 }).ReasonCode);
    }

    [Fact]
    public void ComparisonEvaluator_ComputesRepeatableMedianAndRejectsInterruptedOrMismatchedRuns()
    {
        var samplesA = new[]
        {
            new BenchmarkSampleDto(1, 1.0, 1024 * 1024, 100.0, "MB/s"),
            new BenchmarkSampleDto(2, 1.0, 1024 * 1024, 110.0, "MB/s"),
            new BenchmarkSampleDto(3, 1.0, 1024 * 1024, 105.0, "MB/s")
        };
        var (medA, varA) = BenchmarkComparisonEvaluator.ComputeStats(samplesA);
        Assert.Equal(105.0, medA);
        Assert.NotNull(varA);

        var profileId = Guid.NewGuid();
        var runA = new BenchmarkRunRecord(
            Guid.NewGuid(), Guid.NewGuid(), "site-a", profileId, "1.0.0", "CpuHashing", new string('c', 64),
            @"C:\ProgramData\Cordon\Hive\BenchmarkScratch", BenchmarkRunStatus.Completed, "ok", true, true,
            medA, varA, "MB/s", "Win11", "Balanced", 62.0, "S-1-5-21-sup", samplesA, NowUtc, NowUtc.AddSeconds(5));

        var runB = runA with { RunId = Guid.NewGuid(), MedianValue = 126.0 };
        var cmpOk = BenchmarkComparisonEvaluator.Compare(runA, runB);
        Assert.True(cmpOk.Comparable);
        Assert.Equal(20.0, cmpOk.DeltaPercent);

        var runDiffVer = runB with { ProfileVersion = "2.0.0" };
        Assert.False(BenchmarkComparisonEvaluator.Compare(runA, runDiffVer).Comparable);

        var runInterrupted = runB with { Status = BenchmarkRunStatus.InvalidInterrupted, IsValidForComparison = false };
        Assert.False(BenchmarkComparisonEvaluator.Compare(runA, runInterrupted).Comparable);
    }

    [Fact]
    public void ProfileCrypto_NormalizesTimestampsToMicrosecondPrecision_AndSyntheticDatasetIsDeterministic()
    {
        var (priv, pub, _) = BenchmarkProfileCrypto.CreateSigningKeyPair();
        // Sub-microsecond ticks (123 ticks = 12.3 microseconds -> 3 sub-microsecond remainder ticks)
        var subMicroIssued = new DateTimeOffset(NowUtc.AddDays(-1).UtcTicks + 123, TimeSpan.Zero);
        var subMicroExpires = new DateTimeOffset(NowUtc.AddDays(30).UtcTicks + 456, TimeSpan.Zero);

        var profile = CreateSampleProfile() with
        {
            IssuedUtc = subMicroIssued,
            ExpiresUtc = subMicroExpires
        };

        var signed = BenchmarkProfileCrypto.Sign(profile, priv, pub);
        Assert.Equal(BenchmarkProfileCrypto.TruncateToMicrosecondsUtc(subMicroIssued), signed.Profile.IssuedUtc);
        Assert.Equal(BenchmarkProfileCrypto.TruncateToMicrosecondsUtc(subMicroExpires), signed.Profile.ExpiresUtc);
        Assert.True(BenchmarkProfileCrypto.Verify(signed, out _, pub, NowUtc));

        // Simulate Postgres TIMESTAMPTZ microsecond roundtrip + DeserializeCanonical reconstruction
        var pgRebuilt = signed.Profile with
        {
            IssuedUtc = BenchmarkProfileCrypto.TruncateToMicrosecondsUtc(signed.Profile.IssuedUtc),
            ExpiresUtc = BenchmarkProfileCrypto.TruncateToMicrosecondsUtc(signed.Profile.ExpiresUtc)
        };
        Assert.True(BenchmarkProfileCrypto.Verify(signed with { Profile = pgRebuilt }, out _, pub, NowUtc));

        var fromCanonical = BenchmarkProfileCrypto.DeserializeCanonical(signed.CanonicalJson);
        Assert.NotNull(fromCanonical);
        Assert.True(BenchmarkProfileCrypto.Verify(signed with { Profile = fromCanonical! }, out _, pub, NowUtc));

        // Deterministic synthetic dataset digest
        var shaA = SyntheticBenchmarkDataset.ComputeExpectedSha256(196608);
        var shaB = SyntheticBenchmarkDataset.ComputeExpectedSha256(196608);
        Assert.Equal(64, shaA.Length);
        Assert.Equal(shaA, shaB);
    }
}
