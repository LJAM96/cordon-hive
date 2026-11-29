using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Software;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public interface IQualityAssuranceRepository
{
    Task<ApprovedConfigProfile> CreateConfigProfileAsync(
        ApprovedConfigProfile profile,
        CancellationToken cancellationToken = default);

    Task<ApprovedConfigProfile?> GetConfigProfileByIdAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApprovedConfigProfile>> ListConfigProfilesAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default);

    Task<ValidationRecord> CreateValidationRecordAsync(
        ValidationRecord record,
        CancellationToken cancellationToken = default);

    Task<ValidationRecord?> GetValidationRecordByIdAsync(
        Guid validationRecordId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ValidationRecord>> ListValidationRecordsAsync(
        Guid? productId = null,
        Guid? releaseId = null,
        CancellationToken cancellationToken = default);

    Task<ValidationRecord?> ReviewValidationRecordAsync(
        Guid validationRecordId,
        bool approve,
        string reviewerSid,
        string? reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<ValidationRecord?> WithdrawValidationRecordAsync(
        Guid validationRecordId,
        string reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<ValidationException> CreateValidationExceptionAsync(
        ValidationException exception,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ValidationException>> ListValidationExceptionsAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default);

    Task<ModuleIntegrityObservationRecord> AppendObservationAsync(
        ModuleIntegrityObservationRecord observation,
        CancellationToken cancellationToken = default);

    Task<ModuleIntegrityObservationRecord?> GetLatestObservationAsOfAsync(
        Guid deviceId,
        Guid productId,
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default);
}

internal static class QaSerialization
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string SerializeSettings(IReadOnlyDictionary<string, string> settings) =>
        JsonSerializer.Serialize(settings, JsonOptions);

    public static IReadOnlyDictionary<string, string> DeserializeSettings(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
        ?? new Dictionary<string, string>(StringComparer.Ordinal);

    public static string SerializeModuleSpecs(IReadOnlyList<ValidationModuleSpecDto> modules) =>
        JsonSerializer.Serialize(modules, JsonOptions);

    public static IReadOnlyList<ValidationModuleSpecDto> DeserializeModuleSpecs(string json) =>
        JsonSerializer.Deserialize<ValidationModuleSpecDto[]>(json, JsonOptions) ?? Array.Empty<ValidationModuleSpecDto>();

    public static string SerializeObservedModules(IReadOnlyList<ObservedModuleDto> modules) =>
        JsonSerializer.Serialize(modules, JsonOptions);

    public static IReadOnlyList<ObservedModuleDto> DeserializeObservedModules(string json) =>
        JsonSerializer.Deserialize<ObservedModuleDto[]>(json, JsonOptions) ?? Array.Empty<ObservedModuleDto>();
}

public sealed class InMemoryQualityAssuranceRepository : IQualityAssuranceRepository
{
    private readonly InMemoryHiveStore _store;

    public InMemoryQualityAssuranceRepository(InMemoryHiveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<ApprovedConfigProfile> CreateConfigProfileAsync(
        ApprovedConfigProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_store.SyncRoot)
        {
            _store.QaConfigProfiles[profile.ProfileId] = profile;
            return Task.FromResult(profile);
        }
    }

    public Task<ApprovedConfigProfile?> GetConfigProfileByIdAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.QaConfigProfiles.TryGetValue(profileId, out var profile);
            return Task.FromResult(profile);
        }
    }

    public Task<IReadOnlyList<ApprovedConfigProfile>> ListConfigProfilesAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<ApprovedConfigProfile> items = _store.QaConfigProfiles.Values
                .Where(p => !productId.HasValue || p.ProductId == productId.Value)
                .OrderByDescending(p => p.CreatedAtUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<ValidationRecord> CreateValidationRecordAsync(
        ValidationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_store.SyncRoot)
        {
            var nextRevision = _store.QaValidationRecords.Values
                .Where(r => r.ProductId == record.ProductId && r.ReleaseId == record.ReleaseId)
                .Select(r => r.RevisionNumber)
                .DefaultIfEmpty(0)
                .Max() + 1;

            var stored = record with { RevisionNumber = nextRevision };
            _store.QaValidationRecords[stored.ValidationRecordId] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<ValidationRecord?> GetValidationRecordByIdAsync(
        Guid validationRecordId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.QaValidationRecords.TryGetValue(validationRecordId, out var record);
            return Task.FromResult(record);
        }
    }

    public Task<IReadOnlyList<ValidationRecord>> ListValidationRecordsAsync(
        Guid? productId = null,
        Guid? releaseId = null,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<ValidationRecord> items = _store.QaValidationRecords.Values
                .Where(r => !productId.HasValue || r.ProductId == productId.Value)
                .Where(r => !releaseId.HasValue || r.ReleaseId == releaseId.Value)
                .OrderByDescending(r => r.RevisionNumber)
                .ThenByDescending(r => r.CreatedAtUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<ValidationRecord?> ReviewValidationRecordAsync(
        Guid validationRecordId,
        bool approve,
        string reviewerSid,
        string? reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.QaValidationRecords.TryGetValue(validationRecordId, out var existing))
            {
                return Task.FromResult<ValidationRecord?>(null);
            }

            if (existing.Status is ValidationRecordStatus.Withdrawn or ValidationRecordStatus.Superseded)
            {
                return Task.FromResult<ValidationRecord?>(existing);
            }

            if (approve && existing.SupersedesRecordId is Guid priorId &&
                _store.QaValidationRecords.TryGetValue(priorId, out var priorRecord) &&
                priorRecord.Status == ValidationRecordStatus.Approved)
            {
                _store.QaValidationRecords[priorId] = priorRecord with { Status = ValidationRecordStatus.Superseded };
            }

            var updated = existing with
            {
                Status = approve ? ValidationRecordStatus.Approved : ValidationRecordStatus.Rejected,
                ApprovedBySid = reviewerSid,
                ApprovedAtUtc = nowUtc,
                RevokedReason = !approve ? reason : existing.RevokedReason
            };

            _store.QaValidationRecords[validationRecordId] = updated;
            return Task.FromResult<ValidationRecord?>(updated);
        }
    }

    public Task<ValidationRecord?> WithdrawValidationRecordAsync(
        Guid validationRecordId,
        string reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.QaValidationRecords.TryGetValue(validationRecordId, out var existing))
            {
                return Task.FromResult<ValidationRecord?>(null);
            }

            var updated = existing with
            {
                Status = ValidationRecordStatus.Withdrawn,
                RevokedAtUtc = nowUtc,
                RevokedReason = reason
            };

            _store.QaValidationRecords[validationRecordId] = updated;
            return Task.FromResult<ValidationRecord?>(updated);
        }
    }

    public Task<ValidationException> CreateValidationExceptionAsync(
        ValidationException exception,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_store.SyncRoot)
        {
            _store.QaValidationExceptions[exception.ExceptionId] = exception;
            return Task.FromResult(exception);
        }
    }

    public Task<IReadOnlyList<ValidationException>> ListValidationExceptionsAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<ValidationException> items = _store.QaValidationExceptions.Values
                .Where(e => !productId.HasValue || e.ProductId == productId.Value)
                .OrderByDescending(e => e.StartsAtUtc)
                .ToList();
            return Task.FromResult(items);
        }
    }

    public Task<ModuleIntegrityObservationRecord> AppendObservationAsync(
        ModuleIntegrityObservationRecord observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        lock (_store.SyncRoot)
        {
            _store.QaModuleObservations.Add(observation);
            return Task.FromResult(observation);
        }
    }

    public Task<ModuleIntegrityObservationRecord?> GetLatestObservationAsOfAsync(
        Guid deviceId,
        Guid productId,
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var latest = _store.QaModuleObservations
                .Where(o => o.DeviceId == deviceId &&
                            o.ProductId == productId &&
                            o.ObservedAtUtc <= asOfUtc &&
                            o.RecordedAtUtc <= asOfUtc)
                .OrderByDescending(o => o.ObservedAtUtc)
                .ThenByDescending(o => o.RecordedAtUtc)
                .FirstOrDefault();

            return Task.FromResult(latest);
        }
    }
}

public sealed class PostgresQualityAssuranceRepository : IQualityAssuranceRepository
{
    private const string RecordColumns = """
        validation_record_id, product_id, release_id, revision_number, supersedes_record_id,
        modules_json::text, intended_use, validation_scope, tested_os_build, config_profile_id,
        report_reference, report_sha256, method_limitations, status, submitted_by_sid,
        approved_by_sid, effective_from_utc, review_due_utc, created_at_utc, approved_at_utc,
        revoked_at_utc, revoked_reason
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresQualityAssuranceRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<ApprovedConfigProfile> CreateConfigProfileAsync(
        ApprovedConfigProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO qa_config_profiles (
                profile_id, product_id, name, allowlisted_settings_json,
                canonical_sha256, created_by_sid, created_at_utc
            )
            VALUES (
                @profile_id, @product_id, @name, @allowlisted_settings_json::jsonb,
                @canonical_sha256, @created_by_sid, @created_at_utc
            )
            RETURNING profile_id, product_id, name, allowlisted_settings_json::text,
                      canonical_sha256, created_by_sid, created_at_utc;
            """;
        cmd.Parameters.AddWithValue("profile_id", profile.ProfileId);
        cmd.Parameters.AddWithValue("product_id", profile.ProductId);
        cmd.Parameters.AddWithValue("name", profile.Name);
        cmd.Parameters.AddWithValue("allowlisted_settings_json", QaSerialization.SerializeSettings(profile.AllowlistedSettings));
        cmd.Parameters.AddWithValue("canonical_sha256", profile.CanonicalSha256);
        cmd.Parameters.AddWithValue("created_by_sid", profile.CreatedBySid);
        cmd.Parameters.AddWithValue("created_at_utc", profile.CreatedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadProfile(reader);
    }

    public async Task<ApprovedConfigProfile?> GetConfigProfileByIdAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT profile_id, product_id, name, allowlisted_settings_json::text,
                   canonical_sha256, created_by_sid, created_at_utc
            FROM qa_config_profiles
            WHERE profile_id = @profile_id;
            """;
        cmd.Parameters.AddWithValue("profile_id", profileId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadProfile(reader) : null;
    }

    public async Task<IReadOnlyList<ApprovedConfigProfile>> ListConfigProfilesAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT profile_id, product_id, name, allowlisted_settings_json::text,
                   canonical_sha256, created_by_sid, created_at_utc
            FROM qa_config_profiles
            WHERE (@product_id::uuid IS NULL OR product_id = @product_id)
            ORDER BY created_at_utc DESC;
            """;
        cmd.Parameters.AddWithValue("product_id", (object?)productId ?? DBNull.Value);

        var items = new List<ApprovedConfigProfile>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadProfile(reader));
        }

        return items;
    }

    public async Task<ValidationRecord> CreateValidationRecordAsync(
        ValidationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO qa_validation_records (
                validation_record_id, product_id, release_id, revision_number, supersedes_record_id,
                modules_json, intended_use, validation_scope, tested_os_build, config_profile_id,
                report_reference, report_sha256, method_limitations, status, submitted_by_sid,
                approved_by_sid, effective_from_utc, review_due_utc, created_at_utc, approved_at_utc,
                revoked_at_utc, revoked_reason
            )
            VALUES (
                @validation_record_id, @product_id, @release_id,
                COALESCE((SELECT MAX(revision_number) FROM qa_validation_records WHERE product_id = @product_id AND release_id = @release_id), 0) + 1,
                @supersedes_record_id, @modules_json::jsonb, @intended_use, @validation_scope, @tested_os_build, @config_profile_id,
                @report_reference, @report_sha256, @method_limitations, @status, @submitted_by_sid,
                @approved_by_sid, @effective_from_utc, @review_due_utc, @created_at_utc, @approved_at_utc,
                @revoked_at_utc, @revoked_reason
            )
            RETURNING {RecordColumns};
            """;
        cmd.Parameters.AddWithValue("validation_record_id", record.ValidationRecordId);
        cmd.Parameters.AddWithValue("product_id", record.ProductId);
        cmd.Parameters.AddWithValue("release_id", record.ReleaseId);
        cmd.Parameters.AddWithValue("supersedes_record_id", (object?)record.SupersedesRecordId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("modules_json", QaSerialization.SerializeModuleSpecs(record.Modules));
        cmd.Parameters.AddWithValue("intended_use", record.IntendedUse);
        cmd.Parameters.AddWithValue("validation_scope", record.ValidationScope);
        cmd.Parameters.AddWithValue("tested_os_build", (object?)record.TestedOsBuild ?? DBNull.Value);
        cmd.Parameters.AddWithValue("config_profile_id", (object?)record.ConfigProfileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("report_reference", (object?)record.ReportReference ?? DBNull.Value);
        cmd.Parameters.AddWithValue("report_sha256", (object?)record.ReportSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("method_limitations", record.MethodLimitations);
        cmd.Parameters.AddWithValue("status", record.Status.ToString());
        cmd.Parameters.AddWithValue("submitted_by_sid", record.SubmittedBySid);
        cmd.Parameters.AddWithValue("approved_by_sid", (object?)record.ApprovedBySid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("effective_from_utc", record.EffectiveFromUtc);
        cmd.Parameters.AddWithValue("review_due_utc", record.ReviewDueUtc);
        cmd.Parameters.AddWithValue("created_at_utc", record.CreatedAtUtc);
        cmd.Parameters.AddWithValue("approved_at_utc", (object?)record.ApprovedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("revoked_at_utc", (object?)record.RevokedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("revoked_reason", (object?)record.RevokedReason ?? DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadRecord(reader);
    }

    public async Task<ValidationRecord?> GetValidationRecordByIdAsync(
        Guid validationRecordId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {RecordColumns} FROM qa_validation_records WHERE validation_record_id = @id;";
        cmd.Parameters.AddWithValue("id", validationRecordId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
    }

    public async Task<IReadOnlyList<ValidationRecord>> ListValidationRecordsAsync(
        Guid? productId = null,
        Guid? releaseId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"SELECT {RecordColumns} FROM qa_validation_records WHERE TRUE");
        if (productId.HasValue)
        {
            sql.Append(" AND product_id = @product_id");
            cmd.Parameters.AddWithValue("product_id", productId.Value);
        }

        if (releaseId.HasValue)
        {
            sql.Append(" AND release_id = @release_id");
            cmd.Parameters.AddWithValue("release_id", releaseId.Value);
        }

        sql.Append(" ORDER BY revision_number DESC, created_at_utc DESC;");
        cmd.CommandText = sql.ToString();

        var items = new List<ValidationRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadRecord(reader));
        }

        return items;
    }

    public async Task<ValidationRecord?> ReviewValidationRecordAsync(
        Guid validationRecordId,
        bool approve,
        string reviewerSid,
        string? reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        ValidationRecord? existing;
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT {RecordColumns} FROM qa_validation_records WHERE validation_record_id = @id FOR UPDATE;";
            selectCmd.Parameters.AddWithValue("id", validationRecordId);
            await using var r = await selectCmd.ExecuteReaderAsync(cancellationToken);
            existing = await r.ReadAsync(cancellationToken) ? ReadRecord(r) : null;
        }

        if (existing is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return null;
        }

        if (existing.Status is ValidationRecordStatus.Withdrawn or ValidationRecordStatus.Superseded)
        {
            await tx.RollbackAsync(cancellationToken);
            return existing;
        }

        if (approve && existing.SupersedesRecordId is Guid priorId)
        {
            await using var supersedeCmd = conn.CreateCommand();
            supersedeCmd.Transaction = tx;
            supersedeCmd.CommandText = """
                UPDATE qa_validation_records
                SET status = 'Superseded'
                WHERE validation_record_id = @prior_id AND status = 'Approved';
                """;
            supersedeCmd.Parameters.AddWithValue("prior_id", priorId);
            await supersedeCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        ValidationRecord updated;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.Transaction = tx;
            updateCmd.CommandText = $"""
                UPDATE qa_validation_records
                SET status = @status,
                    approved_by_sid = @approved_by_sid,
                    approved_at_utc = @approved_at_utc,
                    revoked_reason = COALESCE(@revoked_reason, revoked_reason)
                WHERE validation_record_id = @id
                RETURNING {RecordColumns};
                """;
            updateCmd.Parameters.AddWithValue("id", validationRecordId);
            updateCmd.Parameters.AddWithValue("status", approve ? nameof(ValidationRecordStatus.Approved) : nameof(ValidationRecordStatus.Rejected));
            updateCmd.Parameters.AddWithValue("approved_by_sid", reviewerSid);
            updateCmd.Parameters.AddWithValue("approved_at_utc", nowUtc);
            updateCmd.Parameters.AddWithValue("revoked_reason", !approve && !string.IsNullOrWhiteSpace(reason) ? reason : DBNull.Value);

            await using var reader = await updateCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            updated = ReadRecord(reader);
        }

        await tx.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ValidationRecord?> WithdrawValidationRecordAsync(
        Guid validationRecordId,
        string reason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE qa_validation_records
            SET status = 'Withdrawn',
                revoked_at_utc = @revoked_at_utc,
                revoked_reason = @revoked_reason
            WHERE validation_record_id = @id
            RETURNING {RecordColumns};
            """;
        cmd.Parameters.AddWithValue("id", validationRecordId);
        cmd.Parameters.AddWithValue("revoked_at_utc", nowUtc);
        cmd.Parameters.AddWithValue("revoked_reason", reason);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
    }

    public async Task<ValidationException> CreateValidationExceptionAsync(
        ValidationException exception,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO qa_validation_exceptions (
                exception_id, site_id, device_id, product_id, release_id, reason,
                requested_by_sid, approved_by_sid, starts_at_utc, expires_at_utc,
                revoked_at_utc, revoked_reason
            )
            VALUES (
                @exception_id, @site_id, @device_id, @product_id, @release_id, @reason,
                @requested_by_sid, @approved_by_sid, @starts_at_utc, @expires_at_utc,
                @revoked_at_utc, @revoked_reason
            )
            RETURNING exception_id, site_id, device_id, product_id, release_id, reason,
                      requested_by_sid, approved_by_sid, starts_at_utc, expires_at_utc,
                      revoked_at_utc, revoked_reason;
            """;
        cmd.Parameters.AddWithValue("exception_id", exception.ExceptionId);
        cmd.Parameters.AddWithValue("site_id", exception.SiteId);
        cmd.Parameters.AddWithValue("device_id", (object?)exception.DeviceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("product_id", exception.ProductId);
        cmd.Parameters.AddWithValue("release_id", exception.ReleaseId);
        cmd.Parameters.AddWithValue("reason", exception.Reason);
        cmd.Parameters.AddWithValue("requested_by_sid", exception.RequestedBySid);
        cmd.Parameters.AddWithValue("approved_by_sid", exception.ApprovedBySid);
        cmd.Parameters.AddWithValue("starts_at_utc", exception.StartsAtUtc);
        cmd.Parameters.AddWithValue("expires_at_utc", exception.ExpiresAtUtc);
        cmd.Parameters.AddWithValue("revoked_at_utc", (object?)exception.RevokedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("revoked_reason", (object?)exception.RevokedReason ?? DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadException(reader);
    }

    public async Task<IReadOnlyList<ValidationException>> ListValidationExceptionsAsync(
        Guid? productId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT exception_id, site_id, device_id, product_id, release_id, reason,
                   requested_by_sid, approved_by_sid, starts_at_utc, expires_at_utc,
                   revoked_at_utc, revoked_reason
            FROM qa_validation_exceptions
            WHERE (@product_id::uuid IS NULL OR product_id = @product_id)
            ORDER BY starts_at_utc DESC;
            """;
        cmd.Parameters.AddWithValue("product_id", (object?)productId ?? DBNull.Value);

        var items = new List<ValidationException>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadException(reader));
        }

        return items;
    }

    public async Task<ModuleIntegrityObservationRecord> AppendObservationAsync(
        ModuleIntegrityObservationRecord observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO qa_module_observations (
                observation_id, device_id, product_id, release_id, modules_json,
                observed_config_sha256, observed_os_build, observed_at_utc, recorded_at_utc
            )
            VALUES (
                @observation_id, @device_id, @product_id, @release_id, @modules_json::jsonb,
                @observed_config_sha256, @observed_os_build, @observed_at_utc, @recorded_at_utc
            )
            RETURNING observation_id, device_id, product_id, release_id, modules_json::text,
                      observed_config_sha256, observed_os_build, observed_at_utc, recorded_at_utc;
            """;
        cmd.Parameters.AddWithValue("observation_id", observation.ObservationId);
        cmd.Parameters.AddWithValue("device_id", observation.DeviceId);
        cmd.Parameters.AddWithValue("product_id", observation.ProductId);
        cmd.Parameters.AddWithValue("release_id", (object?)observation.ReleaseId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("modules_json", QaSerialization.SerializeObservedModules(observation.Modules));
        cmd.Parameters.AddWithValue("observed_config_sha256", (object?)observation.ObservedConfigSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("observed_os_build", (object?)observation.ObservedOsBuild ?? DBNull.Value);
        cmd.Parameters.AddWithValue("observed_at_utc", observation.ObservedAtUtc);
        cmd.Parameters.AddWithValue("recorded_at_utc", observation.RecordedAtUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadObservation(reader);
    }

    public async Task<ModuleIntegrityObservationRecord?> GetLatestObservationAsOfAsync(
        Guid deviceId,
        Guid productId,
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT observation_id, device_id, product_id, release_id, modules_json::text,
                   observed_config_sha256, observed_os_build, observed_at_utc, recorded_at_utc
            FROM qa_module_observations
            WHERE device_id = @device_id
              AND product_id = @product_id
              AND observed_at_utc <= @as_of_utc
              AND recorded_at_utc <= @as_of_utc
            ORDER BY observed_at_utc DESC, recorded_at_utc DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("product_id", productId);
        cmd.Parameters.AddWithValue("as_of_utc", asOfUtc);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadObservation(reader) : null;
    }

    private static ApprovedConfigProfile ReadProfile(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetString(2),
            QaSerialization.DeserializeSettings(r.GetString(3)),
            r.GetString(4),
            r.GetString(5),
            r.GetFieldValue<DateTimeOffset>(6));

    private static ValidationRecord ReadRecord(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetGuid(2),
            r.GetInt32(3),
            r.IsDBNull(4) ? null : r.GetGuid(4),
            QaSerialization.DeserializeModuleSpecs(r.GetString(5)),
            r.GetString(6),
            r.GetString(7),
            r.IsDBNull(8) ? null : r.GetInt32(8),
            r.IsDBNull(9) ? null : r.GetGuid(9),
            r.IsDBNull(10) ? null : r.GetString(10),
            r.IsDBNull(11) ? null : r.GetString(11),
            r.GetString(12),
            Enum.Parse<ValidationRecordStatus>(r.GetString(13), ignoreCase: true),
            r.GetString(14),
            r.IsDBNull(15) ? null : r.GetString(15),
            r.GetFieldValue<DateTimeOffset>(16),
            r.GetFieldValue<DateTimeOffset>(17),
            r.GetFieldValue<DateTimeOffset>(18),
            r.IsDBNull(19) ? null : r.GetFieldValue<DateTimeOffset>(19),
            r.IsDBNull(20) ? null : r.GetFieldValue<DateTimeOffset>(20),
            r.IsDBNull(21) ? null : r.GetString(21));

    private static ValidationException ReadException(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetString(1),
            r.IsDBNull(2) ? null : r.GetGuid(2),
            r.GetGuid(3),
            r.GetGuid(4),
            r.GetString(5),
            r.GetString(6),
            r.GetString(7),
            r.GetFieldValue<DateTimeOffset>(8),
            r.GetFieldValue<DateTimeOffset>(9),
            r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10),
            r.IsDBNull(11) ? null : r.GetString(11));

    private static ModuleIntegrityObservationRecord ReadObservation(NpgsqlDataReader r) =>
        new(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetGuid(2),
            r.IsDBNull(3) ? null : r.GetGuid(3),
            QaSerialization.DeserializeObservedModules(r.GetString(4)),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetInt32(6),
            r.GetFieldValue<DateTimeOffset>(7),
            r.GetFieldValue<DateTimeOffset>(8));
}
