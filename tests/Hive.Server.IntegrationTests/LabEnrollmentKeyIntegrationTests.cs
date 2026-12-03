using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class LabEnrollmentKeyIntegrationTests
{
    private const string LabKey = "lab-key-0123456789abcdef0123456789abcdef";
    private const string EnrollRoute = "/api/v1/devices/enroll";

    private static WebApplicationFactory<Program> CreateFactory(string? key, string? siteId = "site-lab")
    {
        var baseFactory = new HiveServerFactory();
        return baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Enrollment:LabEnrollmentKey", key ?? string.Empty);
            builder.UseSetting("Enrollment:LabEnrollmentSiteId", siteId ?? string.Empty);
        });
    }

    [Fact]
    public async Task LabKey_EnrollsManyDevices_IntoConfiguredSite()
    {
        await using var factory = CreateFactory(LabKey);
        using var anon = factory.CreateClient();

        for (var i = 1; i <= 3; i++)
        {
            var response = await anon.PostAsJsonAsync(
                EnrollRoute,
                new EnrollDeviceRequest(LabKey, $"LAB-PC-{i:00}", $"LAB:THUMB:{i:00}", null, "1.0.0"));

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var enrolled = await response.Content.ReadFromJsonAsync<EnrollDeviceResponse>();
            Assert.Equal("site-lab", enrolled!.SiteId);
        }
    }

    [Fact]
    public async Task LabKey_SameCertificateTwice_IsRejectedAsDuplicate()
    {
        await using var factory = CreateFactory(LabKey);
        using var anon = factory.CreateClient();
        var request = new EnrollDeviceRequest(LabKey, "LAB-PC-DUP", "LAB:THUMB:DUP", null, "1.0.0");

        Assert.Equal(HttpStatusCode.Created, (await anon.PostAsJsonAsync(EnrollRoute, request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await anon.PostAsJsonAsync(EnrollRoute, request)).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("too-short-key")]
    public async Task LabKey_DisabledOrTooShort_IsTreatedAsUnknownToken(string? configuredKey)
    {
        await using var factory = CreateFactory(configuredKey);
        using var anon = factory.CreateClient();

        var response = await anon.PostAsJsonAsync(
            EnrollRoute,
            new EnrollDeviceRequest(configuredKey ?? LabKey, "LAB-PC-X", "LAB:THUMB:X", null, "1.0.0"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongKey_IsRejected()
    {
        await using var factory = CreateFactory(LabKey);
        using var anon = factory.CreateClient();

        var response = await anon.PostAsJsonAsync(
            EnrollRoute,
            new EnrollDeviceRequest(LabKey + "x", "LAB-PC-Y", "LAB:THUMB:Y", null, "1.0.0"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
