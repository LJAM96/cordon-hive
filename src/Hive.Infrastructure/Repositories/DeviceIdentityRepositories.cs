using Npgsql;

namespace Hive.Infrastructure.Repositories;

public static class DeviceAssignmentModes
{
    /// <summary>The device is assigned to the user who signs in to it most often.</summary>
    public const string Automatic = "Automatic";

    /// <summary>An administrator chose the assigned user; sign-in history does not change it.</summary>
    public const string Manual = "Manual";

    public static bool TryNormalize(string? value, out string mode)
    {
        if (string.Equals(value?.Trim(), Automatic, StringComparison.OrdinalIgnoreCase))
        {
            mode = Automatic;
            return true;
        }

        if (string.Equals(value?.Trim(), Manual, StringComparison.OrdinalIgnoreCase))
        {
            mode = Manual;
            return true;
        }

        mode = string.Empty;
        return false;
    }
}

/// <summary>Admin-controlled presentation and assignment settings for a device. Absent rows mean defaults.</summary>
public sealed record DeviceProfile(
    Guid DeviceId,
    string? Alias,
    string AssignmentMode,
    string? UpdatedBySid,
    DateTimeOffset UpdatedAtUtc)
{
    public static DeviceProfile Default(Guid deviceId) =>
        new(deviceId, null, DeviceAssignmentModes.Automatic, null, DateTimeOffset.MinValue);
}

/// <summary>Windows account details for a SID, as last reported by an agent (from the user's own token).</summary>
public sealed record DirectoryUser(
    string UserSid,
    string? AccountName,
    string? DisplayName,
    DateTimeOffset UpdatedAtUtc);

public sealed record ObservedSignIn(string UserSid, DateTimeOffset LogonAtUtc);

public sealed record SignInCount(string UserSid, int SignIns, DateTimeOffset LastLogonAtUtc);

public interface IDeviceIdentityRepository
{
    Task<DeviceProfile?> GetProfileAsync(Guid deviceId, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, DeviceProfile>> ListProfilesAsync(CancellationToken ct = default);

    Task<DeviceProfile> UpsertProfileAsync(DeviceProfile profile, CancellationToken ct = default);

    Task UpsertDirectoryUsersAsync(IReadOnlyCollection<DirectoryUser> users, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, DirectoryUser>> ListDirectoryUsersAsync(CancellationToken ct = default);

    Task RecordSignInsAsync(
        Guid deviceId,
        IReadOnlyCollection<ObservedSignIn> signIns,
        DateTimeOffset observedAtUtc,
        CancellationToken ct = default);

    /// <summary>Distinct logon sessions per user on the device since <paramref name="sinceUtc"/>, most first.</summary>
    Task<IReadOnlyList<SignInCount>> CountSignInsAsync(Guid deviceId, DateTimeOffset sinceUtc, CancellationToken ct = default);
}

public sealed class InMemoryDeviceIdentityRepository : IDeviceIdentityRepository
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, DeviceProfile> _profiles = new();
    private readonly Dictionary<string, DirectoryUser> _directory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Guid DeviceId, string UserSid, DateTimeOffset LogonAtUtc), DateTimeOffset> _signIns = new();

    public Task<DeviceProfile?> GetProfileAsync(Guid deviceId, CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult(_profiles.TryGetValue(deviceId, out var profile) ? profile : null);
        }
    }

    public Task<IReadOnlyDictionary<Guid, DeviceProfile>> ListProfilesAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, DeviceProfile>>(new Dictionary<Guid, DeviceProfile>(_profiles));
        }
    }

    public Task<DeviceProfile> UpsertProfileAsync(DeviceProfile profile, CancellationToken ct = default)
    {
        lock (_sync)
        {
            _profiles[profile.DeviceId] = profile;
        }

        return Task.FromResult(profile);
    }

    public Task UpsertDirectoryUsersAsync(IReadOnlyCollection<DirectoryUser> users, CancellationToken ct = default)
    {
        lock (_sync)
        {
            foreach (var user in users)
            {
                _directory.TryGetValue(user.UserSid, out var existing);
                _directory[user.UserSid] = user with
                {
                    AccountName = user.AccountName ?? existing?.AccountName,
                    DisplayName = user.DisplayName ?? existing?.DisplayName
                };
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, DirectoryUser>> ListDirectoryUsersAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyDictionary<string, DirectoryUser>>(
                new Dictionary<string, DirectoryUser>(_directory, StringComparer.OrdinalIgnoreCase));
        }
    }

    public Task RecordSignInsAsync(
        Guid deviceId,
        IReadOnlyCollection<ObservedSignIn> signIns,
        DateTimeOffset observedAtUtc,
        CancellationToken ct = default)
    {
        lock (_sync)
        {
            foreach (var signIn in signIns)
            {
                _signIns[(deviceId, signIn.UserSid.ToUpperInvariant(), signIn.LogonAtUtc)] = observedAtUtc;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SignInCount>> CountSignInsAsync(Guid deviceId, DateTimeOffset sinceUtc, CancellationToken ct = default)
    {
        lock (_sync)
        {
            IReadOnlyList<SignInCount> counts = _signIns.Keys
                .Where(k => k.DeviceId == deviceId && k.LogonAtUtc >= sinceUtc)
                .GroupBy(k => k.UserSid, StringComparer.OrdinalIgnoreCase)
                .Select(g => new SignInCount(g.Key, g.Count(), g.Max(k => k.LogonAtUtc)))
                .OrderByDescending(c => c.SignIns)
                .ThenByDescending(c => c.LastLogonAtUtc)
                .ToList();
            return Task.FromResult(counts);
        }
    }
}

public sealed class PostgresDeviceIdentityRepository : IDeviceIdentityRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresDeviceIdentityRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<DeviceProfile?> GetProfileAsync(Guid deviceId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT device_id, alias, assignment_mode, updated_by_sid, updated_at_utc
            FROM device_profiles WHERE device_id = @device_id;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProfile(reader) : null;
    }

    public async Task<IReadOnlyDictionary<Guid, DeviceProfile>> ListProfilesAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT device_id, alias, assignment_mode, updated_by_sid, updated_at_utc FROM device_profiles;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var profiles = new Dictionary<Guid, DeviceProfile>();
        while (await reader.ReadAsync(ct))
        {
            var profile = ReadProfile(reader);
            profiles[profile.DeviceId] = profile;
        }

        return profiles;
    }

    public async Task<DeviceProfile> UpsertProfileAsync(DeviceProfile profile, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO device_profiles (device_id, alias, assignment_mode, updated_by_sid, updated_at_utc)
            VALUES (@device_id, @alias, @assignment_mode, @updated_by_sid, @updated_at_utc)
            ON CONFLICT (device_id) DO UPDATE SET
                alias = EXCLUDED.alias,
                assignment_mode = EXCLUDED.assignment_mode,
                updated_by_sid = EXCLUDED.updated_by_sid,
                updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("device_id", profile.DeviceId);
        cmd.Parameters.AddWithValue("alias", (object?)profile.Alias ?? DBNull.Value);
        cmd.Parameters.AddWithValue("assignment_mode", profile.AssignmentMode);
        cmd.Parameters.AddWithValue("updated_by_sid", (object?)profile.UpdatedBySid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated_at_utc", profile.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
        return profile;
    }

    public async Task UpsertDirectoryUsersAsync(IReadOnlyCollection<DirectoryUser> users, CancellationToken ct = default)
    {
        if (users.Count == 0)
        {
            return;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        foreach (var user in users)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO directory_users (user_sid, account_name, display_name, updated_at_utc)
                VALUES (@user_sid, @account_name, @display_name, @updated_at_utc)
                ON CONFLICT (user_sid) DO UPDATE SET
                    account_name = COALESCE(EXCLUDED.account_name, directory_users.account_name),
                    display_name = COALESCE(EXCLUDED.display_name, directory_users.display_name),
                    updated_at_utc = EXCLUDED.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("user_sid", user.UserSid.ToUpperInvariant());
            cmd.Parameters.AddWithValue("account_name", (object?)user.AccountName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("display_name", (object?)user.DisplayName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("updated_at_utc", user.UpdatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<IReadOnlyDictionary<string, DirectoryUser>> ListDirectoryUsersAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT user_sid, account_name, display_name, updated_at_utc FROM directory_users;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var users = new Dictionary<string, DirectoryUser>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(ct))
        {
            var user = new DirectoryUser(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3));
            users[user.UserSid] = user;
        }

        return users;
    }

    public async Task RecordSignInsAsync(
        Guid deviceId,
        IReadOnlyCollection<ObservedSignIn> signIns,
        DateTimeOffset observedAtUtc,
        CancellationToken ct = default)
    {
        if (signIns.Count == 0)
        {
            return;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        foreach (var signIn in signIns)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO device_sign_ins (device_id, user_sid, logon_at_utc, last_observed_at_utc)
                VALUES (@device_id, @user_sid, @logon_at_utc, @observed_at_utc)
                ON CONFLICT (device_id, user_sid, logon_at_utc) DO UPDATE SET
                    last_observed_at_utc = EXCLUDED.last_observed_at_utc;
                """;
            cmd.Parameters.AddWithValue("device_id", deviceId);
            cmd.Parameters.AddWithValue("user_sid", signIn.UserSid.ToUpperInvariant());
            cmd.Parameters.AddWithValue("logon_at_utc", signIn.LogonAtUtc);
            cmd.Parameters.AddWithValue("observed_at_utc", observedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<IReadOnlyList<SignInCount>> CountSignInsAsync(Guid deviceId, DateTimeOffset sinceUtc, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT user_sid, COUNT(*)::int AS sign_ins, MAX(logon_at_utc) AS last_logon
            FROM device_sign_ins
            WHERE device_id = @device_id AND logon_at_utc >= @since
            GROUP BY user_sid
            ORDER BY sign_ins DESC, last_logon DESC;
            """;
        cmd.Parameters.AddWithValue("device_id", deviceId);
        cmd.Parameters.AddWithValue("since", sinceUtc);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var counts = new List<SignInCount>();
        while (await reader.ReadAsync(ct))
        {
            counts.Add(new SignInCount(reader.GetString(0), reader.GetInt32(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return counts;
    }

    private static DeviceProfile ReadProfile(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4));
}
