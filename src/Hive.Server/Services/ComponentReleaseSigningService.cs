using System.Security.Cryptography;
using Hive.Contracts;
using Hive.Domain.Lifecycle;
using Microsoft.Extensions.Options;

namespace Hive.Server.Services;

public sealed class ComponentSigningOptions
{
    public const string SectionName = "ComponentSigning";

    public string? PrivateKeyPem { get; set; }

    public string? PublicKeyPem { get; set; }

    public List<string> AdditionalTrustedPublicKeyPems { get; set; } = new();

    public List<string> RevokedKeyIds { get; set; } = new();
}

/// <summary>
/// Independent ECDSA P-256 + SHA-256 manifest signer and offline trust-bundle provider for
/// Hive component releases (FR19, V28), isolated from P5's <see cref="ReleaseSigningService"/>.
/// </summary>
public sealed class ComponentReleaseSigningService
{
    private static readonly TimeSpan TrustBundleValidity = TimeSpan.FromDays(30);

    private readonly string _privateKeyPem;
    private readonly IReadOnlyList<string> _trustedPublicKeyPems;
    private readonly IReadOnlyList<string> _revokedKeyIds;

    public ComponentReleaseSigningService(IOptions<ComponentSigningOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Value;

        if (!string.IsNullOrWhiteSpace(opts.PrivateKeyPem))
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(opts.PrivateKeyPem);
            _privateKeyPem = opts.PrivateKeyPem.Trim();
            PublicKeyPem = (!string.IsNullOrWhiteSpace(opts.PublicKeyPem)
                ? opts.PublicKeyPem
                : ecdsa.ExportSubjectPublicKeyInfoPem()).Trim();
            KeyId = ComponentManifestCrypto.ComputeKeyId(PublicKeyPem);
        }
        else
        {
            var (privatePem, publicPem, keyId) = ComponentManifestCrypto.CreateSigningKeyPair();
            _privateKeyPem = privatePem;
            PublicKeyPem = publicPem.Trim();
            KeyId = keyId;
        }

        _trustedPublicKeyPems = new[] { PublicKeyPem }
            .Concat(opts.AdditionalTrustedPublicKeyPems ?? Enumerable.Empty<string>())
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(static k => k.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        _revokedKeyIds = (opts.RevokedKeyIds ?? Enumerable.Empty<string>())
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string KeyId { get; }

    public string PublicKeyPem { get; }

    public SignedComponentManifestEnvelopeDto SignManifest(ComponentReleaseManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var boundManifest = string.Equals(manifest.KeyId, KeyId, StringComparison.OrdinalIgnoreCase)
            ? manifest
            : manifest with { KeyId = KeyId };
        return ComponentManifestCrypto.Sign(boundManifest, _privateKeyPem, PublicKeyPem);
    }

    public OfflineTrustBundleDto GetTrustBundle(DateTimeOffset utcNow) =>
        new(
            BundleVersion: $"1.0-{KeyId}",
            IssuedAtUtc: utcNow,
            ExpiresAtUtc: utcNow.Add(TrustBundleValidity),
            TrustedPublicKeyPems: _trustedPublicKeyPems,
            RevokedKeyIds: _revokedKeyIds);
}
