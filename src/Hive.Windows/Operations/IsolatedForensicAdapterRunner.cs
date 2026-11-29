using System.Text.Json;
using Hive.Contracts;

namespace Hive.Windows.Operations;

public interface IForensicAdapterProbe
{
    string AdapterSource { get; }
    string ProductName { get; }
    string ProductVersion { get; }

    Task<IReadOnlyList<ForensicOperationEventRequest>> PollAsync(CancellationToken cancellationToken);
}

public sealed record AdapterPollOutcome(
    bool Succeeded,
    string AdapterSource,
    IReadOnlyList<ForensicOperationEventRequest> Events,
    string? SafeErrorCategory = null);

public sealed record LocalProtectionLockEntry(
    Guid OperationId,
    string AdapterSource,
    string ProductName,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset? ExpectedEtaUtc);

/// <summary>
/// Executes forensic operation adapter probes with strict exception/timeout isolation so a faulty
/// or crashing adapter never disrupts the host process or forensic workload (FR26, V35).
/// </summary>
public sealed class IsolatedForensicAdapterRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    public async Task<AdapterPollOutcome> ExecuteProbeAsync(
        IForensicAdapterProbe probe,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);

        var budget = timeout ?? DefaultTimeout;
        if (budget <= TimeSpan.Zero)
        {
            budget = TimeSpan.FromMilliseconds(1);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(budget);

        var probeTask = Task.Run(() => probe.PollAsync(timeoutCts.Token), CancellationToken.None);
        _ = probeTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            var events = await probeTask.WaitAsync(budget, cancellationToken).ConfigureAwait(false);
            return new AdapterPollOutcome(true, probe.AdapterSource, events ?? Array.Empty<ForensicOperationEventRequest>());
        }
        catch (TimeoutException)
        {
            timeoutCts.Cancel();
            return new AdapterPollOutcome(false, probe.AdapterSource, Array.Empty<ForensicOperationEventRequest>(), "adapter_timeout");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timeoutCts.Cancel();
            return new AdapterPollOutcome(false, probe.AdapterSource, Array.Empty<ForensicOperationEventRequest>(), "adapter_timeout");
        }
        catch (OperationCanceledException)
        {
            timeoutCts.Cancel();
            throw;
        }
        catch (Exception)
        {
            return new AdapterPollOutcome(false, probe.AdapterSource, Array.Empty<ForensicOperationEventRequest>(), "adapter_probe_crashed");
        }
    }
}

/// <summary>
/// Persists active forensic workload protection locks locally on disk across offline periods and restarts (V35).
/// Never auto-releases locks based on time/ETA expiry.
/// </summary>
public sealed class LocalProtectionLockStore
{
    private readonly string _filePath;
    private readonly object _syncRoot = new();

    public LocalProtectionLockStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public void AcquireOrRenew(LocalProtectionLockEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_syncRoot)
        {
            var entries = LoadMapLocked();
            entries[entry.OperationId] = entry;
            SaveMapLocked(entries);
        }
    }

    public bool ReleaseExplicitly(Guid operationId)
    {
        lock (_syncRoot)
        {
            var entries = LoadMapLocked();
            if (!entries.Remove(operationId))
            {
                return false;
            }

            SaveMapLocked(entries);
            return true;
        }
    }

    public bool HasActiveProtectionLocks(DateTimeOffset? _ = null)
    {
        // Note: DateTimeOffset parameter intentionally ignored for release; ETA never auto-releases lock (V35).
        return ListActiveLocks().Count > 0;
    }

    public IReadOnlyList<LocalProtectionLockEntry> ListActiveLocks()
    {
        lock (_syncRoot)
        {
            return LoadMapLocked().Values
                .OrderBy(e => e.AcquiredAtUtc)
                .ToList();
        }
    }

    private Dictionary<Guid, LocalProtectionLockEntry> LoadMapLocked()
    {
        if (!File.Exists(_filePath))
        {
            return new Dictionary<Guid, LocalProtectionLockEntry>();
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var list = JsonSerializer.Deserialize<LocalProtectionLockEntry[]>(json);
            return (list ?? Array.Empty<LocalProtectionLockEntry>()).ToDictionary(e => e.OperationId);
        }
        catch
        {
            // Fail closed if store file is corrupted: caller treats lock as indeterminate rather than silently clear.
            return new Dictionary<Guid, LocalProtectionLockEntry>
            {
                [Guid.Empty] = new LocalProtectionLockEntry(Guid.Empty, "corrupt_store_guard", "ProtectionGuard", DateTimeOffset.UtcNow, null)
            };
        }
    }

    private void SaveMapLocked(Dictionary<Guid, LocalProtectionLockEntry> map)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(map.Values.ToArray());
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
