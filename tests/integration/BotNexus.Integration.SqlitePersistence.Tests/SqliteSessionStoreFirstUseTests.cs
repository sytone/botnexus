using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Integration.SqlitePersistence.Tests;

public sealed class SqliteSessionStoreFirstUseTests
{
    [Fact]
    public async Task FirstUse_AutoCreatesTables()
    {
        var directory = Directory.CreateTempSubdirectory("botnexus-session-first-use-");
        var databasePath = Path.Combine(directory.FullName, "sessions.db");
        var connectionString = $"Data Source={databasePath};Pooling=False";
        try
        {
            var store = new SqliteSessionStore(
                connectionString,
                NullLogger<SqliteSessionStore>.Instance,
                new InMemoryConversationStore());

            File.Exists(databasePath).ShouldBeFalse();
            var session = await store.GetOrCreateAsync(SessionId.From("s1"), AgentId.From("agent-a"));
            await store.SaveAsync(session);
            File.Exists(databasePath).ShouldBeTrue();

            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT name
                FROM sqlite_master
                WHERE type = 'table' AND name IN ('sessions', 'session_history')
                ORDER BY name
                """;

            var tables = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
            tables.ShouldBe(new[] { "session_history", "sessions" }, ignoreOrder: false);

            await using var columnCommand = connection.CreateCommand();
            columnCommand.CommandText = "PRAGMA table_info(session_history)";
            var columns = new List<string>();
            await using var columnReader = await columnCommand.ExecuteReaderAsync();
            while (await columnReader.ReadAsync())
                columns.Add(columnReader.GetString(1));

            columns.ShouldContain("is_compaction_summary");
            columns.ShouldContain("is_history");
        }
        finally
        {
            SqlitePoolCleanup.ClearPoolForConnectionString(connectionString);
            directory.Delete(recursive: true);
        }
    }
}
