using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite.Integration.Tests;

/// <summary>
/// File-backed half of <c>SqliteStoreDatabaseTests</c>: every store composing
/// <see cref="SqliteStoreDatabase"/> relies on it creating a missing parent directory on first use.
/// </summary>
public sealed class SqliteStoreDatabaseFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "botnexus-store-db-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task InitializeAsync_MissingParentDirectory_CreatesItAndTheSchema()
    {
        var dbPath = Path.Combine(_root, "nested", "store.db");

        await new SqliteStoreDatabase(dbPath, "CREATE TABLE IF NOT EXISTS item (id INTEGER PRIMARY KEY);", 1, [])
            .InitializeAsync();

        await using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'item'";
        Convert.ToInt64(await command.ExecuteScalarAsync()).ShouldBe(1);
    }

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolsUnder(_root);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A held file handle on Windows must not fail an otherwise-passing test.
        }
    }
}
