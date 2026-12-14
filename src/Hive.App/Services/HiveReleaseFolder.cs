using System.Text.Json;

namespace Hive.App.Services;

/// <summary>A Velopack release folder (scripts/package-installer.ps1 output) ready to publish.</summary>
public sealed record HiveReleaseFolder(string FeedPath, string PackagePath, string Version, long SizeBytes)
{
    public string Summary => $"Cordon Hive {Version}: {Path.GetFileName(PackagePath)} ({InstallerInspector.FormatBytes(SizeBytes)})";

    public static (HiveReleaseFolder? Release, string? Error) Inspect(string folder, string? publishedVersion)
    {
        try
        {
            folder = folder.Trim().Trim('"');
            var feed = Path.Combine(folder, "releases.win.json");
            if (!File.Exists(feed))
            {
                return (null, "That folder has no releases.win.json. Pick the folder package-installer.ps1 created.");
            }

            using var document = JsonDocument.Parse(File.ReadAllText(feed));
            var newest = document.RootElement.GetProperty("Assets").EnumerateArray()
                .Where(a => string.Equals(a.GetProperty("Type").GetString(), "Full", StringComparison.OrdinalIgnoreCase))
                .Select(a => (Raw: a.GetProperty("Version").GetString() ?? string.Empty, File: a.GetProperty("FileName").GetString() ?? string.Empty))
                .Where(a => System.Version.TryParse(a.Raw, out _))
                .MaxBy(a => System.Version.Parse(a.Raw));
            if (string.IsNullOrEmpty(newest.File))
            {
                return (null, "releases.win.json lists no full package.");
            }

            var package = Path.Combine(folder, newest.File);
            if (!File.Exists(package))
            {
                return (null, $"{newest.File} is missing from the folder.");
            }

            if (System.Version.TryParse(publishedVersion, out var published) && System.Version.Parse(newest.Raw) <= published)
            {
                return (null, $"Version {newest.Raw} isn't newer than the published {published}.");
            }

            return (new HiveReleaseFolder(feed, package, newest.Raw, new FileInfo(package).Length), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, $"Couldn't read the release folder: {ex.Message}");
        }
    }
}
