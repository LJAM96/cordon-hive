using Hive.Server.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Hive.Server.IntegrationTests;

public sealed class MutableTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow = new(2026, 11, 27, 13, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

    public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
}

public sealed class HiveServerFactory : WebApplicationFactory<Program>
{
    public MutableTimeProvider Clock { get; } = new();

    public bool RequireEnrollmentProofOfPossession { get; init; }

    public bool EnablePeerPackageCache { get; init; }

    public bool AutoApproveWakeCapabilities { get; init; }

    public int? MaxReconnectPerMinuteFleet { get; init; }

    public int? MaxReconnectPerMinutePerDevice { get; init; }

    public bool EnableHighAvailability { get; init; }

    public string? HaNodeRole { get; init; }

    public string? HaInstanceId { get; init; }

    public string? HaArtifactManifestSha256 { get; init; }

    public bool EnableSoftwareCentreExecution { get; init; }

    public bool EnableBenchmarks { get; init; }

    public string? UpdateFeedDirectory { get; init; }

    /// <summary>This server's package store (a fresh temporary folder).</summary>
    public string PackageStorageRoot { get; } = Path.Combine(Path.GetTempPath(), "hive-it-packages", Guid.NewGuid().ToString("N"));

    public string[]? BenchmarkAllowlistedScratchRoots { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Storage:Provider", "InMemory");
        builder.UseSetting("Authentication:EnableTestingHeaderAuth", "true");
        builder.UseSetting("EscrowVault:MasterKey", "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=");
        // Each test server has its own package store, so tests running side by side never move each other's files.
        builder.UseSetting("PackageStorage:RootPath", PackageStorageRoot);
        if (RequireEnrollmentProofOfPossession)
        {
            builder.UseSetting("Enrollment:RequireProofOfPossession", "true");
        }

        if (UpdateFeedDirectory is not null)
        {
            builder.UseSetting("Updates:FeedDirectory", UpdateFeedDirectory);
        }

        if (AutoApproveWakeCapabilities)
        {
            builder.UseSetting("Power:AutoApproveWakeCapabilities", "true");
        }

        if (EnablePeerPackageCache)
        {
            builder.UseSetting("PeerCache:Enabled", "true");
        }

        if (MaxReconnectPerMinuteFleet.HasValue)
        {
            builder.UseSetting("PeerCache:MaxReconnectPerMinuteFleet", MaxReconnectPerMinuteFleet.Value.ToString());
        }

        if (MaxReconnectPerMinutePerDevice.HasValue)
        {
            builder.UseSetting("PeerCache:MaxReconnectPerMinutePerDevice", MaxReconnectPerMinutePerDevice.Value.ToString());
        }

        if (EnableHighAvailability)
        {
            builder.UseSetting("HighAvailability:Enabled", "true");
        }

        if (!string.IsNullOrWhiteSpace(HaNodeRole))
        {
            builder.UseSetting("HighAvailability:NodeRole", HaNodeRole);
        }

        if (!string.IsNullOrWhiteSpace(HaInstanceId))
        {
            builder.UseSetting("HighAvailability:InstanceId", HaInstanceId);
        }

        if (!string.IsNullOrWhiteSpace(HaArtifactManifestSha256))
        {
            builder.UseSetting("HighAvailability:ArtifactManifestSha256", HaArtifactManifestSha256);
        }

        if (EnableSoftwareCentreExecution)
        {
            builder.UseSetting("SoftwareCentre:EnableSelfServiceExecution", "true");
        }

        if (EnableBenchmarks)
        {
            builder.UseSetting("Benchmarks:Enabled", "true");
        }

        if (BenchmarkAllowlistedScratchRoots is { Length: > 0 })
        {
            for (var i = 0; i < BenchmarkAllowlistedScratchRoots.Length; i++)
            {
                builder.UseSetting($"Benchmarks:AllowlistedScratchRoots:{i}", BenchmarkAllowlistedScratchRoots[i]);
            }
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        });
    }

    public HttpClient CreateUserClient(
        string userSid,
        string roles,
        string sites,
        string? displayName = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.UserSidHeader, userSid);
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.UserNameHeader, displayName ?? userSid);
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.RolesHeader, roles);
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.SitesHeader, sites);
        return client;
    }

    public HttpClient CreateDeviceClient(string certificateThumbprint)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestingHeaderAuthenticationHandler.DeviceThumbprintHeader, certificateThumbprint);
        return client;
    }
}
