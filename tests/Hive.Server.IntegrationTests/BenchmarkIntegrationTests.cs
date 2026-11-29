using System.Net;
using System.Net.Http.Json;
using Hive.Contracts;
using Hive.Infrastructure.Migrations;
using Xunit;

namespace Hive.Server.IntegrationTests;

public sealed class BenchmarkIntegrationTests
{
    [Fact]
    public void MigrationResources_EmbedBenchmarksMigrationAfterForensicOperations()
    {
        var assembly = typeof(PostgreSqlMigrationRunner).Assembly;
        var sqlResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var benchResource = sqlResources.SingleOrDefault(r => r.EndsWith("0019_Benchmarks.sql", StringComparison.Ordinal));
        Assert.NotNull(benchResource);

        var opsIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0018_ForensicOperations.sql", StringComparison.Ordinal));
        var benchIdx = Array.FindIndex(sqlResources, r => r.EndsWith("0019_Benchmarks.sql", StringComparison.Ordinal));
        Assert.True(opsIdx >= 0 && benchIdx > opsIdx);

        using var stream = assembly.GetManifestResourceStream(benchResource!)!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        Assert.Contains("CREATE TABLE IF NOT EXISTS benchmark_profiles", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS benchmark_runs", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Benchmarks_DefaultOff_ProtectionGuardE9Integration_ThermalAndSpaceGuards_AndComparison_EndToEnd()
    {
        var scratchRoot = @"C:\ProgramData\Cordon\Hive\BenchmarkScratch";

        // 1. Default-off flag blocks benchmark runs with 403
        await using (var offFactory = new HiveServerFactory { EnableBenchmarks = false })
        {
            using var adminOff = offFactory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
            var tokenOff = (await (await adminOff.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest("site-a", 30)))
                .Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;
            using var anonOff = offFactory.CreateClient();
            var devOff = (await (await anonOff.PostAsJsonAsync("/api/v1/devices/enroll", new EnrollDeviceRequest(tokenOff.Token, "WS-B-OFF", "THUMB-B-OFF", null, "1.2.3")))
                .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;

            var profOff = (await (await adminOff.PostAsJsonAsync("/api/v1/benchmarks/profiles", new CreateBenchmarkProfileRequest(
                "Synth", "1.0", "CpuHashing", "1.0", 4096, new string('a', 64)))).Content.ReadFromJsonAsync<SignedBenchmarkProfileEnvelopeDto>())!;

            var blockedResp = await adminOff.PostAsJsonAsync("/api/v1/benchmarks/runs", new StartBenchmarkRunRequest(devOff.DeviceId, profOff.Profile.ProfileId, scratchRoot, true, 50, 10_000_000_000));
            Assert.Equal(HttpStatusCode.Forbidden, blockedResp.StatusCode);
        }

        // 2. Enabled benchmarks enforce E9 lock block, evidence path rejection, thermal/space bounds, repeatable compare
        await using var factory = new HiveServerFactory
        {
            EnableBenchmarks = true,
            BenchmarkAllowlistedScratchRoots = [scratchRoot]
        };
        using var admin = factory.CreateUserClient("S-1-5-21-admin", "Administrator", "*");
        using var supervisor = factory.CreateUserClient("S-1-5-21-sup", "Supervisor", "site-a");
        using var examiner = factory.CreateUserClient("S-1-5-21-ex", "Examiner", "site-a");

        var token = (await (await admin.PostAsJsonAsync("/api/v1/enrollment-tokens", new CreateEnrollmentTokenRequest("site-a", 30)))
            .Content.ReadFromJsonAsync<CreateEnrollmentTokenResponse>())!;
        using var anon = factory.CreateClient();
        var device = (await (await anon.PostAsJsonAsync("/api/v1/devices/enroll", new EnrollDeviceRequest(token.Token, "WS-BENCH-01", "THUMB-BENCH-01", null, "1.2.3")))
            .Content.ReadFromJsonAsync<EnrollDeviceResponse>())!;
        using var devClient = factory.CreateDeviceClient("THUMB-BENCH-01");

        var profile = (await (await admin.PostAsJsonAsync("/api/v1/benchmarks/profiles", new CreateBenchmarkProfileRequest(
            "Forensic Synthetic Hash", "1.0", "CpuHashing", "1.0", 65536, new string('b', 64), RepeatCount: 3, MaxTempCelsius: 85.0, MinFreeSpaceBytes: 2_000_000_000)))
            .Content.ReadFromJsonAsync<SignedBenchmarkProfileEnvelopeDto>())!;

        // Examiner cannot start benchmarks -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await examiner.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, scratchRoot, true, 55, 10_000_000_000))).StatusCode);

        // Evidence path rejected -> 400
        Assert.Equal(HttpStatusCode.BadRequest, (await supervisor.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, @"C:\Evidence\Bench", true, 55, 10_000_000_000))).StatusCode);

        // Thermal limit breach rejected -> 409
        Assert.Equal(HttpStatusCode.Conflict, (await supervisor.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, scratchRoot, true, 95.0, 10_000_000_000))).StatusCode);

        // E9 active forensic operation lock blocks benchmark start -> 409 until explicitly released!
        var opId = Guid.NewGuid();
        var t0 = factory.Clock.GetUtcNow();
        (await devClient.PostAsJsonAsync("/api/v1/agent/operations/events", new ForensicOperationEventRequest(
            opId, "process-presence", "Imager", "1.0", "Imaging", "Detected", "Detected",
            1, null, null, null, "Acquiring", null, null, t0))).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Conflict, (await supervisor.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, scratchRoot, true, 55.0, 10_000_000_000))).StatusCode);

        (await supervisor.PostAsJsonAsync($"/api/v1/operations/{opId:D}/release-lock", new ReleaseOperationLockRequest("Acquisition finished"))).EnsureSuccessStatusCode();

        // Start Run 1 and Run 2 & record repeatable results
        var run1Resp = await supervisor.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, scratchRoot, true, 55.0, 10_000_000_000));
        Assert.Equal(HttpStatusCode.Created, run1Resp.StatusCode);
        var run1 = (await run1Resp.Content.ReadFromJsonAsync<BenchmarkRunDto>())!;

        await devClient.PostAsJsonAsync($"/api/v1/benchmarks/runs/{run1.RunId:D}/results", new RecordBenchmarkResultRequest(
            "Completed", "ok",
            [
                new BenchmarkSampleDto(1, 1.0, 65536, 100.0, "MB/s"),
                new BenchmarkSampleDto(2, 1.0, 65536, 102.0, "MB/s"),
                new BenchmarkSampleDto(3, 1.0, 65536, 101.0, "MB/s")
            ],
            ScratchCleanedConfirmed: true));

        var run2 = (await (await supervisor.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, scratchRoot, true, 56.0, 10_000_000_000)))
            .Content.ReadFromJsonAsync<BenchmarkRunDto>())!;

        await devClient.PostAsJsonAsync($"/api/v1/benchmarks/runs/{run2.RunId:D}/results", new RecordBenchmarkResultRequest(
            "Completed", "ok",
            [
                new BenchmarkSampleDto(1, 1.0, 65536, 120.0, "MB/s"),
                new BenchmarkSampleDto(2, 1.0, 65536, 122.0, "MB/s"),
                new BenchmarkSampleDto(3, 1.0, 65536, 121.0, "MB/s")
            ],
            ScratchCleanedConfirmed: true));

        var cmp = await supervisor.GetFromJsonAsync<BenchmarkComparisonDto>($"/api/v1/benchmarks/compare?runIdA={run1.RunId:D}&runIdB={run2.RunId:D}");
        Assert.NotNull(cmp);
        Assert.True(cmp.Comparable);
        Assert.Equal(101.0, cmp.MedianA);
        Assert.Equal(121.0, cmp.MedianB);

        // 3. Cancelled run cannot be revived by delayed device Completed submission -> 409 Conflict
        var runCancelled = (await (await supervisor.PostAsJsonAsync("/api/v1/benchmarks/runs",
            new StartBenchmarkRunRequest(device.DeviceId, profile.Profile.ProfileId, scratchRoot, true, 55.0, 10_000_000_000)))
            .Content.ReadFromJsonAsync<BenchmarkRunDto>())!;

        var cancelResp = await supervisor.PostAsync($"/api/v1/benchmarks/runs/{runCancelled.RunId:D}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        var lateResultResp = await devClient.PostAsJsonAsync($"/api/v1/benchmarks/runs/{runCancelled.RunId:D}/results", new RecordBenchmarkResultRequest(
            "Completed", "ok",
            [new BenchmarkSampleDto(1, 1.0, 65536, 150.0, "MB/s")],
            ScratchCleanedConfirmed: true));
        Assert.Equal(HttpStatusCode.Conflict, lateResultResp.StatusCode);

        var allRuns = await supervisor.GetFromJsonAsync<BenchmarkRunDto[]>($"/api/v1/benchmarks/runs?deviceId={device.DeviceId:D}");
        var cancelledRecord = allRuns!.Single(r => r.RunId == runCancelled.RunId);
        Assert.Equal("CancelledProtectedWorkload", cancelledRecord.Status);
        Assert.False(cancelledRecord.IsValidForComparison);
    }
}
