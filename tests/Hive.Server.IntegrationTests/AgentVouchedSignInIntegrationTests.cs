using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class AgentVouchedSignInIntegrationTests
{
    private const string AdminGroupSid = "S-1-5-21-1000000001-1000000002-1000000003-1143";
    private const string ExaminerGroupSid = "S-1-5-21-1000000001-1000000002-1000000003-1191";
    private const string UnmappedGroupSid = "S-1-5-21-1000000001-1000000002-1000000003-1112";
    private const string DeveloperUserSid = "S-1-5-21-1000000001-1000000002-1000000003-1347";
    private const string OrdinaryUserSid = "S-1-5-21-1000000001-1000000002-1000000003-2001";
    private const string SessionsRoute = "/api/v1/agent/user-sessions";

    private static WebApplicationFactory<Program> CreateFactory(bool enabled)
    {
        var baseFactory = new HiveServerFactory();
        return baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Authentication:Jwt:SigningKey", LocalJwtServerFactory.DefaultSigningKey);
            builder.UseSetting("Authentication:AgentVouchedSignIn:Enabled", enabled ? "true" : "false");
            builder.UseSetting("AdRoleMapping:RoleGroupMappings:Administrator:0", AdminGroupSid);
            builder.UseSetting("AdRoleMapping:RoleGroupMappings:Administrator:1", DeveloperUserSid);
            builder.UseSetting("AdRoleMapping:RoleGroupMappings:Examiner:0", ExaminerGroupSid);
            builder.UseSetting("AdRoleMapping:AllSitesGroups:0", AdminGroupSid);
            builder.UseSetting("AdRoleMapping:AllSitesGroups:1", DeveloperUserSid);
            builder.UseSetting("AdRoleMapping:SiteGroupMappings:site-a:0", ExaminerGroupSid);
        });
    }

    private static HttpClient CreateDeviceClient(WebApplicationFactory<Program> factory, string thumbprint)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            Hive.Server.Authentication.TestingHeaderAuthenticationHandler.DeviceThumbprintHeader,
            thumbprint);
        return client;
    }

    private static HttpClient CreateAdminClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.UserSidHeader, "S-1-5-21-admin");
        client.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.UserNameHeader, "admin");
        client.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.RolesHeader, "Administrator");
        client.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.SitesHeader, "*");
        return client;
    }

    private static async Task<HttpClient> EnrollDeviceClientAsync(WebApplicationFactory<Program> factory, string thumbprint)
    {
        using var admin = CreateAdminClient(factory);
        var tokenResp = await admin.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest("site-a", 15));
        tokenResp.EnsureSuccessStatusCode();
        var token = (await tokenResp.Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;

        using var anon = factory.CreateClient();
        var enrollResp = await anon.PostAsJsonAsync(
            "/api/v1/devices/enroll",
            new EnrollDeviceRequest(token.Token, "LAB-WS-01", thumbprint, null, "1.0.0"));
        enrollResp.EnsureSuccessStatusCode();
        return CreateDeviceClient(factory, thumbprint);
    }

    [Fact]
    public async Task Disabled_ByDefault_Returns404()
    {
        await using var factory = CreateFactory(enabled: false);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-DISABLED");

        var resp = await device.PostAsJsonAsync(SessionsRoute, new AgentUserSessionRequest(DeveloperUserSid, "CCU\\48348", []));

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task AdminGroupMember_GetsAdministratorSession_ThatRefreshesWithSameRoles()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-ADMIN");

        var resp = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\lab.admin", [AdminGroupSid, UnmappedGroupSid]));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var session = (await resp.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(["Administrator"], session.User.Roles);
        Assert.True(session.User.AllSitesAccess);
        Assert.Equal("CCU\\lab.admin", session.User.DisplayName);
        Assert.False(session.MustChangePassword);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken);
        Assert.Contains(jwt.Claims, c => c.Type == "hive:role" && c.Value == "Administrator");
        Assert.Contains(jwt.Claims, c => c.Type == "hive:actor_type" && c.Value == "User");

        using var anon = factory.CreateClient();
        var refreshResp = await anon.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(session.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
        var refreshed = (await refreshResp.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(["Administrator"], refreshed.User.Roles);
        Assert.Equal(session.User.UserSid, refreshed.User.UserSid);
    }

    [Fact]
    public async Task AccessChosenOnTheUsersPage_WinsOverAdGroups_AtEverySignIn()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-ACCESS");
        using var admin = CreateAdminClient(factory);

        async Task<LoginResponse> SignInAsync(params string[] groups)
        {
            var resp = await device.PostAsJsonAsync(SessionsRoute, new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\45228", groups));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return (await resp.Content.ReadFromJsonAsync<LoginResponse>())!;
        }

        // The page knows which AD groups give which access.
        var overview = (await admin.GetFromJsonAsync<UserAccessOverviewDto>("/api/v1/users/access"))!;
        Assert.Contains(AdminGroupSid, overview.AdministratorSourceSids);
        Assert.Contains(ExaminerGroupSid, overview.UserSourceSids);
        Assert.Empty(overview.Overrides);

        // An examiner (Lima Users) made an administrator: applies to their account at once, and at every sign-in.
        var examinerSession = await SignInAsync(ExaminerGroupSid);
        Assert.Equal(["Examiner"], examinerSession.User.Roles);
        (await admin.PutAsJsonAsync(
            $"/api/v1/users/access/{OrdinaryUserSid}",
            new SetUserAccessRequest("Administrator", "CCU\\45228", "Sam Green"))).EnsureSuccessStatusCode();
        using var anon = factory.CreateClient();
        var refreshed = (await (await anon.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(examinerSession.RefreshToken)))
            .Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Contains("Administrator", refreshed.User.Roles);
        Assert.Contains("Administrator", (await SignInAsync(ExaminerGroupSid)).User.Roles);

        // Made a normal user again, even though they are in the AD admin group: their admin sessions end.
        (await admin.PutAsJsonAsync(
            $"/api/v1/users/access/{OrdinaryUserSid}", new SetUserAccessRequest("User", null, null))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(refreshed.RefreshToken))).StatusCode);
        var demoted = await SignInAsync(AdminGroupSid);
        Assert.Equal(["Examiner"], demoted.User.Roles);
        Assert.True(demoted.User.AllSitesAccess);

        var saved = Assert.Single((await admin.GetFromJsonAsync<UserAccessOverviewDto>("/api/v1/users/access"))!.Overrides);
        Assert.Equal("User", saved.Level);
        Assert.Equal("Sam Green", saved.DisplayName);

        // Back to AD groups.
        (await admin.PutAsJsonAsync(
            $"/api/v1/users/access/{OrdinaryUserSid}", new SetUserAccessRequest("Default", null, null))).EnsureSuccessStatusCode();
        Assert.Equal(["Administrator"], (await SignInAsync(AdminGroupSid)).User.Roles);

        // Normal users can't change access, and nonsense is refused.
        using var examiner = factory.CreateClient();
        examiner.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.UserSidHeader, "S-1-5-21-examiner");
        examiner.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.UserNameHeader, "examiner");
        examiner.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.RolesHeader, "Examiner");
        examiner.DefaultRequestHeaders.Add(Hive.Server.Authentication.TestingHeaderAuthenticationHandler.SitesHeader, "*");
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.GetAsync("/api/v1/users/access")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.PutAsJsonAsync(
            $"/api/v1/users/access/{OrdinaryUserSid}", new SetUserAccessRequest("Administrator", null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(
            $"/api/v1/users/access/{OrdinaryUserSid}", new SetUserAccessRequest("Owner", null, null))).StatusCode);
    }

    [Fact]
    public async Task DeveloperUserSidOverride_GrantsAdministrator_WithoutAnyGroups()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-DEV");

        var resp = await device.PostAsJsonAsync(SessionsRoute, new AgentUserSessionRequest(DeveloperUserSid, "CCU\\48348", null));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var session = (await resp.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(["Administrator"], session.User.Roles);
        Assert.True(session.User.AllSitesAccess);
    }

    [Fact]
    public async Task ExaminerGroupMember_GetsExaminerScopedToMappedSite()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-EXAM");

        var resp = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\examiner", [ExaminerGroupSid]));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var session = (await resp.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(["Examiner"], session.User.Roles);
        Assert.Equal(["site-a"], session.User.AllowedSiteIds);
        Assert.False(session.User.AllSitesAccess);
    }

    [Fact]
    public async Task UserRemovedFromAllMappedGroups_IsDenied_AndExistingRefreshTokenIsRevoked()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-REVOKE");

        var first = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\leaver", [ExaminerGroupSid]));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var session = (await first.Content.ReadFromJsonAsync<LoginResponse>())!;

        var denied = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\leaver", [UnmappedGroupSid]));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var anon = factory.CreateClient();
        var refreshResp = await anon.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(session.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResp.StatusCode);
    }

    [Fact]
    public async Task DisabledAccount_IsDenied()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-DISABLE");

        var first = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\disabled", [ExaminerGroupSid]));
        var session = (await first.Content.ReadFromJsonAsync<LoginResponse>())!;

        using var admin = CreateAdminClient(factory);
        var users = (await admin.GetFromJsonAsync<List<UserAccountDto>>("/api/v1/users"))!;
        var vouched = users.Single(u => u.Username.Equals($"ad:{OrdinaryUserSid}", StringComparison.OrdinalIgnoreCase));
        var patch = await admin.PatchAsJsonAsync(
            $"/api/v1/users/{vouched.UserId:D}",
            new UpdateUserRequest(null, null, null, null, IsActive: false));
        patch.EnsureSuccessStatusCode();

        var denied = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\disabled", [ExaminerGroupSid]));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.NotNull(session.AccessToken);
    }

    [Fact]
    public async Task UserCaller_CannotVouch()
    {
        await using var factory = CreateFactory(enabled: true);
        using var admin = CreateAdminClient(factory);

        var resp = await admin.PostAsJsonAsync(SessionsRoute, new AgentUserSessionRequest(DeveloperUserSid, "CCU\\48348", []));

        Assert.True(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"Unexpected {resp.StatusCode}");
    }

    [Theory]
    [InlineData("S-1-5-18")]
    [InlineData("not-a-sid")]
    [InlineData("")]
    public async Task NonAccountSid_IsRejected(string userSid)
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, $"THUMB-VOUCH-BAD-{Guid.NewGuid():N}");

        var resp = await device.PostAsJsonAsync(SessionsRoute, new AgentUserSessionRequest(userSid, null, [AdminGroupSid]));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task CreateUser_WithReservedAdPrefix_IsRejected()
    {
        await using var factory = CreateFactory(enabled: true);
        using var admin = CreateAdminClient(factory);

        var resp = await admin.PostAsJsonAsync(
            "/api/v1/users",
            new CreateUserRequest($"ad:{DeveloperUserSid}", "Impostor", "CorrectHorseBatteryStaple!99", ["Examiner"], [], false));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task AutomaticallyAssignedWindowsUser_SeesTheirWorkstation_WithAdDisplayName()
    {
        await using var factory = CreateFactory(enabled: true);
        using var device = await EnrollDeviceClientAsync(factory, "THUMB-VOUCH-ASSIGN");

        var signIns = await device.PutAsJsonAsync(
            "/api/v1/agent/sign-ins",
            new AgentSignInReportRequest([new AgentSignedInUserDto(OrdinaryUserSid, "CCU\\48348", "Luke Mulvaney", new DateTimeOffset(2026, 11, 27, 12, 30, 0, TimeSpan.Zero), "Active")]));
        Assert.Equal(HttpStatusCode.NoContent, signIns.StatusCode);

        var resp = await device.PostAsJsonAsync(
            SessionsRoute,
            new AgentUserSessionRequest(OrdinaryUserSid, "CCU\\48348", [ExaminerGroupSid], "Luke Mulvaney"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var session = (await resp.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal("Luke Mulvaney", session.User.DisplayName);
        Assert.Equal(OrdinaryUserSid, session.User.WindowsSid);

        // The session carries the Windows SID, which is what automatic assignment records.
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken);
        Assert.Contains(jwt.Claims, c => c.Type == "hive:windows_sid" && c.Value == OrdinaryUserSid);

        using var admin = CreateAdminClient(factory);
        var workstations = (await admin.GetFromJsonAsync<DeviceSummaryDto[]>("/api/v1/workstations"))!;
        var assigned = Assert.Single(workstations);
        Assert.Equal(OrdinaryUserSid, assigned.AssignedUserSid);
        Assert.Equal("Luke Mulvaney (48348)", assigned.AssignedUserDisplayName);
    }
}
