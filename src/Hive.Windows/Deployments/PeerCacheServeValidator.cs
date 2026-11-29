using Hive.Contracts;
using Hive.Domain.Resilience;

namespace Hive.Windows.Deployments;

public sealed record PeerServeValidationOutcome(
    bool Allowed,
    int HttpStatusCode,
    string ReasonCode,
    string Message,
    Stream? ContentStream = null,
    long ContentLength = 0,
    string? ETag = null);

/// <summary>
/// Data-only E12 cache serving gate: validates mTLS receiver identity, signed grant,
/// replay nonce, online revocation callback, active forensic workload protection, and
/// digest-only immutable cache lookup. Never accepts arbitrary paths or management commands (V40).
/// </summary>
public sealed class PeerCacheServeValidator
{
    private readonly VerifiedPackageCacheStore _cacheStore;
    private readonly string _trustedGrantPublicKeyPem;
    private readonly Guid _localDeviceId;
    private readonly Func<bool?> _isProtectedModeActive;
    private readonly Func<ValidateTransferGrantRequest, CancellationToken, Task<ValidateTransferGrantResponse>>? _onlineGrantValidator;
    private readonly object _nonceLock = new();
    private readonly HashSet<string> _seenNonces = new(StringComparer.Ordinal);
    private readonly Queue<string> _nonceOrder = new();
    private const int MaxTrackedNonces = 4096;

    public PeerCacheServeValidator(
        VerifiedPackageCacheStore cacheStore,
        string trustedGrantPublicKeyPem,
        Guid localDeviceId,
        Func<bool?> isProtectedModeActive,
        Func<ValidateTransferGrantRequest, CancellationToken, Task<ValidateTransferGrantResponse>>? onlineGrantValidator = null)
    {
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedGrantPublicKeyPem);
        _trustedGrantPublicKeyPem = trustedGrantPublicKeyPem;
        _localDeviceId = localDeviceId;
        _isProtectedModeActive = isProtectedModeActive ?? throw new ArgumentNullException(nameof(isProtectedModeActive));
        _onlineGrantValidator = onlineGrantValidator;
    }

    public async Task<PeerServeValidationOutcome> AuthorizeAndOpenReadAsync(
        PackageTransferGrantDto? grant,
        Guid authenticatedReceiverDeviceId,
        string requestedSha256,
        long startOffset,
        long requestedLength,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        if (!PeerCacheNetworkValidator.IsValidSha256Hex(requestedSha256))
        {
            return new PeerServeValidationOutcome(
                false,
                400,
                "invalid_digest_path",
                "Requested package identifier must be a valid 64-character SHA-256 hex digest; arbitrary paths are forbidden.");
        }

        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(requestedSha256);

        // Unknown or active local forensic protection defers peer serving immediately (fail closed).
        var protectionActive = _isProtectedModeActive() ?? true;

        var nonceAlreadySeen = false;
        if (grant is not null && !string.IsNullOrWhiteSpace(grant.Nonce))
        {
            lock (_nonceLock)
            {
                nonceAlreadySeen = _seenNonces.Contains(grant.Nonce);
            }
        }

        if (!_cacheStore.TryGetInfo(normalizedSha, out var cachedInfo) || cachedInfo is null)
        {
            return new PeerServeValidationOutcome(
                false,
                404,
                "digest_not_cached",
                "Requested digest is not present in verified local cache.");
        }

        if (startOffset < 0 || startOffset >= cachedInfo.SizeBytes)
        {
            return new PeerServeValidationOutcome(
                false,
                416,
                "range_not_satisfiable",
                "Requested byte offset is out of range.");
        }

        var effectiveLength = requestedLength <= 0
            ? cachedInfo.SizeBytes - startOffset
            : Math.Min(requestedLength, cachedInfo.SizeBytes - startOffset);
        var endInclusive = startOffset + effectiveLength - 1;

        var eval = PeerTransferPolicyEvaluator.VerifyGrantForServing(
            grant,
            _trustedGrantPublicKeyPem,
            _localDeviceId,
            authenticatedReceiverDeviceId,
            normalizedSha,
            endInclusive,
            protectionActive,
            nonceAlreadySeen,
            nowUtc);

        if (!eval.Eligible)
        {
            var status = eval.ReasonCode == "protected_workload_active" ? 503 : 403;
            return new PeerServeValidationOutcome(false, status, eval.ReasonCode, eval.Message);
        }

        if (_onlineGrantValidator is not null)
        {
            ValidateTransferGrantResponse onlineCheck;
            try
            {
                onlineCheck = await _onlineGrantValidator(
                    new ValidateTransferGrantRequest(
                        grant!.GrantId,
                        authenticatedReceiverDeviceId,
                        normalizedSha,
                        grant.Nonce),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new PeerServeValidationOutcome(
                    false,
                    503,
                    "online_grant_check_failed",
                    $"Online entitlement check failed closed: {ex.Message}");
            }

            if (!onlineCheck.Valid)
            {
                return new PeerServeValidationOutcome(
                    false,
                    403,
                    onlineCheck.ReasonCode,
                    "Transfer grant rejected by online central revocation/entitlement check.");
            }
        }

        lock (_nonceLock)
        {
            if (!_seenNonces.Add(grant!.Nonce))
            {
                return new PeerServeValidationOutcome(
                    false,
                    403,
                    "grant_nonce_replayed",
                    "Transfer grant nonce has already been consumed.");
            }

            _nonceOrder.Enqueue(grant.Nonce);
            while (_nonceOrder.Count > MaxTrackedNonces)
            {
                var evicted = _nonceOrder.Dequeue();
                _seenNonces.Remove(evicted);
            }
        }

        var stream = _cacheStore.OpenReadRange(normalizedSha, startOffset, effectiveLength);
        if (stream is null)
        {
            return new PeerServeValidationOutcome(
                false,
                404,
                "digest_not_cached",
                "Verified digest could not be opened.");
        }

        return new PeerServeValidationOutcome(
            true,
            startOffset > 0 ? 206 : 200,
            "grant_serving_authorized",
            "Serving verified immutable package bytes.",
            stream,
            effectiveLength,
            $"\"{normalizedSha}\"");
    }
}
