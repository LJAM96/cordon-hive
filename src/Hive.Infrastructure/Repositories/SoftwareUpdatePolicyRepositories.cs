using Hive.Domain.Software;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

public static class SoftwareUpdateActions
{
    public const string Notified = "Notified";
    public const string Queued = "Queued";

    /// <summary>The PC's user chose "Update now" (from the notification or Software Centre).</summary>
    public const string StartedByUser = "StartedByUser";
}

/// <summary>Per-tool update policy plus a record of which PCs have already been notified or queued for a release.</summary>
public interface ISoftwareUpdatePolicyRepository
{
    Task<SoftwareUpdatePolicySetting?> GetPolicyAsync(Guid productId, CancellationToken ct = default);

    Task<IReadOnlyList<SoftwareUpdatePolicySetting>> ListPoliciesAsync(CancellationToken ct = default);

    Task<SoftwareUpdatePolicySetting> UpsertPolicyAsync(SoftwareUpdatePolicySetting setting, CancellationToken ct = default);

    /// <summary>Records that <paramref name="action"/> happened for the device and release. False if already recorded.</summary>
    Task<bool> TryRecordActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default);

    /// <summary>Replaces any recorded action for the device and release (e.g. Notified becomes StartedByUser).</summary>
    Task SetActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default);

    /// <summary>Forgets which PCs were handled for a release, so its rollout runs again (after a rollback).</summary>
    Task ClearActionsAsync(Guid releaseId, CancellationToken ct = default);

    Task<SoftwareReleaseInstallOptions?> GetInstallOptionsAsync(Guid releaseId, CancellationToken ct = default);

    Task UpsertInstallOptionsAsync(SoftwareReleaseInstallOptions options, CancellationToken ct = default);
}

public sealed class InMemorySoftwareUpdatePolicyRepository : ISoftwareUpdatePolicyRepository
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, SoftwareUpdatePolicySetting> _policies = new();
    private readonly Dictionary<(Guid ReleaseId, Guid DeviceId), string> _actions = new();
    private readonly Dictionary<Guid, SoftwareReleaseInstallOptions> _installOptions = new();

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

    public Task ClearActionsAsync(Guid releaseId, CancellationToken ct = default)
    {
        lock (_sync)
        {
            foreach (var key in _actions.Keys.Where(k => k.Item1 == releaseId).ToList())
            {
                _actions.Remove(key);
            }

            return Task.CompletedTask;
        }
    }

    public Task SetActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        lock (_sync)
        {
            _actions[(releaseId, deviceId)] = action;
            return Task.CompletedTask;
        }
    }

    public Task<SoftwareReleaseInstallOptions?> GetInstallOptionsAsync(Guid releaseId, CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult(_installOptions.TryGetValue(releaseId, out var options) ? options : null);
        }
    }

    public Task UpsertInstallOptionsAsync(SoftwareReleaseInstallOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_sync)
        {
            _installOptions[options.ReleaseId] = options;
            return Task.CompletedTask;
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

    public async Task ClearActionsAsync(Guid releaseId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM software_update_actions WHERE release_id = @release_id;";
        cmd.Parameters.AddWithValue("release_id", releaseId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetActionAsync(Guid releaseId, Guid deviceId, string action, DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO software_update_actions (release_id, device_id, action, created_at_utc)
            VALUES (@release_id, @device_id, @action, @created_at_utc)
            ON CONFLICT (release_id, device_id) DO UPDATE SET
                action = EXCLUDED.action,
                created_at_utc = EXCLUDED.created_at_utc;
            """;
        cmd.Parameters.AddWithValue("release_id", releaseId);
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("action", action);
        cmd.Parameters.AddWithValue("created_at_utc", nowUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<SoftwareReleaseInstallOptions?> GetInstallOptionsAsync(Guid releaseId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT release_id, installer_family, silent_args, additional_package_ids, protected_processes, updated_at_utc,
                   portable_install_dir, portable_launch_exe, portable_shortcut_name
            FROM software_release_install_options WHERE release_id = @release_id;
            """;
        cmd.Parameters.AddWithValue("release_id", releaseId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new SoftwareReleaseInstallOptions(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetFieldValue<Guid[]>(3),
            reader.GetFieldValue<string[]>(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) || reader.IsDBNull(7) || reader.IsDBNull(8)
                ? null
                : new PortableInstallSpec(reader.GetString(6), reader.GetString(7), reader.GetString(8)));
    }

    public async Task UpsertInstallOptionsAsync(SoftwareReleaseInstallOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO software_release_install_options
                (release_id, installer_family, silent_args, additional_package_ids, protected_processes, updated_at_utc,
                 portable_install_dir, portable_launch_exe, portable_shortcut_name)
            VALUES (@release_id, @installer_family, @silent_args, @additional_package_ids, @protected_processes, @updated_at_utc,
                    @portable_install_dir, @portable_launch_exe, @portable_shortcut_name)
            ON CONFLICT (release_id) DO UPDATE SET
                installer_family = EXCLUDED.installer_family,
                silent_args = EXCLUDED.silent_args,
                additional_package_ids = EXCLUDED.additional_package_ids,
                protected_processes = EXCLUDED.protected_processes,
                updated_at_utc = EXCLUDED.updated_at_utc,
                portable_install_dir = EXCLUDED.portable_install_dir,
                portable_launch_exe = EXCLUDED.portable_launch_exe,
                portable_shortcut_name = EXCLUDED.portable_shortcut_name;
            """;
        cmd.Parameters.AddWithValue("release_id", options.ReleaseId);
        cmd.Parameters.AddWithValue("installer_family", options.InstallerFamily);
        cmd.Parameters.AddWithValue("silent_args", options.SilentArgs);
        cmd.Parameters.AddWithValue("additional_package_ids", options.AdditionalPackageIds.ToArray());
        cmd.Parameters.AddWithValue("protected_processes", options.ProtectedProcesses.ToArray());
        cmd.Parameters.AddWithValue("updated_at_utc", options.UpdatedAtUtc);
        cmd.Parameters.AddWithValue("portable_install_dir", (object?)options.Portable?.InstallDir ?? DBNull.Value);
        cmd.Parameters.AddWithValue("portable_launch_exe", (object?)options.Portable?.LaunchExe ?? DBNull.Value);
        cmd.Parameters.AddWithValue("portable_shortcut_name", (object?)options.Portable?.ShortcutName ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static SoftwareUpdatePolicySetting Read(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            SoftwareUpdatePolicies.TryParse(reader.GetString(1), out var policy) ? policy : SoftwareUpdatePolicies.Default,
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3));
}
