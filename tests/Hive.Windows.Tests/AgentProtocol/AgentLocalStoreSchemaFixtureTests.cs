using System.Text;
using Hive.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Freezes live <see cref="AgentLocalStore"/> SQLite schema and ISO timestamp format (R0 / V43).
/// </summary>
public sealed class AgentLocalStoreSchemaFixtureTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    private sealed record TimestampFormatFixture(
        string ColumnName,
        string InputDateTimeOffset,
        string StoredSqliteText,
        string FormatNote);

    public AgentLocalStoreSchemaFixtureTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "CordonHiveAgentProtocolTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "agent.db");
    }

    [Fact]
    public async Task AgentLocalStore_SchemaAndTimestampFormatMatch()
    {
        await using (var store = AgentLocalStore.FromFilePath(_dbPath))
        {
            await store.InitializeAsync();

            var fixedCreatedUtc = new DateTimeOffset(2026, 1, 1, 2, 3, 4, 500, TimeSpan.FromHours(2));
            await store.EnqueueOutboundAsync(
                itemType: "telemetry_batch",
                payloadJson: "{\"ping\":true}",
                isCritical: false,
                coalesceKey: null,
                createdAtUtc: fixedCreatedUtc);
        }

        string journalMode;
        var objects = new List<(string Type, string Name, string Sql)>();
        string storedCreatedAtUtc;

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        await using (var conn = new SqliteConnection(connStr))
        {
            await conn.OpenAsync();

            await using (var pragmaCmd = conn.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA journal_mode;";
                journalMode = Convert.ToString(await pragmaCmd.ExecuteScalarAsync()) ?? string.Empty;
            }

            await using (var schemaCmd = conn.CreateCommand())
            {
                schemaCmd.CommandText = """
                    SELECT type, name, sql
                    FROM sqlite_master
                    WHERE name NOT LIKE 'sqlite_%'
                    ORDER BY type, name;
                    """;
                await using var reader = await schemaCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    objects.Add((
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? string.Empty : reader.GetString(2)));
                }
            }

            await using (var tsCmd = conn.CreateCommand())
            {
                tsCmd.CommandText = "SELECT created_at_utc FROM outbound_queue LIMIT 1;";
                storedCreatedAtUtc = Convert.ToString(await tsCmd.ExecuteScalarAsync()) ?? string.Empty;
            }
        }

        Assert.Equal("wal", journalMode.ToLowerInvariant());

        var sb = new StringBuilder();
        sb.AppendLine($"-- PRAGMA journal_mode = {journalMode.ToLowerInvariant()}");
        sb.AppendLine("-- Queried from live AgentLocalStore initialization via sqlite_master");
        foreach (var (type, name, sql) in objects)
        {
            sb.AppendLine();
            sb.AppendLine($"-- {type}: {name}");
            sb.Append(sql.TrimEnd(';').Replace("\r\n", "\n", StringComparison.Ordinal));
            sb.AppendLine(";");
        }

        ProtocolFixture.AssertMatches("store/agent-db.schema.sql", sb.ToString());

        var tsFixture = new TimestampFormatFixture(
            ColumnName: "outbound_queue.created_at_utc",
            InputDateTimeOffset: "2026-01-01T02:03:04.5000000+02:00",
            StoredSqliteText: storedCreatedAtUtc,
            FormatNote: "value.ToUniversalTime().ToString(\"O\", CultureInfo.InvariantCulture)");

        ProtocolFixture.AssertMatches("store/timestamp-format.json", ProtocolFixture.SerializePretty(tsFixture));
        Assert.Equal("2026-01-01T00:03:04.5000000+00:00", storedCreatedAtUtc);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp sqlite files.
            }
        }
    }
}
