using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite.Integration.Tests;

/// <summary>
/// File-backed half of <c>SqliteStoreDatabaseTests</c>: directory creation on first use, and the
/// initialization race, which needs a versioned file store for its migration checkpoint.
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

    [Fact]
    public async Task InitializeAsync_ConcurrentFirstCalls_RunTheSchemaOnce()
    {
        // Migrations only run when upgrading a versioned file store, so stamp v1 and upgrade to v2.
        // The upgraded schema is deliberately non-idempotent: a waiter rerunning it would throw.
        var dbPath = Path.Combine(_root, "race.db");
        const string Schema = "CREATE TABLE IF NOT EXISTS item (id INTEGER PRIMARY KEY);";
        await new SqliteStoreDatabase(dbPath, Schema, 1, []).InitializeAsync();

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var runs = 0;
        var gate = new SqliteSchemaMigration(2, "gate", _ =>
        {
            Interlocked.Increment(ref runs);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });
        var database = new SqliteStoreDatabase(dbPath, Schema + "CREATE TABLE once (id INTEGER);", 2, [gate]);

        try
        {
            // Hold the first initializer inside the lock, then queue the rest behind it.
            var first = Task.Run(() => database.InitializeAsync());
            entered.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the migration checkpoint must run for this test to race");
            var waiters = Enumerable.Range(0, 7).Select(_ => database.InitializeAsync()).ToArray();
            waiters.ShouldAllBe(task => !task.IsCompleted);

            release.Set();
            await Task.WhenAll(waiters.Append(first));
            runs.ShouldBe(1);
        }
        finally
        {
            release.Set();
        }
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
