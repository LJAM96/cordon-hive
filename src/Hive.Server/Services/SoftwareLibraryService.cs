using System.Text;
using System.Text.RegularExpressions;
using Hive.Domain.Software;
using Hive.Infrastructure.Repositories;

namespace Hive.Server.Services;

/// <summary>
/// Keeps the package store laid out by tool, so it is also readable by people browsing the share:
/// <c>{tool}/current/{version}/{installer files}</c> for the version PCs are on,
/// <c>{tool}/pending/{version}/...</c> for a submitted update waiting for an approver to release it, and
/// <c>{tool}/archive/{version}/...</c> for every earlier or withdrawn version, kept for rollback. Each version folder
/// is a complete installer set (main package plus any side files). Nothing is ever deleted here.
/// </summary>
public sealed partial class SoftwareLibraryService
{
    public const string CurrentFolder = "current";
    public const string ArchiveFolder = "archive";
    public const string PendingFolder = "pending";

    private readonly ISoftwareRepository _softwareRepository;
    private readonly ISoftwareUpdatePolicyRepository _policyRepository;
    private readonly IDeploymentRepository _deploymentRepository;
    private readonly IPackageArtifactStore _store;
    private readonly ILogger<SoftwareLibraryService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SoftwareLibraryService(
        ISoftwareRepository softwareRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        IDeploymentRepository deploymentRepository,
        IPackageArtifactStore store,
        ILogger<SoftwareLibraryService> logger)
    {
        _softwareRepository = softwareRepository;
        _policyRepository = policyRepository;
        _deploymentRepository = deploymentRepository;
        _store = store;
        _logger = logger;
    }

    /// <summary>Folder name for a tool, e.g. "X-Ways Forensics" becomes "x-ways-forensics".</summary>
    public static string ToolFolder(string productName)
    {
        var slug = NonFolderCharacters().Replace(productName.Trim().ToLowerInvariant(), "-").Trim('-', '.');
        return string.IsNullOrEmpty(slug) ? "tool" : slug;
    }

    /// <summary>Where a release's packages belong, or null for drafts that were replaced before being released.</summary>
    public static string? FolderFor(SoftwareRelease release, SoftwareRelease? current, VersionScheme scheme)
    {
        if (current is not null && release.ReleaseId == current.ReleaseId)
        {
            return CurrentFolder;
        }

        if (release.ApprovalState == ReleaseApprovalState.Draft)
        {
            // Waiting to be released, unless an approved newer version overtook it.
            return current is null ||
                   SoftwareVersionComparer.Compare(release.VersionRaw, current.VersionRaw, scheme) == VersionComparisonOutcome.Newer
                ? PendingFolder
                : ArchiveFolder;
        }

        return ArchiveFolder;
    }

    /// <summary>Files every package of the given tool (or of all tools) where it belongs. Best effort; never throws.</summary>
    public async Task OrganizeAsync(Guid? productId = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var products = productId is { } id
                ? (await _softwareRepository.GetProductByIdAsync(id, ct)) is { } one ? [one] : []
                : await _softwareRepository.ListProductsAsync(ct);
            foreach (var product in products)
            {
                try
                {
                    await OrganizeProductAsync(product, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not organise the package folder for {Product}.", product.Name);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OrganizeProductAsync(SoftwareProduct product, CancellationToken ct)
    {
        var releases = await _softwareRepository.ListReleasesAsync(product.ProductId, ct);
        var current = SoftwareUpdateRolloutService.CurrentApprovedOf(releases);
        var tool = ToolFolder(product.Name);
        var placed = new HashSet<Guid>();

        // The current release first, so a package shared with another release stays with the current one.
        foreach (var release in releases
                     .OrderByDescending(r => current is not null && r.ReleaseId == current.ReleaseId)
                     .ThenByDescending(r => r.CreatedAtUtc))
        {
            var folder = FolderFor(release, current, product.VersionScheme);
            if (folder is null)
            {
                continue;
            }

            foreach (var package in await PackagesOfAsync(release, ct))
            {
                if (!placed.Add(package.Id))
                {
                    continue;
                }

                var destination = $"{tool}/{folder}/{SafeName(release.VersionRaw)}/{SafeName(package.FileName)}";
                await PlaceAsync(package.Id, package.StoragePath, destination, ct);
            }
        }
    }

    private async Task<IReadOnlyList<Hive.Domain.Deployments.PackageArtifact>> PackagesOfAsync(
        SoftwareRelease release,
        CancellationToken ct)
    {
        var packages = new List<Hive.Domain.Deployments.PackageArtifact>();
        if (!string.IsNullOrWhiteSpace(release.PackageSha256) &&
            await _deploymentRepository.GetPackageBySha256Async(release.PackageSha256, ct) is { } main)
        {
            packages.Add(main);
        }

        var options = await _policyRepository.GetInstallOptionsAsync(release.ReleaseId, ct);
        foreach (var extraId in options?.AdditionalPackageIds ?? [])
        {
            if (await _deploymentRepository.GetPackageByIdAsync(extraId, ct) is { } extra)
            {
                packages.Add(extra);
            }
        }

        return packages;
    }

    private async Task PlaceAsync(Guid packageId, string storagePath, string destination, CancellationToken ct)
    {
        var located = _store.Locate(storagePath);
        if (located is null)
        {
            _logger.LogWarning("Package {PackageId} is missing from the store ({Path}).", packageId, storagePath);
            return;
        }

        if (string.Equals(_store.RelativePath(located), destination, StringComparison.Ordinal))
        {
            if (!string.Equals(located, storagePath, StringComparison.Ordinal))
            {
                await _deploymentRepository.UpdatePackageStoragePathAsync(packageId, located, ct);
            }

            return;
        }

        var moved = _store.Move(located, destination);
        try
        {
            await _deploymentRepository.UpdatePackageStoragePathAsync(packageId, moved, ct);
        }
        catch
        {
            // Keep the file where the database says it is.
            _store.Move(moved, _store.RelativePath(located));
            throw;
        }

        _logger.LogInformation("Filed package {PackageId} at {Destination}.", packageId, _store.RelativePath(moved));
    }

    /// <summary>A file or folder name safe on both Windows shares and Linux.</summary>
    internal static string SafeName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            builder.Append(ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(ch) ? '_' : ch);
        }

        var safe = builder.ToString().Trim('.', ' ');
        return safe.Length == 0 ? "unnamed" : safe;
    }

    [GeneratedRegex("[^a-z0-9.]+")]
    private static partial Regex NonFolderCharacters();
}

/// <summary>Files existing packages by tool shortly after start-up (e.g. after the store was moved or remounted).</summary>
public sealed class SoftwareLibraryStartupService(SoftwareLibraryService library, ILogger<SoftwareLibraryStartupService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            await library.OrganizeAsync(ct: stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Organising the package store at start-up failed.");
        }
    }
}
