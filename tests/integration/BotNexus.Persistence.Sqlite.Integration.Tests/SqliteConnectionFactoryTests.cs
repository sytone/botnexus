using System.Diagnostics;

namespace BotNexus.Persistence.Sqlite.Integration.Tests;

/// <summary>
/// Connection-factory behaviour that is only observable on a database file: the foreign-key
/// validation receipt written beside it and the file's write time under a read-only open.
/// </summary>
public sealed class SqliteConnectionFactoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("botnexus-connfactory-").FullName;

    private string DbPath => Path.Combine(_dir, "factory.db");

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolsUnder(_dir);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; a lingering handle on Windows must not fail the test.
        }
    }

    [Fact]
    public async Task Create_validates_foreign_keys_once_per_schema_generation()
    {
        var validationCount = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "BotNexus.Persistence.Sqlite",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                // The listener is process-wide and the assembly runs in parallel; count only this database.
                if (activity.OperationName == "sqlite.foreign_key_validation"
                    && activity.GetTagItem("db.namespace") is string dataSource
                    && string.Equals(Path.GetFullPath(dataSource), Path.GetFullPath(DbPath), StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref validationCount);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await using (var first = SqliteConnectionFactory.Create($"Data Source={DbPath}"))
        {
            await first.OpenAsync();
            await first.CloseAsync();
            await first.OpenAsync();
        }

        await using (var second = SqliteConnectionFactory.Create($"Data Source={DbPath}"))
        {
            await second.OpenAsync();
            await using var schemaChange = second.CreateCommand();
            schemaChange.CommandText = "CREATE TABLE schema_generation_two (id INTEGER PRIMARY KEY);";
            await schemaChange.ExecuteNonQueryAsync();
        }

        await using (var third = SqliteConnectionFactory.Create($"Data Source={DbPath}"))
        {
            await third.OpenAsync();
            await third.CloseAsync();
            await third.OpenAsync();
        }

        validationCount.ShouldBe(2);
        File.ReadAllText(DbPath + ".botnexus-fk-validation").ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Create_does_not_mutate_a_read_only_store_after_validation()
    {
        await using (var seed = SqliteConnectionFactory.Create($"Data Source={DbPath}"))
        {
            await seed.OpenAsync();
            await using var schema = seed.CreateCommand();
            schema.CommandText = "CREATE TABLE item (id INTEGER PRIMARY KEY);";
            await schema.ExecuteNonQueryAsync();
        }

        var lastWriteUtc = File.GetLastWriteTimeUtc(DbPath);
        await using var readOnly = SqliteConnectionFactory.Create($"Data Source={DbPath};Mode=ReadOnly");
        await readOnly.OpenAsync();

        File.GetLastWriteTimeUtc(DbPath).ShouldBe(lastWriteUtc);
    }
}
