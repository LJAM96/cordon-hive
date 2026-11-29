using System.Text.Json;
using System.Text.Json.Schema;
using Hive.Agent;
using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Domain.Devices;
using Hive.Domain.Power;
using Hive.Domain.Software;
using Hive.Windows.Ipc;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Freezes enum serialization tokens, default <see cref="AgentOptions"/>, and JSON Schemas for all agent DTOs (R0 / V43).
/// </summary>
public sealed class AgentEnumAndSchemaFixtureTests
{
    private sealed record EnumValueEntry(
        string MemberName,
        long NumericValue,
        string SerializedJsonToken,
        string DtoStringRepresentation);

    private sealed record EnumFixtureGroup(
        string EnumName,
        string FullTypeName,
        IReadOnlyList<EnumValueEntry> Values);

    [Fact]
    public void Enums_SerializedTokensAndStringFormsMatch()
    {
        var enumTypes = new Type[]
        {
            typeof(EnrollmentState),
            typeof(ConnectivityState),
            typeof(WakeRequestState),
            typeof(DetectionConfidence),
            typeof(DeploymentState),
            typeof(DeploymentPolicy),
            typeof(DriveType)
        };

        var groups = enumTypes.Select(type =>
        {
            var entries = Enum.GetValues(type)
                .Cast<Enum>()
                .Select(val => new EnumValueEntry(
                    MemberName: val.ToString(),
                    NumericValue: Convert.ToInt64(val),
                    SerializedJsonToken: JsonSerializer.Serialize(val, type, NamedPipeFraming.SerializerOptions),
                    DtoStringRepresentation: val.ToString()))
                .ToArray();

            return new EnumFixtureGroup(type.Name, type.FullName ?? type.Name, entries);
        }).ToArray();

        ProtocolFixture.AssertMatches("enums/enums.json", ProtocolFixture.SerializePretty(groups));
    }

    [Fact]
    public void AgentOptions_DefaultsMatchAndFeatureFlagsAreDisabled()
    {
        var defaults = new AgentOptions();
        var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        Assert.StartsWith(commonAppData, defaults.DatabasePath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(commonAppData, defaults.PeerCacheDirectory, StringComparison.OrdinalIgnoreCase);

        defaults.DatabasePath = NormalizeProgramDataPath(defaults.DatabasePath, commonAppData);
        defaults.PeerCacheDirectory = NormalizeProgramDataPath(defaults.PeerCacheDirectory, commonAppData);

        Assert.False(defaults.EnableFleetIntelligenceCollection);
        Assert.False(defaults.EnableWakeRelay);
        Assert.False(defaults.IncludeCurrentUserRegistry);
        Assert.False(defaults.EnablePeerPackageCache);
        Assert.False(defaults.EnablePeerPackageServing);

        var actualJson = ProtocolFixture.SerializePretty(defaults);
        ProtocolFixture.AssertMatches("defaults/agent-options.json", actualJson);
    }

    [Fact]
    public void JsonSchemas_AllHttpAndIpcDtosMatch()
    {
        var dtoTypes = new Type[]
        {
            // HTTP DTOs
            typeof(EnrollDeviceRequest),
            typeof(EnrollDeviceResponse),
            typeof(HeartbeatRequest),
            typeof(HeartbeatResponse),
            typeof(ObservedSessionDto),
            typeof(MetricsBatchRequest),
            typeof(MetricsBatchResponse),
            typeof(MetricSampleDto),
            typeof(VolumeSnapshotDto),
            typeof(ProcessSnapshotDto),
            typeof(ProcessEntryDto),
            typeof(InventorySnapshotRequest),
            typeof(InventorySnapshotResponse),
            typeof(InstalledSoftwareItemDto),
            typeof(HardwareObservationRequest),
            typeof(CpuHardwareDto),
            typeof(GpuHardwareDto),
            typeof(MemoryHardwareDto),
            typeof(ManagedDiskDto),
            typeof(NetworkAdapterDto),
            typeof(SystemBoardHardwareDto),
            typeof(DisplayDeviceDto),
            typeof(OsObservationRequest),
            typeof(HealthEventBatchRequest),
            typeof(HealthEventBatchResponse),
            typeof(SanitizedHealthEventDto),
            typeof(AgentWakePermitsResponse),
            typeof(WakeRelayPermitDto),
            typeof(ReportWakeAttemptRequest),
            typeof(WakeRequestDto),
            // IPC & Resilience DTOs
            typeof(IpcEnvelope),
            typeof(IpcHelloRequest),
            typeof(IpcHelloResponse),
            typeof(IpcAgentStatusResponse),
            typeof(IpcLocalTelemetryResponse),
            typeof(IpcProtectionLockRequest),
            typeof(IpcProtectionLockResponse),
            typeof(BrokerInstallRequest),
            typeof(BrokerInstallResult),
            typeof(IpcResilienceStatusResponse),
            typeof(LocalQueueHealthDto)
        };

        foreach (var dtoType in dtoTypes)
        {
            var schemaNode = ProtocolFixture.SchemaSerializerOptions.GetJsonSchemaAsNode(dtoType);
            var schemaJson = ProtocolFixture.NormalizeLineEndings(
                schemaNode.ToJsonString(ProtocolFixture.PrettySerializerOptions));
            ProtocolFixture.AssertMatches($"schemas/{dtoType.Name}.schema.json", schemaJson);
        }
    }

    private static string NormalizeProgramDataPath(string path, string commonAppData)
    {
        var relative = Path.GetRelativePath(commonAppData, path).Replace('\\', '/');
        return $"%ProgramData%/{relative}";
    }
}
