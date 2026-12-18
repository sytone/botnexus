using System.Diagnostics;
using BotNexus.Persistence.Sqlite;
using Microsoft.Data.Sqlite;

namespace BotNexus.Integration.SqlitePersistence.Tests;

public sealed class SqliteConnectionFactoryFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("botnexus-connfactory-file-").FullName;

    private string DatabasePath => Path.Combine(_directory, "factory.db");

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolsUnder(_directory);
        Directory.Delete(_directory, recursive: true);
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
                if (activity.OperationName == "sqlite.foreign_key_validation")
                    Interlocked.Increment(ref validationCount);
            },
        };
        ActivitySource.AddActivityListener(listener);

        await using (var first = SqliteConnectionFactory.Create($"Data Source={DatabasePath}"))
        {
            await first.OpenAsync();
            await first.CloseAsync();
            await first.OpenAsync();
        }

        await using (var second = SqliteConnectionFactory.Create($"Data Source={DatabasePath}"))
        {
            await second.OpenAsync();
            await using var schemaChange = second.CreateCommand();
            schemaChange.CommandText = "CREATE TABLE schema_generation_two (id INTEGER PRIMARY KEY);";
            await schemaChange.ExecuteNonQueryAsync();
        }

        await using (var third = SqliteConnectionFactory.Create($"Data Source={DatabasePath}"))
        {
            await third.OpenAsync();
            await third.CloseAsync();
            await third.OpenAsync();
        }

        validationCount.ShouldBe(2);
        File.ReadAllText(DatabasePath + ".botnexus-fk-validation").ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Create_does_not_mutate_a_read_only_store_after_validation()
    {
        await using (var seed = SqliteConnectionFactory.Create($"Data Source={DatabasePath}"))
        {
            await seed.OpenAsync();
            await using var schema = seed.CreateCommand();
            schema.CommandText = "CREATE TABLE item (id INTEGER PRIMARY KEY);";
            await schema.ExecuteNonQueryAsync();
        }

        var lastWriteUtc = File.GetLastWriteTimeUtc(DatabasePath);
        await using var readOnly = SqliteConnectionFactory.Create($"Data Source={DatabasePath};Mode=ReadOnly");
        await readOnly.OpenAsync();

        File.GetLastWriteTimeUtc(DatabasePath).ShouldBe(lastWriteUtc);
    }
}
