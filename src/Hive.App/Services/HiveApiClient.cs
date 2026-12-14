using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hive.Contracts;

namespace Hive.App.Services;

public enum ApiErrorKind
{
    None,
    Unauthorized,
    Forbidden,
    Offline,
    Conflict,
    BadRequest,
    ServerError,
    InvalidResponse
}

public sealed record ApiResult<T>(
    bool IsSuccess,
    T? Value,
    ApiErrorKind ErrorKind,
    HttpStatusCode? StatusCode,
    string? ErrorMessage)
{
    public static ApiResult<T> Success(T value, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(true, value, ApiErrorKind.None, statusCode, null);

    public static ApiResult<T> Failure(
        ApiErrorKind errorKind,
        string errorMessage,
        HttpStatusCode? statusCode = null) =>
        new(false, default, errorKind, statusCode, errorMessage);
}

public sealed record WorkstationProfileResponse(string? Alias, string AssignmentMode, string? AssignedUserSid);

public sealed class HiveApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AppSettings _settings;
    private readonly DpapiTokenStore _tokenStore;
    private readonly HttpClient _httpClient;
    // Installer uploads run for many minutes, so they use a client without the normal request timeout.
    private readonly HttpClient _uploadClient;
    private readonly object _tokenLock = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _refreshExpiresAtUtc;

    public bool HasStoredSession
    {
        get
        {
            lock (_tokenLock)
            {
                return (!string.IsNullOrWhiteSpace(_accessToken) || !string.IsNullOrWhiteSpace(_refreshToken)) &&
                       _refreshExpiresAtUtc > DateTimeOffset.UtcNow;
            }
        }
    }

    public HiveApiClient(AppSettings settings, DpapiTokenStore? tokenStore = null)
    {
        _settings = settings;
        _tokenStore = tokenStore ?? new DpapiTokenStore();

        var handler = new HttpClientHandler
        {
            UseDefaultCredentials = true,
            PreAuthenticate = true
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(_settings.RequestTimeoutSeconds, 3, 120))
        };
        _uploadClient = new HttpClient(
            new HttpClientHandler { UseDefaultCredentials = true, PreAuthenticate = true },
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        RestoreSessionFromStore();
    }

    public Task<bool> RestoreSessionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(RestoreSessionFromStore());
    }

    public async Task<ApiResult<LoginResponse>> LoginAsync(
        string username,
        string password,
        CancellationToken ct = default)
    {
        var requestPayload = new LoginRequest(username, password, Environment.MachineName);
        var result = await SendJsonAsync<LoginRequest, LoginResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/auth/login",
            requestPayload,
            attachBearerToken: false,
            allowRefreshRetry: false,
            includeIdempotencyHeader: false,
            ct).ConfigureAwait(false);

        if (result.IsSuccess && result.Value is not null)
        {
            StoreSessionTokens(
                result.Value.AccessToken,
                result.Value.RefreshToken,
                result.Value.RefreshTokenExpiresAtUtc);
        }

        return result;
    }

    /// <summary>Adopts a session issued through agent-vouched sign-in (same storage path as password login).</summary>
    public void AdoptVouchedSession(LoginResponse session)
    {
        ArgumentNullException.ThrowIfNull(session);
        StoreSessionTokens(session.AccessToken, session.RefreshToken, session.RefreshTokenExpiresAtUtc);
    }

    /// <summary>Forgets the stored session locally (used when it does not belong to the signed-in Windows user).</summary>
    public void DiscardSession() => ClearSession();

    public Task<ApiResult<LoginResponse>> RefreshAsync(CancellationToken ct = default) =>
        RefreshCoreAsync(expectedAccessToken: null, ct);

    public async Task<ApiResult<bool>> LogoutAsync(CancellationToken ct = default)
    {
        var (_, refreshToken) = GetTokensSnapshot();
        try
        {
            var result = await SendNoContentAsync(
                HttpMethod.Post,
                $"{ProtocolConstants.ApiPrefix}/auth/logout",
                new LogoutRequest(refreshToken),
                attachBearerToken: true,
                allowRefreshRetry: false,
                ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            ClearSession();
        }
    }

    public Task<ApiResult<bool>> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken ct = default) =>
        SendNoContentAsync(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/auth/change-password",
            new ChangePasswordRequest(currentPassword, newPassword),
            attachBearerToken: true,
            allowRefreshRetry: false,
            ct);

    public Task<ApiResult<MeResponse>> GetMeAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<MeResponse>($"{ProtocolConstants.ApiPrefix}/me", cancellationToken);

    /// <summary>
    /// User view: an administrator previewing the app as an ordinary user. Workstation, operation and ticket
    /// lists are narrowed to this PC. Presentation only; the server still authorises every call.
    /// </summary>
    public bool RestrictToLocalWorkstation { get; set; }

    public Task<ApiResult<IReadOnlyList<DeviceSummaryDto>>> GetWorkstationsAsync(
        CancellationToken cancellationToken = default) =>
        RestrictToLocalWorkstation
            ? GetLocalWorkstationsAsync(cancellationToken)
            : GetListAsync<DeviceSummaryDto>(
                $"{ProtocolConstants.ApiPrefix}/workstations",
                "workstation",
                cancellationToken);

    public Task<ApiResult<IReadOnlyList<DeviceSummaryDto>>> GetMyWorkstationsAsync(
        CancellationToken cancellationToken = default) =>
        RestrictToLocalWorkstation
            ? GetLocalWorkstationsAsync(cancellationToken)
            : GetListAsync<DeviceSummaryDto>(
                $"{ProtocolConstants.ApiPrefix}/me/workstations",
                "workstation",
                cancellationToken);

    /// <summary>This PC's workstation record (found by hostname), whether or not it is assigned to the caller.</summary>
    private async Task<ApiResult<IReadOnlyList<DeviceSummaryDto>>> GetLocalWorkstationsAsync(CancellationToken ct)
    {
        var result = await GetListAsync<DeviceSummaryDto>(
            $"{ProtocolConstants.ApiPrefix}/workstations", "workstation", ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            result = await GetListAsync<DeviceSummaryDto>(
                $"{ProtocolConstants.ApiPrefix}/me/workstations", "workstation", ct).ConfigureAwait(false);
        }

        return Narrow(result, d => IsLocalHostname(d.Hostname));
    }

    private async Task<HashSet<Guid>> GetLocalDeviceIdsAsync(CancellationToken ct)
    {
        var local = await GetLocalWorkstationsAsync(ct).ConfigureAwait(false);
        return local.Value?.Select(d => d.DeviceId).ToHashSet() ?? [];
    }

    internal static bool IsLocalHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return false;
        }

        var shortName = hostname.Trim().Split('.')[0];
        return string.Equals(shortName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    private static ApiResult<IReadOnlyList<T>> Narrow<T>(ApiResult<IReadOnlyList<T>> result, Func<T, bool> keep) =>
        result.IsSuccess && result.Value is not null
            ? result with { Value = result.Value.Where(keep).ToList() }
            : result;

    public Task<ApiResult<DeviceDetailDto>> GetWorkstationDetailAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<DeviceDetailDto>($"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}", cancellationToken);

    public Task<ApiResult<DeviceTelemetryResponse>> GetWorkstationTelemetryAsync(
        Guid deviceId,
        int sampleLimit = 60,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(sampleLimit, 1, 500);
        return GetJsonAsync<DeviceTelemetryResponse>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/telemetry?sampleLimit={safeLimit}",
            cancellationToken);
    }

    public Task<ApiResult<WorkstationHistoryResponse>> GetWorkstationHistoryAsync(
        Guid deviceId,
        int hours = 24,
        int bucketMinutes = 60,
        CancellationToken cancellationToken = default)
    {
        var safeHours = Math.Clamp(hours, 1, 168);
        var safeBucketMinutes = Math.Clamp(bucketMinutes, 5, 1440);
        return GetJsonAsync<WorkstationHistoryResponse>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/history?hours={safeHours}&bucketMinutes={safeBucketMinutes}",
            cancellationToken);
    }

    public Task<ApiResult<WorkstationHardwareResponse>> GetWorkstationHardwareAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<WorkstationHardwareResponse>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/hardware",
            cancellationToken);

    public Task<ApiResult<WorkstationOsResponse>> GetWorkstationOsAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<WorkstationOsResponse>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/os",
            cancellationToken);

    public Task<ApiResult<WorkstationHealthResponse>> GetWorkstationHealthAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<WorkstationHealthResponse>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/health",
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<SoftwareProductDto>>> GetSoftwareProductsAsync(
        CancellationToken cancellationToken = default) =>
        GetListAsync<SoftwareProductDto>(
            $"{ProtocolConstants.ApiPrefix}/software/products",
            "software products",
            cancellationToken);

    public Task<ApiResult<SoftwareProductDto>> CreateSoftwareProductAsync(
        CreateSoftwareProductRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateSoftwareProductRequest, SoftwareProductDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/products",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    /// <summary>
    /// Streams an installer file (which can be several GB, e.g. from a network share) to the server, reporting
    /// bytes sent. The server hashes it and reuses an identical copy it already holds.
    /// </summary>
    public Task<ApiResult<HiveUpdateFeedDto>> GetHiveUpdateFeedAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<HiveUpdateFeedDto>($"{ProtocolConstants.ApiPrefix}/updates/feed", cancellationToken);

    /// <summary>Uploads one Hive release file (package first, releases.win.json last) to the server's update feed.</summary>
    public async Task<ApiResult<HiveUpdateFeedDto>> PutHiveUpdateFileAsync(
        string filePath,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        var fileName = Path.GetFileName(filePath);
        try
        {
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(
                        HttpMethod.Put,
                        BuildEndpointUri($"{ProtocolConstants.ApiPrefix}/updates/feed/{Uri.EscapeDataString(fileName)}"));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Content = new FileUploadContent(filePath, progress);
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken,
                _uploadClient).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<HiveUpdateFeedDto>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var value = await response.Content.ReadFromJsonAsync<HiveUpdateFeedDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return value is null
                ? ApiResult<HiveUpdateFeedDto>.Failure(ApiErrorKind.InvalidResponse, "Empty response from Hive server.")
                : ApiResult<HiveUpdateFeedDto>.Success(value, response.StatusCode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return ApiResult<HiveUpdateFeedDto>.Failure(ApiErrorKind.Offline, $"Could not read or send '{fileName}' ({ex.Message}).");
        }
        catch (JsonException)
        {
            return ApiResult<HiveUpdateFeedDto>.Failure(ApiErrorKind.InvalidResponse, "Received invalid JSON response from Hive server.");
        }
    }

    public async Task<ApiResult<StreamedPackageResponse>> StreamPackageFileAsync(
        string filePath,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        var fileName = Path.GetFileName(filePath);
        try
        {
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(
                        HttpMethod.Put,
                        BuildEndpointUri($"{ProtocolConstants.ApiPrefix}/packages/stream?fileName={Uri.EscapeDataString(fileName)}"));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Content = new FileUploadContent(filePath, progress);
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken,
                _uploadClient).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<StreamedPackageResponse>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var value = await response.Content.ReadFromJsonAsync<StreamedPackageResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return value is null
                ? ApiResult<StreamedPackageResponse>.Failure(ApiErrorKind.InvalidResponse, "Empty upload response from Hive server.")
                : ApiResult<StreamedPackageResponse>.Success(value, response.StatusCode);
        }
        catch (IOException ex)
        {
            return ApiResult<StreamedPackageResponse>.Failure(ApiErrorKind.Offline, $"Could not read or send '{fileName}' ({ex.Message}).");
        }
        catch (UnauthorizedAccessException ex)
        {
            return ApiResult<StreamedPackageResponse>.Failure(ApiErrorKind.Forbidden, $"Could not read '{fileName}' ({ex.Message}).");
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<StreamedPackageResponse>.Failure(ApiErrorKind.Offline, $"Upload of '{fileName}' failed ({ex.Message}).");
        }
        catch (JsonException)
        {
            return ApiResult<StreamedPackageResponse>.Failure(ApiErrorKind.InvalidResponse, "Received invalid JSON response from Hive server.");
        }
    }

    public Task<ApiResult<PublishSoftwareUpdateResponse>> PublishSoftwareUpdateAsync(
        Guid productId,
        PublishSoftwareUpdateRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<PublishSoftwareUpdateRequest, PublishSoftwareUpdateResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/products/{productId:D}/publish",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<PublishSoftwareUpdateResponse>> ReleaseSoftwareUpdateAsync(
        Guid releaseId,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<object, PublishSoftwareUpdateResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/releases/{releaseId:D}/release",
            new { },
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<AvailableSoftwareUpdateDto>>> GetAvailableSoftwareUpdatesAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetListAsync<AvailableSoftwareUpdateDto>(
            $"{ProtocolConstants.ApiPrefix}/software/updates?deviceId={deviceId:D}",
            "software updates",
            cancellationToken);

    public Task<ApiResult<AvailableSoftwareUpdateDto>> StartSoftwareUpdateAsync(
        StartSoftwareUpdateRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<StartSoftwareUpdateRequest, AvailableSoftwareUpdateDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/updates/start",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<SoftwareUpdatePolicyDto>>> GetSoftwareUpdatePoliciesAsync(
        CancellationToken cancellationToken = default) =>
        GetListAsync<SoftwareUpdatePolicyDto>(
            $"{ProtocolConstants.ApiPrefix}/software/update-policies",
            "software update policies",
            cancellationToken);

    public Task<ApiResult<SetSoftwareUpdatePolicyResponse>> SetSoftwareUpdatePolicyAsync(
        Guid productId,
        SetSoftwareUpdatePolicyRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<SetSoftwareUpdatePolicyRequest, SetSoftwareUpdatePolicyResponse>(
            HttpMethod.Put,
            $"{ProtocolConstants.ApiPrefix}/software/products/{productId:D}/update-policy",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<SoftwareReleaseDto>>> GetSoftwareReleasesAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        var path = productId is { } pid
            ? $"{ProtocolConstants.ApiPrefix}/software/releases?productId={pid:D}"
            : $"{ProtocolConstants.ApiPrefix}/software/releases";
        return GetListAsync<SoftwareReleaseDto>(path, "software releases", cancellationToken);
    }

    public Task<ApiResult<SoftwareReleaseDto>> CreateSoftwareReleaseAsync(
        CreateSoftwareReleaseRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateSoftwareReleaseRequest, SoftwareReleaseDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/releases",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SoftwareReleaseDto>> ApproveSoftwareReleaseAsync(
        Guid releaseId,
        ApproveSoftwareReleaseRequest? request = null,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<ApproveSoftwareReleaseRequest, SoftwareReleaseDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/releases/{releaseId:D}/approve",
            request ?? new ApproveSoftwareReleaseRequest(),
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<SoftwareExemptionDto>>> GetSoftwareExemptionsAsync(
        Guid? deviceId = null,
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>(2);
        if (deviceId is { } did)
        {
            query.Add($"deviceId={did:D}");
        }
        if (productId is { } pid)
        {
            query.Add($"productId={pid:D}");
        }

        var path = query.Count == 0
            ? $"{ProtocolConstants.ApiPrefix}/software/exemptions"
            : $"{ProtocolConstants.ApiPrefix}/software/exemptions?{string.Join("&", query)}";

        return GetListAsync<SoftwareExemptionDto>(path, "software exemptions", cancellationToken);
    }

    public Task<ApiResult<SoftwareExemptionDto>> CreateSoftwareExemptionAsync(
        CreateSoftwareExemptionRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateSoftwareExemptionRequest, SoftwareExemptionDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/exemptions",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SoftwareExemptionDto>> RevokeSoftwareExemptionAsync(
        Guid exemptionId,
        RevokeSoftwareExemptionRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<RevokeSoftwareExemptionRequest, SoftwareExemptionDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/exemptions/{exemptionId:D}/revoke",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<DeviceComplianceSummaryDto>>> GetFleetComplianceAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(siteId)
            ? $"{ProtocolConstants.ApiPrefix}/software/compliance"
            : $"{ProtocolConstants.ApiPrefix}/software/compliance?siteId={Uri.EscapeDataString(siteId.Trim())}";
        return GetListAsync<DeviceComplianceSummaryDto>(path, "fleet compliance", cancellationToken);
    }

    public Task<ApiResult<DeviceComplianceSummaryDto>> GetWorkstationComplianceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<DeviceComplianceSummaryDto>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/compliance",
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<ComponentReleaseDto>>> GetComponentReleasesAsync(
        CancellationToken cancellationToken = default) =>
        GetListAsync<ComponentReleaseDto>(
            $"{ProtocolConstants.ApiPrefix}/component-releases",
            "component releases",
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<UpdateRingDto>>> GetUpdateRingsAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(siteId)
            ? $"{ProtocolConstants.ApiPrefix}/update-rings"
            : $"{ProtocolConstants.ApiPrefix}/update-rings?siteId={Uri.EscapeDataString(siteId.Trim())}";
        return GetListAsync<UpdateRingDto>(path, "update rings", cancellationToken);
    }

    public Task<ApiResult<IReadOnlyList<ComponentUpdateAttemptDto>>> GetComponentRolloutAttemptsAsync(
        CancellationToken cancellationToken = default) =>
        GetListAsync<ComponentUpdateAttemptDto>(
            $"{ProtocolConstants.ApiPrefix}/component-rollouts/attempts",
            "component rollout attempts",
            cancellationToken);

    public Task<ApiResult<NotificationSyncResponse>> SyncMyNotificationsAsync(
        string? cursor,
        CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(cursor)
            ? $"{ProtocolConstants.ApiPrefix}/me/notifications"
            : $"{ProtocolConstants.ApiPrefix}/me/notifications?cursor={Uri.EscapeDataString(cursor.Trim())}";
        return GetJsonAsync<NotificationSyncResponse>(path, ct);
    }

    public Task<ApiResult<AdminNotificationSummaryDto>> PublishNotificationAsync(
        CreateNotificationRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<CreateNotificationRequest, AdminNotificationSummaryDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/notifications",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            ct);

    public Task<ApiResult<IReadOnlyList<AdminNotificationSummaryDto>>> GetAdminNotificationsAsync(
        CancellationToken ct = default) =>
        GetListAsync<AdminNotificationSummaryDto>(
            $"{ProtocolConstants.ApiPrefix}/notifications",
            "admin notifications",
            ct);

    public Task<ApiResult<bool>> CancelNotificationAsync(
        Guid notificationId,
        string reason,
        CancellationToken ct = default) =>
        SendNoContentAsync(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/notifications/{notificationId:D}/cancel",
            new CancelNotificationRequest(reason),
            attachBearerToken: true,
            allowRefreshRetry: true,
            ct,
            idempotencyKey: Guid.NewGuid().ToString("N"));

    public Task<ApiResult<RdpAuthorizationResponse>> RequestRdpAsync(
        Guid deviceId,
        RdpRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<RdpRequest, RdpAuthorizationResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/rdp-request",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            ct);

    public Task<ApiResult<RemoteAssistanceOfferResponse>> RequestRemoteAssistanceAsync(
        Guid deviceId,
        RemoteAssistanceOfferRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<RemoteAssistanceOfferRequest, RemoteAssistanceOfferResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/remote-assistance",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<WakeCapabilityDto>> GetWakeCapabilityAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<WakeCapabilityDto>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/wake-capability",
            cancellationToken);

    public Task<ApiResult<WakeRequestDto>> RequestWakeAsync(
        Guid deviceId,
        CreateWakeRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateWakeRequest, WakeRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/wake",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<WakeRequestDto>>> GetWakeRequestsAsync(
        Guid? targetDeviceId = null,
        CancellationToken cancellationToken = default)
    {
        var path = targetDeviceId is { } did
            ? $"{ProtocolConstants.ApiPrefix}/wake-requests?targetDeviceId={did:D}"
            : $"{ProtocolConstants.ApiPrefix}/wake-requests";
        return GetListAsync<WakeRequestDto>(path, "wake requests", cancellationToken);
    }

    public Task<ApiResult<WakeRequestDto>> CancelWakeRequestAsync(
        Guid wakeRequestId,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<object, WakeRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/wake-requests/{wakeRequestId:D}/cancel",
            new { },
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<EscrowCredentialStatusDto>> GetEscrowCredentialStatusAsync(
        Guid deviceId,
        CancellationToken ct = default) =>
        GetJsonAsync<EscrowCredentialStatusDto>(
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/escrow-credential",
            ct);

    public async Task<ApiResult<EscrowCredentialStatusDto>> UpsertEscrowCredentialAsync(
        Guid deviceId,
        UpsertEscrowCredentialRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var idempotencyKey = Guid.NewGuid().ToString("N");
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(
                        HttpMethod.Put,
                        BuildEndpointUri($"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/escrow-credential"));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, idempotencyKey);
                    message.Content = JsonContent.Create(request, options: JsonOptions);
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<EscrowCredentialStatusDto>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, ct).ConfigureAwait(false));
            }

            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                return ApiResult<EscrowCredentialStatusDto>.Success(
                    new EscrowCredentialStatusDto(
                        deviceId,
                        HasEscrowedCredential: true,
                        AccountUsername: request.AccountUsername.Trim(),
                        UpdatedBySid: null,
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        KeyVersion: 1),
                    response.StatusCode);
            }

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return ApiResult<EscrowCredentialStatusDto>.Success(
                    new EscrowCredentialStatusDto(
                        deviceId,
                        HasEscrowedCredential: true,
                        AccountUsername: request.AccountUsername.Trim(),
                        UpdatedBySid: null,
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        KeyVersion: 1),
                    response.StatusCode);
            }

            var status = JsonSerializer.Deserialize<EscrowCredentialStatusDto>(text, JsonOptions);
            if (status is null)
            {
                return ApiResult<EscrowCredentialStatusDto>.Failure(
                    ApiErrorKind.InvalidResponse,
                    "Empty escrow credential status response from Hive server.");
            }

            return ApiResult<EscrowCredentialStatusDto>.Success(status, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<EscrowCredentialStatusDto>.Failure(
                ApiErrorKind.Offline,
                $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ApiResult<EscrowCredentialStatusDto>.Failure(
                ApiErrorKind.Offline,
                "Hive server request timed out.");
        }
        catch (JsonException)
        {
            return ApiResult<EscrowCredentialStatusDto>.Failure(
                ApiErrorKind.InvalidResponse,
                "Received invalid escrow credential status JSON from Hive server.");
        }
    }

    public async Task<ApiResult<bool>> DeleteEscrowCredentialAsync(
        Guid deviceId,
        CancellationToken ct = default)
    {
        try
        {
            var idempotencyKey = Guid.NewGuid().ToString("N");
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(
                        HttpMethod.Delete,
                        BuildEndpointUri($"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/escrow-credential"));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, idempotencyKey);
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<bool>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, ct).ConfigureAwait(false));
            }

            return ApiResult<bool>.Success(true, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<bool>.Failure(
                ApiErrorKind.Offline,
                $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ApiResult<bool>.Failure(
                ApiErrorKind.Offline,
                "Hive server request timed out.");
        }
    }

    public Task<ApiResult<RevealEscrowCredentialResponse>> RevealEscrowCredentialAsync(
        Guid deviceId,
        RevealEscrowCredentialRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<RevealEscrowCredentialRequest, RevealEscrowCredentialResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/escrow-credential/reveal",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            ct);

    public Task<ApiResult<bool>> RecordNotificationDeliveryAsync(
        Guid notificationId,
        RecordDeliveryRequest request,
        CancellationToken ct = default) =>
        SendNoContentAsync(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/me/notifications/{notificationId:D}/delivery",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            ct);

    public Task<ApiResult<UserNotificationDto?>> MarkNotificationReadAsync(
        Guid notificationId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken ct = default) =>
        SendNotificationActionAsync(
            $"{ProtocolConstants.ApiPrefix}/me/notifications/{notificationId:D}/read",
            expectedVersion,
            idempotencyKey,
            ct);

    public Task<ApiResult<UserNotificationDto?>> AcknowledgeNotificationAsync(
        Guid notificationId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken ct = default) =>
        SendNotificationActionAsync(
            $"{ProtocolConstants.ApiPrefix}/me/notifications/{notificationId:D}/ack",
            expectedVersion,
            idempotencyKey,
            ct);

    public Task<ApiResult<UserNotificationDto?>> CompleteNotificationAsync(
        Guid notificationId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken ct = default) =>
        SendNotificationActionAsync(
            $"{ProtocolConstants.ApiPrefix}/me/notifications/{notificationId:D}/complete",
            expectedVersion,
            idempotencyKey,
            ct);

    /// <summary>Sets a workstation's alias and/or assignment mode ("Automatic" or "Manual").</summary>
    public Task<ApiResult<WorkstationProfileResponse>> UpdateWorkstationProfileAsync(
        Guid deviceId,
        UpdateDeviceProfileRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<UpdateDeviceProfileRequest, WorkstationProfileResponse>(
            HttpMethod.Put,
            $"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/profile",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: false,
            cancellationToken);

    public async Task<ApiResult<DeviceSummaryDto?>> UpdateWorkstationAssignmentAsync(
        Guid deviceId,
        UpdateAssignmentRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var idempotencyKey = Guid.NewGuid().ToString("N");
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(
                        HttpMethod.Patch,
                        BuildEndpointUri($"{ProtocolConstants.ApiPrefix}/workstations/{deviceId:D}/assignment"));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, idempotencyKey);
                    message.Content = JsonContent.Create(request, options: JsonOptions);
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<DeviceSummaryDto?>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                return ApiResult<DeviceSummaryDto?>.Success(null, response.StatusCode);
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return ApiResult<DeviceSummaryDto?>.Success(null, response.StatusCode);
            }

        var updated = JsonSerializer.Deserialize<DeviceSummaryDto>(text, JsonOptions);
        return ApiResult<DeviceSummaryDto?>.Success(updated, response.StatusCode);
    }
    catch (HttpRequestException ex)
    {
        return ApiResult<DeviceSummaryDto?>.Failure(ApiErrorKind.Offline, $"Unable to reach Hive server ({ex.Message}).");
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return ApiResult<DeviceSummaryDto?>.Failure(ApiErrorKind.Offline, "Request to Hive server timed out.");
    }
    catch (JsonException)
    {
        return ApiResult<DeviceSummaryDto?>.Failure(ApiErrorKind.InvalidResponse, "Received an invalid response payload from Hive server.");
    }
}

public Task<ApiResult<PagedResponse<AuditEventDto>>> GetAuditEventsAsync(
    int page,
    int pageSize,
    string? siteId,
    string? action,
    string? actorId,
    string? result,
    CancellationToken cancellationToken = default)
{
    var query = BuildAuditQueryParameters(siteId, action, actorId, result);
    query.Insert(0, $"pageSize={Math.Clamp(pageSize, 1, 200)}");
    query.Insert(0, $"page={Math.Max(1, page)}");
    return GetJsonAsync<PagedResponse<AuditEventDto>>(
        $"{ProtocolConstants.ApiPrefix}/audit?{string.Join("&", query)}",
        cancellationToken);
}

public Task<ApiResult<string>> ExportAuditAsync(
    string format,
    string? siteId,
    string? action,
    string? actorId,
    string? result,
    CancellationToken cancellationToken = default)
{
    var safeFormat = string.IsNullOrWhiteSpace(format) ? "csv" : format.Trim();
    var query = BuildAuditQueryParameters(siteId, action, actorId, result);
    query.Insert(0, $"format={Uri.EscapeDataString(safeFormat)}");
    return GetTextAsync(
        $"{ProtocolConstants.ApiPrefix}/audit/export?{string.Join("&", query)}",
        cancellationToken);
}

public Task<ApiResult<OperationalStatusDto>> GetOperationalStatusAsync(
    CancellationToken cancellationToken = default) =>
    GetJsonAsync<OperationalStatusDto>(
        $"{ProtocolConstants.ApiPrefix}/operations/status",
        cancellationToken);

    public Task<ApiResult<EmergencyStopResponse>> SetEmergencyStopAsync(
        EmergencyStopRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<EmergencyStopRequest, EmergencyStopResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/operations/emergency-stop",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<AssetSummaryDto>>> GetAssetsAsync(
        string? siteId = null,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            query.Add($"siteId={Uri.EscapeDataString(siteId.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query.Add($"status={Uri.EscapeDataString(status.Trim())}");
        }

        var path = query.Count == 0
            ? $"{ProtocolConstants.ApiPrefix}/assets"
            : $"{ProtocolConstants.ApiPrefix}/assets?{string.Join("&", query)}";

        return GetListAsync<AssetSummaryDto>(path, "assets", cancellationToken);
    }

    public Task<ApiResult<AssetDetailDto>> CreateAssetAsync(
        CreateAssetRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateAssetRequest, AssetDetailDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/assets",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<AssetDetailDto>> TransitionAssetStatusAsync(
        Guid assetId,
        TransitionAssetStatusRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<TransitionAssetStatusRequest, AssetDetailDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/assets/{assetId:D}/transition",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<AssetDetailDto>> TransferAssetAsync(
        Guid assetId,
        TransferAssetRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<TransferAssetRequest, AssetDetailDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/assets/{assetId:D}/transfer",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<AssetQrPayloadDto>> GetAssetQrPayloadAsync(
        Guid assetId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<AssetQrPayloadDto>(
            $"{ProtocolConstants.ApiPrefix}/assets/{assetId:D}/qr-payload",
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<SupportTicketDto>>> GetSupportTicketsAsync(
        string? siteId = null,
        Guid? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            query.Add($"siteId={Uri.EscapeDataString(siteId.Trim())}");
        }

        if (deviceId.HasValue && deviceId.Value != Guid.Empty)
        {
            query.Add($"deviceId={deviceId.Value:D}");
        }

        var path = query.Count == 0
            ? $"{ProtocolConstants.ApiPrefix}/support/tickets"
            : $"{ProtocolConstants.ApiPrefix}/support/tickets?{string.Join('&', query)}";
        return RestrictToLocalWorkstation
            ? GetLocalSupportTicketsAsync(path, cancellationToken)
            : GetListAsync<SupportTicketDto>(path, "support tickets", cancellationToken);
    }

    /// <summary>User view: tickets for this PC or reported by the signed-in Windows user.</summary>
    private async Task<ApiResult<IReadOnlyList<SupportTicketDto>>> GetLocalSupportTicketsAsync(string path, CancellationToken ct)
    {
        var ticketsTask = GetListAsync<SupportTicketDto>(path, "support tickets", ct);
        var localIds = await GetLocalDeviceIdsAsync(ct).ConfigureAwait(false);
        string? mySid;
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            mySid = identity.User?.Value;
        }

        return Narrow(await ticketsTask.ConfigureAwait(false), t =>
            (t.DeviceId is { } id && localIds.Contains(id)) ||
            string.Equals(t.ReporterUserSid, mySid, StringComparison.OrdinalIgnoreCase));
    }

    public Task<ApiResult<SupportTicketDto>> GetSupportTicketAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<SupportTicketDto>(
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}",
            cancellationToken);

    public Task<ApiResult<SupportTicketDto>> CreateSupportTicketAsync(
        CreateSupportTicketRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateSupportTicketRequest, SupportTicketDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/support/tickets",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<TicketCommentDto>> AddSupportTicketCommentAsync(
        Guid ticketId,
        AddTicketCommentRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<AddTicketCommentRequest, TicketCommentDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/comments",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SupportTicketDto>> UpdateSupportTicketWorkflowAsync(
        Guid ticketId,
        UpdateTicketWorkflowRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<UpdateTicketWorkflowRequest, SupportTicketDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/workflow",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SupportTicketDto>> ApproveSupportTicketAsync(
        Guid ticketId,
        ApproveTicketRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<ApproveTicketRequest, SupportTicketDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/approve",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SupportTicketDto>> FulfillEquipmentRequestAsync(
        Guid ticketId,
        FulfillEquipmentRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<FulfillEquipmentRequest, SupportTicketDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/fulfill-equipment",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<TicketAttachmentDto>> UploadSupportTicketAttachmentAsync(
        Guid ticketId,
        string fileName,
        byte[] payload,
        string? contentType = null,
        CancellationToken cancellationToken = default) =>
        UploadMultipartAsync<TicketAttachmentDto>(
            $"{ProtocolConstants.ApiPrefix}/support/tickets/{ticketId:D}/attachments",
            fileName,
            payload,
            contentType,
            "attachment",
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<LocationDto>>> GetLocationsAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(siteId)
            ? $"{ProtocolConstants.ApiPrefix}/laboratory/locations"
            : $"{ProtocolConstants.ApiPrefix}/laboratory/locations?siteId={Uri.EscapeDataString(siteId.Trim())}";
        return GetListAsync<LocationDto>(path, "laboratory locations", cancellationToken);
    }

    public Task<ApiResult<LocationDto>> CreateLocationAsync(
        CreateLocationRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateLocationRequest, LocationDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/laboratory/locations",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<FloorPlanSummaryDto>>> GetFloorPlansAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(siteId)
            ? $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans"
            : $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans?siteId={Uri.EscapeDataString(siteId.Trim())}";
        return GetListAsync<FloorPlanSummaryDto>(path, "floor plans", cancellationToken);
    }

    public Task<ApiResult<FloorPlanSummaryDto>> CreateFloorPlanAsync(
        CreateFloorPlanRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateFloorPlanRequest, FloorPlanSummaryDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<FloorPlanDetailDto>> GetFloorPlanDetailAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<FloorPlanDetailDto>(
            $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans/{floorPlanId:D}",
            cancellationToken);

    public Task<ApiResult<FloorPlanDetailDto>> SaveFloorPlanLayoutAsync(
        Guid floorPlanId,
        SaveFloorPlanLayoutRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<SaveFloorPlanLayoutRequest, FloorPlanDetailDto>(
            HttpMethod.Put,
            $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans/{floorPlanId:D}/layout",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<FloorPlanDetailDto>> RevertFloorPlanRevisionAsync(
        Guid floorPlanId,
        RevertFloorPlanRevisionRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<RevertFloorPlanRevisionRequest, FloorPlanDetailDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans/{floorPlanId:D}/revert",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<FloorPlanSummaryDto>> UploadFloorPlanBackgroundAsync(
        Guid floorPlanId,
        string fileName,
        byte[] payload,
        string? contentType = null,
        CancellationToken cancellationToken = default) =>
        UploadMultipartAsync<FloorPlanSummaryDto>(
            $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans/{floorPlanId:D}/background",
            fileName,
            payload,
            contentType,
            "floor plan background",
            cancellationToken);

    public Task<ApiResult<byte[]>> GetFloorPlanBackgroundBytesAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default) =>
        GetBytesAsync(
            $"{ProtocolConstants.ApiPrefix}/laboratory/floorplans/{floorPlanId:D}/background",
            cancellationToken);

    public Task<ApiResult<SoftwareCentreCatalogResponse>> GetSoftwareCentreCatalogAsync(
        Guid? deviceId = null,
        string? search = null,
        string? category = null,
        CancellationToken cancellationToken = default)
    {
        var queryParts = new List<string>();
        if (deviceId.HasValue)
        {
            queryParts.Add($"deviceId={deviceId.Value:D}");
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            queryParts.Add($"search={Uri.EscapeDataString(search.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "All", StringComparison.OrdinalIgnoreCase))
        {
            queryParts.Add($"category={Uri.EscapeDataString(category.Trim())}");
        }

        var path = queryParts.Count == 0
            ? $"{ProtocolConstants.ApiPrefix}/software-centre/catalog"
            : $"{ProtocolConstants.ApiPrefix}/software-centre/catalog?{string.Join("&", queryParts)}";

        return GetJsonAsync<SoftwareCentreCatalogResponse>(path, cancellationToken);
    }

    public Task<ApiResult<IReadOnlyList<MaintenanceWindowDto>>> GetMaintenanceWindowsAsync(
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(siteId)
            ? $"{ProtocolConstants.ApiPrefix}/software-centre/windows"
            : $"{ProtocolConstants.ApiPrefix}/software-centre/windows?siteId={Uri.EscapeDataString(siteId.Trim())}";
        return GetListAsync<MaintenanceWindowDto>(path, "maintenance windows", cancellationToken);
    }

    public Task<ApiResult<IReadOnlyList<SoftwareCentreRequestDto>>> GetSoftwareCentreRequestsAsync(
        Guid? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        var path = deviceId.HasValue
            ? $"{ProtocolConstants.ApiPrefix}/software-centre/requests?deviceId={deviceId.Value:D}"
            : $"{ProtocolConstants.ApiPrefix}/software-centre/requests";
        return GetListAsync<SoftwareCentreRequestDto>(path, "Software Centre requests", cancellationToken);
    }

    public Task<ApiResult<SoftwareCentreRequestDto>> CreateSoftwareCentreRequestAsync(
        CreateSoftwareCentreRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateSoftwareCentreRequest, SoftwareCentreRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software-centre/requests",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SoftwareCentreRequestDto>> ApproveSoftwareCentreRequestAsync(
        Guid requestId,
        ApproveSoftwareCentreRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<ApproveSoftwareCentreRequest, SoftwareCentreRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{requestId:D}/approve",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SoftwareCentreRequestDto>> DeferSoftwareCentreRequestAsync(
        Guid requestId,
        DeferSoftwareCentreRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<DeferSoftwareCentreRequest, SoftwareCentreRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{requestId:D}/defer",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<SoftwareCentreRequestDto>> CreateSoftwareRollbackRequestAsync(
        CreateSoftwareRollbackRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<CreateSoftwareRollbackRequest, SoftwareCentreRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software-centre/rollback",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<IReadOnlyList<SoftwareCentreHistoryEntryDto>>> GetSoftwareCentreHistoryAsync(
        Guid? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        var path = deviceId.HasValue
            ? $"{ProtocolConstants.ApiPrefix}/software-centre/history?deviceId={deviceId.Value:D}"
            : $"{ProtocolConstants.ApiPrefix}/software-centre/history";
        return GetListAsync<SoftwareCentreHistoryEntryDto>(path, "Software Centre history", cancellationToken);
    }

    public Task<ApiResult<IReadOnlyList<ValidationRecordDto>>> GetValidationRecordsAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        var path = productId.HasValue
            ? $"{ProtocolConstants.ApiPrefix}/quality/validations?productId={productId.Value:D}"
            : $"{ProtocolConstants.ApiPrefix}/quality/validations";
        return GetListAsync<ValidationRecordDto>(path, "validation records", cancellationToken);
    }

    public Task<ApiResult<ValidationRecordDto>> ReviewValidationRecordAsync(
        Guid recordId,
        ReviewValidationRecordRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<ReviewValidationRecordRequest, ValidationRecordDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/quality/validations/{recordId:D}/review",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            cancellationToken);

    public Task<ApiResult<AsOfComplianceReportDto>> GetAsOfComplianceReportAsync(
        DateTimeOffset asOfUtc,
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = $"{ProtocolConstants.ApiPrefix}/quality/reports/as-of?asOfUtc={Uri.EscapeDataString(asOfUtc.ToString("O"))}";
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            path += $"&siteId={Uri.EscapeDataString(siteId.Trim())}";
        }

        return GetJsonAsync<AsOfComplianceReportDto>(path, cancellationToken);
    }

    public Task<ApiResult<string>> ExportAsOfComplianceReportAsync(
        DateTimeOffset asOfUtc,
        string format = "csv",
        string? siteId = null,
        CancellationToken cancellationToken = default)
    {
        var path = $"{ProtocolConstants.ApiPrefix}/quality/reports/as-of/export?format={Uri.EscapeDataString(format)}&asOfUtc={Uri.EscapeDataString(asOfUtc.ToString("O"))}";
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            path += $"&siteId={Uri.EscapeDataString(siteId.Trim())}";
        }

        return GetTextAsync(path, cancellationToken);
    }

    private async Task<ApiResult<TResponse>> UploadMultipartAsync<TResponse>(
        string relativePath,
        string fileName,
        byte[] payload,
        string? contentType,
        string resourceLabel,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(payload);

        try
        {
            var idempotencyKey = Guid.NewGuid().ToString("N");
            var effectiveContentType = string.IsNullOrWhiteSpace(contentType)
                ? "application/octet-stream"
                : contentType.Trim();

            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, idempotencyKey);

                    var multipart = new MultipartFormDataContent();
                    var fileContent = new ByteArrayContent(payload);
                    fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(effectiveContentType);
                    multipart.Add(fileContent, "file", Path.GetFileName(fileName));
                    message.Content = multipart;
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<TResponse>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var dto = await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (dto is null)
            {
                return ApiResult<TResponse>.Failure(
                    ApiErrorKind.InvalidResponse,
                    $"Empty {resourceLabel} response from Hive server.");
            }

            return ApiResult<TResponse>.Success(dto, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<TResponse>.Failure(
                ApiErrorKind.Offline,
                $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<TResponse>.Failure(
                ApiErrorKind.Offline,
                "Hive server request timed out.");
        }
        catch (JsonException)
        {
            return ApiResult<TResponse>.Failure(
                ApiErrorKind.InvalidResponse,
                $"Received invalid {resourceLabel} JSON from Hive server.");
        }
    }

    private async Task<ApiResult<byte[]>> GetBytesAsync(string relativePath, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<byte[]>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return ApiResult<byte[]>.Success(bytes, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<byte[]>.Failure(ApiErrorKind.Offline, $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<byte[]>.Failure(ApiErrorKind.Offline, "Hive server request timed out.");
        }
    }

private static List<string> BuildAuditQueryParameters(
    string? siteId,
    string? action,
    string? actorId,
    string? result)
{
    var query = new List<string>(6);
    if (!string.IsNullOrWhiteSpace(siteId))
    {
        query.Add($"siteId={Uri.EscapeDataString(siteId.Trim())}");
    }
    if (!string.IsNullOrWhiteSpace(action))
    {
        query.Add($"action={Uri.EscapeDataString(action.Trim())}");
    }
    if (!string.IsNullOrWhiteSpace(actorId))
    {
        query.Add($"actorId={Uri.EscapeDataString(actorId.Trim())}");
    }
    if (!string.IsNullOrWhiteSpace(result))
    {
        query.Add($"result={Uri.EscapeDataString(result.Trim())}");
    }
    return query;
}

private async Task<ApiResult<string>> GetTextAsync(string relativePath, CancellationToken cancellationToken)
{
    try
    {
        using var response = await SendWithAuthRetryAsync(
            () =>
            {
                var message = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUri(relativePath));
                message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                return message;
            },
            attachBearerToken: true,
            allowRefreshRetry: true,
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return MapHttpError<string>(
                response.StatusCode,
                await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ApiResult<string>.Success(content, response.StatusCode);
    }
    catch (HttpRequestException ex)
    {
        return ApiResult<string>.Failure(ApiErrorKind.Offline, $"Hive server unreachable on LAN ({ex.Message}).");
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return ApiResult<string>.Failure(ApiErrorKind.Offline, "Hive server request timed out.");
    }
}

    private async Task<ApiResult<IReadOnlyList<T>>> GetListAsync<T>(
        string relativePath,
        string resourceLabel,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<IReadOnlyList<T>>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            IReadOnlyList<T> items;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                items = doc.RootElement.Deserialize<List<T>>(JsonOptions) ?? [];
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                     doc.RootElement.TryGetProperty("items", out var itemsElement))
            {
                items = itemsElement.Deserialize<List<T>>(JsonOptions) ?? [];
            }
            else
            {
                return ApiResult<IReadOnlyList<T>>.Failure(
                    ApiErrorKind.InvalidResponse,
                    $"Unexpected {resourceLabel} list format from Hive server.");
            }

            return ApiResult<IReadOnlyList<T>>.Success(items, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<IReadOnlyList<T>>.Failure(
                ApiErrorKind.Offline,
                $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<IReadOnlyList<T>>.Failure(
                ApiErrorKind.Offline,
                "Hive server request timed out.");
        }
        catch (JsonException)
        {
            return ApiResult<IReadOnlyList<T>>.Failure(
                ApiErrorKind.InvalidResponse,
                $"Received invalid {resourceLabel} JSON from Hive server.");
        }
    }

    private async Task<ApiResult<T>> GetJsonAsync<T>(string relativePath, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<T>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (value is null)
            {
                return ApiResult<T>.Failure(ApiErrorKind.InvalidResponse, "Empty JSON response from Hive server.");
            }

            return ApiResult<T>.Success(value, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<T>.Failure(ApiErrorKind.Offline, $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<T>.Failure(ApiErrorKind.Offline, "Hive server request timed out.");
        }
        catch (JsonException)
        {
            return ApiResult<T>.Failure(ApiErrorKind.InvalidResponse, "Received invalid JSON response from Hive server.");
        }
    }

    private async Task<ApiResult<TResponse>> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativePath,
        TRequest payload,
        bool attachBearerToken,
        bool allowRefreshRetry,
        bool includeIdempotencyHeader,
        CancellationToken cancellationToken)
    {
        try
        {
            var idempotencyKey = includeIdempotencyHeader ? Guid.NewGuid().ToString("N") : null;
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(method, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    if (idempotencyKey is not null)
                    {
                        message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, idempotencyKey);
                    }
                    message.Content = JsonContent.Create(payload, options: JsonOptions);
                    return message;
                },
                attachBearerToken,
                allowRefreshRetry,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<TResponse>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var value = await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (value is null)
            {
                return ApiResult<TResponse>.Failure(ApiErrorKind.InvalidResponse, "Empty JSON response from Hive server.");
            }

            return ApiResult<TResponse>.Success(value, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<TResponse>.Failure(ApiErrorKind.Offline, $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<TResponse>.Failure(ApiErrorKind.Offline, "Hive server request timed out.");
        }
        catch (JsonException)
        {
            return ApiResult<TResponse>.Failure(ApiErrorKind.InvalidResponse, "Received invalid JSON response from Hive server.");
        }
    }

    private async Task<ApiResult<UserNotificationDto?>> SendNotificationActionAsync(
        string relativePath,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var effectiveKey = string.IsNullOrWhiteSpace(idempotencyKey)
                ? Guid.NewGuid().ToString("N")
                : idempotencyKey.Trim();
            var payload = new NotificationActionRequest(expectedVersion);

            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, effectiveKey);
                    message.Content = JsonContent.Create(payload, options: JsonOptions);
                    return message;
                },
                attachBearerToken: true,
                allowRefreshRetry: true,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<UserNotificationDto?>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                return ApiResult<UserNotificationDto?>.Success(null, response.StatusCode);
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return ApiResult<UserNotificationDto?>.Success(null, response.StatusCode);
            }

            var updated = JsonSerializer.Deserialize<UserNotificationDto>(text, JsonOptions);
            return ApiResult<UserNotificationDto?>.Success(updated, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<UserNotificationDto?>.Failure(ApiErrorKind.Offline, $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<UserNotificationDto?>.Failure(ApiErrorKind.Offline, "Hive server request timed out.");
        }
        catch (JsonException)
        {
            return ApiResult<UserNotificationDto?>.Failure(ApiErrorKind.InvalidResponse, "Received invalid notification response from Hive server.");
        }
    }

    private async Task<ApiResult<bool>> SendNoContentAsync<TRequest>(
        HttpMethod method,
        string relativePath,
        TRequest payload,
        bool attachBearerToken,
        bool allowRefreshRetry,
        CancellationToken cancellationToken,
        string? idempotencyKey = null)
    {
        try
        {
            using var response = await SendWithAuthRetryAsync(
                () =>
                {
                    var message = new HttpRequestMessage(method, BuildEndpointUri(relativePath));
                    message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));
                    if (!string.IsNullOrWhiteSpace(idempotencyKey))
                    {
                        message.Headers.Add(ProtocolConstants.IdempotencyKeyHeader, idempotencyKey);
                    }
                    message.Content = JsonContent.Create(payload, options: JsonOptions);
                    return message;
                },
                attachBearerToken,
                allowRefreshRetry,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return MapHttpError<bool>(
                    response.StatusCode,
                    await SafeReadErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            return ApiResult<bool>.Success(true, response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<bool>.Failure(ApiErrorKind.Offline, $"Hive server unreachable on LAN ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult<bool>.Failure(ApiErrorKind.Offline, "Hive server request timed out.");
        }
    }

    private async Task<HttpResponseMessage> SendWithAuthRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        bool attachBearerToken,
        bool allowRefreshRetry,
        CancellationToken cancellationToken,
        HttpClient? client = null)
    {
        client ??= _httpClient;
        var (tokenUsed, refreshToken) = GetTokensSnapshot();
        using var initialMessage = requestFactory();
        if (attachBearerToken && !string.IsNullOrWhiteSpace(tokenUsed))
        {
            initialMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenUsed);
        }

        var response = await client.SendAsync(initialMessage, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized ||
            !allowRefreshRetry ||
            string.IsNullOrWhiteSpace(refreshToken))
        {
            return response;
        }

        var refreshResult = await RefreshCoreAsync(tokenUsed, cancellationToken).ConfigureAwait(false);
        if (!refreshResult.IsSuccess)
        {
            return response;
        }

        response.Dispose();

        var (newAccessToken, _) = GetTokensSnapshot();
        using var retryMessage = requestFactory();
        if (attachBearerToken && !string.IsNullOrWhiteSpace(newAccessToken))
        {
            retryMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", newAccessToken);
        }

        return await client.SendAsync(retryMessage, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ApiResult<LoginResponse>> RefreshCoreAsync(
        string? expectedAccessToken,
        CancellationToken ct)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (currentAccessToken, currentRefreshToken) = GetTokensSnapshot();

            // Another concurrent request may have already rotated the tokens while we waited.
            if (expectedAccessToken is not null &&
                !string.IsNullOrWhiteSpace(currentAccessToken) &&
                !string.Equals(currentAccessToken, expectedAccessToken, StringComparison.Ordinal))
            {
                return ApiResult<LoginResponse>.Success(
                    new LoginResponse(
                        currentAccessToken,
                        DateTimeOffset.UtcNow,
                        currentRefreshToken ?? string.Empty,
                        _refreshExpiresAtUtc,
                        false,
                        new MeResponse(string.Empty, string.Empty, [], [], false)));
            }

            if (string.IsNullOrWhiteSpace(currentRefreshToken))
            {
                ClearSession();
                return ApiResult<LoginResponse>.Failure(
                    ApiErrorKind.Unauthorized,
                    "No refresh token is available.",
                    HttpStatusCode.Unauthorized);
            }

            var result = await SendJsonAsync<RefreshTokenRequest, LoginResponse>(
                HttpMethod.Post,
                $"{ProtocolConstants.ApiPrefix}/auth/refresh",
                new RefreshTokenRequest(currentRefreshToken),
                attachBearerToken: false,
                allowRefreshRetry: false,
                includeIdempotencyHeader: false,
                ct).ConfigureAwait(false);

            if (result.IsSuccess && result.Value is not null)
            {
                StoreSessionTokens(
                    result.Value.AccessToken,
                    result.Value.RefreshToken,
                    result.Value.RefreshTokenExpiresAtUtc);
            }
            else if (!ct.IsCancellationRequested)
            {
                ClearSession();
            }

            return result;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private bool RestoreSessionFromStore()
    {
        var stored = _tokenStore.Load();
        if (stored is null || stored.RefreshExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            ClearSession();
            return false;
        }

        lock (_tokenLock)
        {
            _accessToken = stored.AccessToken;
            _refreshToken = stored.RefreshToken;
            _refreshExpiresAtUtc = stored.RefreshExpiresAtUtc;
        }

        return true;
    }

    private void StoreSessionTokens(
        string accessToken,
        string refreshToken,
        DateTimeOffset refreshExpiresAtUtc)
    {
        lock (_tokenLock)
        {
            _accessToken = accessToken;
            _refreshToken = refreshToken;
            _refreshExpiresAtUtc = refreshExpiresAtUtc;
        }

        _tokenStore.Save(new StoredSessionTokens(accessToken, refreshToken, refreshExpiresAtUtc));
    }

    private void ClearSession()
    {
        lock (_tokenLock)
        {
            _accessToken = null;
            _refreshToken = null;
            _refreshExpiresAtUtc = DateTimeOffset.MinValue;
        }

        _tokenStore.Clear();
    }

    public Task<ApiResult<CapacitySnapshotDto>> GetCapacitySnapshotAsync(CancellationToken ct = default) =>
        GetJsonAsync<CapacitySnapshotDto>($"{ProtocolConstants.ApiPrefix}/operations/capacity", ct);

    public Task<ApiResult<PeerCacheStatusDto>> GetPeerCacheStatusAsync(CancellationToken ct = default) =>
        GetJsonAsync<PeerCacheStatusDto>($"{ProtocolConstants.ApiPrefix}/peer-cache/status", ct);

    public Task<ApiResult<IReadOnlyList<CacheHostDto>>> GetPeerCacheHostsAsync(
        string? siteId = null,
        CancellationToken ct = default)
    {
        var query = string.IsNullOrWhiteSpace(siteId)
            ? string.Empty
            : $"?siteId={Uri.EscapeDataString(siteId.Trim())}";
        return GetJsonAsync<IReadOnlyList<CacheHostDto>>($"{ProtocolConstants.ApiPrefix}/peer-cache/hosts{query}", ct);
    }

    public Task<ApiResult<CacheHostDto>> ApprovePeerCacheHostAsync(
        ApproveCacheHostRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<ApproveCacheHostRequest, CacheHostDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/peer-cache/hosts/approve",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            ct);

    public Task<ApiResult<PeerCacheKillSwitchResponse>> UpdatePeerCacheKillSwitchAsync(
        PeerCacheKillSwitchRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<PeerCacheKillSwitchRequest, PeerCacheKillSwitchResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/peer-cache/kill-switch",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            ct);

    public Task<ApiResult<IReadOnlyList<TransferEventDto>>> GetPeerCacheEventsAsync(
        string? siteId = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        var query = string.IsNullOrWhiteSpace(siteId)
            ? $"?limit={Math.Clamp(limit, 1, 500)}"
            : $"?siteId={Uri.EscapeDataString(siteId.Trim())}&limit={Math.Clamp(limit, 1, 500)}";
        return GetJsonAsync<IReadOnlyList<TransferEventDto>>($"{ProtocolConstants.ApiPrefix}/peer-cache/events{query}", ct);
    }

    public Task<ApiResult<ClusterTopologyStatusDto>> GetHighAvailabilityStatusAsync(CancellationToken ct = default) =>
        GetJsonAsync<ClusterTopologyStatusDto>($"{ProtocolConstants.ApiPrefix}/ha/status", ct);

    public Task<ApiResult<ClusterResyncCursorDto>> GetClusterResyncCursorAsync(CancellationToken ct = default) =>
        GetJsonAsync<ClusterResyncCursorDto>($"{ProtocolConstants.ApiPrefix}/ha/resync-cursor", ct);

    public Task<ApiResult<IReadOnlyList<RpoRtoDrillRecordDto>>> ListHaDrillsAsync(int limit = 20, CancellationToken ct = default) =>
        GetJsonAsync<IReadOnlyList<RpoRtoDrillRecordDto>>($"{ProtocolConstants.ApiPrefix}/ha/drills?limit={Math.Clamp(limit, 1, 200)}", ct);

    public string? GetAccessTokenSnapshot()
    {
        lock (_tokenLock)
        {
            return _accessToken;
        }
    }

    public Task<ApiResult<IReadOnlyList<UserAccountDto>>> GetUsersAsync(CancellationToken ct = default) =>
        GetListAsync<UserAccountDto>($"{ProtocolConstants.ApiPrefix}/users", "users", ct);

    public Task<ApiResult<SoftwareCatalogueDto>> GetSoftwareCatalogueAsync(Guid? deviceId, CancellationToken ct = default) =>
        GetJsonAsync<SoftwareCatalogueDto>(
            deviceId is Guid id
                ? $"{ProtocolConstants.ApiPrefix}/software/catalogue?deviceId={id:D}"
                : $"{ProtocolConstants.ApiPrefix}/software/catalogue",
            ct);

    public Task<ApiResult<SoftwareCatalogueActionResponse>> StartSoftwareCatalogueActionAsync(
        SoftwareCatalogueActionRequest request,
        CancellationToken ct = default) =>
        SendJsonAsync<SoftwareCatalogueActionRequest, SoftwareCatalogueActionResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/catalogue/actions",
            request,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: true,
            ct);

    public Task<ApiResult<IReadOnlyList<SoftwareProductMachineDto>>> GetSoftwareProductMachinesAsync(
        Guid productId,
        CancellationToken ct = default) =>
        GetListAsync<SoftwareProductMachineDto>(
            $"{ProtocolConstants.ApiPrefix}/software/products/{productId:D}/machines",
            "machines",
            ct);

    public Task<ApiResult<UserAccessOverviewDto>> GetUserAccessAsync(CancellationToken ct = default) =>
        GetJsonAsync<UserAccessOverviewDto>($"{ProtocolConstants.ApiPrefix}/users/access", ct);

    public Task<ApiResult<UserAccessOverrideDto>> SetUserAccessAsync(string userSid, SetUserAccessRequest request, CancellationToken ct = default) =>
        SendJsonAsync<SetUserAccessRequest, UserAccessOverrideDto>(
            HttpMethod.Put, $"{ProtocolConstants.ApiPrefix}/users/access/{Uri.EscapeDataString(userSid)}", request, ct);

    public Task<ApiResult<UserAccountDto>> CreateUserAsync(CreateUserRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CreateUserRequest, UserAccountDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/users", request, ct);

    public Task<ApiResult<UserAccountDto>> UpdateUserAsync(Guid userId, UpdateUserRequest request, CancellationToken ct = default) =>
        SendJsonAsync<UpdateUserRequest, UserAccountDto>(HttpMethod.Patch, $"{ProtocolConstants.ApiPrefix}/users/{userId:D}", request, ct);

    public Task<ApiResult<BulkWakeResponse>> CreateBulkWakeAsync(BulkWakeRequest request, CancellationToken ct = default) =>
        SendJsonAsync<BulkWakeRequest, BulkWakeResponse>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/wake-requests/bulk", request, ct);

    public Task<ApiResult<AssetDetailDto>> GetAssetDetailAsync(Guid assetId, CancellationToken ct = default) =>
        GetJsonAsync<AssetDetailDto>($"{ProtocolConstants.ApiPrefix}/assets/{assetId:D}", ct);

    public Task<ApiResult<AssetDetailDto>> VerifyAssetAsync(Guid assetId, VerifyAssetRequest request, CancellationToken ct = default) =>
        SendJsonAsync<VerifyAssetRequest, AssetDetailDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/assets/{assetId:D}/verify", request, ct);

    public Task<ApiResult<AssetQrPayloadDto>> RevokeAssetQrAsync(Guid assetId, RevokeAssetQrRequest request, CancellationToken ct = default) =>
        SendJsonAsync<RevokeAssetQrRequest, AssetQrPayloadDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/assets/{assetId:D}/qr/revoke", request, ct);

    public Task<ApiResult<IReadOnlyList<AssetReconciliationCandidateDto>>> ReconcileDeviceAssetsAsync(Guid deviceId, CancellationToken ct = default) =>
        SendJsonAsync<object, IReadOnlyList<AssetReconciliationCandidateDto>>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/assets/reconcile/{deviceId:D}", new { }, ct);

    public Task<ApiResult<ValidationRecordDto>> CreateValidationRecordAsync(CreateValidationRecordRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CreateValidationRecordRequest, ValidationRecordDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/quality/validations", request, ct);

    public Task<ApiResult<ValidationRecordDto>> WithdrawValidationRecordAsync(Guid recordId, string reason, CancellationToken ct = default) =>
        SendJsonAsync<WithdrawValidationRecordRequest, ValidationRecordDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/quality/validations/{recordId:D}/withdraw",
            new WithdrawValidationRecordRequest(reason),
            ct);

    public Task<ApiResult<IReadOnlyList<ValidationExceptionDto>>> GetValidationExceptionsAsync(CancellationToken ct = default) =>
        GetListAsync<ValidationExceptionDto>($"{ProtocolConstants.ApiPrefix}/quality/exceptions", "validation exceptions", ct);

    public Task<ApiResult<ValidationExceptionDto>> CreateValidationExceptionAsync(CreateValidationExceptionRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CreateValidationExceptionRequest, ValidationExceptionDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/quality/exceptions", request, ct);

    public Task<ApiResult<SoftwareReleaseDto>> WithdrawSoftwareReleaseAsync(Guid releaseId, string reason, CancellationToken ct = default) =>
        SendJsonAsync<WithdrawSoftwareReleaseRequest, SoftwareReleaseDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/releases/{releaseId:D}/withdraw",
            new WithdrawSoftwareReleaseRequest(reason),
            ct);

    public Task<ApiResult<RollbackSoftwareResponse>> RollBackSoftwareAsync(Guid productId, Guid releaseId, string reason, CancellationToken ct = default) =>
        SendJsonAsync<RollbackSoftwareRequest, RollbackSoftwareResponse>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software/products/{productId:D}/rollback",
            new RollbackSoftwareRequest(releaseId, reason),
            ct);

    public Task<ApiResult<SoftwareCentreRequestDto>> RejectSoftwareCentreRequestAsync(Guid requestId, string reason, CancellationToken ct = default) =>
        SendJsonAsync<RejectSoftwareCentreRequest, SoftwareCentreRequestDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{requestId:D}/reject",
            new RejectSoftwareCentreRequest(reason),
            ct);

    public Task<ApiResult<UpdateRingDto>> PauseUpdateRingAsync(Guid ringId, CancellationToken ct = default) =>
        SendJsonAsync<object, UpdateRingDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/update-rings/{ringId:D}/pause", new { }, ct);

    public Task<ApiResult<UpdateRingDto>> ResumeUpdateRingAsync(Guid ringId, CancellationToken ct = default) =>
        SendJsonAsync<object, UpdateRingDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/update-rings/{ringId:D}/resume", new { }, ct);

    public Task<ApiResult<ComponentReleaseDto>> ApproveComponentReleaseAsync(Guid releaseId, CancellationToken ct = default) =>
        SendJsonAsync<object, ComponentReleaseDto>(HttpMethod.Post, $"{ProtocolConstants.ApiPrefix}/component-releases/{releaseId:D}/approve", new { }, ct);

    public Task<ApiResult<ComponentReleaseDto>> RevokeComponentReleaseAsync(Guid releaseId, string reason, CancellationToken ct = default) =>
        SendJsonAsync<RevokeComponentReleaseRequest, ComponentReleaseDto>(
            HttpMethod.Post,
            $"{ProtocolConstants.ApiPrefix}/component-releases/{releaseId:D}/revoke",
            new RevokeComponentReleaseRequest(reason),
            ct);

    public Task<ApiResult<OfflineTrustBundleDto>> GetTrustBundleAsync(CancellationToken ct = default) =>
        GetJsonAsync<OfflineTrustBundleDto>($"{ProtocolConstants.ApiPrefix}/component-releases/trust-bundle", ct);

    public Task<ApiResult<IReadOnlyList<SignedBenchmarkProfileEnvelopeDto>>> GetBenchmarkProfilesAsync(CancellationToken ct = default) =>
        GetListAsync<SignedBenchmarkProfileEnvelopeDto>($"{ProtocolConstants.ApiPrefix}/benchmarks/profiles", "benchmark profiles", ct);

    public Task<ApiResult<IReadOnlyList<BenchmarkRunDto>>> GetBenchmarkRunsAsync(Guid? deviceId = null, CancellationToken ct = default)
    {
        var path = deviceId.HasValue
            ? $"{ProtocolConstants.ApiPrefix}/benchmarks/runs?deviceId={deviceId.Value:D}"
            : $"{ProtocolConstants.ApiPrefix}/benchmarks/runs";
        return GetListAsync<BenchmarkRunDto>(path, "benchmark runs", ct);
    }

    private Task<ApiResult<TResponse>> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativePath,
        TRequest payload,
        CancellationToken cancellationToken) =>
        SendJsonAsync<TRequest, TResponse>(
            method,
            relativePath,
            payload,
            attachBearerToken: true,
            allowRefreshRetry: true,
            includeIdempotencyHeader: false,
            cancellationToken);

    private (string? AccessToken, string? RefreshToken) GetTokensSnapshot()
    {
        lock (_tokenLock)
        {
            return (_accessToken, _refreshToken);
        }
    }

    private Uri BuildEndpointUri(string relativePath)
    {
        var baseUrl = _settings.BaseUrl.TrimEnd('/');
        var path = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        return new Uri($"{baseUrl}{path}", UriKind.Absolute);
    }

    private static ApiResult<T> MapHttpError<T>(HttpStatusCode statusCode, string? detail) =>
        statusCode switch
        {
            HttpStatusCode.Unauthorized => ApiResult<T>.Failure(
                ApiErrorKind.Unauthorized,
                detail ?? "Authentication required or session expired (401 Unauthorized).",
                statusCode),
            HttpStatusCode.Forbidden => ApiResult<T>.Failure(
                ApiErrorKind.Forbidden,
                detail ?? "You do not have permission for this action (403 Forbidden).",
                statusCode),
            HttpStatusCode.Conflict => ApiResult<T>.Failure(
                ApiErrorKind.Conflict,
                detail ?? "Record was modified by another user (409 Conflict). Refresh and try again.",
                statusCode),
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => ApiResult<T>.Failure(
                ApiErrorKind.BadRequest,
                detail ?? $"Request rejected by server ({(int)statusCode}).",
                statusCode),
            _ => ApiResult<T>.Failure(
                ApiErrorKind.ServerError,
                detail ?? $"Hive server returned HTTP {(int)statusCode}.",
                statusCode)
        };

    private static async Task<string?> SafeReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("detail", out var detail) &&
                    detail.ValueKind == JsonValueKind.String)
                {
                    return detail.GetString();
                }

                if (doc.RootElement.TryGetProperty("message", out var message) &&
                    message.ValueKind == JsonValueKind.String)
                {
                    return message.GetString();
                }

                if (doc.RootElement.TryGetProperty("title", out var title) &&
                    title.ValueKind == JsonValueKind.String)
                {
                    return title.GetString();
                }
            }

            return body.Length <= 240 ? body : body[..240];
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _refreshLock.Dispose();
        _httpClient.Dispose();
    }
}
