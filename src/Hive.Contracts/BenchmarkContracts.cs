namespace Hive.Contracts;

public sealed record BenchmarkProfileDto(
    Guid ProfileId,
    string Name,
    string ProfileVersion,
    string WorkloadKind,
    string ToolVersion,
    long SyntheticDatasetBytes,
    string DatasetSha256,
    int RepeatCount,
    double MaxTempCelsius,
    long MinFreeSpaceBytes,
    DateTimeOffset IssuedUtc,
    DateTimeOffset ExpiresUtc,
    string KeyId);

public sealed record SignedBenchmarkProfileEnvelopeDto(
    BenchmarkProfileDto Profile,
    string CanonicalJson,
    string SignatureBase64,
    string Algorithm,
    string PublicKeyPem);

public sealed record CreateBenchmarkProfileRequest(
    string Name,
    string ProfileVersion,
    string WorkloadKind,
    string ToolVersion,
    long SyntheticDatasetBytes,
    string DatasetSha256,
    int RepeatCount = 3,
    double MaxTempCelsius = 90.0,
    long MinFreeSpaceBytes = 4L * 1024L * 1024L * 1024L,
    int ValidDays = 180);

public sealed record StartBenchmarkRunRequest(
    Guid DeviceId,
    Guid ProfileId,
    string ScratchRootPath,
    bool UserConsentConfirmed,
    double? CurrentTempCelsius = null,
    long? AvailableFreeSpaceBytes = null);

public sealed record BenchmarkSampleDto(
    int Iteration,
    double DurationSeconds,
    long BytesProcessed,
    double? ThroughputMbPerSec,
    string Units);

public sealed record RecordBenchmarkResultRequest(
    string OutcomeStatus,
    string ReasonCode,
    IReadOnlyList<BenchmarkSampleDto> Samples,
    bool ScratchCleanedConfirmed,
    string? EnvironmentSummary = null,
    string? PowerPlan = null,
    double? PeakTempCelsius = null,
    DateTimeOffset? CompletedAtUtc = null);

public sealed record BenchmarkRunDto(
    Guid RunId,
    Guid DeviceId,
    string SiteId,
    Guid ProfileId,
    string ProfileVersion,
    string WorkloadKind,
    string DatasetSha256,
    string ScratchRootPath,
    string Status,
    string ReasonCode,
    bool IsValidForComparison,
    bool ScratchCleaned,
    double? MedianValue,
    double? VarianceValue,
    string Units,
    string? EnvironmentSummary,
    string? PowerPlan,
    double? PeakTempCelsius,
    string RequestedBySid,
    IReadOnlyList<BenchmarkSampleDto> Samples,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record BenchmarkComparisonDto(
    bool Comparable,
    string ReasonCode,
    string Message,
    Guid RunIdA,
    Guid RunIdB,
    double? MedianA,
    double? MedianB,
    double? DeltaPercent);
