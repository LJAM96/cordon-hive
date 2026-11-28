using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Fleet;
using Hive.Domain.Identity;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class FleetFoundationsDomainTests
{
    private static HardwareObservationRequest CreateHardwareObservation(
        CpuHardwareDto? cpu = null,
        MemoryHardwareDto? memory = null,
        IReadOnlyList<GpuHardwareDto>? gpus = null,
        IReadOnlyList<ManagedDiskDto>? disks = null,
        IReadOnlyList<NetworkAdapterDto>? nics = null,
        SystemBoardHardwareDto? board = null,
        IReadOnlyList<DisplayDeviceDto>? displays = null,
        string confidence = "High") =>
        new(
            BootId: Guid.NewGuid(),
            Sequence: 1,
            ObservedAtUtc: new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
            Cpu: cpu ?? new CpuHardwareDto("AMD Ryzen 9 7950X", 32, 16, 4500, null, null),
            Gpus: gpus ?? [new GpuHardwareDto("NVIDIA RTX 4090", "560.94", 25769803776L, null)],
            Memory: memory ?? new MemoryHardwareDto(137438953472L, null, 4800, 4),
            ManagedDisks: disks ?? [new ManagedDiskDto("disk-0", "Samsung 990 PRO", "4B2QJXD7", "S12345", 2000398934016L, null, null, "Healthy")],
            NetworkAdapters: nics ?? [new NetworkAdapterDto("nic-0", "Intel I225-V", "00:11:22:33:44:55", 2_500_000_000L, true)],
            SystemBoard: board ?? new SystemBoardHardwareDto("ASUS", "ProArt X670E", "MB-9988", "2104", true, true, true),
            Displays: displays ?? [new DisplayDeviceDto("disp-0", "Dell U2723QE", 3840, 2160)],
            Source: "Wmi+Registry",
            Confidence: confidence);

    private static OsObservationRequest CreateOsObservation(
        string? edition = "Enterprise",
        string? architecture = "x64",
        int? buildNumber = 26100,
        int? ubr = 2033,
        IReadOnlyList<string>? kbs = null,
        string bitLockerStatus = "Protected") =>
        new(
            BootId: Guid.NewGuid(),
            Sequence: 1,
            ObservedAtUtc: new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
            Edition: edition,
            Architecture: architecture,
            DisplayVersion: "24H2",
            BuildNumber: buildNumber,
            Ubr: ubr,
            InstallDateUtc: new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero),
            ObservedKbs: kbs ?? ["KB5046617"],
            PendingRestart: false,
            BitLockerStatus: bitLockerStatus,
            Source: "Registry+Wmi",
            Confidence: "High");

    private static OsPolicy CreateOsPolicy(
        Guid? policyId = null,
        string name = "Win11 24H2 Baseline",
        string scopeSiteId = "site-a",
        string? targetEdition = "Enterprise",
        string? targetArchitecture = "x64",
        int minBuild = 26100,
        int minUbr = 1000,
        int? maxBuild = 26100,
        int? maxUbr = 3000,
        IReadOnlyList<string>? requiredKbs = null,
        OsPolicyState state = OsPolicyState.Active,
        DateTimeOffset? effectiveFrom = null,
        DateTimeOffset? effectiveUntil = null) =>
        new(
            PolicyId: policyId ?? Guid.NewGuid(),
            Name: name,
            ScopeSiteId: scopeSiteId,
            TargetEdition: targetEdition,
            TargetArchitecture: targetArchitecture,
            MinBuildNumber: minBuild,
            MinUbr: minUbr,
            MaxBuildNumber: maxBuild,
            MaxUbr: maxUbr,
            RequiredKbs: requiredKbs ?? ["KB5046617"],
            State: state,
            Revision: 1,
            EffectiveFromUtc: effectiveFrom ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EffectiveUntilUtc: effectiveUntil,
            CreatedBySid: "S-1-5-21-9001",
            CreatedAtUtc: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static HealthEventRecord CreateHealthEvent(
        Guid deviceId,
        string channel,
        string provider,
        int eventId,
        DateTimeOffset occurredAtUtc,
        int occurrenceCount = 1,
        string level = "Error",
        string category = "Storage") =>
        new(
            EventRecordId: Guid.NewGuid(),
            DeviceId: deviceId,
            Fingerprint: EventHealthSanitizer.ComputeFingerprint(channel, provider, 1, 100),
            Channel: channel,
            Provider: provider,
            EventId: eventId,
            Level: level,
            Category: category,
            SanitisedReason: "Controller reset detected.",
            RecordId: 100,
            ChannelGeneration: 1,
            OccurredAtUtc: occurredAtUtc,
            OccurrenceCount: occurrenceCount);

    private static ActorIdentity CreateUser(
        HiveRole[] roles,
        string[]? sites = null,
        bool allSites = false,
        string sid = "S-1-5-21-1001") =>
        new(
            UserSid: sid,
            DisplayName: "Policy Operator",
            Roles: new HashSet<HiveRole>(roles),
            AllowedSiteIds: new HashSet<string>(sites ?? ["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: allSites,
            IsDevice: false,
            DeviceId: null);

    [Fact]
    public void HardwareChangeDetector_InitialObservation_RecordsBaseline()
    {
        var deviceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 11, 28, 12, 5, 0, TimeSpan.Zero);
        var current = CreateHardwareObservation(confidence: "Medium");

        var changes = HardwareChangeDetector.Diff(deviceId, previous: null, current, now);

        var change = Assert.Single(changes);
        Assert.Equal(deviceId, change.DeviceId);
        Assert.Equal("SystemBaseline", change.ComponentCategory);
        Assert.Equal("initial", change.ComponentKey);
        Assert.Equal("BaselineRecorded", change.ChangeType);
        Assert.Null(change.BeforeJson);
        Assert.NotNull(change.AfterJson);
        Assert.Equal("Medium", change.Confidence);
        Assert.Equal(now, change.DetectedAtUtc);

        using var doc = JsonDocument.Parse(change.AfterJson!);
        Assert.Equal("AMD Ryzen 9 7950X", doc.RootElement.GetProperty("cpu").GetString());
        Assert.Equal(137438953472L, doc.RootElement.GetProperty("memoryBytes").GetInt64());
        Assert.Equal(1, doc.RootElement.GetProperty("gpuCount").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("diskCount").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("nicCount").GetInt32());
    }

    [Fact]
    public void HardwareChangeDetector_UnchangedAndVolatileSensorChanges_ReturnNoChangesAndPreserveNulls()
    {
        var deviceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var previous = CreateHardwareObservation(
            cpu: new CpuHardwareDto("Intel Xeon W-2465X", 32, 16, 3100, TemperatureCelsius: null, IsThrottling: null, ReasonIfUnavailable: "Sensor unsupported"),
            memory: new MemoryHardwareDto(137438953472L, AvailableBytes: null, ConfiguredSpeedMhz: 4800, SlotCount: 4, ReasonIfUnavailable: "Partial SMBIOS"),
            gpus: [new GpuHardwareDto("NVIDIA RTX A4500", "552.22", 21474836480L, TemperatureCelsius: null)],
            disks: [new ManagedDiskDto("disk-0", "Micron 7450", "1.0", "SER-01", 1920383410176L, TemperatureCelsius: null, WearPercentRemaining: null, HealthStatus: "Healthy")]);

        // Only volatile sensor readings and availability numbers change; null sensors remain null where unpopulated.
        var current = previous with
        {
            Sequence = 2,
            Cpu = previous.Cpu! with { TemperatureCelsius = 61.5, IsThrottling = false },
            Memory = previous.Memory! with { AvailableBytes = 68719476736L },
            Gpus = [previous.Gpus[0] with { TemperatureCelsius = 54.0 }],
            ManagedDisks = [previous.ManagedDisks[0] with { TemperatureCelsius = 38.0, WearPercentRemaining = 99 }],
            NetworkAdapters = [previous.NetworkAdapters[0] with { LinkSpeedBitsPerSec = 1_000_000_000L, IsUp = false }]
        };

        Assert.Null(previous.Cpu!.TemperatureCelsius);
        Assert.Null(previous.Cpu.IsThrottling);
        Assert.Null(previous.Memory!.AvailableBytes);
        Assert.Null(previous.Gpus[0].TemperatureCelsius);
        Assert.Null(previous.ManagedDisks[0].TemperatureCelsius);
        Assert.Null(previous.ManagedDisks[0].WearPercentRemaining);

        Assert.Empty(HardwareChangeDetector.Diff(deviceId, previous, previous, now));
        Assert.Empty(HardwareChangeDetector.Diff(deviceId, previous, current, now));
    }

    [Fact]
    public void HardwareChangeDetector_CpuRamGpuDiskBoard_DetectsAddedUpdatedRemoved()
    {
        var deviceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var baseline = CreateHardwareObservation(
            cpu: new CpuHardwareDto("CPU A", 16, 8, 4000, null, null),
            memory: new MemoryHardwareDto(68719476736L, null, 4800, 2),
            gpus: [new GpuHardwareDto("RTX 4080", "555.00", 17179869184L, null)],
            disks:
            [
                new ManagedDiskDto("disk-0", "Disk Zero", "FW1", "S0", 1_000_000_000_000L, null, null, "Healthy"),
                new ManagedDiskDto("disk-old", "Old SSD", "FW0", "SOLD", 500_000_000_000L, null, null, "Healthy")
            ],
            board: new SystemBoardHardwareDto("Dell", "Precision 7865", "BRD-1", "1.0.0", true, true, true));

        // 1. Update CPU, RAM, Board, GPU driver, Disk health; remove disk-old; add disk-new and second GPU.
        var upgraded = baseline with
        {
            Cpu = new CpuHardwareDto("CPU B", 32, 16, 4500, null, null),
            Memory = new MemoryHardwareDto(137438953472L, null, 4800, 4),
            SystemBoard = baseline.SystemBoard! with { BiosVersion = "1.2.0" },
            Gpus =
            [
                new GpuHardwareDto("RTX 4080", "560.94", 17179869184L, null),
                new GpuHardwareDto("RTX 4090", "560.94", 25769803776L, null)
            ],
            ManagedDisks =
            [
                new ManagedDiskDto("DISK-0", "Disk Zero", "FW2", "S0", 1_000_000_000_000L, null, null, "Warning"),
                new ManagedDiskDto("disk-new", "New NVMe", "FW1", "SNEW", 2_000_000_000_000L, null, null, "Healthy")
            ]
        };

        var upgradeChanges = HardwareChangeDetector.Diff(deviceId, baseline, upgraded, now);
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "Cpu" && c.ChangeType == "Updated");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "Memory" && c.ChangeType == "Updated");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "SystemBoard" && c.ChangeType == "Updated");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "Gpu" && c.ComponentKey == "RTX 4080|17179869184" && c.ChangeType == "Updated");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "Gpu" && c.ComponentKey == "RTX 4090|25769803776" && c.ChangeType == "Added");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "ManagedDisk" && c.ComponentKey.Equals("disk-0", StringComparison.OrdinalIgnoreCase) && c.ChangeType == "Updated");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "ManagedDisk" && c.ComponentKey == "disk-new" && c.ChangeType == "Added");
        Assert.Contains(upgradeChanges, c => c.ComponentCategory == "ManagedDisk" && c.ComponentKey == "disk-old" && c.ChangeType == "Removed");

        // 2. Singleton Added & Removed transitions (null <-> non-null) and GPU Removed.
        var stripped = new HardwareObservationRequest(
            BootId: Guid.NewGuid(),
            Sequence: 3,
            ObservedAtUtc: now,
            Cpu: null,
            Gpus: [],
            Memory: null,
            ManagedDisks: [],
            NetworkAdapters: [],
            SystemBoard: null,
            Displays: [],
            Source: "Wmi",
            Confidence: "Low");

        var removedChanges = HardwareChangeDetector.Diff(deviceId, upgraded, stripped, now);
        Assert.Contains(removedChanges, c => c.ComponentCategory == "Cpu" && c.ChangeType == "Removed");
        Assert.Contains(removedChanges, c => c.ComponentCategory == "Memory" && c.ChangeType == "Removed");
        Assert.Contains(removedChanges, c => c.ComponentCategory == "SystemBoard" && c.ChangeType == "Removed");
        Assert.Contains(removedChanges, c => c.ComponentCategory == "Gpu" && c.ComponentKey == "RTX 4090|25769803776" && c.ChangeType == "Removed");
        Assert.Contains(removedChanges, c => c.ComponentCategory == "ManagedDisk" && c.ComponentKey == "disk-new" && c.ChangeType == "Removed");

        var restoredChanges = HardwareChangeDetector.Diff(deviceId, stripped, baseline, now);
        Assert.Contains(restoredChanges, c => c.ComponentCategory == "Cpu" && c.ChangeType == "Added");
        Assert.Contains(restoredChanges, c => c.ComponentCategory == "Memory" && c.ChangeType == "Added");
        Assert.Contains(restoredChanges, c => c.ComponentCategory == "SystemBoard" && c.ChangeType == "Added");
        Assert.Contains(restoredChanges, c => c.ComponentCategory == "Gpu" && c.ChangeType == "Added");
        Assert.Contains(restoredChanges, c => c.ComponentCategory == "ManagedDisk" && c.ComponentKey == "disk-0" && c.ChangeType == "Added");
    }

    [Fact]
    public void WindowsOsPolicyEvaluator_CompareBuildAndUbr_UsesStrictNumericComparison()
    {
        // Lexicographical string comparison fails here because "26100.900" > "26100.1000".
        Assert.True(string.Compare("26100.900", "26100.1000", StringComparison.Ordinal) > 0);
        Assert.True(WindowsOsPolicyEvaluator.CompareBuildAndUbr(26100, 900, 26100, 1000) < 0);
        Assert.True(WindowsOsPolicyEvaluator.CompareBuildAndUbr(26100, 1000, 26100, 900) > 0);
        Assert.Equal(0, WindowsOsPolicyEvaluator.CompareBuildAndUbr(26100, 1000, 26100, 1000));
        Assert.True(WindowsOsPolicyEvaluator.CompareBuildAndUbr(22631, 4500, 26100, 1) < 0);

        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = CreateOsPolicy(minBuild: 26100, minUbr: 1000, maxBuild: null, maxUbr: null);

        var obs900 = CreateOsObservation(buildNumber: 26100, ubr: 900);
        var obs1000 = CreateOsObservation(buildNumber: 26100, ubr: 1000);

        var result900 = WindowsOsPolicyEvaluator.Evaluate("site-a", obs900, [policy], [], now);
        var result1000 = WindowsOsPolicyEvaluator.Evaluate("site-a", obs1000, [policy], [], now);

        Assert.Equal(WindowsOsComplianceStatus.Outdated, result900.Status);
        Assert.Equal(policy.PolicyId, result900.MatchedPolicyId);
        Assert.Equal(WindowsOsComplianceStatus.Compliant, result1000.Status);
        Assert.Equal(policy.PolicyId, result1000.MatchedPolicyId);
    }

    [Fact]
    public void WindowsOsPolicyEvaluator_EvaluatesCompliantOutdatedAndAheadUnapproved()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = CreateOsPolicy(
            minBuild: 26100,
            minUbr: 1000,
            maxBuild: 26100,
            maxUbr: 2500,
            requiredKbs: ["KB5046617", "KB5048667"]);

        var compliant = WindowsOsPolicyEvaluator.Evaluate(
            "SITE-A",
            CreateOsObservation(buildNumber: 26100, ubr: 2033, kbs: [" kb5046617 ", "KB5048667"]),
            [policy],
            [],
            now);
        Assert.Equal(WindowsOsComplianceStatus.Compliant, compliant.Status);
        Assert.Equal(policy.PolicyId, compliant.MatchedPolicyId);

        var missingKb = WindowsOsPolicyEvaluator.Evaluate(
            "site-a",
            CreateOsObservation(buildNumber: 26100, ubr: 2033, kbs: ["KB5046617"]),
            [policy],
            [],
            now);
        Assert.Equal(WindowsOsComplianceStatus.Outdated, missingKb.Status);
        Assert.Contains("KB5048667", missingKb.Reason, StringComparison.OrdinalIgnoreCase);

        var lowBuild = WindowsOsPolicyEvaluator.Evaluate(
            "site-a",
            CreateOsObservation(buildNumber: 22631, ubr: 4500, kbs: ["KB5046617", "KB5048667"]),
            [policy],
            [],
            now);
        Assert.Equal(WindowsOsComplianceStatus.Outdated, lowBuild.Status);

        // Newer UBR or newer Build above policy max MUST NOT be auto-approved.
        var aheadUbr = WindowsOsPolicyEvaluator.Evaluate(
            "site-a",
            CreateOsObservation(buildNumber: 26100, ubr: 2501, kbs: ["KB5046617", "KB5048667"]),
            [policy],
            [],
            now);
        Assert.Equal(WindowsOsComplianceStatus.AheadUnapproved, aheadUbr.Status);
        Assert.Equal(policy.PolicyId, aheadUbr.MatchedPolicyId);

        var aheadBuild = WindowsOsPolicyEvaluator.Evaluate(
            "site-a",
            CreateOsObservation(buildNumber: 26200, ubr: 1, kbs: ["KB5046617", "KB5048667"]),
            [policy],
            [],
            now);
        Assert.Equal(WindowsOsComplianceStatus.AheadUnapproved, aheadBuild.Status);
    }

    [Fact]
    public void WindowsOsPolicyEvaluator_Exceptions_ActiveGrantsExemptAndExpiredFallsThrough()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var deviceId = Guid.NewGuid();
        var policy = CreateOsPolicy(minBuild: 26100, minUbr: 2000);
        var outdatedObs = CreateOsObservation(buildNumber: 26100, ubr: 900);

        var activeException = new OsPolicyException(
            Guid.NewGuid(),
            deviceId,
            policy.PolicyId,
            "Vendor forensic tool requires pinned UBR",
            "S-1-5-21-9002",
            now.AddDays(-2),
            now.AddDays(5));

        var exempt = WindowsOsPolicyEvaluator.Evaluate("site-a", outdatedObs, [policy], [activeException], now);
        Assert.Equal(WindowsOsComplianceStatus.Exempt, exempt.Status);
        Assert.Equal(policy.PolicyId, exempt.MatchedPolicyId);
        Assert.Equal(activeException.ExceptionId, exempt.ActiveExceptionId);

        var expiredException = activeException with { ExpiresAtUtc = now };
        var afterExpiry = WindowsOsPolicyEvaluator.Evaluate("site-a", outdatedObs, [policy], [expiredException], now);
        Assert.Equal(WindowsOsComplianceStatus.Outdated, afterExpiry.Status);
        Assert.Null(afterExpiry.ActiveExceptionId);
    }

    [Fact]
    public void WindowsOsPolicyEvaluator_PolicyConflict_NotApplicable_AndUnknown()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var obs = CreateOsObservation();

        // Two overlapping active policies for same site/edition/architecture -> PolicyConflict.
        var p1 = CreateOsPolicy(name: "Global Policy", scopeSiteId: "*");
        var p2 = CreateOsPolicy(name: "Site-A Policy", scopeSiteId: "site-a");
        var conflict = WindowsOsPolicyEvaluator.Evaluate("site-a", obs, [p1, p2], [], now);
        Assert.Equal(WindowsOsComplianceStatus.PolicyConflict, conflict.Status);
        Assert.Null(conflict.MatchedPolicyId);

        // Non-overlapping (Draft / Expired / Other site / Other edition) -> NotApplicable.
        var draft = CreateOsPolicy(scopeSiteId: "site-a", state: OsPolicyState.Draft);
        var expired = CreateOsPolicy(scopeSiteId: "site-a", effectiveUntil: now.AddMinutes(-1));
        var otherSite = CreateOsPolicy(scopeSiteId: "site-b");
        var otherEdition = CreateOsPolicy(scopeSiteId: "site-a", targetEdition: "Pro");

        var notApplicable = WindowsOsPolicyEvaluator.Evaluate(
            "site-a",
            obs,
            [draft, expired, otherSite, otherEdition],
            [],
            now);
        Assert.Equal(WindowsOsComplianceStatus.NotApplicable, notApplicable.Status);
        Assert.Null(notApplicable.MatchedPolicyId);

        // Unknown on null observation or missing/invalid fields.
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", null, [p2], [], now).Status);
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", obs with { Edition = " " }, [p2], [], now).Status);
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", obs with { Architecture = null }, [p2], [], now).Status);
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", obs with { BuildNumber = null }, [p2], [], now).Status);
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", obs with { BuildNumber = 0 }, [p2], [], now).Status);
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", obs with { Ubr = null }, [p2], [], now).Status);
        Assert.Equal(WindowsOsComplianceStatus.Unknown, WindowsOsPolicyEvaluator.Evaluate("site-a", obs with { Ubr = -1 }, [p2], [], now).Status);
    }

    [Theory]
    [InlineData(null, "Unknown")]
    [InlineData("", "Unknown")]
    [InlineData("   ", "Unknown")]
    [InlineData("123456-234567-345678-456789-567890-678901-789012-890123", "Unknown")]
    [InlineData("Protected 123456-234567-345678-456789-567890-678901-789012-890123", "Unknown")]
    [InlineData(" protected ", "Protected")]
    [InlineData("ProtectionOn", "Protected")]
    [InlineData("Unprotected", "Unprotected")]
    [InlineData("ProtectionOff", "Unprotected")]
    [InlineData("Encrypted", "Encrypted")]
    [InlineData("RecoveryKeyPresent", "Unknown")]
    public void WindowsOsPolicyEvaluator_SanitizeBitLockerStatus_ScrubsRecoveryKeysAndNormalizes(
        string? rawStatus,
        string expected)
    {
        Assert.Equal(expected, WindowsOsPolicyEvaluator.SanitizeBitLockerStatus(rawStatus));
    }

    [Fact]
    public void EventHealthSanitizer_SecurityChannelDenied_AndAllowedChannelsProvidersValidated()
    {
        var securityCustomRule = new HealthRule(
            Guid.NewGuid(), "Security", "Microsoft-Windows-Security-Auditing", 4625, "Auth", "Critical", 15, 1, true);

        Assert.False(EventHealthSanitizer.IsChannelAllowed("Security"));
        Assert.False(EventHealthSanitizer.IsChannelAllowed("  security "));
        Assert.False(EventHealthSanitizer.IsEventAllowed("Security", "WHEA-Logger"));
        Assert.False(EventHealthSanitizer.IsEventAllowed("Security", "Microsoft-Windows-Security-Auditing", [securityCustomRule]));

        Assert.True(EventHealthSanitizer.IsChannelAllowed("System"));
        Assert.True(EventHealthSanitizer.IsChannelAllowed("Application"));
        Assert.True(EventHealthSanitizer.IsChannelAllowed("Microsoft-Windows-WHEA-Logger/Operational"));
        Assert.False(EventHealthSanitizer.IsChannelAllowed("Custom-Unapproved-Channel"));
        Assert.False(EventHealthSanitizer.IsChannelAllowed(" "));

        Assert.True(EventHealthSanitizer.IsEventAllowed("System", "WHEA-Logger"));
        Assert.True(EventHealthSanitizer.IsEventAllowed("System", "stornvme"));
        Assert.False(EventHealthSanitizer.IsEventAllowed("System", "UnknownVendorProvider"));

        var enabledCustomRule = new HealthRule(
            Guid.NewGuid(), "System", "CustomVendorDriver", 1001, "Driver", "Warning", 30, 2, IsEnabled: true);
        var disabledCustomRule = enabledCustomRule with { IsEnabled = false };

        Assert.False(EventHealthSanitizer.IsEventAllowed("System", "CustomVendorDriver", [disabledCustomRule]));
        Assert.True(EventHealthSanitizer.IsEventAllowed("System", "CustomVendorDriver", [enabledCustomRule]));
    }

    [Fact]
    public void EventHealthSanitizer_ComputeFingerprint_IsDeterministic()
    {
        var fp1 = EventHealthSanitizer.ComputeFingerprint("System", "WHEA-Logger", 3, 4219);
        var fp2 = EventHealthSanitizer.ComputeFingerprint("  system ", " whea-logger ", 3, 4219);
        var fpDifferentGen = EventHealthSanitizer.ComputeFingerprint("System", "WHEA-Logger", 4, 4219);
        var fpDifferentRecord = EventHealthSanitizer.ComputeFingerprint("System", "WHEA-Logger", 3, 4220);

        Assert.Equal(64, fp1.Length);
        Assert.Equal(fp1, fp2);
        Assert.NotEqual(fp1, fpDifferentGen);
        Assert.NotEqual(fp1, fpDifferentRecord);
        Assert.Throws<ArgumentException>(() => EventHealthSanitizer.ComputeFingerprint(" ", "WHEA-Logger", 1, 1));
        Assert.Throws<ArgumentException>(() => EventHealthSanitizer.ComputeFingerprint("System", "", 1, 1));
    }

    [Fact]
    public void EventHealthSanitizer_SanitizeReason_StripsXmlPathsAndDomainUsers()
    {
        const string raw =
            @"<EventData><Data>Error on C:\Cases\Case01\image.E01 and \\nas01\forensics\vol.dd for CORDON\j.doe   </Data></EventData>";

        var sanitized = EventHealthSanitizer.SanitizeReason(raw);

        Assert.DoesNotContain("<", sanitized);
        Assert.DoesNotContain(">", sanitized);
        Assert.DoesNotContain(@"C:\Cases", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\nas01\forensics", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"CORDON\j.doe", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Error on [redacted-path] and [redacted-path] for [redacted-user]", sanitized);

        Assert.Equal("Event recorded.", EventHealthSanitizer.SanitizeReason(null));
        Assert.Equal("Event recorded.", EventHealthSanitizer.SanitizeReason("  <Empty/>  "));

        var overlong = new string('x', EventHealthSanitizer.MaxSanitizedReasonLength + 40);
        Assert.Equal(EventHealthSanitizer.MaxSanitizedReasonLength, EventHealthSanitizer.SanitizeReason(overlong).Length);
    }

    [Fact]
    public void EventHealthSanitizer_EvaluateHealthSummary_HysteresisAndLogGap()
    {
        var deviceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        var warningRule = new HealthRule(
            Guid.NewGuid(), "System", "stornvme", 11, "NVMe Reset", "Warning", WindowMinutes: 30, ThresholdCount: 3, IsEnabled: true);
        var criticalRule = new HealthRule(
            Guid.NewGuid(), "System", "WHEA-Logger", 18, "Hardware Error", "Critical", WindowMinutes: 60, ThresholdCount: 2, IsEnabled: true);

        // Single non-threshold event (1 < threshold 3) -> Healthy.
        var singleEvent = CreateHealthEvent(deviceId, "System", "stornvme", 11, now.AddMinutes(-5), occurrenceCount: 1);
        var healthy = EventHealthSanitizer.EvaluateHealthSummary([singleEvent], [warningRule, criticalRule], hasRecentLogGap: false, now);
        Assert.Equal("Healthy", healthy.OverallHealthStatus);
        Assert.Empty(healthy.ActiveWarnings);

        // Out-of-window events do not contribute toward threshold.
        var staleEvents = new[]
        {
            CreateHealthEvent(deviceId, "System", "stornvme", 11, now.AddMinutes(-45), occurrenceCount: 5),
            singleEvent
        };
        var stillHealthy = EventHealthSanitizer.EvaluateHealthSummary(staleEvents, [warningRule], hasRecentLogGap: false, now);
        Assert.Equal("Healthy", stillHealthy.OverallHealthStatus);

        // Threshold met via OccurrenceCount -> Warning.
        var thresholdWarningEvents = new[]
        {
            CreateHealthEvent(deviceId, "System", "stornvme", 11, now.AddMinutes(-10), occurrenceCount: 3)
        };
        var warning = EventHealthSanitizer.EvaluateHealthSummary(thresholdWarningEvents, [warningRule, criticalRule], hasRecentLogGap: false, now);
        Assert.Equal("Warning", warning.OverallHealthStatus);
        Assert.Single(warning.ActiveWarnings);

        // Critical threshold met -> Critical.
        var criticalEvents = new[]
        {
            CreateHealthEvent(deviceId, "System", "WHEA-Logger", 18, now.AddMinutes(-15), occurrenceCount: 1),
            CreateHealthEvent(deviceId, "System", "WHEA-Logger", 18, now.AddMinutes(-2), occurrenceCount: 1)
        };
        var critical = EventHealthSanitizer.EvaluateHealthSummary(criticalEvents, [warningRule, criticalRule], hasRecentLogGap: false, now);
        Assert.Equal("Critical", critical.OverallHealthStatus);
        Assert.Single(critical.ActiveWarnings);

        // Log gap with no events -> Warning with log-gap warning.
        var logGap = EventHealthSanitizer.EvaluateHealthSummary([], [warningRule], hasRecentLogGap: true, now);
        Assert.Equal("Warning", logGap.OverallHealthStatus);
        Assert.Contains(logGap.ActiveWarnings, w => w.Contains("log rollover or clear gap", StringComparison.OrdinalIgnoreCase));

        // Empty rules fallback: non-critical event -> Healthy, Kernel-Power 41 -> Warning.
        var benignNoRule = CreateHealthEvent(deviceId, "Application", "Application Error", 1000, now.AddMinutes(-1));
        Assert.Equal("Healthy", EventHealthSanitizer.EvaluateHealthSummary([benignNoRule], [], hasRecentLogGap: false, now).OverallHealthStatus);

        var kp41 = CreateHealthEvent(deviceId, "System", "Microsoft-Windows-Kernel-Power", 41, now.AddMinutes(-1));
        Assert.Equal("Warning", EventHealthSanitizer.EvaluateHealthSummary([kp41], [], hasRecentLogGap: false, now).OverallHealthStatus);
    }

    [Theory]
    [InlineData(HiveRole.Administrator, true)]
    [InlineData(HiveRole.SoftwareAdmin, true)]
    [InlineData(HiveRole.SoftwareApprover, false)]
    [InlineData(HiveRole.Supervisor, false)]
    [InlineData(HiveRole.Auditor, false)]
    [InlineData(HiveRole.Examiner, false)]
    [InlineData(HiveRole.RemoteAccess, false)]
    [InlineData(HiveRole.BreakGlassCustodian, false)]
    public void ScopeAuthorizationService_CanManageFleetPolicies_EnforcesRolesAndScope(
        HiveRole role,
        bool expectedForAllowedSite)
    {
        var scopedUser = CreateUser([role], sites: ["site-a"], allSites: false);
        Assert.Equal(expectedForAllowedSite, ScopeAuthorizationService.CanManageFleetPolicies(scopedUser, "site-a"));
        Assert.False(ScopeAuthorizationService.CanManageFleetPolicies(scopedUser, "site-b"));
        Assert.Equal(expectedForAllowedSite, ScopeAuthorizationService.CanManageFleetPolicies(scopedUser, "*"));
        Assert.False(ScopeAuthorizationService.CanManageFleetPolicies(scopedUser, " "));

        var allSitesUser = CreateUser([role], sites: [], allSites: true);
        Assert.Equal(expectedForAllowedSite, ScopeAuthorizationService.CanManageFleetPolicies(allSitesUser, "site-z"));

        var deviceActor = new ActorIdentity(
            UserSid: "device",
            DisplayName: "LAB-PC-01",
            Roles: new HashSet<HiveRole>([HiveRole.Administrator, HiveRole.SoftwareAdmin]),
            AllowedSiteIds: new HashSet<string>(["site-a"], StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: true,
            IsDevice: true,
            DeviceId: Guid.NewGuid());
        Assert.False(ScopeAuthorizationService.CanManageFleetPolicies(deviceActor, "site-a"));
        Assert.False(ScopeAuthorizationService.CanManageFleetPolicies(deviceActor, "*"));
    }
}
