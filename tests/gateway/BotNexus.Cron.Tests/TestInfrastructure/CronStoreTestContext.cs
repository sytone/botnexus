using BotNexus.Domain.Primitives;
using BotNexus.Testing;
using Microsoft.Data.Sqlite;
using System.IO.Abstractions;

namespace BotNexus.Cron.Tests.TestInfrastructure;

internal sealed class CronStoreTestContext : IAsyncDisposable
{
    private readonly SqliteMemoryDatabase _database;

    private CronStoreTestContext(SqliteMemoryDatabase database, SqliteCronStore store)
    {
        _database = database;
        DbPath = database.DataSource;
        ConnectionString = database.ConnectionString;
        Store = store;
    }

    public string DbPath { get; }
    public string ConnectionString { get; }
    public SqliteCronStore Store { get; }

    public static async Task<CronStoreTestContext> CreateAsync()
    {
        var database = new SqliteMemoryDatabase(nameof(CronStoreTestContext));
        var store = new SqliteCronStore(new SqliteConnectionStringBuilder(database.ConnectionString), new FileSystem());
        await store.InitializeAsync();
        return new CronStoreTestContext(database, store);
    }

    /// <summary>
    /// Creates a context whose store uses the requested retention window for deterministic rollup tests.
    /// </summary>
    public static async Task<CronStoreTestContext> CreateAsync(int retentionDays)
    {
        var database = new SqliteMemoryDatabase(nameof(CronStoreTestContext));
        var store = new SqliteCronStore(
            new SqliteConnectionStringBuilder(database.ConnectionString),
            new FileSystem(),
            retentionDaysAccessor: () => retentionDays);
        await store.InitializeAsync();
        return new CronStoreTestContext(database, store);
    }

    public SqliteCronStore CreateStore(
        Func<int>? retentionDaysAccessor = null,
        TimeProvider? timeProvider = null)
        => new(new SqliteConnectionStringBuilder(ConnectionString), retentionDaysAccessor: retentionDaysAccessor, timeProvider: timeProvider);

    public static CronJob CreateJob(
        string id,
        string agentId = "agent-a",
        string actionType = "agent-prompt",
        bool enabled = true)
    {
        return new CronJob
        {
            Id = JobId.From(id),
            Name = $"Job {id}",
            Schedule = "*/1 * * * *",
            ActionType = actionType,
            AgentId = AgentId.From(agentId),
            Message = "Run scheduled task",
            Enabled = enabled,
            CreatedBy = "test-agent",
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = new Dictionary<string, object?> { ["source"] = "tests" }
        };
    }

    public ValueTask DisposeAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }
}
