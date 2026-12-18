using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite.Tests;

public sealed class SqliteSchemaMigratorMemoryTests
{
    [Fact]
    public void Named_shared_memory_store_is_not_versioned()
    {
        using var database = new SqliteMemoryDatabase(nameof(SqliteSchemaMigratorMemoryTests));
        using var connection = new SqliteConnection(database.ConnectionString);
        connection.Open();

        SqliteSchemaMigrator.Apply(
            connection,
            codeVersion: 3,
            migrations: [new SqliteSchemaMigration(3, "must-not-run", _ => throw new InvalidOperationException())]);

        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '{SqliteStoreIdentity.TableName}';";
        Assert.Null(command.ExecuteScalar());
    }
}
