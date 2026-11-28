using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Infrastructure.Sqlite;
using Hive.Windows.Fleet;
using Hive.Windows.Ipc;
using Hive.Windows.SystemInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hive.Agent;

/// <summary>
/// Periodically collects Windows hardware, OS, and sanitized Event Log health observations
/// when <see cref="AgentOptions.EnableFleetIntelligenceCollection"/> is enabled, persisting
/// Event Log bookmarks in <see cref="IAgentLocalStore"/> and queueing failed uploads offline.
/// </summary>
public sealed class FleetIntelligenceWorker : BackgroundService
{
    public const string HealthBookmarksCursorKey = "fleet_health_bookmarks";
    public const string HardwareObservationItemType = "fleet_hardware_observation";
    public const string OsObservationItemType = "fleet_os_observation";
    public const string HealthEventBatchItemType = "fleet_health_events";

    public const string HardwareCoalesceKey = "fleet_hardware";
    public const string OsCoalesceKey = "fleet_os";

    private readonly IAgentLocalStore _store;
    private readonly IHardwareInventoryCollector _hardwareCollector;
    private readonly IOsObservationCollector _osCollector;
    private readonly IEventLogHealthCollector _healthCollector;
    private readonly WindowsMachineInfoProvider _machineInfoProvider;
    private readonly AgentHttpClientFactory _httpClientFactory;
    private readonly AgentOptions _options;
    private readonly ILogger<FleetIntelligenceWorker> _logger;

    private Guid _bootId;
    private long _sequence;
    private int _consecutiveFailures;

    public FleetIntelligenceWorker(
        IAgentLocalStore store,
        IHardwareInventoryCollector hardwareCollector,
        IOsObservationCollector osCollector,
        IEventLogHealthCollector healthCollector,
        WindowsMachineInfoProvider machineInfoProvider,
        AgentHttpClientFactory httpClientFactory,
        IOptions<AgentOptions> options,
        ILogger<FleetIntelligenceWorker> logger)
    {
        _store = store;
        _hardwareCollector = hardwareCollector;
        _osCollector = osCollector;
        _healthCollector = healthCollector;
        _machineInfoProvider = machineInfoProvider;
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableFleetIntelligenceCollection)
        {
            _logger.LogDebug("FleetIntelligenceWorker is disabled by configuration; idling with zero traffic.");
            return;
        }

        await _store.InitializeAsync(stoppingToken).ConfigureAwait(false);
        _bootId = _machineInfoProvider.GetMachineInfo().BootId;

        while (!stoppingToken.IsCancellationRequested)
        {
            var outcome = await CollectAndSendOnceAsync(stoppingToken).ConfigureAwait(false);
            if (outcome.HaltWorker || outcome.Disabled)
            {
                if (outcome.HaltWorker)
                {
                    _logger.LogWarning("FleetIntelligenceWorker halting because device enrollment is {State}.", outcome.EnrollmentState);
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

    public async Task<FleetCycleOutcome> CollectAndSendOnceAsync(CancellationToken cancellationToken)
    {
        if (!_options.EnableFleetIntelligenceCollection)
        {
            return new FleetCycleOutcome(
                HaltWorker: false,
                Disabled: true,
                EnrollmentState: EnrollmentState.Pending,
                NextDelay: TimeSpan.Zero);
        }

        var pollInterval = TimeSpan.FromMinutes(Math.Clamp(_options.FleetPollIntervalMinutes, 1, 1440));
        var retryBaseInterval = TimeSpan.FromSeconds(Math.Clamp(_options.HeartbeatIntervalSeconds, 5, 60));

        var state = await _store.GetDeviceStateAsync(cancellationToken).ConfigureAwait(false);
        var enrollmentState = HeartbeatWorker.ParseEnrollmentState(state?.EnrollmentState);

        if (enrollmentState is EnrollmentState.Revoked or EnrollmentState.Decommissioned)
        {
            return new FleetCycleOutcome(HaltWorker: true, Disabled: false, enrollmentState, TimeSpan.Zero);
        }

        if (state is null || enrollmentState != EnrollmentState.Active)
        {
            return new FleetCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, retryBaseInterval);
        }

        if (_bootId == Guid.Empty)
        {
            _bootId = _machineInfoProvider.GetMachineInfo().BootId;
        }

        var seq = Interlocked.Increment(ref _sequence);
        var nowUtc = DateTimeOffset.UtcNow;

        var hardware = _hardwareCollector.Collect(_bootId, seq);
        var os = _osCollector.Collect(_bootId, seq);
        var previousBookmarkXml = await _store
            .GetSyncCursorAsync(HealthBookmarksCursorKey, cancellationToken)
            .ConfigureAwait(false);
        var (healthBatch, updatedBookmarkXml) = _healthCollector.Collect(_bootId, seq, previousBookmarkXml);

        if (!string.IsNullOrWhiteSpace(updatedBookmarkXml) &&
            !string.Equals(previousBookmarkXml, updatedBookmarkXml, StringComparison.Ordinal))
        {
            await _store
                .SaveSyncCursorAsync(HealthBookmarksCursorKey, updatedBookmarkXml, nowUtc, cancellationToken)
                .ConfigureAwait(false);
        }

        var pendingPayloads = BuildCurrentPayloads(hardware, os, healthBatch);

        if (string.IsNullOrWhiteSpace(_options.ApiBaseUrl) ||
            !Uri.TryCreate(_options.ApiBaseUrl, UriKind.Absolute, out var baseUri))
        {
            await EnqueuePayloadsAsync(pendingPayloads, nowUtc, cancellationToken).ConfigureAwait(false);
            var delay = RecordFailureAndComputeBackoff(retryBaseInterval, "ApiBaseUrl is not configured.", null);
            return new FleetCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
        }

        var httpClient = _httpClientFactory.GetOrCreateClient(state.CertificateThumbprint);

        var drainResult = await DrainQueuedAsync(httpClient, baseUri, nowUtc, cancellationToken).ConfigureAwait(false);
        if (drainResult.Halted)
        {
            return new FleetCycleOutcome(HaltWorker: true, Disabled: false, EnrollmentState.Revoked, TimeSpan.Zero);
        }

        if (!drainResult.Succeeded)
        {
            await EnqueuePayloadsAsync(pendingPayloads, nowUtc, cancellationToken).ConfigureAwait(false);
            var delay = RecordFailureAndComputeBackoff(retryBaseInterval, drainResult.FailureReason ?? "Queued fleet drain failed.", drainResult.Exception);
            return new FleetCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
        }

        var anyFailed = false;
        string? firstFailureReason = null;
        Exception? firstException = null;

        foreach (var item in pendingPayloads)
        {
            try
            {
                var endpoint = new Uri(baseUri, item.EndpointPath);
                var outcome = await PostJsonPayloadAsync(httpClient, endpoint, item.PayloadJson, cancellationToken)
                    .ConfigureAwait(false);

                if (outcome == PostOutcome.UnauthorizedOrForbidden)
                {
                    await HandleRevocationAsync(nowUtc, cancellationToken).ConfigureAwait(false);
                    return new FleetCycleOutcome(HaltWorker: true, Disabled: false, EnrollmentState.Revoked, TimeSpan.Zero);
                }

                if (outcome != PostOutcome.Success)
                {
                    anyFailed = true;
                    firstFailureReason ??= $"Server returned non-success status for {item.EndpointPath}.";
                    await EnqueueSinglePayloadAsync(item, nowUtc, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                anyFailed = true;
                firstFailureReason ??= ex.Message;
                firstException ??= ex;
                await EnqueueSinglePayloadAsync(item, nowUtc, cancellationToken).ConfigureAwait(false);
            }
        }

        if (anyFailed)
        {
            var delay = RecordFailureAndComputeBackoff(retryBaseInterval, firstFailureReason ?? "Fleet upload failed.", firstException);
            return new FleetCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, delay);
        }

        _consecutiveFailures = 0;
        return new FleetCycleOutcome(HaltWorker: false, Disabled: false, enrollmentState, pollInterval);
    }

    private static List<FleetOutboundPayload> BuildCurrentPayloads(
        HardwareObservationRequest hardware,
        OsObservationRequest os,
        HealthEventBatchRequest healthBatch)
    {
        var items = new List<FleetOutboundPayload>(3)
        {
            new(
                HardwareObservationItemType,
                HardwareCoalesceKey,
                $"{ProtocolConstants.ApiPrefix}/agent/hardware",
                JsonSerializer.Serialize(hardware, NamedPipeFraming.SerializerOptions)),
            new(
                OsObservationItemType,
                OsCoalesceKey,
                $"{ProtocolConstants.ApiPrefix}/agent/os",
                JsonSerializer.Serialize(os, NamedPipeFraming.SerializerOptions))
        };

        if (healthBatch.Events.Count > 0 || healthBatch.LogGapDetected)
        {
            items.Add(new(
                HealthEventBatchItemType,
                null,
                $"{ProtocolConstants.ApiPrefix}/agent/health-events",
                JsonSerializer.Serialize(healthBatch, NamedPipeFraming.SerializerOptions)));
        }

        return items;
    }

    private async Task<DrainResult> DrainQueuedAsync(
        HttpClient httpClient,
        Uri baseUri,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var limit = Math.Clamp(_store.MaxQueueItems, 1, 1000);
        var pending = await _store.GetPendingOutboundAsync(limit, cancellationToken).ConfigureAwait(false);
        var fleetItems = pending
            .Where(static item => TryGetEndpointForItemType(item.ItemType, out _))
            .ToArray();

        if (fleetItems.Length == 0)
        {
            return DrainResult.Success();
        }

        var completedIds = new List<long>(fleetItems.Length);

        foreach (var item in fleetItems)
        {
            if (!TryGetEndpointForItemType(item.ItemType, out var endpointPath))
            {
                continue;
            }

            try
            {
                var endpoint = new Uri(baseUri, endpointPath);
                var outcome = await PostJsonPayloadAsync(httpClient, endpoint, item.PayloadJson, cancellationToken)
                    .ConfigureAwait(false);

                if (outcome == PostOutcome.UnauthorizedOrForbidden)
                {
                    if (completedIds.Count > 0)
                    {
                        await _store.RemoveOutboundBatchAsync(completedIds, cancellationToken).ConfigureAwait(false);
                    }

                    await HandleRevocationAsync(nowUtc, cancellationToken).ConfigureAwait(false);
                    return DrainResult.Revoked();
                }

                if (outcome != PostOutcome.Success)
                {
                    if (completedIds.Count > 0)
                    {
                        await _store.RemoveOutboundBatchAsync(completedIds, cancellationToken).ConfigureAwait(false);
                    }

                    return DrainResult.Failed($"Queued fleet upload to {endpointPath} returned non-success status.", null);
                }

                completedIds.Add(item.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (completedIds.Count > 0)
                {
                    await _store.RemoveOutboundBatchAsync(completedIds, cancellationToken).ConfigureAwait(false);
                }

                return DrainResult.Failed(ex.Message, ex);
            }
        }

        if (completedIds.Count > 0)
        {
            await _store.RemoveOutboundBatchAsync(completedIds, cancellationToken).ConfigureAwait(false);
        }

        return DrainResult.Success();
    }

    private static bool TryGetEndpointForItemType(string itemType, out string endpointPath)
    {
        switch (itemType)
        {
            case HardwareObservationItemType:
                endpointPath = $"{ProtocolConstants.ApiPrefix}/agent/hardware";
                return true;
            case OsObservationItemType:
                endpointPath = $"{ProtocolConstants.ApiPrefix}/agent/os";
                return true;
            case HealthEventBatchItemType:
                endpointPath = $"{ProtocolConstants.ApiPrefix}/agent/health-events";
                return true;
            default:
                endpointPath = string.Empty;
                return false;
        }
    }

    private async Task EnqueuePayloadsAsync(
        IReadOnlyList<FleetOutboundPayload> payloads,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        foreach (var payload in payloads)
        {
            await EnqueueSinglePayloadAsync(payload, nowUtc, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task EnqueueSinglePayloadAsync(
        FleetOutboundPayload payload,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        _store.EnqueueOutboundAsync(
            payload.ItemType,
            payload.PayloadJson,
            isCritical: false,
            coalesceKey: payload.CoalesceKey,
            createdAtUtc: nowUtc,
            cancellationToken: cancellationToken);

    private static async Task<PostOutcome> PostJsonPayloadAsync(
        HttpClient httpClient,
        Uri endpoint,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payloadJson, System.Text.Encoding.UTF8, "application/json")
        };
        message.Headers.Add(ProtocolConstants.CorrelationIdHeader, Guid.NewGuid().ToString("N"));

        using var response = await httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return PostOutcome.UnauthorizedOrForbidden;
        }

        return response.IsSuccessStatusCode ? PostOutcome.Success : PostOutcome.TransientError;
    }

    private TimeSpan RecordFailureAndComputeBackoff(TimeSpan retryBaseInterval, string reason, Exception? ex)
    {
        _consecutiveFailures++;
        var backoff = HeartbeatWorker.ComputeJitteredBackoff(_consecutiveFailures, retryBaseInterval);

        if (ex is not null)
        {
            _logger.LogWarning(
                ex,
                "Fleet intelligence upload failed ({Reason}); queued offline payload(s) and backing off for {BackoffSeconds:F1}s.",
                reason,
                backoff.TotalSeconds);
        }
        else
        {
            _logger.LogWarning(
                "Fleet intelligence upload failed ({Reason}); queued offline payload(s) and backing off for {BackoffSeconds:F1}s.",
                reason,
                backoff.TotalSeconds);
        }

        return backoff;
    }

    private async Task HandleRevocationAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        _logger.LogWarning("Fleet intelligence upload rejected with HTTP 401/403; transitioning local enrollment state to Revoked and halting.");
        await _store.UpdateEnrollmentStateAsync(
            EnrollmentState.Revoked.ToString(),
            nowUtc,
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record FleetOutboundPayload(
        string ItemType,
        string? CoalesceKey,
        string EndpointPath,
        string PayloadJson);

    private enum PostOutcome
    {
        Success,
        TransientError,
        UnauthorizedOrForbidden
    }

    private readonly record struct DrainResult(bool Succeeded, bool Halted, string? FailureReason, Exception? Exception)
    {
        public static DrainResult Success() => new(true, false, null, null);
        public static DrainResult Revoked() => new(false, true, null, null);
        public static DrainResult Failed(string reason, Exception? ex) => new(false, false, reason, ex);
    }
}

public sealed record FleetCycleOutcome(
    bool HaltWorker,
    bool Disabled,
    EnrollmentState EnrollmentState,
    TimeSpan NextDelay);
