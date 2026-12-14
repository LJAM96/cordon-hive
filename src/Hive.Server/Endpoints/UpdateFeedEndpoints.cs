using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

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

        // Administrators publish new Hive (app + agent) versions from the app instead of copying files by hand.
        api.MapGet("/updates/feed", GetFeed)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);
        api.MapPut("/updates/feed/{fileName}", PutFeedFile)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);
        return api;
    }

    private const string FeedFileName = "releases.win.json";
    private const long MaxFeedJsonBytes = 1024 * 1024;

    private static IResult GetFeed(HttpContext context, IOptions<UpdateFeedOptions> options)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || !actor.HasRole(HiveRole.Administrator))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only Administrators can manage Hive updates.");
        }

        var directory = options.Value.FeedDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Results.Ok(new HiveUpdateFeedDto(null, Array.Empty<string>(), false));
        }

        var files = Directory.GetFiles(directory).Select(Path.GetFileName).OfType<string>()
            .Where(f => SafeFileName().IsMatch(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return Results.Ok(new HiveUpdateFeedDto(ReadFeedVersion(Path.Combine(directory, FeedFileName)), files, IsWritable(directory)));
    }

    /// <summary>
    /// Stores one feed file. Packages are uploaded first; the feed JSON last, and only if every package it lists is
    /// present with the listed SHA-256 and its version is newer than the current feed (no accidental downgrades).
    /// </summary>
    private static async Task<IResult> PutFeedFile(
        string fileName,
        HttpContext context,
        IOptions<UpdateFeedOptions> options,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || !actor.HasRole(HiveRole.Administrator))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only Administrators can publish Hive updates.");
        }

        var directory = options.Value.FeedDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Update feed not configured", "The server has no update feed folder.");
        }

        var isFeed = string.Equals(fileName, FeedFileName, StringComparison.Ordinal);
        if (!isFeed && !PackageFileName().IsMatch(fileName))
        {
            return HiveApiEndpoints.ValidationProblem($"Only {FeedFileName} and CordonHive-<version>-full.nupkg can be published.");
        }

        if (!IsWritable(directory))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Update feed is read-only", "The server can't write to its update feed folder.");
        }

        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = isFeed ? MaxFeedJsonBytes : null;
        }

        var target = Path.Combine(directory, fileName);
        var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.upload");
        string sha256;
        long size;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await context.Request.Body.CopyToAsync(output, cancellationToken);
            }

            size = new FileInfo(temp).Length;
            sha256 = await HashAsync(temp, cancellationToken);
            if (size == 0 || (context.Request.ContentLength is long declared && declared != size))
            {
                return HiveApiEndpoints.ValidationProblem("The upload was empty or incomplete.");
            }

            if (isFeed)
            {
                var problem = await ValidateFeedAsync(temp, directory, cancellationToken);
                if (problem is not null)
                {
                    return HiveApiEndpoints.ValidationProblem(problem);
                }
            }

            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                isFeed ? "HiveUpdatePublished" : "HiveUpdatePackageUploaded",
                "HiveUpdateFeed",
                fileName,
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                timeProvider.GetUtcNow(),
                JsonSerializer.Serialize(new { fileName, sha256, size, version = isFeed ? ReadFeedVersion(target) : null })),
            cancellationToken);

        return Results.Ok(new HiveUpdateFeedDto(ReadFeedVersion(Path.Combine(directory, FeedFileName)), new[] { fileName }, true));
    }

    private static async Task<string?> ValidateFeedAsync(string candidate, string directory, CancellationToken ct)
    {
        List<(Version Version, string File, string Sha)> fulls;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(candidate, ct));
            fulls = document.RootElement.GetProperty("Assets").EnumerateArray()
                .Where(a => string.Equals(a.GetProperty("Type").GetString(), "Full", StringComparison.OrdinalIgnoreCase))
                .Select(a => (
                    Version: Version.TryParse(a.GetProperty("Version").GetString(), out var v) ? v : new Version(0, 0),
                    File: a.GetProperty("FileName").GetString() ?? string.Empty,
                    Sha: a.GetProperty("SHA256").GetString() ?? string.Empty))
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return $"{FeedFileName} isn't a Velopack release feed.";
        }

        if (fulls.Count == 0)
        {
            return $"{FeedFileName} lists no full package.";
        }

        foreach (var (_, file, sha) in fulls)
        {
            var path = Path.Combine(directory, file);
            if (!PackageFileName().IsMatch(file) || !File.Exists(path))
            {
                return $"Upload {file} before publishing the feed.";
            }

            if (!string.Equals(await HashAsync(path, ct), sha, StringComparison.OrdinalIgnoreCase))
            {
                return $"{file} on the server doesn't match the SHA-256 in {FeedFileName}.";
            }
        }

        var newest = fulls.Max(f => f.Version)!;
        if (Version.TryParse(ReadFeedVersion(Path.Combine(directory, FeedFileName)), out var current) && newest < current)
        {
            return $"Version {newest} is older than the published {current}.";
        }

        return null;
    }

    private static string? ReadFeedVersion(string feedPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(feedPath));
            return document.RootElement.GetProperty("Assets").EnumerateArray()
                .Where(a => string.Equals(a.GetProperty("Type").GetString(), "Full", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.GetProperty("Version").GetString())
                .Where(v => v is not null)
                .MaxBy(v => Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0));
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static IResult GetUpdateFile(string fileName, IOptions<UpdateFeedOptions> options)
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

    [GeneratedRegex(@"^CordonHive-\d+\.\d+\.\d+-full\.nupkg$")]
    private static partial Regex PackageFileName();

    [GeneratedRegex(@"^(releases\.[A-Za-z0-9_-]+\.json|[A-Za-z0-9_-]+-\d+\.\d+\.\d+[A-Za-z0-9.+_-]*-(full|delta)\.nupkg)$")]
    private static partial Regex SafeFileName();
}
