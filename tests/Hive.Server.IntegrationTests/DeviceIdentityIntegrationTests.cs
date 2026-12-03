using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class DeviceIdentityIntegrationTests
{
    private const string Alice = "S-1-5-21-1000000001-1000000002-1000000003-3001";
    private const string Bob = "S-1-5-21-1000000001-1000000002-1000000003-3002";

    [Fact]
    public async Task SignIns_AssignTheMostFrequentUser_AndShowAdDisplayNames()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin-ident", "Administrator", "site-a");
        var device = await EnrollDeviceAsync(factory, admin, "site-a", "B00005", "THUMB-IDENT-1");
        using var agent = factory.CreateDeviceClient("THUMB-IDENT-1");

        var now = factory.Clock.GetUtcNow();
        // Bob signs in once; Alice signs in three times (one session reported twice counts once).
        await ReportAsync(agent, (Bob, "CCU\\bob", "Bob Builder", now.AddDays(-3)));
        await ReportAsync(agent, (Alice, "CCU\\48348", "Luke Mulvaney", now.AddDays(-2)));
        await ReportAsync(agent, (Alice, "CCU\\48348", "Luke Mulvaney", now.AddDays(-2)));
        await ReportAsync(agent, (Alice, "CCU\\48348", null, now.AddDays(-1)), (Bob, "CCU\\bob", null, now.AddHours(-2)));
        await ReportAsync(agent, (Alice, "CCU\\48348", null, now.AddHours(-1)));

        var detail = await GetDetailAsync(admin, device.DeviceId);
        Assert.Equal(Alice, detail.AssignedUserSid);
        Assert.Equal("Luke Mulvaney (48348)", detail.AssignedUserDisplayName);
        Assert.Equal("Automatic", detail.AssignmentMode);
        Assert.NotNull(detail.FrequentUsers);
        Assert.Equal(3, detail.FrequentUsers![0].SignIns);
        Assert.Equal("48348", detail.FrequentUsers[0].AccountName);
        Assert.Equal(2, detail.FrequentUsers[1].SignIns);

        var summaries = await admin.GetFromJsonAsync<DeviceSummaryDto[]>("/api/v1/workstations");
        var summary = Assert.Single(summaries!);
        Assert.Equal("Luke Mulvaney (48348)", summary.AssignedUserDisplayName);
    }

    [Fact]
    public async Task ManualAssignment_IsPinned_UntilSwitchedBackToAutomatic()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin-ident", "Administrator", "site-a");
        var device = await EnrollDeviceAsync(factory, admin, "site-a", "B00006", "THUMB-IDENT-2");
        using var agent = factory.CreateDeviceClient("THUMB-IDENT-2");

        var current = await GetDetailAsync(admin, device.DeviceId);
        var assign = await admin.PatchAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/assignment",
            new UpdateAssignmentRequest(null, Bob, current.RowVersion));
        Assert.True(assign.IsSuccessStatusCode, await assign.Content.ReadAsStringAsync());

        var now = factory.Clock.GetUtcNow();
        await ReportAsync(agent, (Alice, "CCU\\alice", "Alice", now.AddHours(-3)));
        await ReportAsync(agent, (Alice, "CCU\\alice", "Alice", now.AddHours(-2)));

        var pinned = await GetDetailAsync(admin, device.DeviceId);
        Assert.Equal(Bob, pinned.AssignedUserSid);
        Assert.Equal("Manual", pinned.AssignmentMode);

        var auto = await admin.PutAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/profile",
            new UpdateDeviceProfileRequest(null, "Automatic", UpdateAlias: false));
        Assert.True(auto.IsSuccessStatusCode, await auto.Content.ReadAsStringAsync());

        var automatic = await GetDetailAsync(admin, device.DeviceId);
        Assert.Equal(Alice, automatic.AssignedUserSid);
        Assert.Equal("Automatic", automatic.AssignmentMode);
    }

    [Fact]
    public async Task Alias_IsShownInsteadOfTheComputerName_AndValidated()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin-ident", "Administrator", "site-a");
        using var examiner = factory.CreateUserClient("S-1-5-21-examiner-ident", "Examiner", "site-a");
        var device = await EnrollDeviceAsync(factory, admin, "site-a", "B00007", "THUMB-IDENT-3");

        var forbidden = await examiner.PutAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/profile",
            new UpdateDeviceProfileRequest("Imaging Bench 2", null));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var invalid = await admin.PutAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/profile",
            new UpdateDeviceProfileRequest("bad<alias>", null));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var set = await admin.PutAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/profile",
            new UpdateDeviceProfileRequest("Imaging Bench 2", null));
        Assert.True(set.IsSuccessStatusCode, await set.Content.ReadAsStringAsync());

        var summary = Assert.Single((await admin.GetFromJsonAsync<DeviceSummaryDto[]>("/api/v1/workstations"))!);
        Assert.Equal("Imaging Bench 2", summary.Alias);
        Assert.Equal("Imaging Bench 2", summary.DisplayName);
        Assert.Equal("B00007", summary.Hostname);

        var cleared = await admin.PutAsJsonAsync(
            $"/api/v1/workstations/{device.DeviceId:D}/profile",
            new UpdateDeviceProfileRequest("", null));
        Assert.True(cleared.IsSuccessStatusCode);
        var detail = await GetDetailAsync(admin, device.DeviceId);
        Assert.Null(detail.Alias);
        Assert.Equal("B00007", detail.DisplayName);
    }

    [Fact]
    public async Task SignInReport_RequiresADeviceCertificate_AndAccountSids()
    {
        await using var factory = new HiveServerFactory();
        using var admin = factory.CreateUserClient("S-1-5-21-admin-ident", "Administrator", "site-a");
        await EnrollDeviceAsync(factory, admin, "site-a", "B00008", "THUMB-IDENT-4");
        using var agent = factory.CreateDeviceClient("THUMB-IDENT-4");

        var asUser = await admin.PutAsJsonAsync("/api/v1/agent/sign-ins", new AgentSignInReportRequest([]));
        Assert.Contains(asUser.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });

        var badSid = await agent.PutAsJsonAsync(
            "/api/v1/agent/sign-ins",
            new AgentSignInReportRequest([new AgentSignedInUserDto("S-1-5-18", "NT AUTHORITY\\SYSTEM", null, factory.Clock.GetUtcNow(), "Active")]));
        Assert.Equal(HttpStatusCode.BadRequest, badSid.StatusCode);
    }

    private static async Task ReportAsync(
        HttpClient agent,
        params (string Sid, string Account, string? Display, DateTimeOffset LogonAt)[] users)
    {
        var resp = await agent.PutAsJsonAsync(
            "/api/v1/agent/sign-ins",
            new AgentSignInReportRequest(users
                .Select(u => new AgentSignedInUserDto(u.Sid, u.Account, u.Display, u.LogonAt, "Active"))
                .ToArray()));
        Assert.True(resp.StatusCode == HttpStatusCode.NoContent, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<DeviceDetailDto> GetDetailAsync(HttpClient admin, Guid deviceId) =>
        (await admin.GetFromJsonAsync<DeviceDetailDto>($"/api/v1/workstations/{deviceId:D}"))!;

    private static async Task<EnrollDeviceResponse> EnrollDeviceAsync(
        HiveServerFactory factory,
        HttpClient adminClient,
        string siteId,
        string hostname,
        string thumbprint)
    {
        var tokenResp = await adminClient.PostAsJsonAsync(
            "/api/v1/enrollment-tokens",
            new CreateEnrollmentTokenRequest(siteId, 30));
        tokenResp.EnsureSuccessStatusCode();
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;

        using var anon = factory.CreateClient();
        var enrollResp = await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, hostname, thumbprint, null, "1.2.3"));
        enrollResp.EnsureSuccessStatusCode();
        return (await enrollResp.Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
    }
}
