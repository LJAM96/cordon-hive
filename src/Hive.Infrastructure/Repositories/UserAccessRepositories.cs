using Npgsql;

namespace Hive.Infrastructure.Repositories;

/// <summary>Hive access an administrator chose for one Windows account (wins over the AD group mapping).</summary>
public enum UserAccessLevel
{
    User,
    Administrator
}

public sealed record UserAccessOverride(
    string UserSid,
    UserAccessLevel Level,
    string? AccountName,
    string? DisplayName,
    string UpdatedBySid,
    DateTimeOffset UpdatedAtUtc);

public interface IUserAccessRepository
{
    Task<UserAccessOverride?> GetAsync(string userSid, CancellationToken ct = default);

    Task<IReadOnlyList<UserAccessOverride>> ListAsync(CancellationToken ct = default);

    Task UpsertAsync(UserAccessOverride value, CancellationToken ct = default);

    /// <summary>Back to the AD group mapping.</summary>
    Task RemoveAsync(string userSid, CancellationToken ct = default);
}

public sealed class InMemoryUserAccessRepository : IUserAccessRepository
{
    private readonly object _sync = new();
    private readonly Dictionary<string, UserAccessOverride> _items = new(StringComparer.OrdinalIgnoreCase);

    public Task<UserAccessOverride?> GetAsync(string userSid, CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult(_items.GetValueOrDefault(userSid));
        }
    }

    public Task<IReadOnlyList<UserAccessOverride>> ListAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<UserAccessOverride>>(_items.Values.ToArray());
        }
    }

    public Task UpsertAsync(UserAccessOverride value, CancellationToken ct = default)
    {
        lock (_sync)
        {
            var existing = _items.GetValueOrDefault(value.UserSid);
            _items[value.UserSid] = value with
            {
                AccountName = value.AccountName ?? existing?.AccountName,
                DisplayName = value.DisplayName ?? existing?.DisplayName
            };
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string userSid, CancellationToken ct = default)
    {
        lock (_sync)
        {
            _items.Remove(userSid);
        }

        return Task.CompletedTask;
    }
}

public sealed class PostgresUserAccessRepository(NpgsqlDataSource dataSource) : IUserAccessRepository
{
    private const string Columns = "user_sid, access_level, account_name, display_name, updated_by_sid, updated_at_utc";

    public async Task<UserAccessOverride?> GetAsync(string userSid, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM user_access_overrides WHERE user_sid = @sid;";
        cmd.Parameters.AddWithValue("sid", userSid);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<UserAccessOverride>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM user_access_overrides;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var items = new List<UserAccessOverride>();
        while (await reader.ReadAsync(ct))
        {
            items.Add(Read(reader));
        }

        return items;
    }

    public async Task UpsertAsync(UserAccessOverride value, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO user_access_overrides (user_sid, access_level, account_name, display_name, updated_by_sid, updated_at_utc)
            VALUES (@sid, @level, @account, @display, @by, @at)
            ON CONFLICT (user_sid) DO UPDATE SET
                access_level = EXCLUDED.access_level,
                account_name = COALESCE(EXCLUDED.account_name, user_access_overrides.account_name),
                display_name = COALESCE(EXCLUDED.display_name, user_access_overrides.display_name),
                updated_by_sid = EXCLUDED.updated_by_sid,
                updated_at_utc = EXCLUDED.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("sid", value.UserSid);
        cmd.Parameters.AddWithValue("level", value.Level.ToString());
        cmd.Parameters.AddWithValue("account", (object?)value.AccountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("display", (object?)value.DisplayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("by", value.UpdatedBySid);
        cmd.Parameters.AddWithValue("at", value.UpdatedAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RemoveAsync(string userSid, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM user_access_overrides WHERE user_sid = @sid;";
        cmd.Parameters.AddWithValue("sid", userSid);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static UserAccessOverride Read(NpgsqlDataReader reader) =>
        new(
            reader.GetString(0),
            Enum.Parse<UserAccessLevel>(reader.GetString(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4),
            reader.GetFieldValue<DateTimeOffset>(5));
}
