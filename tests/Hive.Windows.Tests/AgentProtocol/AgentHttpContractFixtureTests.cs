using System.Text.Json;
using Hive.Contracts;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Freezes all HTTP wire contracts and routes exercised by <c>Hive.Agent</c> (R0 / V43).
/// </summary>
public sealed class AgentHttpContractFixtureTests
{
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BootId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SnapshotId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid WakeRequestId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid PermitId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid RelayDeviceId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid TargetDeviceId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly DateTimeOffset FixedUtc = ProtocolFixture.FixedUtc;

    private const string SamplePublicKeyPem =
        "-----BEGIN PUBLIC KEY-----\n" +
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAESYNTHETICPUBLICKEYPLACEHOLDER00000000000000000000000=\n" +
        "-----END PUBLIC KEY-----";

    private sealed record AgentRouteSpec(
        string Name,
        string AgentMethod,
        string ServerMethod,
        string Path,
        string Auth,
        string? RequestType,
        string ResponseType,
        string IdempotencyAndNotes,
        int[] SuccessStatuses,
        int[] ErrorStatusesAgentHandles);

    private sealed record HardwareObservationResponseFixture(int RecordedChanges);

    private sealed record OsObservationResponseFixture(Guid DeviceId, DateTimeOffset ReceivedAtUtc);

    private sealed record ProblemDetailsFixture(
        string? Type,
        string? Title,
        int? Status,
        string? Detail);

    private static IReadOnlyList<AgentRouteSpec> BuildExpectedRoutes() =>
    [
        new(
            Name: "devices-enroll",
            AgentMethod: "POST",
            ServerMethod: "POST",
            Path: "/api/v1/devices/enroll",
            Auth: "AllowAnonymous (optional or required PoP signature via EnrollmentProofOfPossession)",
            RequestType: nameof(EnrollDeviceRequest),
            ResponseType: nameof(EnrollDeviceResponse),
            IdempotencyAndNotes: "CLI one-shot enrollment via AgentEnrollmentBootstrapper; sends X-Correlation-Id (Guid N).",
            SuccessStatuses: [201],
            ErrorStatusesAgentHandles: [400, 401, 409, 422]),
        new(
            Name: "agent-heartbeat",
            AgentMethod: "POST",
            ServerMethod: "POST",
            Path: "/api/v1/agent/heartbeat",
            Auth: "DeviceOnly (client certificate mTLS mapped to active Device)",
            RequestType: nameof(HeartbeatRequest),
            ResponseType: nameof(HeartbeatResponse),
            IdempotencyAndNotes: "Sent by HeartbeatWorker every HeartbeatIntervalSeconds (default 15s); server confirms awaiting wakes and returns nextHeartbeatSeconds.",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [401, 403]),
        new(
            Name: "agent-metrics",
            AgentMethod: "POST",
            ServerMethod: "POST",
            Path: "/api/v1/agent/metrics",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: nameof(MetricsBatchRequest),
            ResponseType: nameof(MetricsBatchResponse),
            IdempotencyAndNotes: "Sent by TelemetryWorker; server deduplicates by (DeviceId, BootId, SampleSequence); offline queue itemType=telemetry_batch (routine, non-coalesced).",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [400, 401, 403]),
        new(
            Name: "agent-inventory",
            AgentMethod: "PUT",
            ServerMethod: "PUT",
            Path: "/api/v1/agent/inventory",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: nameof(InventorySnapshotRequest),
            ResponseType: nameof(InventorySnapshotResponse),
            IdempotencyAndNotes: "Sent by InventoryWorker; offline queue itemType=software_inventory (routine, coalesceKey=software_inventory).",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [400, 401, 403]),
        new(
            Name: "agent-hardware",
            AgentMethod: "POST",
            ServerMethod: "PUT",
            Path: "/api/v1/agent/hardware",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: nameof(HardwareObservationRequest),
            ResponseType: "anonymous { recordedChanges }",
            IdempotencyAndNotes: "KNOWN GAP: FleetIntelligenceWorker sends POST while FleetIntelligenceEndpoints maps PUT. Offline coalesceKey=fleet_hardware.",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [400, 401, 403]),
        new(
            Name: "agent-os",
            AgentMethod: "POST",
            ServerMethod: "PUT",
            Path: "/api/v1/agent/os",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: nameof(OsObservationRequest),
            ResponseType: "anonymous { deviceId, receivedAtUtc }",
            IdempotencyAndNotes: "KNOWN GAP: FleetIntelligenceWorker sends POST while FleetIntelligenceEndpoints maps PUT. Offline coalesceKey=fleet_os.",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [400, 401, 403]),
        new(
            Name: "agent-health-events",
            AgentMethod: "POST",
            ServerMethod: "POST",
            Path: "/api/v1/agent/health-events",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: nameof(HealthEventBatchRequest),
            ResponseType: nameof(HealthEventBatchResponse),
            IdempotencyAndNotes: "Sent by FleetIntelligenceWorker when Events.Count > 0 or LogGapDetected=true; Security channel rejected on server.",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [400, 401, 403]),
        new(
            Name: "agent-wake-permits",
            AgentMethod: "GET",
            ServerMethod: "GET",
            Path: "/api/v1/agent/wake-permits",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: null,
            ResponseType: nameof(AgentWakePermitsResponse),
            IdempotencyAndNotes: "Polled by WakeRelayWorker only when EnableWakeRelay=true; returns short-lived ECDSA P-256 signed permits.",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [401, 403]),
        new(
            Name: "agent-wake-attempt",
            AgentMethod: "POST",
            ServerMethod: "POST",
            Path: "/api/v1/agent/wake/{wakeRequestId:D}/attempt",
            Auth: "DeviceOnly (client certificate mTLS)",
            RequestType: nameof(ReportWakeAttemptRequest),
            ResponseType: nameof(WakeRequestDto),
            IdempotencyAndNotes: "Sent by WakeRelayWorker after evaluating/sending magic packet for a permit; route param is uppercase/lowercase hyphenated UUID 'D'.",
            SuccessStatuses: [200],
            ErrorStatusesAgentHandles: [400, 401, 403, 404, 409])
    ];

    [Fact]
    public void RoutesCatalog_MatchesAgentWorkerRoutes()
    {
        var routes = BuildExpectedRoutes();
        var actualJson = ProtocolFixture.SerializePretty(routes);
        ProtocolFixture.AssertMatches("http/routes.json", actualJson);

        var reloaded = ProtocolFixture.Deserialize<AgentRouteSpec[]>(ProtocolFixture.ReadFixtureText("http/routes.json"));
        Assert.Equal(actualJson, ProtocolFixture.SerializePretty(reloaded));

        // Hardcoded set of routes extracted from Hive.Agent callers.
        var expectedPairs = new (string AgentMethod, string Path)[]
        {
            ("POST", "/api/v1/devices/enroll"),
            ("POST", "/api/v1/agent/heartbeat"),
            ("POST", "/api/v1/agent/metrics"),
            ("PUT", "/api/v1/agent/inventory"),
            ("POST", "/api/v1/agent/hardware"),
            ("POST", "/api/v1/agent/os"),
            ("POST", "/api/v1/agent/health-events"),
            ("GET", "/api/v1/agent/wake-permits"),
            ("POST", "/api/v1/agent/wake/{wakeRequestId:D}/attempt")
        };

        Assert.Equal(
            expectedPairs,
            reloaded.Select(r => (r.AgentMethod, r.Path)).ToArray());
    }

    [Fact]
    public void DevicesEnroll_FixturesRoundTrip()
    {
        AssertPair(
            "http/devices-enroll.request.minimal.json",
            new EnrollDeviceRequest(
                Token: "synthetic-token-0001",
                Hostname: "SYNTH-LAB-01",
                CertificateThumbprint: "0123456789ABCDEF0123456789ABCDEF01234567",
                AssetNumber: null,
                AgentVersion: "1.0.0.0",
                CertificatePem: null,
                ProofOfPossessionSignatureBase64: null));

        AssertPair(
            "http/devices-enroll.request.populated.json",
            new EnrollDeviceRequest(
                Token: "synthetic-token-0002",
                Hostname: "SYNTH-LAB-02",
                CertificateThumbprint: "FEDCBA9876543210FEDCBA9876543210FEDCBA98",
                AssetNumber: "ASSET-SYNTH-002",
                AgentVersion: "1.0.0.0",
                CertificatePem: SamplePublicKeyPem,
                ProofOfPossessionSignatureBase64: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="));

        AssertPair(
            "http/devices-enroll.response.minimal.json",
            new EnrollDeviceResponse(
                DeviceId: DeviceId,
                SiteId: "default",
                PolicyRevision: 0,
                EnrolledAtUtc: FixedUtc));

        AssertPair(
            "http/devices-enroll.response.populated.json",
            new EnrollDeviceResponse(
                DeviceId: DeviceId,
                SiteId: "lab-a",
                PolicyRevision: 7,
                EnrolledAtUtc: FixedUtc));
    }

    [Fact]
    public void Heartbeat_FixturesAndWireBytesRoundTrip()
    {
        var minimal = new HeartbeatRequest(
            BootId: BootId,
            AgentVersion: "1.0.0.0",
            Capabilities: ["p1-heartbeat", "p1-ipc", "p2-telemetry"],
            Sessions: Array.Empty<ObservedSessionDto>(),
            Hostname: null,
            ProtectedModeActive: false,
            ProtectedModeReason: null);

        AssertPair("http/agent-heartbeat.request.minimal.json", minimal);

        var populated = new HeartbeatRequest(
            BootId: BootId,
            AgentVersion: "1.0.0.0",
            Capabilities: ["p1-heartbeat", "p1-ipc", "p2-telemetry"],
            Sessions:
            [
                new ObservedSessionDto(
                    SessionId: 1,
                    UserSid: "S-1-5-21-1000-2000-3000-1001",
                    SessionState: "Active",
                    ObservedAtUtc: FixedUtc)
            ],
            Hostname: "SYNTH-LAB-01",
            ProtectedModeActive: true,
            ProtectedModeReason: "manual_protection_lock");

        AssertPair("http/agent-heartbeat.request.populated.json", populated);

        // Freeze compact wire JSON bytes exactly as HttpContent transmits them.
        var wireJson = ProtocolFixture.SerializeCompact(populated);
        ProtocolFixture.AssertMatches("http/agent-heartbeat.request.wire.json", wireJson);
        var wireText = ProtocolFixture.ReadFixtureText("http/agent-heartbeat.request.wire.json").TrimEnd('\n');
        var roundTripped = ProtocolFixture.Deserialize<HeartbeatRequest>(wireText);
        Assert.Equal(wireJson, ProtocolFixture.SerializeCompact(roundTripped));

        AssertPair(
            "http/agent-heartbeat.response.minimal.json",
            new HeartbeatResponse(
                PolicyRevision: 0,
                ServerTimeUtc: FixedUtc,
                NextHeartbeatSeconds: 15));

        AssertPair(
            "http/agent-heartbeat.response.populated.json",
            new HeartbeatResponse(
                PolicyRevision: 12,
                ServerTimeUtc: FixedUtc.AddSeconds(15),
                NextHeartbeatSeconds: 30));
    }

    [Fact]
    public void Metrics_FixturesRoundTrip()
    {
        AssertPair(
            "http/agent-metrics.request.minimal.json",
            new MetricsBatchRequest(
                Samples:
                [
                    new MetricSampleDto(
                        BootId: BootId,
                        SampleSequence: 1,
                        SampledAtUtc: FixedUtc,
                        CpuPercent: null,
                        MemoryUsedPercent: null,
                        MemoryUsedBytes: null,
                        MemoryTotalBytes: null,
                        GpuPercent: null,
                        DiskActivePercent: null)
                ],
                Volumes: null,
                ProcessSnapshot: null));

        AssertPair(
            "http/agent-metrics.request.populated.json",
            new MetricsBatchRequest(
                Samples:
                [
                    new MetricSampleDto(
                        BootId: BootId,
                        SampleSequence: 42,
                        SampledAtUtc: FixedUtc,
                        CpuPercent: 12.5,
                        MemoryUsedPercent: 48.25,
                        MemoryUsedBytes: 16L * 1024 * 1024 * 1024,
                        MemoryTotalBytes: 32L * 1024 * 1024 * 1024,
                        GpuPercent: null,
                        DiskActivePercent: null)
                ],
                Volumes:
                [
                    new VolumeSnapshotDto(
                        VolumeId: "C:",
                        DriveType: "Fixed",
                        TotalBytes: 1000L * 1024 * 1024 * 1024,
                        FreeBytes: 620L * 1024 * 1024 * 1024,
                        ObservedAtUtc: FixedUtc)
                ],
                ProcessSnapshot: new ProcessSnapshotDto(
                    SnapshotId: SnapshotId,
                    SampledAtUtc: FixedUtc,
                    Processes:
                    [
                        new ProcessEntryDto(
                            ImageName: "synth-tool",
                            Pid: 4200,
                            StartTimeUtc: FixedUtc.AddMinutes(-10),
                            CpuPercent: 1.75,
                            WorkingSetBytes: 64L * 1024 * 1024)
                    ])));

        AssertPair(
            "http/agent-metrics.response.minimal.json",
            new MetricsBatchResponse(AcceptedSamples: 0, DuplicateSamples: 0, ServerTimeUtc: FixedUtc));

        AssertPair(
            "http/agent-metrics.response.populated.json",
            new MetricsBatchResponse(AcceptedSamples: 1, DuplicateSamples: 0, ServerTimeUtc: FixedUtc.AddSeconds(1)));
    }

    [Fact]
    public void Inventory_FixturesRoundTrip()
    {
        AssertPair(
            "http/agent-inventory.request.minimal.json",
            new InventorySnapshotRequest(
                DetectionRevision: 1,
                IsComplete: false,
                Items: Array.Empty<InstalledSoftwareItemDto>(),
                CapturedAtUtc: FixedUtc));

        AssertPair(
            "http/agent-inventory.request.populated.json",
            new InventorySnapshotRequest(
                DetectionRevision: 1,
                IsComplete: true,
                Items:
                [
                    new InstalledSoftwareItemDto(
                        DisplayName: "Synthetic Examination Suite",
                        Publisher: "Synthetic Labs Ltd",
                        ObservedVersionRaw: "4.2.1",
                        DetectionSource: "UninstallHklm64",
                        InstallScope: "Machine",
                        ConfidenceState: "Verified",
                        ObservedAtUtc: FixedUtc)
                ],
                CapturedAtUtc: FixedUtc));

        AssertPair(
            "http/agent-inventory.response.minimal.json",
            new InventorySnapshotResponse(StoredCount: 0, ServerTimeUtc: FixedUtc));

        AssertPair(
            "http/agent-inventory.response.populated.json",
            new InventorySnapshotResponse(StoredCount: 1, ServerTimeUtc: FixedUtc.AddSeconds(2)));
    }

    [Fact]
    public void FleetIntelligence_FixturesRoundTrip()
    {
        AssertPair(
            "http/agent-hardware.request.minimal.json",
            new HardwareObservationRequest(
                BootId: BootId,
                Sequence: 1,
                ObservedAtUtc: FixedUtc,
                Cpu: null,
                Gpus: Array.Empty<GpuHardwareDto>(),
                Memory: null,
                ManagedDisks: Array.Empty<ManagedDiskDto>(),
                NetworkAdapters: Array.Empty<NetworkAdapterDto>(),
                SystemBoard: null,
                Displays: Array.Empty<DisplayDeviceDto>(),
                Source: "WindowsNativeReadOnly",
                Confidence: "Unknown"));

        AssertPair(
            "http/agent-hardware.request.populated.json",
            new HardwareObservationRequest(
                BootId: BootId,
                Sequence: 2,
                ObservedAtUtc: FixedUtc,
                Cpu: new CpuHardwareDto(
                    Name: "Synthetic x64 Processor",
                    LogicalCores: 16,
                    PhysicalCores: 8,
                    MaxClockMhz: 3800.0,
                    TemperatureCelsius: null,
                    IsThrottling: null,
                    ReasonIfUnavailable: "NotQueriedSafely"),
                Gpus:
                [
                    new GpuHardwareDto(
                        Name: "Synthetic Display Adapter",
                        DriverVersion: "31.0.0.1",
                        DedicatedVramBytes: 8L * 1024 * 1024 * 1024,
                        TemperatureCelsius: null,
                        ReasonIfUnavailable: "NotQueriedSafely")
                ],
                Memory: new MemoryHardwareDto(
                    TotalBytes: 32L * 1024 * 1024 * 1024,
                    AvailableBytes: 24L * 1024 * 1024 * 1024,
                    ConfiguredSpeedMhz: null,
                    SlotCount: null,
                    ReasonIfUnavailable: null),
                ManagedDisks:
                [
                    new ManagedDiskDto(
                        DiskKey: "C:",
                        Model: "FixedDrive",
                        FirmwareVersion: null,
                        SerialNumber: null,
                        CapacityBytes: 1000L * 1024 * 1024 * 1024,
                        TemperatureCelsius: null,
                        WearPercentRemaining: null,
                        HealthStatus: "Unknown",
                        ReasonIfUnavailable: "NotQueriedSafely")
                ],
                NetworkAdapters:
                [
                    new NetworkAdapterDto(
                        AdapterKey: "eth0",
                        Description: "Synthetic Gigabit Ethernet",
                        MacAddress: "02:00:00:00:00:01",
                        LinkSpeedBitsPerSec: 1_000_000_000,
                        IsUp: true)
                ],
                SystemBoard: new SystemBoardHardwareDto(
                    Manufacturer: "Synthetic Corp",
                    Model: "Workstation-X1",
                    SerialNumber: "SN-SYNTH-0001",
                    BiosVersion: "1.4.0",
                    TpmPresent: true,
                    TpmReady: true,
                    SecureBootEnabled: true),
                Displays:
                [
                    new DisplayDeviceDto(
                        DisplayKey: "DISPLAY1",
                        Name: "Synthetic Monitor 27",
                        WidthPx: 2560,
                        HeightPx: 1440)
                ],
                Source: "WindowsNativeReadOnly",
                Confidence: "Partial"));

        AssertPair("http/agent-hardware.response.minimal.json", new HardwareObservationResponseFixture(RecordedChanges: 0));
        AssertPair("http/agent-hardware.response.populated.json", new HardwareObservationResponseFixture(RecordedChanges: 2));

        AssertPair(
            "http/agent-os.request.minimal.json",
            new OsObservationRequest(
                BootId: BootId,
                Sequence: 1,
                ObservedAtUtc: FixedUtc,
                Edition: null,
                Architecture: null,
                DisplayVersion: null,
                BuildNumber: null,
                Ubr: null,
                InstallDateUtc: null,
                ObservedKbs: Array.Empty<string>(),
                PendingRestart: null,
                BitLockerStatus: "Unknown",
                Source: "WindowsRegistry",
                Confidence: "Unknown"));

        AssertPair(
            "http/agent-os.request.populated.json",
            new OsObservationRequest(
                BootId: BootId,
                Sequence: 2,
                ObservedAtUtc: FixedUtc,
                Edition: "Enterprise",
                Architecture: "X64",
                DisplayVersion: "24H2",
                BuildNumber: 26100,
                Ubr: 2033,
                InstallDateUtc: FixedUtc.AddDays(-30),
                ObservedKbs: ["KB5044284"],
                PendingRestart: false,
                BitLockerStatus: "Protected",
                Source: "WindowsRegistry",
                Confidence: "Partial"));

        AssertPair("http/agent-os.response.minimal.json", new OsObservationResponseFixture(DeviceId: DeviceId, ReceivedAtUtc: FixedUtc));
        AssertPair("http/agent-os.response.populated.json", new OsObservationResponseFixture(DeviceId: DeviceId, ReceivedAtUtc: FixedUtc.AddSeconds(1)));

        AssertPair(
            "http/agent-health-events.request.minimal.json",
            new HealthEventBatchRequest(
                BootId: BootId,
                Sequence: 1,
                LogGapDetected: false,
                GapReason: null,
                Events: Array.Empty<SanitizedHealthEventDto>()));

        AssertPair(
            "http/agent-health-events.request.populated.json",
            new HealthEventBatchRequest(
                BootId: BootId,
                Sequence: 2,
                LogGapDetected: false,
                GapReason: null,
                Events:
                [
                    new SanitizedHealthEventDto(
                        Channel: "System",
                        Provider: "Microsoft-Windows-Ntfs",
                        EventId: 55,
                        Level: "Warning",
                        Category: "Storage",
                        SanitisedReason: "Volume file system corruption warning reported.",
                        RecordId: 1001,
                        ChannelGeneration: 1,
                        OccurredAtUtc: FixedUtc.AddMinutes(-2),
                        OccurrenceCount: 1)
                ]));

        AssertPair(
            "http/agent-health-events.response.minimal.json",
            new HealthEventBatchResponse(AcceptedEvents: 0, DuplicateEvents: 0, AlertsRaised: 0));

        AssertPair(
            "http/agent-health-events.response.populated.json",
            new HealthEventBatchResponse(AcceptedEvents: 1, DuplicateEvents: 0, AlertsRaised: 1));
    }

    [Fact]
    public void WakeRelay_FixturesRoundTrip()
    {
        AssertPair(
            "http/agent-wake-permits.response.minimal.json",
            new AgentWakePermitsResponse(
                ServerUtc: FixedUtc,
                PermitSigningPublicKeyPem: SamplePublicKeyPem,
                Permits: Array.Empty<WakeRelayPermitDto>()));

        AssertPair(
            "http/agent-wake-permits.response.populated.json",
            new AgentWakePermitsResponse(
                ServerUtc: FixedUtc,
                PermitSigningPublicKeyPem: SamplePublicKeyPem,
                Permits:
                [
                    new WakeRelayPermitDto(
                        PermitId: PermitId,
                        WakeRequestId: WakeRequestId,
                        RelayDeviceId: RelayDeviceId,
                        TargetDeviceId: TargetDeviceId,
                        TargetMacAddress: "02:00:00:00:00:02",
                        ApprovedSubnetCidr: "10.20.0.0/24",
                        ApprovedBroadcastAddress: "10.20.0.255",
                        UdpPort: 9,
                        IssuedAtUtc: FixedUtc,
                        ExpiresAtUtc: FixedUtc.AddMinutes(15),
                        SignatureBase64: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                        KeyId: "0123456789abcdef")
                ]));

        AssertPair(
            "http/agent-wake-attempt.request.minimal.json",
            new ReportWakeAttemptRequest(
                PermitId: PermitId,
                Outcome: "Sent",
                Message: null));

        AssertPair(
            "http/agent-wake-attempt.request.populated.json",
            new ReportWakeAttemptRequest(
                PermitId: PermitId,
                Outcome: "Failed",
                Message: "Wake relay disabled on local node."));

        AssertPair(
            "http/agent-wake-attempt.response.minimal.json",
            new WakeRequestDto(
                WakeRequestId: WakeRequestId,
                TargetDeviceId: TargetDeviceId,
                TargetHostname: "SYNTH-TARGET-01",
                SiteId: "default",
                State: "Sent",
                Reason: "Scheduled maintenance",
                RequestedBySid: "S-1-5-21-1000-2000-3000-500",
                AssignedRelayDeviceId: null,
                CreatedAtUtc: FixedUtc,
                ScheduledForUtc: null,
                ExpiresAtUtc: FixedUtc.AddMinutes(15),
                SentAtUtc: null,
                ConfirmedAtUtc: null,
                FollowUpRdpRequested: false,
                LastMessage: null));

        AssertPair(
            "http/agent-wake-attempt.response.populated.json",
            new WakeRequestDto(
                WakeRequestId: WakeRequestId,
                TargetDeviceId: TargetDeviceId,
                TargetHostname: "SYNTH-TARGET-01",
                SiteId: "lab-a",
                State: "AwaitingHeartbeat",
                Reason: "Remote examination session",
                RequestedBySid: "S-1-5-21-1000-2000-3000-500",
                AssignedRelayDeviceId: RelayDeviceId,
                CreatedAtUtc: FixedUtc,
                ScheduledForUtc: FixedUtc.AddMinutes(1),
                ExpiresAtUtc: FixedUtc.AddMinutes(15),
                SentAtUtc: FixedUtc.AddSeconds(10),
                ConfirmedAtUtc: null,
                FollowUpRdpRequested: true,
                LastMessage: "Magic packet sent (102 bytes)."));
    }

    [Fact]
    public void ProblemDetails_ErrorBodyFixturesRoundTrip()
    {
        AssertPair(
            "http/error.problem-details.400-validation.json",
            new ProblemDetailsFixture(
                Type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                Title: "Validation failed",
                Status: 400,
                Detail: "At least one metric sample is required."));

        AssertPair(
            "http/error.problem-details.403-forbidden.json",
            new ProblemDetailsFixture(
                Type: "https://tools.ietf.org/html/rfc9110#section-15.5.4",
                Title: "Forbidden",
                Status: 403,
                Detail: "Device is not active."));
    }

    private static void AssertPair<T>(string relativePath, T value)
    {
        var expectedJson = ProtocolFixture.SerializePretty(value);
        ProtocolFixture.AssertMatches(relativePath, expectedJson);

        var fileText = ProtocolFixture.ReadFixtureText(relativePath);
        var roundTripped = ProtocolFixture.Deserialize<T>(fileText);
        Assert.Equal(expectedJson, ProtocolFixture.SerializePretty(roundTripped));
    }
}
