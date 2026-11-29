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
}
