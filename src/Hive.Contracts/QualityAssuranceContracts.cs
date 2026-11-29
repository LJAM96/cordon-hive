namespace Hive.Contracts;

public sealed record ValidationModuleSpecDto(
    string ModuleName,
    string ExpectedVersion,
    string? ExpectedSha256);

public sealed record ObservedModuleDto(
    string ModuleName,
    string? ObservedVersion,
    string? ObservedSha256,
    string? SignerSubject,
    string Source,
    DateTimeOffset ObservedAtUtc);

public sealed record ApprovedConfigProfileDto(
    Guid ProfileId,
    Guid ProductId,
    string Name,
    IReadOnlyDictionary<string, string> AllowlistedSettings,
    string CanonicalSha256,
    string CreatedBySid,
    DateTimeOffset CreatedAtUtc);

public sealed record CreateApprovedConfigProfileRequest(
    Guid ProductId,
    string Name,
    IReadOnlyDictionary<string, string> AllowlistedSettings);

public sealed record ValidationRecordDto(
    Guid ValidationRecordId,
    Guid ProductId,
    Guid ReleaseId,
    int RevisionNumber,
    Guid? SupersedesRecordId,
    IReadOnlyList<ValidationModuleSpecDto> Modules,
    string IntendedUse,
    string ValidationScope,
    int? TestedOsBuild,
    Guid? ConfigProfileId,
    string? ReportReference,
    string? ReportSha256,
    string MethodLimitations,
    string Status,
    string SubmittedBySid,
    string? ApprovedBySid,
    DateTimeOffset EffectiveFromUtc,
    DateTimeOffset ReviewDueUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedReason);

public sealed record CreateValidationRecordRequest(
    Guid ProductId,
    Guid ReleaseId,
    Guid? SupersedesRecordId,
    IReadOnlyList<ValidationModuleSpecDto> Modules,
    string IntendedUse,
    string ValidationScope,
    int? TestedOsBuild,
    Guid? ConfigProfileId,
    string? ReportReference,
    string? ReportSha256,
    string MethodLimitations,
    DateTimeOffset EffectiveFromUtc,
    DateTimeOffset ReviewDueUtc);

public sealed record ReviewValidationRecordRequest(
    bool Approve,
    string? Reason = null);

public sealed record WithdrawValidationRecordRequest(
    string Reason);

public sealed record ValidationExceptionDto(
    Guid ExceptionId,
    string SiteId,
    Guid? DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string Reason,
    string RequestedBySid,
    string ApprovedBySid,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedReason);

public sealed record CreateValidationExceptionRequest(
    string SiteId,
    Guid? DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string Reason,
    string RequestedBySid,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record ModuleIntegrityObservationRequest(
    Guid ProductId,
    Guid? ReleaseId,
    IReadOnlyList<ObservedModuleDto> Modules,
    string? ObservedConfigSha256,
    int? ObservedOsBuild,
    DateTimeOffset ObservedAtUtc);

public sealed record ModuleIntegrityObservationDto(
    Guid ObservationId,
    Guid DeviceId,
    Guid ProductId,
    Guid? ReleaseId,
    IReadOnlyList<ObservedModuleDto> Modules,
    string? ObservedConfigSha256,
    int? ObservedOsBuild,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset RecordedAtUtc);

public sealed record AsOfDeviceComplianceItemDto(
    Guid DeviceId,
    string Hostname,
    string SiteId,
    Guid ProductId,
    string ProductName,
    Guid? ValidationRecordId,
    string Status,
    string ReasonCode,
    string Reason,
    DateTimeOffset? LastObservedAtUtc,
    double? ObservationGapHours,
    string CoverageCaveat,
    Guid? ActiveExceptionId);

public sealed record AsOfComplianceReportDto(
    DateTimeOffset AsOfUtc,
    DateTimeOffset GeneratedAtUtc,
    string ScopeSummary,
    string PolicyCaveat,
    IReadOnlyList<AsOfDeviceComplianceItemDto> Items);
