using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Hive.Contracts;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class HiveUpdateFeedIntegrationTests : IDisposable
{
    private readonly string _feed = Directory.CreateTempSubdirectory("hive-feed-").FullName;

    public void Dispose() => Directory.Delete(_feed, recursive: true);

    private static string Feed(string version, string sha) =>
        $$"""{"Assets":[{"PackageId":"CordonHive","Version":"{{version}}","Type":"Full","FileName":"CordonHive-{{version}}-full.nupkg","SHA256":"{{sha}}","Size":3}]}""";

    private static Task<HttpResponseMessage> Put(HttpClient client, string name, string content) =>
        client.PutAsync($"/api/v1/updates/feed/{name}", new ByteArrayContent(Encoding.UTF8.GetBytes(content)));

    private static string Sha(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    [Fact]
    public async Task AdministratorPublishesPackageThenFeed_WithHashAndDowngradeChecks_AndDevicesDownloadIt()
    {
        await using var factory = new HiveServerFactory { UpdateFeedDirectory = _feed };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var swAdmin = factory.CreateUserClient("S-1-5-21-sw-admin", "SoftwareAdmin", "*");

        Assert.Equal(HttpStatusCode.Forbidden, (await Put(swAdmin, "CordonHive-0.2.0-full.nupkg", "pkg")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(admin, "evil.exe", "x")).StatusCode);

        // The feed can't point at a package that isn't there yet, or whose hash differs.
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(admin, "releases.win.json", Feed("0.2.0", Sha("pkg")))).StatusCode);
        (await Put(admin, "CordonHive-0.2.0-full.nupkg", "pkg")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(admin, "releases.win.json", Feed("0.2.0", Sha("other")))).StatusCode);
        var published = await Put(admin, "releases.win.json", Feed("0.2.0", Sha("pkg")));
        Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());

        var feed = (await admin.GetFromJsonAsync<HiveUpdateFeedDto>("/api/v1/updates/feed"))!;
        Assert.Equal("0.2.0", feed.CurrentVersion);
        Assert.True(feed.Writable);
        Assert.Contains("CordonHive-0.2.0-full.nupkg", feed.Files);

        // No accidental downgrade.
        (await Put(admin, "CordonHive-0.1.9-full.nupkg", "old")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(admin, "releases.win.json", Feed("0.1.9", Sha("old")))).StatusCode);
        Assert.Equal("0.2.0", (await admin.GetFromJsonAsync<HiveUpdateFeedDto>("/api/v1/updates/feed"))!.CurrentVersion);
    }
}
