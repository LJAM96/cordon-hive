using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class UpdateFeedIntegrationTests : IDisposable
{
    private const string FeedJson = """{"Assets":[{"PackageId":"CordonHive","Version":"1.0.0","Type":"Full","FileName":"CordonHive-1.0.0-full.nupkg","SHA256":"AB","Size":3}]}""";
    private readonly string _feedDir = Directory.CreateTempSubdirectory("hive-feed-").FullName;

    public UpdateFeedIntegrationTests()
    {
        File.WriteAllText(Path.Combine(_feedDir, "releases.win.json"), FeedJson);
        File.WriteAllBytes(Path.Combine(_feedDir, "CordonHive-1.0.0-full.nupkg"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(_feedDir, "secret.txt"), "not part of the feed");
    }

    public void Dispose() => Directory.Delete(_feedDir, recursive: true);

    private const string LabKey = "feed-test-lab-key-0123456789abcdef0123";

    private WebApplicationFactory<Program> CreateFactory(string? feedDir) =>
        new HiveServerFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Updates:FeedDirectory", feedDir ?? string.Empty);
            b.UseSetting("Enrollment:LabEnrollmentKey", LabKey);
            b.UseSetting("Enrollment:LabEnrollmentSiteId", "site-a");
        });

    private static async Task<HttpClient> DeviceClient(WebApplicationFactory<Program> factory)
    {
        using (var anon = factory.CreateClient())
        {
            var enroll = await anon.PostAsJsonAsync(
                "/api/v1/devices/enroll", new EnrollDeviceRequest(LabKey, "FEED-PC", "FEED-THUMB", null, "1.0.0"));
            enroll.EnsureSuccessStatusCode();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            Hive.Server.Authentication.TestingHeaderAuthenticationHandler.DeviceThumbprintHeader, "FEED-THUMB");
        return client;
    }

    [Fact]
    public async Task Device_DownloadsFeedAndPackage()
    {
        await using var factory = CreateFactory(_feedDir);
        using var device = await DeviceClient(factory);

        Assert.Equal(FeedJson, await device.GetStringAsync("/api/v1/agent/updates/releases.win.json"));
        Assert.Equal([1, 2, 3], await device.GetByteArrayAsync("/api/v1/agent/updates/CordonHive-1.0.0-full.nupkg"));
    }

    [Fact]
    public async Task Anonymous_IsRejected()
    {
        await using var factory = CreateFactory(_feedDir);
        using var anon = factory.CreateClient();

        var response = await anon.GetAsync("/api/v1/agent/updates/releases.win.json");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("secret.txt")]
    [InlineData("..%2Fsecret.txt")]
    [InlineData("CordonHive-9.9.9-full.nupkg")]
    public async Task NonFeedOrMissingFiles_AreNotFound(string fileName)
    {
        await using var factory = CreateFactory(_feedDir);
        using var device = await DeviceClient(factory);

        var response = await device.GetAsync($"/api/v1/agent/updates/{fileName}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task FeedDisabled_IsNotFound()
    {
        await using var factory = CreateFactory(null);
        using var device = await DeviceClient(factory);

        var response = await device.GetAsync("/api/v1/agent/updates/releases.win.json");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
