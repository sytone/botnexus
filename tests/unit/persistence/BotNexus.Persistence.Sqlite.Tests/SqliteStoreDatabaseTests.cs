using Shouldly;

namespace BotNexus.Persistence.Sqlite.Tests;

/// <summary>
/// The shared lifecycle every simple SQLite store delegates to (#5263): lazy schema creation
/// and serialised writes. Schema versioning is skipped for in-memory databases, so the
/// initialization race uses a file-backed store.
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
    public async Task WriteAsync_SecondWriter_WaitsForTheFirst()
    {
        var database = NewDatabase();
        await database.InitializeAsync(CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = false;

        var first = database.WriteAsync((_, _) => release.Task, CancellationToken.None);
        // Without the write lock the second callback would run synchronously inside this call.
        var second = database.WriteAsync((_, _) => { secondEntered = true; return Task.CompletedTask; }, CancellationToken.None);

        secondEntered.ShouldBeFalse();
        release.SetResult();
        await Task.WhenAll(first, second);
        secondEntered.ShouldBeTrue();
    }

    [Fact]
    public async Task InitializeAsync_ConcurrentFirstCalls_RunTheSchemaOnce()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var runs = 0;
        var migration = new SqliteSchemaMigration(2, "gate", _ =>
        {
            Interlocked.Increment(ref runs);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });
        // Migrations only run when upgrading a versioned file store, so stamp v1 and upgrade to v2.
        var directory = Directory.CreateTempSubdirectory("bn-sqlite-race-");
        var path = Path.Combine(directory.FullName, "race.db");
        try
        {
            await new SqliteStoreDatabase(path, Schema, schemaVersion: 1, migrations: []).InitializeAsync(CancellationToken.None);
            var database = new SqliteStoreDatabase(path, Schema, schemaVersion: 2, migrations: [migration]);

            // Hold the first initializer inside the lock, then queue the rest behind it.
            var first = Task.Run(() => database.InitializeAsync(CancellationToken.None));
            entered.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the migration checkpoint must run for this test to race");
            var waiters = Enumerable.Range(0, 7).Select(_ => database.InitializeAsync(CancellationToken.None)).ToArray();
            waiters.ShouldAllBe(task => !task.IsCompleted);

            release.Set();
            await Task.WhenAll(waiters.Append(first));
            runs.ShouldBe(1);
        }
        finally
        {
            release.Set();
            await using (var connection = await new SqliteStoreDatabase(path, Schema, schemaVersion: 2, migrations: []).OpenAsync(CancellationToken.None))
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
            }

            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InitializeAsync_AfterAFailure_RetriesOnTheNextCall()
    {
        using var keeper = _db.Open();
        Execute(keeper, "CREATE TABLE item (id INTEGER);");
        var database = new SqliteStoreDatabase(_db.DataSource, "CREATE TABLE item (id INTEGER);", schemaVersion: 1, migrations: []);

        await Should.ThrowAsync<Microsoft.Data.Sqlite.SqliteException>(() => database.InitializeAsync(CancellationToken.None));
        Execute(keeper, "DROP TABLE item;");

        await database.InitializeAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(":memory:")]
    [InlineData("file::memory:")]
    public void Constructor_PrivateInMemorySource_IsRejected(string dbPath)
        => Should.Throw<ArgumentException>(() => new SqliteStoreDatabase(dbPath, Schema, schemaVersion: 1, migrations: []));

    private static void Execute(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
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
