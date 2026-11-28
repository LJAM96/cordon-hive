using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Infrastructure.Sqlite;
using Hive.Windows.Ipc;
using Hive.Windows.Power;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hive.Agent;

/// <summary>
/// Polls for signed one-target Wake-on-LAN relay permits when <see cref="AgentOptions.EnableWakeRelay"/>
/// is enabled, verifies and executes each permit via <see cref="WakeOnLanRelayExecutor"/>, and reports
/// transmission attempts back to the server. Idles with zero HTTP or UDP traffic when disabled.
/// </summary>
public sealed class WakeRelayWorker : BackgroundService
{
    private readonly IAgentLocalStore _store;
    private readonly WakeOnLanRelayExecutor _executor;
    private readonly AgentHttpClientFactory _httpClientFactory;
    private readonly AgentOptions _options;
    private readonly ILogger<WakeRelayWorker> _logger;
    private int _consecutiveFailures;

    public WakeRelayWorker(
        IAgentLocalStore store,
        WakeOnLanRelayExecutor executor,
        AgentHttpClientFactory httpClientFactory,
        IOptions<AgentOptions> options,
        ILogger<WakeRelayWorker> logger)
    {
        _store = store;
        _executor = executor;
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableWakeRelay)
        {
            _logger.LogDebug("WakeRelayWorker is disabled by configuration; idling with zero traffic.");
            return;
        }

        await _store.InitializeAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            var outcome = await RunCycleCoreAsync(stoppingToken).ConfigureAwait(false);
            if (outcome.HaltWorker || outcome.Disabled)
            {
                if (outcome.HaltWorker)
                {
                    _logger.LogWarning("WakeRelayWorker halting because device enrollment is {State}.", outcome.EnrollmentState);
                }

                break;
            }

            try
            {
                await Task.Delay(outcome.NextDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task RunOnceAsync(CancellationToken cancellationToken) =>
        _ = await RunCycleCoreAsync(cancellationToken).ConfigureAwait(false);

    private async Task<WakeCycleOutcome> RunCycleCoreAsync(CancellationToken cancellationToken)
    {
        if (!_options.EnableWakeRelay)
        {
            return new WakeCycleOutcome(
                HaltWorker: false,
                Disabled: true,
                EnrollmentState.Pending,
                TimeSpan.Zero);
        }

        var pollInterval = TimeSpan.FromSeconds(Math.Clamp(_options.WakeRelayPollIntervalSeconds, 5, 300));
        var state = await _store.GetDeviceStateAsync(cancellationToken).ConfigureAwait(false);
        var enrollmentState = HeartbeatWorker.ParseEnrollmentState(state?.EnrollmentState);

        if (enrollmentState is EnrollmentState.Revoked or EnrollmentState.Decommissioned)
        {
            return new WakeCycleOutcome(HaltWorker: true, Disabled: false, enrollmentState, TimeSpan.Zero);
        }

        if (state is null ||
            !state.DeviceId.HasValue ||
            state.DeviceId.Value == Guid.Empty ||
            enrollmentState != EnrollmentState.Active)
        {
            return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, pollInterval);
        }

        if (string.IsNullOrWhiteSpace(_options.ApiBaseUrl) ||
            !Uri.TryCreate(_options.ApiBaseUrl, UriKind.Absolute, out var baseUri))
        {
            var delay = RecordFailureAndComputeBackoff(pollInterval, "ApiBaseUrl is not configured.", ex: null);
            return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
        }

        var httpClient = _httpClientFactory.GetOrCreateClient(state.CertificateThumbprint);
        var permitsEndpoint = new Uri(baseUri, $"{ProtocolConstants.ApiPrefix}/agent/wake-permits");

        AgentWakePermitsResponse? permitsResponse;
        try
        {
            using var getRequest = new HttpRequestMessage(HttpMethod.Get, permitsEndpoint);
            getRequest.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));

            using var response = await httpClient.SendAsync(getRequest, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                await HandleRevocationAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                return new WakeCycleOutcome(HaltWorker: true, Disabled: false, EnrollmentState.Revoked, TimeSpan.Zero);
            }

            if (!response.IsSuccessStatusCode)
            {
                var delay = RecordFailureAndComputeBackoff(
                    pollInterval,
                    $"GET wake-permits returned HTTP {(int)response.StatusCode}.",
                    ex: null);
                return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
            }

            permitsResponse = await response.Content
                .ReadFromJsonAsync<AgentWakePermitsResponse>(NamedPipeFraming.SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var delay = RecordFailureAndComputeBackoff(pollInterval, ex.Message, ex);
            return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
        }

        if (permitsResponse is null || permitsResponse.Permits is null || permitsResponse.Permits.Count == 0)
        {
            _consecutiveFailures = 0;
            return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, pollInterval);
        }

        var anyReportFailed = false;
        string? firstReportError = null;
        Exception? firstReportException = null;

        foreach (var permit in permitsResponse.Permits)
        {
            var execResult = await _executor.ExecuteAsync(
                _options.EnableWakeRelay,
                _options.AllowedWakeRelaySubnets,
                state.DeviceId.Value,
                permit,
                permitsResponse.PermitSigningPublicKeyPem,
                DateTimeOffset.UtcNow,
                cancellationToken).ConfigureAwait(false);

            var attemptEndpoint = new Uri(
                baseUri,
                $"{ProtocolConstants.ApiPrefix}/agent/wake/{permit.WakeRequestId:D}/attempt");
            var attemptRequest = new ReportWakeAttemptRequest(
                permit.PermitId,
                execResult.Sent ? "Sent" : "Failed",
                execResult.Message);

            try
            {
                using var postMessage = new HttpRequestMessage(HttpMethod.Post, attemptEndpoint)
                {
                    Content = JsonContent.Create(attemptRequest, options: NamedPipeFraming.SerializerOptions)
                };
                postMessage.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));

                using var postResponse = await httpClient.SendAsync(postMessage, cancellationToken).ConfigureAwait(false);
                if (postResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    await HandleRevocationAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                    return new WakeCycleOutcome(HaltWorker: true, Disabled: false, EnrollmentState.Revoked, TimeSpan.Zero);
                }

                if (!postResponse.IsSuccessStatusCode)
                {
                    anyReportFailed = true;
                    firstReportError ??= $"POST wake attempt returned HTTP {(int)postResponse.StatusCode}.";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                anyReportFailed = true;
                firstReportError ??= ex.Message;
                firstReportException ??= ex;
            }
        }

        if (anyReportFailed)
        {
            var delay = RecordFailureAndComputeBackoff(
                pollInterval,
                firstReportError ?? "Wake attempt reporting failed.",
                firstReportException);
            return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
        }

        _consecutiveFailures = 0;
        return new WakeCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, pollInterval);
    }

    private TimeSpan RecordFailureAndComputeBackoff(TimeSpan baseInterval, string reason, Exception? ex)
    {
        _consecutiveFailures++;
        var backoff = HeartbeatWorker.ComputeJitteredBackoff(_consecutiveFailures, baseInterval);

        if (ex is not null)
        {
            _logger.LogWarning(
                ex,
                "Wake relay cycle failed ({Reason}); backing off for {BackoffSeconds:F1}s.",
                reason,
                backoff.TotalSeconds);
        }
        else
        {
            _logger.LogWarning(
                "Wake relay cycle failed ({Reason}); backing off for {BackoffSeconds:F1}s.",
                reason,
                backoff.TotalSeconds);
        }

        return backoff;
    }

    private async Task HandleRevocationAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        _logger.LogWarning("Wake relay request rejected with HTTP 401/403; transitioning local enrollment state to Revoked and halting.");
        await _store.UpdateEnrollmentStateAsync(
            EnrollmentState.Revoked.ToString(),
            nowUtc,
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record WakeCycleOutcome(
        bool HaltWorker,
        bool Disabled,
        EnrollmentState EnrollmentState,
        TimeSpan NextDelay);
}
