using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Audit;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static BotNexus.Gateway.Tests.Audit.ToolAuditWriteAheadTestFactory;

namespace BotNexus.Gateway.Integration.Tests.Audit;

/// <summary>
/// File-backed half of the audit deadline suite: an exclusive lock held by a second connection
/// must surface as a bounded failure. In-memory databases do not honour the busy timeout the same way.
/// </summary>
public sealed class ToolAuditDeadlineTests
{
    [Theory]
    [InlineData("exec")]
    [InlineData("shell")]
    [InlineData("process")]
    public async Task PersistStartAsync_LockedSqlite_SideEffectingToolFailsClosedWithoutLateAuditRow(
        string toolName)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, nameof(ToolAuditDeadlineTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var databasePath = Path.Combine(directory, "sessions.db");
            var connectionString = $"Data Source={databasePath};Pooling=False";
            var conversations = new InMemoryConversationStore();
            await conversations.CreateAsync(new Conversation
            {
                ConversationId = ConversationId.From("conv"),
                AgentId = AgentId.From("agent-a")
            });
            var store = new SqliteSessionStore(connectionString, NullLogger<SqliteSessionStore>.Instance, conversations);
            var session = await store.GetOrCreateAsync(SessionId.From("session-a"), AgentId.From("agent-a"));
            session.ConversationId = ConversationId.From("conv");
            await store.SaveAsync(session);

            await using var lockConnection = new SqliteConnection(connectionString);
            await lockConnection.OpenAsync();
            await using var lockCommand = lockConnection.CreateCommand();
            lockCommand.CommandText = "BEGIN EXCLUSIVE;";
            await lockCommand.ExecuteNonQueryAsync();

            var error = await Should.ThrowAsync<InvalidOperationException>(() =>
                Create(store).PersistStartAsync(
                    $"call-{toolName}", toolName, Args("command", "danger"), CancellationToken.None));

            // The bounded store returns only after its write attempt has definitively failed.
            // Runner scheduling is not part of the persistence deadline contract.
            var boundedFailure = error.InnerException.ShouldBeOfType<BoundedSessionAppendException>();
            boundedFailure.Reason.ShouldBe(BoundedSessionAppendFailureReason.Locked);
            boundedFailure.InnerException.ShouldBeOfType<SqliteException>().SqliteErrorCode.ShouldBeOneOf(5, 6);
            error.Message.ShouldContain(toolName);
            error.Message.ShouldContain("audit unavailable", Case.Insensitive);
            error.Message.ShouldContain("lock", Case.Insensitive);

            lockCommand.CommandText = "ROLLBACK;";
            await lockCommand.ExecuteNonQueryAsync();

            var reloaded = await new SqliteSessionStore(
                    connectionString, NullLogger<SqliteSessionStore>.Instance, conversations)
                .GetAsync(SessionId.From("session-a"));
            reloaded.ShouldNotBeNull().GetHistorySnapshot()
                .ShouldNotContain(entry => entry.ToolCallId == $"call-{toolName}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
