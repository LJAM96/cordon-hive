using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Infrastructure.Sqlite;
using Hive.Windows.Ipc;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Live cross-language interoperability tests between C# <see cref="NamedPipeClient"/> /
/// <see cref="AgentLocalStore"/> and the native Rust <c>hive-agent.exe</c> binary (R5 / V46 / V47).
/// </summary>
public sealed class RustAgentInteropTests : IDisposable
{
    private readonly string _tempDir;

    public RustAgentInteropTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CordonHiveRustInterop", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CordonHive.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate CordonHive.sln ancestor directory.");
    }

    private static string ResolveRustAgentExe()
    {
        var repoRoot = FindRepoRoot();
        var release = Path.Combine(repoRoot, "native", "target", "release", "hive-agent.exe");
        if (File.Exists(release))
        {
            return release;
        }
        var debug = Path.Combine(repoRoot, "native", "target", "debug", "hive-agent.exe");
        if (File.Exists(debug))
        {
            return debug;
        }
        throw new FileNotFoundException(
            $"Native Rust hive-agent.exe not found at '{release}' or '{debug}'. Run cargo build first.");
    }

    private static Process StartRustSyntheticAgent(string exePath, string pipeName, string? dbPath, int durationSeconds = 30)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--console");
        psi.ArgumentList.Add("--synthetic");
        psi.ArgumentList.Add("--duration-seconds");
        psi.ArgumentList.Add(durationSeconds.ToString());
        psi.ArgumentList.Add("--pipe-name");
        psi.ArgumentList.Add(pipeName);
        if (!string.IsNullOrWhiteSpace(dbPath))
        {
            psi.ArgumentList.Add("--db-path");
            psi.ArgumentList.Add(dbPath);
        }

        return Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start hive-agent.exe synthetic process.");
    }

    private static async Task<NamedPipeClient> ConnectWithRetryAsync(string pipeName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        Exception? lastErr = null;
        while (DateTime.UtcNow < deadline)
        {
            var client = new NamedPipeClient(pipeName);
            try
            {
                await client.ConnectAsync(timeoutMilliseconds: 500).ConfigureAwait(false);
                return client;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or FileNotFoundException)
            {
                lastErr = ex;
                await client.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
        throw new TimeoutException($"Timed out connecting C# NamedPipeClient to Rust pipe '{pipeName}'.", lastErr);
    }

    private static async Task StopProcessCleanlyAsync(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore exit race.
        }
    }

    [Fact]
    public async Task V47_CSharpNamedPipeClient_InteroperatesEndToEnd_WithLiveRustAgent()
    {
        var exePath = ResolveRustAgentExe();
        var pipeName = $"CordonHive.RustInterop.{Guid.NewGuid():N}";
        var expectedSid = WindowsIdentity.GetCurrent().User?.Value;
        Assert.False(string.IsNullOrWhiteSpace(expectedSid));

        using var rustProc = StartRustSyntheticAgent(exePath, pipeName, dbPath: null, durationSeconds: 30);
        try
        {
            await using var client = await ConnectWithRetryAsync(pipeName);

            // 1. hello + OS caller SID verification (spoofed claim in ClientName ignored)
            var helloReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.Hello,
                Guid.NewGuid().ToString("N"),
                NamedPipeFraming.SerializePayload(new IpcHelloRequest(1, "SpoofedSid:S-1-5-18-FAKE"))));

            Assert.Equal(IpcMessageTypes.Hello, helloReply.MessageType);
            var helloPayload = NamedPipeFraming.DeserializePayload<IpcHelloResponse>(helloReply.PayloadJson);
            Assert.Equal(ProtocolConstants.IpcProtocolVersion, helloPayload.ServerVersion);
            Assert.Equal(expectedSid, helloPayload.AuthenticatedCallerSid);

            // 2. get_status
            var statusReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetStatus,
                Guid.NewGuid().ToString("N"),
                "{}"));
            var statusPayload = NamedPipeFraming.DeserializePayload<IpcAgentStatusResponse>(statusReply.PayloadJson);
            Assert.NotNull(statusPayload.DeviceId);
            Assert.Equal("Active", statusPayload.EnrollmentState);

            // 3. get_local_telemetry within <= 65536 framing bound
            var telemetryReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetLocalTelemetry,
                Guid.NewGuid().ToString("N"),
                "{}"));
            Assert.Equal(IpcMessageTypes.GetLocalTelemetry, telemetryReply.MessageType);
            var telemetryPayload = NamedPipeFraming.DeserializePayload<IpcLocalTelemetryResponse>(telemetryReply.PayloadJson);
            Assert.NotNull(telemetryPayload);

            // 4. set_protection_lock -> get_protection_lock -> get_resilience_status (fail-closed)
            var lockSetReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.SetProtectionLock,
                Guid.NewGuid().ToString("N"),
                NamedPipeFraming.SerializePayload(new IpcProtectionLockRequest(true, "r5-interop"))));
            var lockSetPayload = NamedPipeFraming.DeserializePayload<IpcProtectionLockResponse>(lockSetReply.PayloadJson);
            Assert.True(lockSetPayload.ProtectedModeActive);
            Assert.Equal("r5-interop", lockSetPayload.ReasonCode);
            Assert.Equal(expectedSid, lockSetPayload.LockedBySid);

            var lockGetReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetProtectionLock,
                Guid.NewGuid().ToString("N"),
                "{}"));
            var lockGetPayload = NamedPipeFraming.DeserializePayload<IpcProtectionLockResponse>(lockGetReply.PayloadJson);
            Assert.True(lockGetPayload.ProtectedModeActive);
            Assert.Equal("r5-interop", lockGetPayload.ReasonCode);

            var resilienceReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetResilienceStatus,
                Guid.NewGuid().ToString("N"),
                "{}"));
            var resiliencePayload = NamedPipeFraming.DeserializePayload<IpcResilienceStatusResponse>(resilienceReply.PayloadJson);
            Assert.True(resiliencePayload.PrivilegedWorkBlocked);

            // 5. Unsupported message type returns canonical UNSUPPORTED_MESSAGE_TYPE error
            var unsupportedReply = await client.SendAsync(new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.RequestEligibleUpdate,
                Guid.NewGuid().ToString("N"),
                "{}"));
            Assert.Equal(IpcMessageTypes.Error, unsupportedReply.MessageType);
            using var errDoc = JsonDocument.Parse(unsupportedReply.PayloadJson);
            Assert.Equal("UNSUPPORTED_MESSAGE_TYPE", errDoc.RootElement.GetProperty("code").GetString());
        }
        finally
        {
            await StopProcessCleanlyAsync(rustProc);
        }
    }

    [Fact]
    public async Task V46_SqliteAgentDb_BidirectionalCutoverAndRollback_BetweenCSharpAndRust()
    {
        var exePath = ResolveRustAgentExe();
        var pipeName = $"CordonHive.RustCutover.{Guid.NewGuid():N}";
        var dbPath = Path.Combine(_tempDir, "cutover-agent.db");
        var deviceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 11, 29, 16, 0, 0, TimeSpan.Zero);

        // Phase 1: Seed state + queued telemetry + sync cursor using C# AgentLocalStore (simulating C# Hive.Agent before cutover).
        await using (var csharpBefore = AgentLocalStore.FromFilePath(dbPath, maxQueueItems: 50))
        {
            await csharpBefore.InitializeAsync();
            await csharpBefore.SaveDeviceStateAsync(new AgentDeviceState(
                DeviceId: deviceId,
                SiteId: "lab-cutover",
                CertificateThumbprint: "AABBCCDD11223344",
                EnrollmentState: EnrollmentState.Active.ToString(),
                PolicyRevision: 19,
                LastHeartbeatUtc: now,
                ProtectedModeActive: false,
                UpdatedAtUtc: now));
            await csharpBefore.EnqueueOutboundAsync(
                "telemetry_batch",
                "{\"samples\":[]}",
                isCritical: false,
                createdAtUtc: now);
            await csharpBefore.SaveSyncCursorAsync("fleet_health_bookmarks", "csharp-bm-7", now);
        }

        // Phase 2: Cut over to native Rust agent on the exact same agent.db and mutate protection lock via IPC.
        using (var rustProc = StartRustSyntheticAgent(exePath, pipeName, dbPath, durationSeconds: 20))
        {
            try
            {
                await using var client = await ConnectWithRetryAsync(pipeName);
                var statusReply = await client.SendAsync(new IpcEnvelope(
                    ProtocolConstants.IpcProtocolVersion,
                    IpcMessageTypes.GetStatus,
                    Guid.NewGuid().ToString("N"),
                    "{}"));
                var status = NamedPipeFraming.DeserializePayload<IpcAgentStatusResponse>(statusReply.PayloadJson);

                Assert.Equal(deviceId, status.DeviceId);
                Assert.Equal("Active", status.EnrollmentState);
                Assert.Equal(19, status.PolicyRevision);
                Assert.True(status.PendingQueueCount >= 1);
                Assert.False(status.ProtectedModeActive);

                var lockReply = await client.SendAsync(new IpcEnvelope(
                    ProtocolConstants.IpcProtocolVersion,
                    IpcMessageTypes.SetProtectionLock,
                    Guid.NewGuid().ToString("N"),
                    NamedPipeFraming.SerializePayload(new IpcProtectionLockRequest(true, "r5-cutover-check"))));
                var lockPayload = NamedPipeFraming.DeserializePayload<IpcProtectionLockResponse>(lockReply.PayloadJson);
                Assert.True(lockPayload.ProtectedModeActive);
            }
            finally
            {
                await StopProcessCleanlyAsync(rustProc);
            }
        }

        // Phase 3: Re-open the same agent.db with C# AgentLocalStore (simulating inspection or rollback).
        await using var csharpAfter = AgentLocalStore.FromFilePath(dbPath, maxQueueItems: 50);
        await csharpAfter.InitializeAsync();

        var reloadedState = await csharpAfter.GetDeviceStateAsync();
        Assert.NotNull(reloadedState);
        Assert.Equal(deviceId, reloadedState!.DeviceId);
        Assert.Equal("lab-cutover", reloadedState.SiteId);
        Assert.Equal("AABBCCDD11223344", reloadedState.CertificateThumbprint);
        Assert.Equal(19, reloadedState.PolicyRevision);
        Assert.True(reloadedState.ProtectedModeActive);

        var lockCursor = await csharpAfter.GetSyncCursorAsync("maintenance_lock");
        Assert.False(string.IsNullOrWhiteSpace(lockCursor));
        Assert.Contains("r5-cutover-check", lockCursor!, StringComparison.Ordinal);

        var preservedBookmark = await csharpAfter.GetSyncCursorAsync("fleet_health_bookmarks");
        Assert.Equal("csharp-bm-7", preservedBookmark);

        var pendingCount = await csharpAfter.GetOutboundCountAsync();
        Assert.True(pendingCount >= 1);
    }
}
