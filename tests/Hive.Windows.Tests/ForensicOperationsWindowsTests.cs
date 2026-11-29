using Hive.Contracts;
using Hive.Windows.Operations;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class ForensicOperationsWindowsTests : IDisposable
{
    private readonly string _lockFile = Path.Combine(Path.GetTempPath(), $"hive-ops-locks-{Guid.NewGuid():N}", "locks.json");

    public void Dispose()
    {
        try
        {
            var dir = Path.GetDirectoryName(_lockFile);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class ThrowingProbe : IForensicAdapterProbe
    {
        public string AdapterSource => "crashing-adapter";
        public string ProductName => "FaultyTool";
        public string ProductVersion => "1.0";

        public Task<IReadOnlyList<ForensicOperationEventRequest>> PollAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated adapter native crash");
    }

    private sealed class HangingAsyncProbe : IForensicAdapterProbe
    {
        public string AdapterSource => "hanging-async-adapter";
        public string ProductName => "SlowTool";
        public string ProductVersion => "1.0";

        public async Task<IReadOnlyList<ForensicOperationEventRequest>> PollAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            return Array.Empty<ForensicOperationEventRequest>();
        }
    }

    private sealed class BlockingSyncProbe : IForensicAdapterProbe
    {
        public string AdapterSource => "blocking-sync-adapter";
        public string ProductName => "SyncTool";
        public string ProductVersion => "1.0";

        public Task<IReadOnlyList<ForensicOperationEventRequest>> PollAsync(CancellationToken cancellationToken)
        {
            Thread.Sleep(TimeSpan.FromSeconds(5));
            return Task.FromResult<IReadOnlyList<ForensicOperationEventRequest>>(Array.Empty<ForensicOperationEventRequest>());
        }
    }

    [Fact]
    public async Task IsolatedRunner_ContainsAdapterCrash_AndLocalLockStorePersistsAcrossRestartAndEtaExpiry()
    {
        var runner = new IsolatedForensicAdapterRunner();
        var outcome = await runner.ExecuteProbeAsync(new ThrowingProbe());
        Assert.False(outcome.Succeeded);
        Assert.Equal("adapter_probe_crashed", outcome.SafeErrorCategory);
        Assert.Empty(outcome.Events);

        var opId = Guid.NewGuid();
        var store1 = new LocalProtectionLockStore(_lockFile);
        store1.AcquireOrRenew(new LocalProtectionLockEntry(
            opId,
            "cordon-capture-sdk",
            "Cordon Capture",
            DateTimeOffset.UtcNow.AddHours(-2),
            ExpectedEtaUtc: DateTimeOffset.UtcNow.AddHours(-1))); // Past ETA!

        // Simulate restart with fresh LocalProtectionLockStore instance
        var store2 = new LocalProtectionLockStore(_lockFile);
        Assert.True(store2.HasActiveProtectionLocks(DateTimeOffset.UtcNow.AddDays(10)));
        Assert.Single(store2.ListActiveLocks());

        // Only explicit release clears the lock
        Assert.True(store2.ReleaseExplicitly(opId));
        var store3 = new LocalProtectionLockStore(_lockFile);
        Assert.False(store3.HasActiveProtectionLocks());
    }

    [Fact]
    public async Task IsolatedRunner_BoundsHangingAsyncAndBlockingSyncProbesIndependentlyOfCancellationToken()
    {
        var runner = new IsolatedForensicAdapterRunner();

        var swAsync = System.Diagnostics.Stopwatch.StartNew();
        var asyncTimeout = await runner.ExecuteProbeAsync(new HangingAsyncProbe(), TimeSpan.FromMilliseconds(50));
        swAsync.Stop();
        Assert.False(asyncTimeout.Succeeded);
        Assert.Equal("adapter_timeout", asyncTimeout.SafeErrorCategory);
        Assert.True(swAsync.Elapsed < TimeSpan.FromSeconds(2));

        var swSync = System.Diagnostics.Stopwatch.StartNew();
        var syncTimeout = await runner.ExecuteProbeAsync(new BlockingSyncProbe(), TimeSpan.FromMilliseconds(50));
        swSync.Stop();
        Assert.False(syncTimeout.Succeeded);
        Assert.Equal("adapter_timeout", syncTimeout.SafeErrorCategory);
        Assert.True(swSync.Elapsed < TimeSpan.FromSeconds(2));
    }
}
