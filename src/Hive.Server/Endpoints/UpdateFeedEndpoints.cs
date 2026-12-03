using System.Text.RegularExpressions;
using Hive.Server.Authentication;

namespace Hive.Server.Endpoints;

public sealed class UpdateFeedOptions
{
    public const string SectionName = "Updates";

    /// <summary>
    /// Folder holding the Velopack release output (releases.win.json + *.nupkg) produced by
    /// scripts/package-installer.ps1. Empty disables the feed. Enrolled agents download from it and apply
    /// updates to the machine-wide app install.
    /// </summary>
    public string? FeedDirectory { get; set; }
}

public static partial class UpdateFeedEndpoints
{
    public static RouteGroupBuilder MapUpdateFeedEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/agent/updates/{fileName}", GetUpdateFile)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);
        return api;
    }

    private static IResult GetUpdateFile(string fileName, Microsoft.Extensions.Options.IOptions<UpdateFeedOptions> options)
    {
        var directory = options.Value.FeedDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !SafeFileName().IsMatch(fileName))
        {
            return Results.NotFound();
        }

        var root = Path.GetFullPath(directory);
        var path = Path.GetFullPath(Path.Combine(root, fileName));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !File.Exists(path))
        {
            return Results.NotFound();
        }

        var contentType = fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? "application/json"
            : "application/octet-stream";
        return Results.File(path, contentType, enableRangeProcessing: true);
    }

    [GeneratedRegex(@"^(releases\.[A-Za-z0-9_-]+\.json|[A-Za-z0-9_-]+-\d+\.\d+\.\d+[A-Za-z0-9.+_-]*-(full|delta)\.nupkg)$")]
    private static partial Regex SafeFileName();
}
