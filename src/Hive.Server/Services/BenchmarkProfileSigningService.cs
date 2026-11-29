using System.Security.Cryptography;
using Hive.Contracts;
using Hive.Domain.Benchmarks;
using Microsoft.Extensions.Options;

namespace Hive.Server.Services;

public sealed class BenchmarkOptions
{
    public const string SectionName = "Benchmarks";

    public bool Enabled { get; set; }

    public string? PrivateKeyPem { get; set; }

    public string? PublicKeyPem { get; set; }

    public string[] AllowlistedScratchRoots { get; set; } = [@"C:\ProgramData\Cordon\Hive\BenchmarkScratch"];
}

/// <summary>
/// Signs versioned synthetic benchmark profiles using ECDSA P-256 + SHA-256 (FR20, V36).
/// </summary>
public sealed class BenchmarkProfileSigningService
{
    private readonly string _privateKeyPem;

    public BenchmarkProfileSigningService(IOptions<BenchmarkOptions> options)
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
            KeyId = BenchmarkProfileCrypto.ComputeKeyId(PublicKeyPem);
        }
        else
        {
            var (privatePem, publicPem, keyId) = BenchmarkProfileCrypto.CreateSigningKeyPair();
            _privateKeyPem = privatePem;
            PublicKeyPem = publicPem;
            KeyId = keyId;
        }
    }

    public string PublicKeyPem { get; }
    public string KeyId { get; }

    public SignedBenchmarkProfileEnvelopeDto Sign(BenchmarkProfileDto profile) =>
        BenchmarkProfileCrypto.Sign(profile with { KeyId = KeyId }, _privateKeyPem, PublicKeyPem);
}
