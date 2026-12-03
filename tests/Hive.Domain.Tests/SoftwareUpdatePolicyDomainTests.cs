using Hive.Domain.Software;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class SoftwareUpdatePolicyDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static readonly SoftwareProduct Product = new(
        Guid.NewGuid(), "FTK Imager", "Exterro", VersionScheme.NumericSegments, "FTK Imager", 1, [], Now.AddDays(-10));

    private static readonly SoftwareRelease Approved = new(
        Guid.NewGuid(), Product.ProductId, "4.7.3", VersionScheme.NumericSegments, ReleaseApprovalState.Approved,
        "VAL-1", new string('a', 64), null, "S-1-5-21-admin", "S-1-5-21-approver", Now.AddDays(-1), Now.AddDays(-1), null, null);

    private static DeviceSoftwareInstallation Installed(string name, string version) =>
        new(name, "Exterro", version, "RegistryMachine64", "Machine", DetectionConfidence.Verified, Now);

    [Theory]
    [InlineData("NotifyOnly", SoftwareUpdatePolicy.NotifyOnly)]
    [InlineData("forceupdate", SoftwareUpdatePolicy.ForceUpdate)]
    [InlineData("Force Update", SoftwareUpdatePolicy.ForceUpdate)]
    public void TryParse_AcceptsBothPolicies(string raw, SoftwareUpdatePolicy expected)
    {
        Assert.True(SoftwareUpdatePolicies.TryParse(raw, out var policy));
        Assert.Equal(expected, policy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Sometimes")]
    [InlineData("7")]
    public void TryParse_RejectsAnythingElse(string? raw) =>
        Assert.False(SoftwareUpdatePolicies.TryParse(raw, out _));

    [Fact]
    public void NeedsUpdate_OnlyForAnOlderVerifiedVersion()
    {
        bool Needs(params DeviceSoftwareInstallation[] items) =>
            SoftwareUpdatePolicies.NeedsUpdate(Guid.NewGuid(), Product, Approved, items, true, [], Now);

        Assert.True(Needs(Installed("FTK Imager", "4.7.1")));
        Assert.False(Needs(Installed("FTK Imager", "4.7.3")));
        Assert.False(Needs(Installed("FTK Imager", "4.8.0")));
        Assert.False(Needs(Installed("Autopsy", "4.0")));
        Assert.False(Needs());
    }

    [Fact]
    public void NeedsUpdate_RespectsExemptions()
    {
        var deviceId = Guid.NewGuid();
        var exemption = new SoftwareExemption(
            Guid.NewGuid(), deviceId, Product.ProductId, "4.7.1", "Case in progress", "S-1-5-21-admin",
            Now.AddDays(-1), Now.AddDays(5), null, null, null);

        Assert.False(SoftwareUpdatePolicies.NeedsUpdate(
            deviceId, Product, Approved, [Installed("FTK Imager", "4.7.1")], true, [exemption], Now));
    }
}
