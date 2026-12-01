using Hive.Contracts;
using Microsoft.AspNetCore.SignalR.Client;

namespace Hive.App.Services;

/// <summary>
/// Connects to the server SignalR StateHub (/hubs/state) using the caller's authenticated bearer token.
/// Coalesces rapid StateChanged hints over a bounded window so views perform authoritative API refreshes
/// without notification storms or client-side peer authority.
/// </summary>
public sealed class HiveSignalRService : IAsyncDisposable
{
    private readonly HiveApiClient _apiClient;
    private readonly AppSettings _settings;
    private readonly object _gate = new();
    private readonly HashSet<string> _pendingTypes = new(StringComparer.OrdinalIgnoreCase);

    private HubConnection? _connection;
    private CancellationTokenSource? _debounceCts;
    private bool _isStarting;

    public string ConnectionStatusLabel { get; private set; } = "Polling fallback";
    public bool IsRealtimeConnected { get; private set; }
    public DateTimeOffset? LastHintReceivedLocal { get; private set; }

    public event EventHandler<IReadOnlyList<string>>? StateHintsCoalesced;
    public event EventHandler? ConnectionStatusChanged;

    public HiveSignalRService(HiveApiClient apiClient, AppSettings settings)
    {
        _apiClient = apiClient;
        _settings = settings;
    }

    public async Task EnsureConnectedAsync()
    {
        var token = _apiClient.GetAccessTokenSnapshot();
        if (string.IsNullOrWhiteSpace(token))
        {
            await DisconnectAsync();
            return;
        }

        lock (_gate)
        {
            if (_isStarting || (_connection is not null && _connection.State is HubConnectionState.Connected or HubConnectionState.Connecting or HubConnectionState.Reconnecting))
            {
                return;
            }

            _isStarting = true;
        }

        try
        {
            var hubUrl = $"{_settings.BaseUrl.TrimEnd('/')}/hubs/state";
            var connection = new HubConnectionBuilder()
                .WithUrl(hubUrl, options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult(_apiClient.GetAccessTokenSnapshot());
                    options.UseDefaultCredentials = true;
                })
                .WithAutomaticReconnect(new[]
                {
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(15),
                    TimeSpan.FromSeconds(30)
                })
                .Build();

            connection.On<StateChangedEnvelope>("StateChanged", envelope =>
            {
                EnqueueHint(envelope.Type);
            });

            connection.Reconnecting += _ =>
            {
                SetStatus(connected: false, "Reconnecting SignalR");
                return Task.CompletedTask;
            };

            connection.Reconnected += _ =>
            {
                SetStatus(connected: true, "Live (SignalR)");
                EnqueueHint("Reconnected");
                return Task.CompletedTask;
            };

            connection.Closed += _ =>
            {
                SetStatus(connected: false, "Polling fallback");
                return Task.CompletedTask;
            };

            await connection.StartAsync();

            lock (_gate)
            {
                _connection = connection;
            }

            SetStatus(connected: true, "Live (SignalR)");
        }
        catch
        {
            SetStatus(connected: false, "Polling fallback");
        }
        finally
        {
            lock (_gate)
            {
                _isStarting = false;
            }
        }
    }

    public async Task DisconnectAsync()
    {
        HubConnection? existing;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            existing = _connection;
            _connection = null;
            cts = _debounceCts;
            _debounceCts = null;
            _pendingTypes.Clear();
        }

        cts?.Cancel();
        cts?.Dispose();

        if (existing is not null)
        {
            try
            {
                await existing.StopAsync();
                await existing.DisposeAsync();
            }
            catch
            {
                // Ignore transport teardown errors on sign-out/offline.
            }
        }

        SetStatus(connected: false, "Disconnected");
    }

    private void EnqueueHint(string? eventType)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(eventType))
            {
                _pendingTypes.Add(eventType.Trim());
            }

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            cts = new CancellationTokenSource();
            _debounceCts = cts;
        }

        LastHintReceivedLocal = DateTimeOffset.Now;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500), cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            string[] batch;
            lock (_gate)
            {
                if (_pendingTypes.Count == 0 || cts.IsCancellationRequested)
                {
                    return;
                }

                batch = _pendingTypes.ToArray();
                _pendingTypes.Clear();
            }

            StateHintsCoalesced?.Invoke(this, batch);
        });
    }

    private void SetStatus(bool connected, string label)
    {
        IsRealtimeConnected = connected;
        ConnectionStatusLabel = label;
        ConnectionStatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
    }
}
