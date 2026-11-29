using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Domain.Resilience;

namespace Hive.Windows.Deployments;

public interface IPeerTransferGateway
{
    Task<TransferGrantIssuanceResponse> RequestTransferGrantAsync(
        RequestTransferGrantRequest request,
        CancellationToken cancellationToken = default);

    Task ReportTransferEventAsync(
        ReportTransferEventRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record PeerAssistedDownloadResult(
    bool Success,
    bool UsedPeerSource,
    bool UsedCentralFallback,
    string ReasonCode,
    string? DestinationPath,
    long BytesOnDisk,
    string? ActualSha256,
    Guid? PeerSourceDeviceId,
    string Message);

/// <summary>
/// Orchestrates optional E12 peer-assisted package retrieval with mandatory independent
/// signed-manifest &amp; whole-file SHA-256 verification, automatic corrupt-peer quarantine reporting,
/// and seamless central HTTPS fallback (V40).
/// </summary>
public sealed class PeerAssistedPackageDownloader
{
    public const string TransferGrantHeaderName = "X-Hive-Transfer-Grant";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int BufferSize = 81920;

    private readonly HttpClient _peerHttpClient;
    private readonly ResumablePackageDownloader _centralDownloader;
    private readonly IPeerTransferGateway _gateway;
    private readonly string? _trustedGrantPublicKeyPem;

    public PeerAssistedPackageDownloader(
        HttpClient peerHttpClient,
        ResumablePackageDownloader centralDownloader,
        IPeerTransferGateway gateway,
        string? trustedGrantPublicKeyPem = null)
    {
        _peerHttpClient = peerHttpClient ?? throw new ArgumentNullException(nameof(peerHttpClient));
        _centralDownloader = centralDownloader ?? throw new ArgumentNullException(nameof(centralDownloader));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _trustedGrantPublicKeyPem = trustedGrantPublicKeyPem;
    }

    public async Task<PeerAssistedDownloadResult> DownloadAsync(
        Guid packageId,
        Uri centralPackageUri,
        string destinationPath,
        SignedManifestEnvelope signedManifest,
        string trustedManifestPublicKeyPem,
        string securityZone,
        bool peerCacheEnabled,
        bool isMeteredConnection,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(centralPackageUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(signedManifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedManifestPublicKeyPem);

        // Cache presence or peer transfer never bypasses central signed-manifest approval.
        if (!ReleaseManifestCrypto.Verify(signedManifest, out var manifestReason, trustedManifestPublicKeyPem, nowUtc))
        {
            return new PeerAssistedDownloadResult(
                Success: false,
                UsedPeerSource: false,
                UsedCentralFallback: false,
                ReasonCode: manifestReason,
                DestinationPath: null,
                BytesOnDisk: 0,
                ActualSha256: null,
                PeerSourceDeviceId: null,
                Message: $"Release manifest verification failed fail-closed ({manifestReason}).");
        }

        var expectedSha256 = signedManifest.Manifest.PackageSha256;
        if (!PeerCacheNetworkValidator.IsValidSha256Hex(expectedSha256))
        {
            return new PeerAssistedDownloadResult(
                Success: false,
                UsedPeerSource: false,
                UsedCentralFallback: false,
                ReasonCode: "invalid_manifest_sha256",
                DestinationPath: null,
                BytesOnDisk: 0,
                ActualSha256: null,
                PeerSourceDeviceId: null,
                Message: "Manifest PackageSha256 is invalid.");
        }

        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(expectedSha256);

        if (!peerCacheEnabled || isMeteredConnection)
        {
            var direct = await _centralDownloader.DownloadAsync(centralPackageUri, destinationPath, normalizedSha, cancellationToken)
                .ConfigureAwait(false);
            return new PeerAssistedDownloadResult(
                direct.Success,
                UsedPeerSource: false,
                UsedCentralFallback: false,
                direct.ReasonCode,
                direct.DestinationPath,
                direct.BytesOnDisk,
                direct.ActualSha256,
                PeerSourceDeviceId: null,
                direct.Message);
        }

        TransferGrantIssuanceResponse grantResponse;
        try
        {
            grantResponse = await _gateway.RequestTransferGrantAsync(
                new RequestTransferGrantRequest(packageId, normalizedSha, securityZone, isMeteredConnection),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await FallbackToCentralAsync(
                packageId,
                centralPackageUri,
                destinationPath,
                normalizedSha,
                Guid.Empty,
                Guid.Empty,
                "grant_request_error",
                $"Grant request failed ({ex.Message}); fell back to central HTTPS.",
                quarantineSuggested: false,
                cancellationToken).ConfigureAwait(false);
        }

        if (!grantResponse.PeerEligible || grantResponse.Grant is null)
        {
            var central = await _centralDownloader.DownloadAsync(centralPackageUri, destinationPath, normalizedSha, cancellationToken)
                .ConfigureAwait(false);
            return new PeerAssistedDownloadResult(
                central.Success,
                UsedPeerSource: false,
                UsedCentralFallback: true,
                central.Success ? "central_fallback_success" : central.ReasonCode,
                central.DestinationPath,
                central.BytesOnDisk,
                central.ActualSha256,
                PeerSourceDeviceId: null,
                $"Peer ineligible ({grantResponse.ReasonCode}); central download: {central.Message}");
        }

        var grant = grantResponse.Grant;
        if (!string.IsNullOrWhiteSpace(_trustedGrantPublicKeyPem) &&
            !TransferGrantCrypto.Verify(grant, _trustedGrantPublicKeyPem, out var grantSigReason))
        {
            return await FallbackToCentralAsync(
                packageId,
                centralPackageUri,
                destinationPath,
                normalizedSha,
                grant.GrantId,
                grant.SourceDeviceId,
                grantSigReason,
                $"Peer transfer grant failed signature check ({grantSigReason}); fell back to central HTTPS.",
                quarantineSuggested: false,
                cancellationToken).ConfigureAwait(false);
        }

        if (!PeerCacheNetworkValidator.TryValidateCacheEndpointUri(grant.SourceEndpointUri, out var normalizedBaseUri, out var endpointReason))
        {
            return await FallbackToCentralAsync(
                packageId,
                centralPackageUri,
                destinationPath,
                normalizedSha,
                grant.GrantId,
                grant.SourceDeviceId,
                endpointReason,
                $"Peer source endpoint rejected ({endpointReason}); fell back to central HTTPS.",
                quarantineSuggested: false,
                cancellationToken).ConfigureAwait(false);
        }

        var peerUri = new Uri($"{normalizedBaseUri}/peer-cache/v1/packages/{normalizedSha}");
        var sw = Stopwatch.StartNew();
        var peerOutcome = await DownloadFromPeerAsync(peerUri, destinationPath, grant, normalizedSha, cancellationToken)
            .ConfigureAwait(false);
        sw.Stop();

        if (peerOutcome.Success)
        {
            await SafeReportEventAsync(
                new ReportTransferEventRequest(
                    grant.GrantId,
                    grant.SourceDeviceId,
                    packageId,
                    normalizedSha,
                    peerOutcome.BytesOnDisk,
                    sw.ElapsedMilliseconds,
                    UsedCentralFallback: false,
                    Outcome: "Completed",
                    ReasonCode: "peer_verified",
                    QuarantineSourceSuggested: false),
                cancellationToken).ConfigureAwait(false);

            return new PeerAssistedDownloadResult(
                Success: true,
                UsedPeerSource: true,
                UsedCentralFallback: false,
                ReasonCode: "peer_verified",
                DestinationPath: peerOutcome.DestinationPath,
                BytesOnDisk: peerOutcome.BytesOnDisk,
                ActualSha256: peerOutcome.ActualSha256,
                PeerSourceDeviceId: grant.SourceDeviceId,
                Message: peerOutcome.Message);
        }

        var quarantineSuggested = string.Equals(peerOutcome.ReasonCode, "sha256_mismatch", StringComparison.OrdinalIgnoreCase);
        return await FallbackToCentralAsync(
            packageId,
            centralPackageUri,
            destinationPath,
            normalizedSha,
            grant.GrantId,
            grant.SourceDeviceId,
            peerOutcome.ReasonCode,
            $"Peer download failed ({peerOutcome.ReasonCode}); fell back to central HTTPS.",
            quarantineSuggested,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PackageDownloadResult> DownloadFromPeerAsync(
        Uri peerUri,
        string destinationPath,
        PackageTransferGrantDto grant,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var fullDestination = Path.GetFullPath(destinationPath);
        var partPath = $"{fullDestination}.peer.part";
        var parentDir = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, peerUri);
            // Send grant strictly in HTTP header, never in URL query string.
            request.Headers.Add(TransferGrantHeaderName, JsonSerializer.Serialize(grant, JsonOptions));

            using var response = await _peerHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new PackageDownloadResult(
                    false,
                    response.StatusCode == HttpStatusCode.ServiceUnavailable ? "peer_deferred_or_busy" : "peer_http_error",
                    null,
                    0,
                    null,
                    $"Peer cache returned HTTP {(int)response.StatusCode}.");
            }

            await using (var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
            {
                await responseStream.CopyToAsync(fileStream, BufferSize, cancellationToken).ConfigureAwait(false);
                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            string actualSha256;
            long totalBytes;
            await using (var hashStream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true))
            {
                totalBytes = hashStream.Length;
                var hashBytes = await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false);
                actualSha256 = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                return new PackageDownloadResult(
                    false,
                    "sha256_mismatch",
                    null,
                    0,
                    actualSha256,
                    $"Peer bytes SHA-256 '{actualSha256}' mismatched expected '{expectedSha256}'.");
            }

            File.Move(partPath, fullDestination, overwrite: true);
            return new PackageDownloadResult(true, "peer_verified", fullDestination, totalBytes, actualSha256, "Peer package verified.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(partPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            return new PackageDownloadResult(false, "peer_transport_error", null, 0, null, ex.Message);
        }
    }

    private async Task<PeerAssistedDownloadResult> FallbackToCentralAsync(
        Guid packageId,
        Uri centralPackageUri,
        string destinationPath,
        string expectedSha256,
        Guid grantId,
        Guid sourceDeviceId,
        string peerFailureReason,
        string summaryPrefix,
        bool quarantineSuggested,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var centralResult = await _centralDownloader
            .DownloadAsync(centralPackageUri, destinationPath, expectedSha256, cancellationToken)
            .ConfigureAwait(false);
        sw.Stop();

        var outcome = quarantineSuggested
            ? "CorruptHash"
            : centralResult.Success ? "FallbackCompleted" : "Failed";

        await SafeReportEventAsync(
            new ReportTransferEventRequest(
                grantId,
                sourceDeviceId,
                packageId,
                expectedSha256,
                centralResult.BytesOnDisk,
                sw.ElapsedMilliseconds,
                UsedCentralFallback: true,
                Outcome: outcome,
                ReasonCode: peerFailureReason,
                QuarantineSourceSuggested: quarantineSuggested),
            cancellationToken).ConfigureAwait(false);

        return new PeerAssistedDownloadResult(
            centralResult.Success,
            UsedPeerSource: false,
            UsedCentralFallback: true,
            centralResult.Success ? "central_fallback_success" : centralResult.ReasonCode,
            centralResult.DestinationPath,
            centralResult.BytesOnDisk,
            centralResult.ActualSha256,
            PeerSourceDeviceId: sourceDeviceId == Guid.Empty ? null : sourceDeviceId,
            $"{summaryPrefix} ({centralResult.Message})");
    }

    private async Task SafeReportEventAsync(ReportTransferEventRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await _gateway.ReportTransferEventAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Reporting transfer telemetry must not abort an otherwise verified central download.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of corrupt temporary file.
        }
    }
}
