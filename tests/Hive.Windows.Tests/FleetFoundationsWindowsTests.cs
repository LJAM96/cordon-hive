using System.Diagnostics;
using Hive.Domain.Fleet;
using Hive.Windows.Fleet;
using Hive.Windows.SystemInfo;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class FleetFoundationsWindowsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public FleetFoundationsWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CordonHiveFleetWindowsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "agent-fleet-test.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void V25_WindowsHardwareInventoryCollector_RealHost_FinishesUnder2Seconds_FixedDisksOnly_AndNullUnsafeSensors()
    {
        var collector = new WindowsHardwareInventoryCollector();
        var bootId = Guid.NewGuid();

        var sw = Stopwatch.StartNew();
        var observation = collector.Collect(bootId, sequence: 1);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 2000, $"Hardware inventory took {sw.ElapsedMilliseconds}ms.");
        Assert.Equal(bootId, observation.BootId);
        Assert.Equal(1, observation.Sequence);
        Assert.Equal("WindowsNativeReadOnly", observation.Source);

        // CPU
        Assert.NotNull(observation.Cpu);
        Assert.False(string.IsNullOrWhiteSpace(observation.Cpu!.Name));
        Assert.Equal(Environment.ProcessorCount, observation.Cpu.LogicalCores);
        Assert.True(observation.Cpu.PhysicalCores >= 1);
        Assert.Null(observation.Cpu.TemperatureCelsius);
        Assert.Null(observation.Cpu.IsThrottling);
        Assert.Equal(WindowsHardwareInventoryCollector.SensorNotQueriedSafelyReason, observation.Cpu.ReasonIfUnavailable);

        // Memory
        Assert.NotNull(observation.Memory);
        Assert.True(observation.Memory!.TotalBytes > 0);
        Assert.NotNull(observation.Memory.AvailableBytes);
        Assert.InRange(observation.Memory.AvailableBytes!.Value, 0L, observation.Memory.TotalBytes);
        Assert.Null(observation.Memory.ConfiguredSpeedMhz);
        Assert.Null(observation.Memory.SlotCount);
        Assert.Equal(WindowsHardwareInventoryCollector.SensorNotQueriedSafelyReason, observation.Memory.ReasonIfUnavailable);

        // Fixed disks ONLY (never Removable / CDRom / Network)
        var expectedFixedKeys = DriveInfo.GetDrives()
            .Where(static d => d.DriveType == DriveType.Fixed)
            .Select(static d => d.Name.Trim().TrimEnd('\\').ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var forbiddenKeys = DriveInfo.GetDrives()
            .Where(static d => d.DriveType != DriveType.Fixed)
            .Select(static d => d.Name.Trim().TrimEnd('\\').ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.NotEmpty(observation.ManagedDisks);
        foreach (var disk in observation.ManagedDisks)
        {
            Assert.Contains(disk.DiskKey, expectedFixedKeys);
            Assert.DoesNotContain(disk.DiskKey, forbiddenKeys);
            Assert.Null(disk.TemperatureCelsius);
            Assert.Null(disk.WearPercentRemaining);
            Assert.Equal(WindowsHardwareInventoryCollector.SensorNotQueriedSafelyReason, disk.ReasonIfUnavailable);
        }

        // GPUs if present must keep thermals null
        foreach (var gpu in observation.Gpus)
        {
            Assert.False(string.IsNullOrWhiteSpace(gpu.Name));
            Assert.Null(gpu.TemperatureCelsius);
            Assert.Equal(WindowsHardwareInventoryCollector.SensorNotQueriedSafelyReason, gpu.ReasonIfUnavailable);
        }
    }

    [Fact]
    public void V26_WindowsOsObservationCollector_RealHost_ReadsNumericBuildAndUbr()
    {
        var collector = new WindowsOsObservationCollector();
        var bootId = Guid.NewGuid();

        var observation = collector.Collect(bootId, sequence: 3);

        Assert.Equal(bootId, observation.BootId);
        Assert.Equal(3, observation.Sequence);
        Assert.False(string.IsNullOrWhiteSpace(observation.Edition));
        Assert.False(string.IsNullOrWhiteSpace(observation.Architecture));
        Assert.NotNull(observation.BuildNumber);
        Assert.True(observation.BuildNumber!.Value > 0);
        Assert.NotNull(observation.Ubr);
        Assert.True(observation.Ubr!.Value >= 0);
        Assert.NotNull(observation.PendingRestart);
        Assert.Equal("Unknown", observation.BitLockerStatus);
        Assert.Equal("WindowsRegistry", observation.Source);
    }

    [Theory]
    [InlineData(true, false, "482910-192837-564738-918273-645382-192837-564738-918273", "Unknown", true)]
    [InlineData(false, true, "RecoveryKey: 123456-123456-123456-123456-123456-123456-123456-123456", "Unknown", true)]
    [InlineData(false, false, "ProtectionOn", "Protected", false)]
    [InlineData(false, false, "ProtectionOff", "Unprotected", false)]
    public void V26_WindowsOsObservationCollector_SyntheticReader_DetectsPendingRebootAndScrubsBitLockerRecoveryKeys(
        bool cbsRebootPending,
        bool wuRebootRequired,
        string? rawBitLocker,
        string expectedBitLockerStatus,
        bool expectedPendingRestart)
    {
        var fakeReader = new FakeOsRegistryReader
        {
            Values =
            {
                [(WindowsOsObservationCollector.CurrentVersionKeyPath, "ProductName")] = "Windows 11 Enterprise",
                [(WindowsOsObservationCollector.CurrentVersionKeyPath, "DisplayVersion")] = "24H2",
                [(WindowsOsObservationCollector.CurrentVersionKeyPath, "CurrentBuildNumber")] = "26100",
                [(WindowsOsObservationCollector.CurrentVersionKeyPath, "UBR")] = 3194,
                [(WindowsOsObservationCollector.CurrentVersionKeyPath, "InstallDate")] = 1735689600L
            },
            SubKeyNames =
            {
                [WindowsOsObservationCollector.CbsPackagesKeyPath] =
                [
                    "Package_for_KB5050009~31bf3856ad364e35~amd64~~26100.3194.1.0",
                    "Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.3194.1.0"
                ]
            },
            BitLockerStatus = rawBitLocker
        };

        if (cbsRebootPending)
        {
            fakeReader.ExistingKeys.Add(WindowsOsObservationCollector.CbsRebootPendingKeyPath);
        }

        if (wuRebootRequired)
        {
            fakeReader.ExistingKeys.Add(WindowsOsObservationCollector.WindowsUpdateRebootRequiredKeyPath);
        }

        var collector = new WindowsOsObservationCollector(
            fakeReader,
            utcNowProvider: () => new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero),
            architectureProvider: () => "X64");

        var observation = collector.Collect(Guid.NewGuid(), sequence: 5);

        Assert.Equal("Windows 11 Enterprise", observation.Edition);
        Assert.Equal("X64", observation.Architecture);
        Assert.Equal("24H2", observation.DisplayVersion);
        Assert.Equal(26100, observation.BuildNumber);
        Assert.Equal(3194, observation.Ubr);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1735689600L).ToUniversalTime(), observation.InstallDateUtc);
        Assert.Contains("KB5050009", observation.ObservedKbs);
        Assert.Equal(expectedPendingRestart, observation.PendingRestart);
        Assert.Equal(expectedBitLockerStatus, observation.BitLockerStatus);
        Assert.Equal("Verified", observation.Confidence);
    }

    [Fact]
    public void V27_WindowsEventLogHealthCollector_EnforcesSecurityDenial_RedactsSecrets_AdvancesBookmark_AndDetectsLogGap()
    {
        var fakeReader = new FakeEventLogReader();
        var collector = new WindowsEventLogHealthCollector(fakeReader);
        var bootId = Guid.NewGuid();
        var occurredAt = new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);

        // Pass 1: includes Security channel request (must be blocked before reader call),
        // an allowlisted Kernel-Power event with path/XML/DOMAIN\user noise,
        // and a non-allowlisted provider that must be dropped.
        fakeReader.SetResponse(
            "System",
            new EventLogReadResult(
                Events:
                [
                    new RawWindowsEventRecord(
                        Channel: "System",
                        Provider: "Microsoft-Windows-Kernel-Power",
                        EventId: 41,
                        Level: "1",
                        RecordId: 101,
                        ChannelGeneration: 500,
                        OccurredAtUtc: occurredAt,
                        RawMessageOrXml: "<Event><Data>CORP\\jdoe crashed while reading C:\\Users\\jdoe\\evidence.e01 and \\\\filesrv\\cases\\secret.bin</Data></Event>"),
                    new RawWindowsEventRecord(
                        Channel: "System",
                        Provider: "UnrelatedNoisyProvider",
                        EventId: 9999,
                        Level: "4",
                        RecordId: 102,
                        ChannelGeneration: 500,
                        OccurredAtUtc: occurredAt,
                        RawMessageOrXml: "Should not pass allowlist")
                ],
                UpdatedChannelBookmarkXml: "<BookmarkList><Bookmark Channel='System' RecordId='102'/></BookmarkList>"));

        var (batch1, bookmark1) = collector.Collect(
            bootId,
            sequence: 1,
            bookmarkXml: null,
            channels: ["Security", "System"]);

        Assert.DoesNotContain("Security", fakeReader.QueriedChannels, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("System", fakeReader.QueriedChannels, StringComparer.OrdinalIgnoreCase);
        Assert.False(batch1.LogGapDetected);

        var accepted = Assert.Single(batch1.Events);
        Assert.Equal("System", accepted.Channel);
        Assert.Equal("Microsoft-Windows-Kernel-Power", accepted.Provider);
        Assert.Equal(41, accepted.EventId);
        Assert.Equal("Critical", accepted.Level);
        Assert.Equal("Power", accepted.Category);
        Assert.DoesNotContain("<Event>", accepted.SanitisedReason);
        Assert.DoesNotContain(@"CORP\jdoe", accepted.SanitisedReason);
        Assert.DoesNotContain(@"C:\Users\jdoe", accepted.SanitisedReason);
        Assert.DoesNotContain(@"\\filesrv", accepted.SanitisedReason);
        Assert.Contains("[redacted-user]", accepted.SanitisedReason);
        Assert.Contains("[redacted-path]", accepted.SanitisedReason);
        Assert.Contains("RecordId=\"102\"", bookmark1);

        // Pass 2: verify bookmark passed back to reader and simulate log clear/rollover gap.
        fakeReader.SetResponse(
            "System",
            new EventLogReadResult(
                Events:
                [
                    new RawWindowsEventRecord(
                        Channel: "System",
                        Provider: "BugCheck",
                        EventId: 1001,
                        Level: "2",
                        RecordId: 1,
                        ChannelGeneration: 501,
                        OccurredAtUtc: occurredAt.AddMinutes(5),
                        RawMessageOrXml: "The computer has rebooted from a bugcheck.")
                ],
                UpdatedChannelBookmarkXml: "<BookmarkList><Bookmark Channel='System' RecordId='1'/></BookmarkList>",
                LogGapDetected: true,
                GapReason: "System event log cleared."));

        var (batch2, bookmark2) = collector.Collect(
            bootId,
            sequence: 2,
            bookmarkXml: bookmark1,
            channels: ["System"]);

        Assert.Equal("<BookmarkList><Bookmark Channel='System' RecordId='102'/></BookmarkList>", fakeReader.LastPreviousBookmarkXmlByChannel["System"]);
        Assert.Equal(102L, fakeReader.LastPreviousRecordIdByChannel["System"]);
        Assert.Equal(500L, fakeReader.LastPreviousGenerationByChannel["System"]);

        Assert.True(batch2.LogGapDetected);
        Assert.False(string.IsNullOrWhiteSpace(batch2.GapReason));
        var bugCheck = Assert.Single(batch2.Events);
        Assert.Equal("BugCheck", bugCheck.Provider);
        Assert.Equal("Error", bugCheck.Level);
        Assert.Contains("RecordId=\"1\"", bookmark2);
        Assert.Contains("Generation=\"501\"", bookmark2);
    }

    [Fact]
    public void V27_WindowsEventXmlParser_ParsesStandardRenderedEventXml()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="disk" />
                <EventID>7</EventID>
                <Level>2</Level>
                <TimeCreated SystemTime="2026-02-01T10:15:30.0000000Z" />
                <EventRecordID>4567</EventRecordID>
                <Channel>System</Channel>
              </System>
              <EventData>
                <Data Name="DeviceName">\Device\Harddisk0\DR0</Data>
              </EventData>
            </Event>
            """;

        var parsedOk = WindowsEventXmlParser.TryParse(xml, "System", channelGeneration: 77, out var record);

        Assert.True(parsedOk);
        Assert.NotNull(record);
        Assert.Equal("System", record!.Channel);
        Assert.Equal("disk", record.Provider);
        Assert.Equal(7, record.EventId);
        Assert.Equal("Error", record.Level);
        Assert.Equal(4567L, record.RecordId);
        Assert.Equal(77L, record.ChannelGeneration);
        Assert.Contains("Harddisk0", record.RawMessageOrXml);
    }

    private sealed class FakeOsRegistryReader : IWindowsOsRegistryReader
    {
        public Dictionary<(string SubKey, string ValueName), object?> Values { get; } = new();
        public HashSet<string> ExistingKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string[]> SubKeyNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? BitLockerStatus { get; set; }

        public object? GetLocalMachineValue(string subKeyPath, string valueName) =>
            Values.TryGetValue((subKeyPath, valueName), out var value) ? value : null;

        public bool LocalMachineSubKeyExists(string subKeyPath) => ExistingKeys.Contains(subKeyPath);

        public IReadOnlyList<string> GetLocalMachineSubKeyNames(string subKeyPath) =>
            SubKeyNames.TryGetValue(subKeyPath, out var names) ? names : Array.Empty<string>();

        public string? ReadBitLockerProtectionStatus() => BitLockerStatus;
    }

    private sealed class FakeEventLogReader : IWindowsEventLogReader
    {
        private readonly Dictionary<string, EventLogReadResult> _responses = new(StringComparer.OrdinalIgnoreCase);

        public List<string> QueriedChannels { get; } = new();
        public Dictionary<string, string?> LastPreviousBookmarkXmlByChannel { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long?> LastPreviousRecordIdByChannel { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long?> LastPreviousGenerationByChannel { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void SetResponse(string channel, EventLogReadResult result) => _responses[channel] = result;

        public EventLogReadResult ReadChannelEvents(
            string channel,
            string? previousBookmarkXml,
            long? previousLastRecordId,
            long? previousChannelGeneration,
            int maxEvents)
        {
            QueriedChannels.Add(channel);
            LastPreviousBookmarkXmlByChannel[channel] = previousBookmarkXml;
            LastPreviousRecordIdByChannel[channel] = previousLastRecordId;
            LastPreviousGenerationByChannel[channel] = previousChannelGeneration;

            return _responses.TryGetValue(channel, out var result)
                ? result
                : new EventLogReadResult(Array.Empty<RawWindowsEventRecord>(), previousBookmarkXml);
        }
    }
}
