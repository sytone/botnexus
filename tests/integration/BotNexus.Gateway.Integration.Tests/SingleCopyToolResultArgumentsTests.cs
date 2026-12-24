using System.Text;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Audit;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// File-backed migration race split from the unit-project class: a reader stays open while the
/// migration commits, which needs WAL journaling on a physical database.
/// </summary>
public sealed class SingleCopyToolResultArgumentsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), nameof(SingleCopyToolResultArgumentsTests), Guid.NewGuid().ToString("N"));
    private readonly InMemoryConversationStore _conversations = new();
    private string ConnectionString => $"Data Source={Path.Combine(_directory, "sessions.db")};Pooling=False";

    public SingleCopyToolResultArgumentsTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData("get")]
    [InlineData("get-or-create")]
    [InlineData("enumerate")]
    [InlineData("conversation")]
    [InlineData("archive")]
    public async Task BulkMigration_LoadBeforeCommitCannotPublishStaleHistoryAfterInvalidation(string readPath)
    {
        var seedStore = CreateStore();
        var session = await seedStore.GetOrCreateAsync(SessionId.From("cache-race"), AgentId.From("agent"));
        var sink = new DefaultToolAuditSink();
        session.AddEntries([sink.ProjectStart("call", "probe", "{}"), sink.ProjectResult("call", "probe", "result", false, 0, "{}")]);
        await seedStore.SaveAsync(session);
        await using (var connection = await OpenAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE session_history SET tool_args='buggy legacy arguments',tool_args_from_invocation=0 WHERE message_kind='tool-result'";
            await command.ExecuteNonQueryAsync();
        }
        var loadedOldHistory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = CreateStore();
        var publications = 0;
        store.BeforeSessionCachePublicationAsync = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref publications) == 1)
            {
                loadedOldHistory.SetResult();
                await releasePublication.Task.WaitAsync(cancellationToken);
            }
        };
        Task read = readPath switch
        {
            "get" => store.GetAsync(session.SessionId),
            "get-or-create" => store.GetOrCreateAsync(session.SessionId, AgentId.From("agent")),
            "enumerate" => store.ListAsync(),
            "conversation" => store.ListByConversationAsync(session.ConversationId),
            "archive" => store.ArchiveAsync(session.SessionId),
            _ => throw new ArgumentOutOfRangeException(nameof(readPath))
        };
        try
        {
            await loadedOldHistory.Task.WaitAsync(TimeSpan.FromSeconds(10));
            store.MigrateLegacyToolData().Cleanup.CleanedRows.ShouldBe(1);
        }
        finally
        {
            releasePublication.TrySetResult();
        }
        await read.WaitAsync(TimeSpan.FromSeconds(10));
        store.BeforeSessionCachePublicationAsync = null;
        // The already-returned aggregate is outside this contract. A subsequent read must not
        // obtain its pre-commit projection from the cache, even after the completion fast path.
        store.MigrateLegacyToolData().Cleanup.CleanedRows.ShouldBe(0);
        var current = (await store.GetAsync(session.SessionId)).ShouldNotBeNull();
        current.GetHistorySnapshot().Last().ToolArgs.ShouldBe("{}");
        current.GetHistorySnapshot().Last().Content.ShouldBe("result");
    }

    private SqliteSessionStore CreateStore()
        => new(ConnectionString, NullLogger<SqliteSessionStore>.Instance, _conversations);

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolForConnectionString(ConnectionString);
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
