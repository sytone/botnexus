using BotNexus.Domain.Primitives;
using System.IO.Abstractions;

namespace BotNexus.Cron.Tests.TestInfrastructure;

internal sealed class CronStoreTestContext : IAsyncDisposable
{
    private readonly InMemorySqliteDatabase _db;

    private CronStoreTestContext(InMemorySqliteDatabase db, SqliteCronStore store)
    {
        _db = db;
        Store = store;
    }

    public string DbPath => _db.DataSource;
    public SqliteCronStore Store { get; }

    public static async Task<CronStoreTestContext> CreateAsync()
    {
        var db = new InMemorySqliteDatabase();
        var store = new SqliteCronStore(db.DataSource, new FileSystem());
        await store.InitializeAsync();
        return new CronStoreTestContext(db, store);
    }

    /// <summary>
    /// Creates a context whose store clamps the #2641 cost-rollup window to
    /// <paramref name="retentionDays"/>, so the retention-reconciliation criterion (AC6) can be
    /// exercised without waiting on the real retention service.
    /// </summary>
    public static async Task<CronStoreTestContext> CreateAsync(int retentionDays)
    {
        var db = new InMemorySqliteDatabase();
        var store = new SqliteCronStore(db.DataSource, new FileSystem(), logger: null, retentionDaysAccessor: () => retentionDays);
        await store.InitializeAsync();
        return new CronStoreTestContext(db, store);
    }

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
        _db.Dispose();
        return ValueTask.CompletedTask;
    }
}