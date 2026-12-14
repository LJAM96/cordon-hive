using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Deployments;
using Hive.Domain.Software;
using Hive.Infrastructure.Repositories;

namespace Hive.Server.Services;

/// <summary>
/// Builds and signs a release's install manifest: which package to download (plus any side files it needs next to
/// it), how to run it silently, which programs must be closed first, and how to verify the result.
/// </summary>
public sealed class SoftwareReleasePublisher
{
    private readonly IDeploymentRepository _deploymentRepository;
    private readonly ISoftwareUpdatePolicyRepository _policyRepository;
    private readonly ReleaseSigningService _signingService;
    private readonly IAuditRepository _auditRepository;
    private readonly TimeProvider _timeProvider;

    public SoftwareReleasePublisher(
        IDeploymentRepository deploymentRepository,
        ISoftwareUpdatePolicyRepository policyRepository,
        ReleaseSigningService signingService,
        IAuditRepository auditRepository,
        TimeProvider timeProvider)
    {
        _deploymentRepository = deploymentRepository;
        _policyRepository = policyRepository;
        _signingService = signingService;
        _auditRepository = auditRepository;
        _timeProvider = timeProvider;
    }

    public async Task<SignedManifestEnvelope> SignAsync(
        SoftwareRelease release,
        SoftwareProduct product,
        IReadOnlyList<string>? extraProtectedProcesses,
        bool rebootAllowed,
        int validDays,
        string actorSid,
        string correlationId,
        CancellationToken ct = default)
    {
        PackageArtifact? package = !string.IsNullOrWhiteSpace(release.PackageSha256)
            ? await _deploymentRepository.GetPackageBySha256Async(release.PackageSha256, ct)
            : null;
        var options = await _policyRepository.GetInstallOptionsAsync(release.ReleaseId, ct);

        string installerType;
        string silentArgs;
        string installProfile;
        if (options is not null)
        {
            installerType = SoftwareInstallerFamilies.InstallerType(options.InstallerFamily);
            silentArgs = options.SilentArgs;
            installProfile = installerType switch
            {
                "MSI" => "validated-msi-no-restart",
                "ZIP" => "validated-portable-folder",
                _ => $"validated-{options.InstallerFamily.ToLowerInvariant()}-silent"
            };
        }
        else
        {
            installerType = package?.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true ? "EXE" : "MSI";
            silentArgs = installerType == "MSI" ? "/qn /norestart" : "/S";
            installProfile = installerType == "MSI" ? "validated-msi-no-restart" : "validated-exe-silent";
        }

        List<SignedManifestFile>? additionalFiles = null;
        if (options is { AdditionalPackageIds.Count: > 0 })
        {
            additionalFiles = new List<SignedManifestFile>(options.AdditionalPackageIds.Count);
            foreach (var packageId in options.AdditionalPackageIds)
            {
                var file = await _deploymentRepository.GetPackageByIdAsync(packageId, ct)
                    ?? throw new InvalidOperationException($"Side file package '{packageId}' no longer exists.");
                additionalFiles.Add(new SignedManifestFile(file.FileName, file.Sha256, file.SizeBytes, ContentUrl(file.Id)));
            }
        }

        var protectedProcesses = product.ProtectedProcessNames
            .Concat(options?.ProtectedProcesses ?? Array.Empty<string>())
            .Concat(extraProtectedProcesses ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Portable tools have no uninstall entry: the agent checks the started program's file version instead.
        var portable = installerType == "ZIP" && options?.Portable is { } spec
            ? new SignedPortableInstall(spec.InstallDir, spec.LaunchExe, spec.ShortcutName)
            : null;
        if (installerType == "ZIP" && portable is null)
        {
            throw new InvalidOperationException("A portable release needs an install folder, program and shortcut name.");
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var manifest = new SignedReleaseManifest(
            release.ReleaseId,
            product.ProductId,
            product.Name,
            release.VersionRaw,
            installerType,
            package?.Sha256 ?? release.PackageSha256 ?? new string('0', 64),
            package?.SizeBytes ?? 0L,
            ContentUrl(package?.Id ?? Guid.Empty),
            silentArgs,
            portable is null ? "SoftwareInventory" : "FileVersion",
            portable is null ? product.MatchPattern : $@"{portable.InstallDir}\{portable.LaunchExe}",
            release.VersionRaw,
            protectedProcesses,
            rebootAllowed,
            installProfile,
            nowUtc,
            nowUtc.AddDays(validDays),
            _signingService.KeyId,
            options is null ? null : package?.FileName,
            additionalFiles,
            portable);

        var envelope = _signingService.SignManifest(manifest);
        await _deploymentRepository.SaveSignedManifestAsync(
            release.ReleaseId, product.ProductId, envelope, actorSid, nowUtc, ct);

        await _auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actorSid,
                "SoftwareReleaseSigned",
                "SoftwareRelease",
                release.ReleaseId.ToString("D"),
                "Success",
                null,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    productId = product.ProductId,
                    version = release.VersionRaw,
                    keyId = envelope.Manifest.KeyId,
                    packageSha256 = envelope.Manifest.PackageSha256,
                    installerType,
                    sideFiles = additionalFiles?.Count ?? 0
                })),
            ct);

        return envelope;
    }

    private static string ContentUrl(Guid packageId) =>
        $"{ProtocolConstants.ApiPrefix}/packages/{packageId:D}/content";
}
