using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Hive.Agent;
using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Domain.Devices;
using Hive.Domain.Resilience;
using Hive.Infrastructure.Sqlite;
using Hive.Windows.Deployments;
using Hive.Windows.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class ResilienceAndPeerCacheWindowsTests : IDisposable
{
    private readonly string _tempDir;

    public ResilienceAndPeerCacheWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CordonHive.E11E12Tests.{Guid.NewGuid():N}");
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

    [Fact]
    public async Task AgentLocalStore_EnforcesByteQuota_CriticalReserve_ExplicitGapCounters_AndAgePruning()
    {
        var dbPath = Path.Combine(_tempDir, "resilience-quota.db");
        await using var store = AgentLocalStore.FromFilePath(
            dbPath,
            maxQueueItems: 50,
            maxQueueBytes: 500,
            criticalReservedBytes: 300);
        await store.InitializeAsync();

        var baseUtc = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        // Routine byte limit is 500 - 300 = 200 bytes. First 120-byte routine item fits.
        var r1 = await store.EnqueueOutboundAsync("telemetry_batch", new string('a', 120), isCritical: false, createdAtUtc: baseUtc);
        Assert.NotNull(r1);

        // Second 120-byte routine item exceeds 200-byte routine allowance -> evicts r1 and increments dropped_routine_count.
        var r2 = await store.EnqueueOutboundAsync("telemetry_batch", new string('b', 120), isCritical: false, createdAtUtc: baseUtc.AddSeconds(10));
        Assert.NotNull(r2);

        // Critical 220-byte item uses reserved critical space without hitting routine eviction.
        var c1 = await store.EnqueueResilientEventAsync(
            new ResilientEventEnvelopeDto(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                "protection_state",
                "agent",
                1,
                IsCritical: true,
                baseUtc.AddSeconds(20),
                null,
                new string('c', 220)),
            cancellationToken: CancellationToken.None);
        Assert.NotNull(c1);

        // Coalesced update increments coalesced_count.
        await store.EnqueueOutboundAsync("telemetry_batch", new string('x', 50), isCritical: false, coalesceKey: "snap", createdAtUtc: baseUtc.AddSeconds(30));
        await store.EnqueueOutboundAsync("telemetry_batch", new string('y', 50), isCritical: false, coalesceKey: "snap", createdAtUtc: baseUtc.AddSeconds(40));

        await store.RecordSyncSuccessAsync(baseUtc.AddMinutes(1), baseUtc.AddMinutes(1).AddSeconds(-2));

        var health = await store.GetQueueHealthAsync(baseUtc.AddMinutes(2));
        Assert.True(health.DroppedRoutineCount >= 1);
        Assert.Equal(1, health.CoalescedCount);
        Assert.Equal(1, health.CriticalPendingCount);
        Assert.False(health.CriticalPersistenceDegraded);
        Assert.Equal(baseUtc.AddMinutes(1), health.LastSuccessfulSyncUtc);

        // Age pruning removes expired routine entries while preserving critical entries.
        var pruned = await store.PruneExpiredRoutineAsync(TimeSpan.FromMinutes(1), baseUtc.AddMinutes(5));
        Assert.True(pruned >= 1);
        var healthAfterPrune = await store.GetQueueHealthAsync(baseUtc.AddMinutes(5));
        Assert.Equal(1, healthAfterPrune.CriticalPendingCount);
        Assert.Equal(0, healthAfterPrune.RoutinePendingCount);
        Assert.True(healthAfterPrune.DroppedExpiredCount >= 1);
    }

    [Fact]
    public async Task AgentUserIpcWorker_GetResilienceStatus_ReportsDegradedStateBlockingPrivilegedWork()
    {
        var dbPath = Path.Combine(_tempDir, "ipc-resilience.db");
        await using var store = AgentLocalStore.FromFilePath(dbPath);
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await store.SetCriticalDegradedStateAsync(true, "Disk quota critical failure", now);

        var runtimeState = new AgentRuntimeState();
        runtimeState.RecordHeartbeatSuccess(now);

        var worker = new AgentUserIpcWorker(
            store,
            runtimeState,
            Options.Create(new AgentOptions()),
            NullLoggerFactory.Instance);

        var req = new IpcEnvelope(ProtocolConstants.IpcProtocolVersion, IpcMessageTypes.GetResilienceStatus, "corr-1", "{}");
        var resp = await worker.HandleRequestAsync(req, "S-1-5-21-user", CancellationToken.None);

        Assert.Equal(IpcMessageTypes.GetResilienceStatus, resp.MessageType);
        var payload = NamedPipeFraming.DeserializePayload<IpcResilienceStatusResponse>(resp.PayloadJson);
        Assert.True(payload.QueueHealth.CriticalPersistenceDegraded);
        Assert.True(payload.PrivilegedWorkBlocked);
        Assert.Contains("Disk quota critical failure", payload.PrivilegedWorkBlockReason);
    }

    [Fact]
    public async Task VerifiedPackageCacheStore_EnforcesDigestOnly_QuotaEviction_CorruptRejection_AndPurge()
    {
        var cacheRoot = Path.Combine(_tempDir, "peer-cache");
        var store = new VerifiedPackageCacheStore(cacheRoot, maxCacheBytes: 100);

        var bytesA = Encoding.UTF8.GetBytes(new string('A', 60));
        var shaA = Convert.ToHexString(SHA256.HashData(bytesA)).ToLowerInvariant();
        var bytesB = Encoding.UTF8.GetBytes(new string('B', 60));
        var shaB = Convert.ToHexString(SHA256.HashData(bytesB)).ToLowerInvariant();

        // Corrupt bytes rejected & deleted
        await using (var corruptStream = new MemoryStream(Encoding.UTF8.GetBytes(new string('Z', 60))))
        {
            var corruptRes = await store.StageAndVerifyAsync(corruptStream, shaA);
            Assert.False(corruptRes.Stored);
            Assert.Equal("sha256_mismatch", corruptRes.ReasonCode);
        }
        Assert.False(store.TryGetInfo(shaA, out _));

        // Store A (60 bytes)
        await using (var streamA = new MemoryStream(bytesA))
        {
            var resA = await store.StageAndVerifyAsync(streamA, shaA);
            Assert.True(resA.Stored);
        }

        // Store B (60 bytes) triggers quota eviction of A (60+60 > 100)
        await using (var streamB = new MemoryStream(bytesB))
        {
            var resB = await store.StageAndVerifyAsync(streamB, shaB);
            Assert.True(resB.Stored);
        }

        Assert.False(store.TryGetInfo(shaA, out _));
        Assert.True(store.TryGetInfo(shaB, out _));
        Assert.Null(store.OpenReadRange("..\\..\\Windows\\System32\\cmd.exe", 0, 10));

        await using (var range = store.OpenReadRange(shaB, 10, 15))
        {
            Assert.NotNull(range);
            var buf = new byte[15];
            var read = await range!.ReadAsync(buf);
            Assert.Equal(15, read);
            Assert.All(buf, b => Assert.Equal((byte)'B', b));
        }

        Assert.Equal(1, store.PurgeAll());
        Assert.Equal(0, store.GetTotalCachedBytes());
    }

    [Fact]
    public async Task PeerCacheServeValidator_EnforcesMtlsReceiver_ProtectedWorkloadDeferral_AndReplayProtection()
    {
        var cacheRoot = Path.Combine(_tempDir, "serve-cache");
        var store = new VerifiedPackageCacheStore(cacheRoot, maxCacheBytes: 1024 * 1024);
        var payload = Encoding.UTF8.GetBytes("VERIFIED-IMMUTABLE-INSTALLER-BYTES");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        await using (var ms = new MemoryStream(payload))
        {
            await store.StageAndVerifyAsync(ms, sha);
        }

        var (priv, pub, keyId) = TransferGrantCrypto.CreateSigningKeyPair();
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var protectedActive = true;

        var grant = TransferGrantCrypto.Sign(
            new PackageTransferGrantDto(Guid.NewGuid(), srcId, "https://10.1.1.2:8443", "THUMB", dstId, "site-a", "lab", Guid.NewGuid(), sha, payload.Length, "nonce-unique-1", 1, now, now.AddMinutes(5), string.Empty, keyId),
            priv,
            pub);

        var validator = new PeerCacheServeValidator(
            store,
            pub,
            srcId,
            () => protectedActive,
            (req, _) => Task.FromResult(new ValidateTransferGrantResponse(true, "grant_valid", payload.Length, now.AddMinutes(5))));

        // Protected workload active -> 503 deferred
        var deferred = await validator.AuthorizeAndOpenReadAsync(grant, dstId, sha, 0, payload.Length, now);
        Assert.False(deferred.Allowed);
        Assert.Equal(503, deferred.HttpStatusCode);

        // Arbitrary path rejected -> 400
        var pathTraversal = await validator.AuthorizeAndOpenReadAsync(grant, dstId, "../secret.txt", 0, 10, now);
        Assert.Equal(400, pathTraversal.HttpStatusCode);

        // Protected cleared -> 200 OK & stream matches
        protectedActive = false;
        var ok = await validator.AuthorizeAndOpenReadAsync(grant, dstId, sha, 0, payload.Length, now);
        Assert.True(ok.Allowed);
        Assert.Equal(200, ok.HttpStatusCode);
        Assert.NotNull(ok.ContentStream);
        await using (var contentStream = ok.ContentStream)
        {
            using var readMs = new MemoryStream();
            await contentStream.CopyToAsync(readMs);
            Assert.Equal(payload, readMs.ToArray());
        }

        // Replayed nonce rejected -> 403
        var replay = await validator.AuthorizeAndOpenReadAsync(grant, dstId, sha, 0, payload.Length, now);
        Assert.False(replay.Allowed);
        Assert.Equal(403, replay.HttpStatusCode);
        Assert.Equal("grant_nonce_replayed", replay.ReasonCode);
    }

    [Fact]
    public async Task PeerAssistedPackageDownloader_VerifiesPeer_QuarantinesCorruptPeerAndFallsBackToCentral_AndRespectsMeteredLinks()
    {
        var goodBytes = Encoding.UTF8.GetBytes("AUTHORITATIVE-PACKAGE-CONTENT-V1");
        var badBytes = Encoding.UTF8.GetBytes("CORRUPTED-PEER-BYTES-ATTACK-0000");
        var goodSha = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();
        var pkgId = Guid.NewGuid();
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var (manPriv, manPub, manKeyId) = ReleaseManifestCrypto.CreateSigningKeyPair();
        var manifest = new SignedReleaseManifest(
            Guid.NewGuid(), Guid.NewGuid(), "Tool", "1.0.0", "msi", goodSha, goodBytes.Length,
            $"/api/v1/packages/{pkgId:D}/content", "/qn", "registry", "HKLM\\Tool", "1.0.0",
            ["ftk.exe"], false, "msi-standard", now.AddMinutes(-5), now.AddHours(1), manKeyId);
        var signedManifest = ReleaseManifestCrypto.Sign(manifest, manPriv, manPub);

        var (grantPriv, grantPub, grantKeyId) = TransferGrantCrypto.CreateSigningKeyPair();
        var grant = TransferGrantCrypto.Sign(
            new PackageTransferGrantDto(Guid.NewGuid(), srcId, "https://10.20.30.5:8443", "THUMB-S", dstId, "site-a", "lab", pkgId, goodSha, goodBytes.Length, "n-dl-1", 1, now, now.AddMinutes(10), string.Empty, grantKeyId),
            grantPriv,
            grantPub);

        var serveCorrupt = true;
        string? observedPeerQuery = null;
        string? observedGrantHeader = null;

        var peerHandler = new StubHttpHandler(req =>
        {
            observedPeerQuery = req.RequestUri?.Query;
            observedGrantHeader = req.Headers.TryGetValues(PeerAssistedPackageDownloader.TransferGrantHeaderName, out var vals)
                ? vals.FirstOrDefault()
                : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(serveCorrupt ? badBytes : goodBytes)
            };
        });

        var centralHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(goodBytes)
        });

        var reportedEvents = new List<ReportTransferEventRequest>();
        var gateway = new FakeGateway(
            _ => new TransferGrantIssuanceResponse(true, "peer_grant_issued", grant, $"/api/v1/packages/{pkgId:D}/content", "ok"),
            ev => reportedEvents.Add(ev));

        using var peerClient = new HttpClient(peerHandler);
        using var centralClient = new HttpClient(centralHandler);
        var downloader = new PeerAssistedPackageDownloader(
            peerClient,
            new ResumablePackageDownloader(centralClient),
            gateway,
            grantPub);

        // 1. Corrupt peer triggers quarantine report + seamless central fallback
        var dest1 = Path.Combine(_tempDir, "fallback.msi");
        var res1 = await downloader.DownloadAsync(
            pkgId,
            new Uri($"https://hive.lan/api/v1/packages/{pkgId:D}/content"),
            dest1,
            signedManifest,
            manPub,
            "lab",
            peerCacheEnabled: true,
            isMeteredConnection: false,
            now);

        Assert.True(res1.Success);
        Assert.False(res1.UsedPeerSource);
        Assert.True(res1.UsedCentralFallback);
        Assert.Equal(goodSha, res1.ActualSha256);
        Assert.Equal(string.Empty, observedPeerQuery); // Grant never in URL
        Assert.False(string.IsNullOrWhiteSpace(observedGrantHeader));
        Assert.Single(reportedEvents);
        Assert.True(reportedEvents[0].QuarantineSourceSuggested);
        Assert.Equal("CorruptHash", reportedEvents[0].Outcome);

        // 2. Healthy peer succeeds directly
        serveCorrupt = false;
        reportedEvents.Clear();
        var dest2 = Path.Combine(_tempDir, "peer-ok.msi");
        var res2 = await downloader.DownloadAsync(
            pkgId,
            new Uri($"https://hive.lan/api/v1/packages/{pkgId:D}/content"),
            dest2,
            signedManifest,
            manPub,
            "lab",
            peerCacheEnabled: true,
            isMeteredConnection: false,
            now);
        Assert.True(res2.Success);
        Assert.True(res2.UsedPeerSource);
        Assert.False(res2.UsedCentralFallback);
        Assert.Equal("Completed", reportedEvents[0].Outcome);

        // 3. Metered link bypasses peer entirely
        reportedEvents.Clear();
        var dest3 = Path.Combine(_tempDir, "metered.msi");
        var res3 = await downloader.DownloadAsync(
            pkgId,
            new Uri($"https://hive.lan/api/v1/packages/{pkgId:D}/content"),
            dest3,
            signedManifest,
            manPub,
            "lab",
            peerCacheEnabled: true,
            isMeteredConnection: true,
            now);
        Assert.True(res3.Success);
        Assert.False(res3.UsedPeerSource);
        Assert.Empty(reportedEvents);
    }

    private sealed class FakeGateway : IPeerTransferGateway
    {
        private readonly Func<RequestTransferGrantRequest, TransferGrantIssuanceResponse> _grantFn;
        private readonly Action<ReportTransferEventRequest> _eventFn;

        public FakeGateway(
            Func<RequestTransferGrantRequest, TransferGrantIssuanceResponse> grantFn,
            Action<ReportTransferEventRequest> eventFn)
        {
            _grantFn = grantFn;
            _eventFn = eventFn;
        }

        public Task<TransferGrantIssuanceResponse> RequestTransferGrantAsync(
            RequestTransferGrantRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_grantFn(request));

        public Task ReportTransferEventAsync(
            ReportTransferEventRequest request,
            CancellationToken cancellationToken = default)
        {
            _eventFn(request);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
