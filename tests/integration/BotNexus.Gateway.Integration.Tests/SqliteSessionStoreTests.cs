using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// File-backed SqliteSessionStore cases split from the unit-project class: lazy creation of the
/// physical database file and WAL journaling are only observable on a real file.
/// </summary>
public sealed class SqliteSessionStoreTests
{
    [Fact]
    public async Task FirstUse_AutoCreatesTables()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();

        File.Exists(fixture.DatabasePath).ShouldBeFalse();

        var session = await store.GetOrCreateAsync(SessionId.From("s1"), AgentId.From("agent-a"));
        await store.SaveAsync(session);

        File.Exists(fixture.DatabasePath).ShouldBeTrue();

        await using var connection = new SqliteConnection(fixture.ConnectionString);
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

    /// <summary>Proves WAL mode is enabled — allows concurrent reads while writing.</summary>
    [Fact]
    public async Task Database_EnablesWalMode()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        // Trigger DB init
        var session = await store.GetOrCreateAsync(SessionId.From("s1"), AgentId.From("agent-a"));
        await store.SaveAsync(session);

        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        var mode = (string?)await cmd.ExecuteScalarAsync();
        mode.ShouldBe("wal", StringCompareShould.IgnoreCase);
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string _directoryPath = Path.Combine(
            Path.GetTempPath(), "botnexus-integration-sessions", Guid.NewGuid().ToString("N"));

        public StoreFixture()
        {
            Directory.CreateDirectory(_directoryPath);
            DatabasePath = Path.Combine(_directoryPath, "sessions.db");
            ConnectionString = $"Data Source={DatabasePath};Pooling=False";
        }

        public string DatabasePath { get; }
        public string ConnectionString { get; }

        public SqliteSessionStore CreateStore()
            => new(ConnectionString, NullLogger<SqliteSessionStore>.Instance, new InMemoryConversationStore());

        public void Dispose()
        {
            SqlitePoolCleanup.ClearPoolForConnectionString(ConnectionString);
            if (Directory.Exists(_directoryPath))
                Directory.Delete(_directoryPath, recursive: true);
        }
    }
}
