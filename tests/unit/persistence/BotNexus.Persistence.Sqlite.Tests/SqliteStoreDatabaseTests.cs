using Shouldly;

namespace BotNexus.Persistence.Sqlite.Tests;

/// <summary>
/// The shared lifecycle every simple SQLite store delegates to (#5263): lazy schema creation
/// and serialised writes. Schema versioning is skipped for in-memory databases and is covered by
/// each store's file-backed schema-version tests.
/// </summary>
public sealed class SqliteStoreDatabaseTests : IDisposable
{
    private const string Schema = "CREATE TABLE IF NOT EXISTS item (id INTEGER PRIMARY KEY, name TEXT NOT NULL);";

    private readonly InMemorySqliteDatabase _db = new();

    private SqliteStoreDatabase NewDatabase()
        => new(_db.DataSource, Schema, schemaVersion: 1, migrations: []);

    [Fact]
    public async Task OpenAsync_FirstUse_CreatesSchema()
    {
        await using var connection = await NewDatabase().OpenAsync(CancellationToken.None);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM item";
        Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task WriteAsync_ConcurrentWriters_AreSerialised()
    {
        var database = NewDatabase();
        var active = 0;
        var maxActive = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => database.WriteAsync(async (connection, ct) =>
        {
            maxActive = Math.Max(maxActive, Interlocked.Increment(ref active));
            await Task.Yield();
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO item (name) VALUES ($name)";
            insert.Parameters.AddWithValue("$name", $"n{i}");
            await insert.ExecuteNonQueryAsync(ct);
            Interlocked.Decrement(ref active);
        }, CancellationToken.None)));

        maxActive.ShouldBe(1);
        using var inspect = _db.Open();
        using var count = inspect.CreateCommand();
        count.CommandText = "SELECT count(*) FROM item";
        Convert.ToInt64(count.ExecuteScalar()).ShouldBe(8);
    }

    [Fact]
    public async Task WriteAsync_ReturnsTheWorkResult()
    {
        var result = await NewDatabase().WriteAsync(
            (connection, _) => Task.FromResult(connection.State),
            CancellationToken.None);

        result.ShouldBe(System.Data.ConnectionState.Open);
    }

    public void Dispose() => _db.Dispose();
}
