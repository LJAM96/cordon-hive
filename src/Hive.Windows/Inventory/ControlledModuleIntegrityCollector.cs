using System.Diagnostics;
using System.Security.Cryptography;
using Hive.Contracts;

namespace Hive.Windows.Inventory;

public sealed record ControlledModuleTarget(
    string ModuleName,
    string RelativePath,
    long? MaxFileSizeBytes = null);

public sealed record ControlledModuleCollectionOptions(
    IReadOnlyList<string> AllowlistedRoots,
    long DefaultMaxFileSizeBytes = 100L * 1024L * 1024L,
    int MaxFilesPerRun = 50);

/// <summary>
/// Read-only controlled executable/module SHA-256 and version inspector (FR25, V34).
/// Strict allowlisted roots only, rejects UNC/traversal/removable drives, enforces size/count budgets,
/// and never repairs or overwrites target files.
/// </summary>
public sealed class ControlledModuleIntegrityCollector
{
    private const int BufferSize = 81920;

    public IReadOnlyList<ObservedModuleDto> InspectModules(
        ControlledModuleCollectionOptions options,
        IReadOnlyList<ControlledModuleTarget> targets,
        DateTimeOffset observedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(targets);

        var maxFiles = Math.Clamp(options.MaxFilesPerRun, 1, 500);
        var defaultMaxBytes = Math.Max(1L, options.DefaultMaxFileSizeBytes);

        var normalizedRoots = options.AllowlistedRoots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Where(r => !IsUncOrTraversal(r) && !IsRemovableDrive(r))
            .Select(r => AppendDirSeparator(Path.GetFullPath(r)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var results = new List<ObservedModuleDto>(targets.Count);
        var filesReadCount = 0;

        foreach (var target in targets)
        {
            if (target is null || string.IsNullOrWhiteSpace(target.ModuleName))
            {
                continue;
            }

            var moduleName = target.ModuleName.Trim();
            if (string.IsNullOrWhiteSpace(target.RelativePath) ||
                IsUncOrTraversal(target.RelativePath) ||
                Path.IsPathRooted(target.RelativePath.Trim()))
            {
                results.Add(new ObservedModuleDto(
                    moduleName,
                    null,
                    null,
                    null,
                    "RejectedPath",
                    observedAtUtc));
                continue;
            }

            if (filesReadCount >= maxFiles)
            {
                results.Add(new ObservedModuleDto(
                    moduleName,
                    null,
                    null,
                    null,
                    "BudgetExceeded",
                    observedAtUtc));
                continue;
            }

            string? resolvedFile = null;
            foreach (var root in normalizedRoots)
            {
                var candidate = Path.GetFullPath(Path.Combine(root, target.RelativePath.Trim()));
                if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(candidate))
                {
                    resolvedFile = candidate;
                    break;
                }
            }

            if (resolvedFile is null)
            {
                results.Add(new ObservedModuleDto(
                    moduleName,
                    null,
                    null,
                    null,
                    "Missing",
                    observedAtUtc));
                continue;
            }

            var maxAllowedBytes = target.MaxFileSizeBytes.HasValue
                ? Math.Min(defaultMaxBytes, Math.Max(1L, target.MaxFileSizeBytes.Value))
                : defaultMaxBytes;

            try
            {
                var info = new FileInfo(resolvedFile);
                if (info.Length > maxAllowedBytes)
                {
                    results.Add(new ObservedModuleDto(
                        moduleName,
                        null,
                        null,
                        null,
                        "FileSizeLimitExceeded",
                        observedAtUtc));
                    continue;
                }

                filesReadCount++;
                string shaHex;
                using (var fs = new FileStream(resolvedFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize, useAsync: false))
                {
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[BufferSize];
                    int read;
                    long totalRead = 0;
                    while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalRead += read;
                        if (totalRead > maxAllowedBytes)
                        {
                            totalRead = -1;
                            break;
                        }

                        hasher.AppendData(buffer, 0, read);
                    }

                    if (totalRead < 0)
                    {
                        results.Add(new ObservedModuleDto(
                            moduleName,
                            null,
                            null,
                            null,
                            "FileSizeLimitExceeded",
                            observedAtUtc));
                        continue;
                    }

                    shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                }

                var version = FileVersionInfo.GetVersionInfo(resolvedFile).FileVersion;
                results.Add(new ObservedModuleDto(
                    moduleName,
                    string.IsNullOrWhiteSpace(version) ? "0.0.0.0" : version.Trim(),
                    shaHex,
                    null,
                    "ControlledModuleRead",
                    observedAtUtc));
            }
            catch
            {
                results.Add(new ObservedModuleDto(
                    moduleName,
                    null,
                    null,
                    null,
                    "UnknownError",
                    observedAtUtc));
            }
        }

        return results;
    }

    private static bool IsUncOrTraversal(string rawPath)
    {
        var trimmed = rawPath.Trim();
        return trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
               trimmed.StartsWith("//", StringComparison.Ordinal) ||
               trimmed.Contains("..", StringComparison.Ordinal);
    }

    private static bool IsRemovableDrive(string rawPath)
    {
        try
        {
            var full = Path.GetFullPath(rawPath.Trim());
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root))
            {
                return true;
            }

            return new DriveInfo(root).DriveType == DriveType.Removable;
        }
        catch
        {
            return true;
        }
    }

    private static string AppendDirSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
}
