using System.Buffers.Binary;
using System.Text;
using Hive.Contracts;
using Hive.Windows.Ipc;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Freezes local named-pipe (<c>CordonHive.Agent.User</c>) envelope contracts and framing vectors (R0 / V43).
/// </summary>
public sealed class AgentIpcContractFixtureTests
{
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BootId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SnapshotId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TargetId = Guid.Parse("88888888-8888-8888-8888-888888888888");
    private static readonly Guid ReleaseId = Guid.Parse("99999999-9999-9999-9999-999999999999");
    private static readonly Guid LeaseId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly DateTimeOffset FixedUtc = ProtocolFixture.FixedUtc;

    private const string CorrelationId = "000102030405060708090a0b0c0d0e0f";
    private const string SyntheticSid = "S-1-5-21-1000-2000-3000-1001";

    private sealed record EmptyIpcRequestFixture();

    private sealed record IpcErrorPayloadFixture(string Code, string Message);

    private sealed record IpcFramingVectorFixture(
        string PipeName,
        int ProtocolVersion,
        int MaxMessageBytes,
        string CompactEnvelopeJson,
        int PayloadLengthBytes,
        string LengthPrefixHexLittleEndian,
        string FullFrameHex);

    [Fact]
    public void IpcEnvelopes_AllMessageTypesRoundTrip()
    {
        AssertEnvelope(
            "ipc/hello.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.Hello,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcHelloRequest(1, "Hive.App"))));

        AssertEnvelope(
            "ipc/hello.response.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.Hello,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcHelloResponse(1, "1.0.0.0", SyntheticSid))));

        AssertEnvelope(
            "ipc/get_status.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetStatus,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new EmptyIpcRequestFixture())));

        AssertEnvelope(
            "ipc/get_status.response.minimal.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetStatus,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcAgentStatusResponse(
                    DeviceId: null,
                    EnrollmentState: "Pending",
                    ConnectivityState: "Offline",
                    LastHeartbeatUtc: null,
                    PolicyRevision: 0,
                    ProtectedModeActive: false,
                    PendingQueueCount: 0))));

        AssertEnvelope(
            "ipc/get_status.response.populated.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetStatus,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcAgentStatusResponse(
                    DeviceId: DeviceId,
                    EnrollmentState: "Active",
                    ConnectivityState: "Online",
                    LastHeartbeatUtc: FixedUtc,
                    PolicyRevision: 5,
                    ProtectedModeActive: true,
                    PendingQueueCount: 3))));

        AssertEnvelope(
            "ipc/get_local_telemetry.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetLocalTelemetry,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new EmptyIpcRequestFixture())));

        AssertEnvelope(
            "ipc/get_local_telemetry.response.populated.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetLocalTelemetry,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcLocalTelemetryResponse(
                    LatestSample: new MetricSampleDto(
                        BootId: BootId,
                        SampleSequence: 10,
                        SampledAtUtc: FixedUtc,
                        CpuPercent: 8.5,
                        MemoryUsedPercent: 40.0,
                        MemoryUsedBytes: 8L * 1024 * 1024 * 1024,
                        MemoryTotalBytes: 20L * 1024 * 1024 * 1024,
                        GpuPercent: null,
                        DiskActivePercent: null),
                    Volumes:
                    [
                        new VolumeSnapshotDto("C:", "Fixed", 500_000_000_000L, 250_000_000_000L, FixedUtc)
                    ],
                    LatestProcessSnapshot: new ProcessSnapshotDto(
                        SnapshotId,
                        FixedUtc,
                        [
                            new ProcessEntryDto("synth-proc", 1234, FixedUtc.AddMinutes(-5), 0.5, 32_000_000L)
                        ]),
                    ConnectivityState: "Online",
                    LastHeartbeatUtc: FixedUtc))));

        AssertEnvelope(
            "ipc/get_protection_lock.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetProtectionLock,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new EmptyIpcRequestFixture())));

        AssertEnvelope(
            "ipc/get_protection_lock.response.populated.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetProtectionLock,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcProtectionLockResponse(
                    ProtectedModeActive: true,
                    ReasonCode: "imaging_in_progress",
                    LockedBySid: SyntheticSid,
                    UpdatedUtc: FixedUtc))));

        AssertEnvelope(
            "ipc/set_protection_lock.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.SetProtectionLock,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcProtectionLockRequest(
                    Enable: true,
                    ReasonCode: "imaging_in_progress"))));

        AssertEnvelope(
            "ipc/set_protection_lock.response.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.SetProtectionLock,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcProtectionLockResponse(
                    ProtectedModeActive: true,
                    ReasonCode: "imaging_in_progress",
                    LockedBySid: SyntheticSid,
                    UpdatedUtc: FixedUtc))));

        // request_eligible_update & broker_install are defined in IpcMessageTypes;
        // AgentUserIpcWorker currently replies UNSUPPORTED_MESSAGE_TYPE for both (broker runs separately).
        AssertEnvelope(
            "ipc/request_eligible_update.unsupported-error.response.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.Error,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcErrorPayloadFixture(
                    Code: "UNSUPPORTED_MESSAGE_TYPE",
                    Message: $"Message type '{IpcMessageTypes.RequestEligibleUpdate}' is not supported."))));

        AssertEnvelope(
            "ipc/broker_install.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.BrokerInstall,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new BrokerInstallRequest(
                    TargetId: TargetId,
                    ReleaseId: ReleaseId,
                    ManifestDigest: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    LeaseId: LeaseId))));

        AssertEnvelope(
            "ipc/broker_install.result.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.BrokerInstall,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new BrokerInstallResult(
                    Accepted: true,
                    ReasonCode: "lease_verified",
                    Message: "Install permitted."))));

        AssertEnvelope(
            "ipc/get_resilience_status.request.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetResilienceStatus,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new EmptyIpcRequestFixture())));

        AssertEnvelope(
            "ipc/get_resilience_status.response.populated.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.GetResilienceStatus,
                CorrelationId,
                NamedPipeFraming.SerializePayload(new IpcResilienceStatusResponse(
                    ConnectivityState: "Online",
                    LastSuccessfulSyncUtc: FixedUtc,
                    LocalClockUtc: FixedUtc,
                    LastCentralTimestampUtc: FixedUtc,
                    QueueHealth: new LocalQueueHealthDto(
                        TotalPendingCount: 1,
                        CriticalPendingCount: 1,
                        RoutinePendingCount: 0,
                        TotalPendingBytes: 256,
                        MaxQueueBytes: 16L * 1024 * 1024,
                        DroppedRoutineCount: 0,
                        DroppedExpiredCount: 0,
                        CoalescedCount: 0,
                        CriticalPersistenceDegraded: false,
                        DegradedReason: null,
                        LastSuccessfulSyncUtc: FixedUtc,
                        OldestPendingOccurredUtc: FixedUtc.AddSeconds(-5),
                        CapturedAtUtc: FixedUtc),
                    PrivilegedWorkBlocked: false,
                    PrivilegedWorkBlockReason: null))));

        AssertEnvelope(
            "ipc/error.invalid-frame.response.json",
            new IpcEnvelope(
                ProtocolConstants.IpcProtocolVersion,
                IpcMessageTypes.Error,
                string.Empty,
                NamedPipeFraming.SerializePayload(new IpcErrorPayloadFixture(
                    Code: "INVALID_FRAME",
                    Message: "Invalid IPC frame length 65537; allowed range is 1..65536 bytes."))));
    }

    [Fact]
    public async Task FramingVectors_WriteAndReadExactBytes()
    {
        var helloEnvelope = new IpcEnvelope(
            ProtocolConstants.IpcProtocolVersion,
            IpcMessageTypes.Hello,
            CorrelationId,
            NamedPipeFraming.SerializePayload(new IpcHelloRequest(1, "Hive.App")));

        await using var stream = new MemoryStream();
        await NamedPipeFraming.WriteEnvelopeAsync(stream, helloEnvelope);
        var frameBytes = stream.ToArray();

        var compactJson = ProtocolFixture.SerializeCompact(helloEnvelope);
        var payloadBytes = Encoding.UTF8.GetBytes(compactJson);
        Assert.Equal(4 + payloadBytes.Length, frameBytes.Length);
        Assert.Equal(payloadBytes.Length, BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(0, 4)));

        var vector = new IpcFramingVectorFixture(
            PipeName: "CordonHive.Agent.User",
            ProtocolVersion: ProtocolConstants.IpcProtocolVersion,
            MaxMessageBytes: ProtocolConstants.MaxIpcMessageBytes,
            CompactEnvelopeJson: compactJson,
            PayloadLengthBytes: payloadBytes.Length,
            LengthPrefixHexLittleEndian: Convert.ToHexString(frameBytes.AsSpan(0, 4)).ToLowerInvariant(),
            FullFrameHex: Convert.ToHexString(frameBytes).ToLowerInvariant());

        ProtocolFixture.AssertMatches("ipc/framing-vectors.json", ProtocolFixture.SerializePretty(vector));

        var loadedVector = ProtocolFixture.Deserialize<IpcFramingVectorFixture>(
            ProtocolFixture.ReadFixtureText("ipc/framing-vectors.json"));
        var expectedBytes = Convert.FromHexString(loadedVector.FullFrameHex);
        Assert.Equal(expectedBytes, frameBytes);

        await using var readStream = new MemoryStream(expectedBytes);
        var decoded = await NamedPipeFraming.ReadEnvelopeAsync(readStream);
        Assert.Equal(helloEnvelope, decoded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ProtocolConstants.MaxIpcMessageBytes + 1)]
    public async Task Framing_NegativeLengths_ThrowInvalidDataException(int invalidLength)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, invalidLength);

        await using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => NamedPipeFraming.ReadEnvelopeAsync(stream));
    }

    [Fact]
    public async Task Framing_TruncatedHeader_ThrowsEndOfStreamException()
    {
        await using var stream = new MemoryStream([0x05, 0x00]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => NamedPipeFraming.ReadEnvelopeAsync(stream));
    }

    private static void AssertEnvelope(string relativePath, IpcEnvelope envelope)
    {
        var expectedJson = ProtocolFixture.SerializePretty(envelope);
        ProtocolFixture.AssertMatches(relativePath, expectedJson);

        var fileText = ProtocolFixture.ReadFixtureText(relativePath);
        var reloaded = ProtocolFixture.Deserialize<IpcEnvelope>(fileText);
        Assert.Equal(expectedJson, ProtocolFixture.SerializePretty(reloaded));
    }
}
