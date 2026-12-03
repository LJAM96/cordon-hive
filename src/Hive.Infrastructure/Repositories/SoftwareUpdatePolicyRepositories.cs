using Hive.Domain.Software;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public static class SoftwareUpdateActions
{
    public const string Notified = "Notified";
    public const string Queued = "Queued";
}

/// <summary>Per-tool update policy plus a record of which PCs have already been notified or queued for a release.</summary>
public interface ISoftwareUpdatePolicyRepository
{
    Task<SoftwareUpdatePolicySetting?> GetPolicyAsync(Guid productId, CancellationToken ct = default);

    Task<IReadOnlyList<SoftwareUpdatePolicySetting>> ListPoliciesAsync(CancellationToken ct = default);

    Task<SoftwareUpdatePolicySetting> UpsertPolicyAsync(SoftwareUpdatePolicySetting setting, CancellationToken ct = default);

    /// <summary>Records that <paramref name="action"/> happened for the device and release. False if already recorded.</summary>
    Task<bool> TryRecordActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default);
}

public sealed class InMemorySoftwareUpdatePolicyRepository : ISoftwareUpdatePolicyRepository
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, SoftwareUpdatePolicySetting> _policies = new();
    private readonly Dictionary<(Guid ReleaseId, Guid DeviceId), string> _actions = new();

    public Task<SoftwareUpdatePolicySetting?> GetPolicyAsync(Guid productId, CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult(_policies.TryGetValue(productId, out var setting) ? setting : null);
        }
    }

    public Task<IReadOnlyList<SoftwareUpdatePolicySetting>> ListPoliciesAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<SoftwareUpdatePolicySetting>>(_policies.Values.ToArray());
        }
    }

    public Task<SoftwareUpdatePolicySetting> UpsertPolicyAsync(SoftwareUpdatePolicySetting setting, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(setting);
        lock (_sync)
        {
            _policies[setting.ProductId] = setting;
            return Task.FromResult(setting);
        }
    }

    public Task<bool> TryRecordActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult(_actions.TryAdd((releaseId, deviceId), action));
        }
    }
}

public sealed class PostgresSoftwareUpdatePolicyRepository : ISoftwareUpdatePolicyRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresSoftwareUpdatePolicyRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<SoftwareUpdatePolicySetting?> GetPolicyAsync(Guid productId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT product_id, policy, updated_by_sid, updated_at_utc
            FROM software_update_policies WHERE product_id = @product_id;
            """;
        cmd.Parameters.AddWithValue("product_id", productId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<SoftwareUpdatePolicySetting>> ListPoliciesAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT product_id, policy, updated_by_sid, updated_at_utc FROM software_update_policies;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var results = new List<SoftwareUpdatePolicySetting>();
        while (await reader.ReadAsync(ct))
        {
            results.Add(Read(reader));
        }

        return results;
    }

    public async Task<SoftwareUpdatePolicySetting> UpsertPolicyAsync(SoftwareUpdatePolicySetting setting, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(setting);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO software_update_policies (product_id, policy, updated_by_sid, updated_at_utc)
            VALUES (@product_id, @policy, @updated_by_sid, @updated_at_utc)
            ON CONFLICT (product_id) DO UPDATE SET
                policy = EXCLUDED.policy,
                updated_by_sid = EXCLUDED.updated_by_sid,
                updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("product_id", setting.ProductId);
        cmd.Parameters.AddWithValue("policy", setting.Policy.ToString());
        cmd.Parameters.AddWithValue("updated_by_sid", setting.UpdatedBySid);
        cmd.Parameters.AddWithValue("updated_at_utc", setting.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
        return setting;
    }

    public async Task<bool> TryRecordActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO software_update_actions (release_id, device_id, action, created_at_utc)
            VALUES (@release_id, @device_id, @action, @created_at_utc)
            ON CONFLICT (release_id, device_id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("release_id", releaseId);
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("action", action);
        cmd.Parameters.AddWithValue("created_at_utc", nowUtc);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static SoftwareUpdatePolicySetting Read(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            SoftwareUpdatePolicies.TryParse(reader.GetString(1), out var policy) ? policy : SoftwareUpdatePolicies.Default,
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3));
}
