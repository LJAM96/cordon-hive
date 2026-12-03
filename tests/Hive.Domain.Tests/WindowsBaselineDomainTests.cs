using Hive.Contracts;
using Hive.Domain.Fleet;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class WindowsBaselineDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static OsObservationRequest Observation(string edition, int build, int ubr = 7309) => new(
        Guid.NewGuid(), 1, Now, edition, "X86_64", "25H2", build, ubr, null, [], false, "Protected", "Registry", "High");

    private static WindowsOsEvaluationResult Evaluate(OsObservationRequest obs) =>
        WindowsOsPolicyEvaluator.Evaluate("CCU-LAB", obs, [], [], Now, WindowsBaseline.Lab);

    [Theory]
    [InlineData("ProfessionalWorkstation")]
    [InlineData("Professional")]
    public void AcceptedEditionOn25H2_IsCompliant(string edition)
    {
        var result = Evaluate(Observation(edition, 26200));

        Assert.Equal(WindowsOsComplianceStatus.Compliant, result.Status);
        Assert.Contains("25H2", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Enterprise", "Windows 11 Enterprise")]
    [InlineData("Core", "Windows 11 Home")]
    public void OtherEditions_AreUnsupported(string edition, string friendly)
    {
        var result = Evaluate(Observation(edition, 26200));

        Assert.Equal(WindowsOsComplianceStatus.UnsupportedEdition, result.Status);
        Assert.Contains(friendly, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OlderRelease_IsOutdated_AndNewerRelease_NeedsApproval()
    {
        Assert.Equal(WindowsOsComplianceStatus.Outdated, Evaluate(Observation("Professional", 26100)).Status);
        Assert.Equal(WindowsOsComplianceStatus.AheadUnapproved, Evaluate(Observation("Professional", 26300)).Status);
    }

    [Fact]
    public void WithoutBaseline_NoPolicyStillMeansNotApplicable()
    {
        var result = WindowsOsPolicyEvaluator.Evaluate("CCU-LAB", Observation("Enterprise", 26200), [], [], Now);

        Assert.Equal(WindowsOsComplianceStatus.NotApplicable, result.Status);
    }

    [Fact]
    public void AnActivePolicy_TakesPrecedenceOverTheBaseline()
    {
        var policy = new OsPolicy(
            Guid.NewGuid(), "Enterprise exception", "*", "Enterprise", null, 26200, 0, null, null, [],
            OsPolicyState.Active, 1, Now.AddDays(-1), null, "S-1-5-21-admin", Now.AddDays(-1));

        var result = WindowsOsPolicyEvaluator.Evaluate(
            "CCU-LAB", Observation("Enterprise", 26200), [policy], [], Now, WindowsBaseline.Lab);

        Assert.Equal(WindowsOsComplianceStatus.Compliant, result.Status);
        Assert.Equal(policy.PolicyId, result.MatchedPolicyId);
    }
}
