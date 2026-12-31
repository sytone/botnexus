using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Sessions;

public sealed class InLoopCompactionFinalSaveTests
{
    [Fact]
    public async Task RunFinalSave_AfterInLoopCompactionOnAnotherInstance_KeepsFoldedRowsHistorical()
    {
        using var db = new InMemorySqliteDatabase();
        var connectionString = new SqliteConnectionStringBuilder { DataSource = db.DataSource, Pooling = false }.ToString();
        var store = new SqliteSessionStore(connectionString, NullLogger<SqliteSessionStore>.Instance, new InMemoryConversationStore());
        var sessionId = SessionId.From("in-loop-compaction");
        var seed = await store.GetOrCreateAsync(sessionId, AgentId.From("agent"));
        seed.AddEntry(new SessionEntry { Role = MessageRole.System, Content = "old summary", IsCompactionSummary = true });
        for (var i = 0; i < 6; i++)
            seed.AddEntry(new SessionEntry { Role = i % 2 == 0 ? MessageRole.User : MessageRole.Assistant, Content = $"turn {i} " + new string('x', 400) });
        await store.SaveAsync(seed);

        // Run start: the run's aggregate (A) takes a crash sentinel and saves, evicting the cache.
        var runAggregate = (await store.GetAsync(sessionId)).ShouldNotBeNull();
        runAggregate.AddEntry(new SessionEntry { Role = MessageRole.System, Content = "sentinel", IsCrashSentinel = true });
        await store.SaveAsync(runAggregate);

        // In-loop compaction reloads the session (B) and compacts it in place.
        var compactionAggregate = (await store.GetAsync(sessionId)).ShouldNotBeNull();
        compactionAggregate.ShouldNotBeSameAs(runAggregate);
        var compactor = Substitute.For<ISessionCompactor>();
        compactor.CompactAsync(Arg.Any<GatewaySession>(), Arg.Any<CompactionOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Success(call.Arg<GatewaySession>())));
        var options = Substitute.For<IOptionsMonitor<CompactionOptions>>();
        options.CurrentValue.Returns(new CompactionOptions());
        var coordinator = new SessionCompactionCoordinator(compactor, store, Substitute.For<IAgentSupervisor>(),
            null, null, options, NullLogger<SessionCompactionCoordinator>.Instance);
        var outcome = await coordinator.CompactAsync(compactionAggregate.AgentId, compactionAggregate, CancellationToken.None,
            handlePolicy: CompactionHandlePolicy.KeepCurrent);
        outcome.Applied.ShouldBeTrue();
        var compactedTokens = LlmSessionCompactor.EstimateVisibleTokenCount((await store.GetAsync(sessionId)).ShouldNotBeNull().Session);

        // Run end: A appends, drops its sentinel (destructive) and takes the final save.
        runAggregate.AddEntry(new SessionEntry { Role = MessageRole.Assistant, Content = "final reply" });
        runAggregate.RemoveCrashSentinels();
        await store.SaveAsync(runAggregate);

        var reloaded = (await store.GetAsync(sessionId)).ShouldNotBeNull();
        var history = reloaded.GetHistorySnapshot();
        history.Where(e => e.Content?.StartsWith("turn ", StringComparison.Ordinal) == true).ShouldAllBe(e => e.IsHistory);
        history.Count(e => e.IsCompactionSummary && !e.IsHistory).ShouldBe(1);
        history.ShouldContain(e => e.Content == "final reply" && !e.IsHistory);
        LlmSessionCompactor.EstimateVisibleTokenCount(reloaded.Session).ShouldBeLessThan(compactedTokens + 50);

        // The load path re-projects legacy multi-summary rows, so pin the raw stored flags too.
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content, is_history FROM session_history WHERE session_id = $s AND (content = 'old summary' OR content LIKE 'turn %')";
        command.Parameters.AddWithValue("$s", sessionId.Value);
        var rows = 0;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows++;
            reader.GetInt64(1).ShouldBe(1, reader.GetString(0)[..Math.Min(12, reader.GetString(0).Length)]);
        }
        rows.ShouldBe(7);
    }

    private static CompactionResult Success(GatewaySession session)
    {
        var snapshot = session.SnapshotHistoryForCompaction();
        var compacted = snapshot.Entries.Select(e => e with { IsHistory = true }).ToList();
        compacted.Add(new SessionEntry { Role = MessageRole.System, Content = "summary", IsCompactionSummary = true });
        return CompactionResult.ForSuccess("summary", compacted, snapshot.Count, 0, 100, 10,
            snapshot.DestructiveVersion, snapshot.Count);
    }
}
