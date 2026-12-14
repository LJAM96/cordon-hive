using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Hive.Domain.Software;

namespace Hive.App.Services;

/// <summary>What the admin picked to publish: the installer, the files that must sit beside it, and what it is.</summary>
public sealed record InstallerSelection(
    string MainFile,
    IReadOnlyList<string> SideFiles,
    string Family,
    string Version,
    long TotalBytes,
    string? PortableFolder = null,
    IReadOnlyList<string>? LaunchCandidates = null)
{
    public bool IsPortable => PortableFolder is not null;

    public string Summary
    {
        get
        {
            if (IsPortable)
            {
                return $"Portable folder (no installer): {LaunchCandidates?.Count ?? 0} programs, {InstallerInspector.FormatBytes(TotalBytes)}. Hive copies the whole folder to each PC.";
            }

            var side = SideFiles.Count switch
            {
                0 => string.Empty,
                1 => " + 1 file beside it",
                _ => $" + {SideFiles.Count} files beside it"
            };
            return $"{InstallerInspector.FamilyLabel(Family)}: {Path.GetFileName(MainFile)}{side} ({InstallerInspector.FormatBytes(TotalBytes)})";
        }
    }
}

/// <summary>
/// Works out from a folder (or a single file) which file is the installer, which files it needs beside it, which
/// installer technology it uses (so the right silent switches are used) and its version.
/// </summary>
public static partial class InstallerInspector
{
    // Documentation and shortcuts that often sit in a release folder but aren't part of the install.
    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".txt", ".md", ".url", ".lnk", ".htm", ".html", ".rtf", ".docx", ".log", ".sha256", ".md5"
    };

    [GeneratedRegex(@"(?<!\d)(\d+\.\d+\.\d+(?:\.\d+)?)(?!\d)")]
    private static partial Regex VersionRegex();

    /// <summary>Returns the selection, or an error message the admin can act on.</summary>
    public static (InstallerSelection? Selection, string? Error) Inspect(string path)
    {
        try
        {
            path = path.Trim().Trim('"');
            if (File.Exists(path))
            {
                return Build(path, Array.Empty<string>());
            }

            if (!Directory.Exists(path))
            {
                return (null, "That folder or file can't be found (or you don't have access to it).");
            }

            var files = Directory.GetFiles(path)
                .Where(f => !IgnoredExtensions.Contains(Path.GetExtension(f)))
                .Where(f => (File.GetAttributes(f) & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var installers = files
                .Where(f => Path.GetExtension(f) is var ext &&
                            (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".msi", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (installers.Length == 0)
            {
                return (null, "The folder has no .exe or .msi installer at the top level.");
            }

            // Several programs and none of them an installer: a portable tool (e.g. X-Ways Forensics).
            if (installers.Length > 1 && installers.All(i => DetectFamily(i) == SoftwareInstallerFamilies.Custom))
            {
                return InspectPortable(path);
            }

            if (installers.Length > 1)
            {
                return (null, $"The folder has {installers.Length} installers ({string.Join(", ", installers.Select(Path.GetFileName))}). Pick the installer file itself instead.");
            }

            return Build(installers[0], files.Where(f => !string.Equals(f, installers[0], StringComparison.OrdinalIgnoreCase)).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"Couldn't read the installer: {ex.Message}");
        }
    }

    /// <summary>
    /// Left out of a portable tool's package by default: case data, scratch space, hash databases and per-user
    /// settings that often live inside a tool's folder (X-Ways keeps Cases, Temp, HashDB and WinHex.cfg there).
    /// </summary>
    public const string DefaultPortableExclusions = "Cases, Temp, HashDB, *.cfg";

    /// <summary>True when the relative path is excluded: a top-level folder name, a file name, or a <c>*.ext</c> pattern.</summary>
    public static bool IsExcluded(string relativePath, IReadOnlyList<string> exclusions)
    {
        var parts = relativePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        var name = parts.Length > 0 ? parts[^1] : relativePath;
        foreach (var rule in exclusions)
        {
            if (rule.StartsWith("*.", StringComparison.Ordinal))
            {
                if (name.EndsWith(rule[1..], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (parts.Length > 0 && string.Equals(parts[0], rule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> ParseExclusions(string? text) =>
        (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(r => r.Length > 0 && r.IndexOfAny(new[] { '\\', '/', ':' }) < 0)
            .ToArray();

    /// <summary>The folder's files to publish (relative paths), leaving out the exclusions.</summary>
    public static IReadOnlyList<string> PortableFiles(string folder, IReadOnlyList<string> exclusions) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f))
            .Where(rel => !IsExcluded(rel, exclusions))
            .ToArray();

    /// <summary>Zips the folder's files (minus exclusions) with paths relative to the folder.</summary>
    public static void CreatePortableArchive(string folder, string zipPath, IReadOnlyList<string> exclusions, CancellationToken ct)
    {
        using var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var rel in PortableFiles(folder, exclusions))
        {
            ct.ThrowIfCancellationRequested();
            System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(
                zip, Path.Combine(folder, rel), rel.Replace('\\', '/'), System.IO.Compression.CompressionLevel.Optimal);
        }
    }

    /// <summary>The folder as a portable tool: which program to start, its version, and the size to publish.</summary>
    public static (InstallerSelection? Selection, string? Error) InspectPortable(string folder, string? exclusions = null)
    {
        try
        {
            folder = folder.Trim().Trim('"');
            if (!Directory.Exists(folder))
            {
                return (null, "A portable tool must be a folder.");
            }

            var programs = Directory.GetFiles(folder, "*.exe")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => Path.GetFileNameWithoutExtension(f.Name).EndsWith("64", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.Length)
                .ToArray();
            if (programs.Length == 0)
            {
                return (null, "The folder has no program (.exe) at the top level.");
            }

            var files = PortableFiles(folder, ParseExclusions(exclusions ?? DefaultPortableExclusions));
            if (files.Count > 50_000)
            {
                return (null, "The folder has too many files to publish as one tool.");
            }

            var total = files.Sum(f => new FileInfo(Path.Combine(folder, f)).Length);
            var main = programs[0].FullName;
            return (new InstallerSelection(
                main,
                Array.Empty<string>(),
                SoftwareInstallerFamilies.Portable,
                DetectFileVersion(main),
                total,
                folder,
                programs.Select(p => p.Name).ToArray()), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"Couldn't read the folder: {ex.Message}");
        }
    }

    /// <summary>
    /// A program's file version (what the agent checks after copying a portable tool), e.g. 21.3.0.0 → 21.3.0.
    /// </summary>
    public static string DetectFileVersion(string program)
    {
        var info = FileVersionInfo.GetVersionInfo(program);
        if (info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0 && info.FilePrivatePart == 0)
        {
            return DetectVersion(program);
        }

        return info.FilePrivatePart != 0
            ? $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}"
            : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
    }

    private static (InstallerSelection?, string?) Build(string main, IReadOnlyList<string> side)
    {
        var extension = Path.GetExtension(main);
        if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "Choose an .exe or .msi installer.");
        }

        var family = DetectFamily(main);
        var version = DetectVersion(main);
        var total = new FileInfo(main).Length + side.Sum(f => new FileInfo(f).Length);
        return (new InstallerSelection(main, side, family, version, total), null);
    }

    public static string DetectFamily(string installer)
    {
        if (Path.GetExtension(installer).Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return SoftwareInstallerFamilies.Msi;
        }

        var info = FileVersionInfo.GetVersionInfo(installer);
        if (info.Comments?.Contains("Inno Setup", StringComparison.OrdinalIgnoreCase) == true)
        {
            return SoftwareInstallerFamilies.InnoSetup;
        }

        // Look for each technology's marker near the start of the file (PE section names, stub strings).
        var head = ReadHead(installer, 4 * 1024 * 1024);
        if (head.Contains(".wixburn", StringComparison.Ordinal))
        {
            return SoftwareInstallerFamilies.WixBurn;
        }

        if (head.Contains("Inno Setup", StringComparison.Ordinal))
        {
            return SoftwareInstallerFamilies.InnoSetup;
        }

        if (head.Contains("Nullsoft", StringComparison.Ordinal))
        {
            return SoftwareInstallerFamilies.Nsis;
        }

        return SoftwareInstallerFamilies.Custom;
    }

    /// <summary>The installer's product version, else a version found in its file or folder name.</summary>
    public static string DetectVersion(string installer)
    {
        if (!Path.GetExtension(installer).Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            var info = FileVersionInfo.GetVersionInfo(installer);
            var fromInfo = VersionRegex().Match(info.ProductVersion ?? string.Empty);
            if (fromInfo.Success)
            {
                return fromInfo.Groups[1].Value;
            }
        }

        foreach (var name in new[] { Path.GetFileNameWithoutExtension(installer), Path.GetFileName(Path.GetDirectoryName(installer)) ?? string.Empty })
        {
            var match = VersionRegex().Match(name);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return string.Empty;
    }

    public static string FamilyLabel(string family) => family switch
    {
        SoftwareInstallerFamilies.Msi => "Windows Installer (MSI)",
        SoftwareInstallerFamilies.InnoSetup => "Inno Setup",
        SoftwareInstallerFamilies.WixBurn => "WiX bundle",
        SoftwareInstallerFamilies.Nsis => "NSIS",
        SoftwareInstallerFamilies.Portable => "Portable folder (no installer)",
        _ => "Other installer"
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{Math.Max(1, bytes / 1024)} KB"
    };

    private static string ReadHead(string path, int maxBytes)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[(int)Math.Min(maxBytes, stream.Length)];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }
}
