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

public sealed class InLoopCompactionFinalSaveTests : IDisposable
{
    private static readonly SessionId Id = SessionId.From("in-loop-compaction");
    private readonly InMemorySqliteDatabase _db = new();
    private readonly string _connectionString;
    private readonly SqliteSessionStore _store;

    public InLoopCompactionFinalSaveTests()
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _db.DataSource, Pooling = false }.ToString();
        _store = new SqliteSessionStore(_connectionString, NullLogger<SqliteSessionStore>.Instance, new InMemoryConversationStore());
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task RunFinalSave_AfterInLoopCompactionOnAnotherInstance_KeepsFoldedRowsHistorical()
    {
        await SeedAsync();

        // Run start: the run's aggregate (A) takes a crash sentinel and saves, evicting the cache.
        var runAggregate = await LoadAsync();
        runAggregate.AddEntry(new SessionEntry { Role = MessageRole.System, Content = "sentinel", IsCrashSentinel = true });
        await _store.SaveAsync(runAggregate);

        // In-loop compaction reloads the session (B) and compacts it in place.
        var compactionAggregate = await LoadAsync();
        compactionAggregate.ShouldNotBeSameAs(runAggregate);
        (await CompactAsync(compactionAggregate, "summary", preserveLast: 0)).Applied.ShouldBeTrue();
        var compactedTokens = LlmSessionCompactor.EstimateVisibleTokenCount((await LoadAsync()).Session);

        // Run end: A appends, drops its sentinel (destructive) and takes the final save.
        runAggregate.AddEntry(new SessionEntry { Role = MessageRole.Assistant, Content = "final reply" });
        runAggregate.RemoveCrashSentinels();
        await _store.SaveAsync(runAggregate);

        var reloaded = await LoadAsync();
        var history = reloaded.GetHistorySnapshot();
        history.Where(IsTurn).ShouldAllBe(e => e.IsHistory);
        history.Count(e => e.IsCompactionSummary && !e.IsHistory).ShouldBe(1);
        history.ShouldContain(e => e.Content == "final reply" && !e.IsHistory);
        LlmSessionCompactor.EstimateVisibleTokenCount(reloaded.Session).ShouldBeLessThan(compactedTokens + 50);

        // The load path re-projects legacy multi-summary rows, so pin the raw stored flags too.
        var folded = (await ReadRawHistoryFlagsAsync())
            .Where(r => r.Content == "old summary" || r.Content.StartsWith("turn ", StringComparison.Ordinal))
            .ToList();
        folded.Count.ShouldBe(7);
        folded.ShouldAllBe(r => r.IsHistory);
    }

    [Fact]
    public async Task StaleCompaction_AfterCommittedCompaction_KeepsCommittedSummaryAsOnlyVisibleSummary()
    {
        await SeedAsync();
        var staleAggregate = await LoadStaleAggregateAsync();

        // A compaction commits first and folds everything, including the latest request.
        (await CompactAsync(await LoadAsync(), "committed summary", preserveLast: 0)).Applied.ShouldBeTrue();

        // A compaction on the stale aggregate preserves the latest request it still sees as visible.
        await CompactAsync(staleAggregate, "stale summary", preserveLast: 1);

        var raw = await ReadRawHistoryFlagsAsync();
        raw.Where(r => r.Content.StartsWith("turn ", StringComparison.Ordinal)).ShouldAllBe(r => r.IsHistory);
        raw.Where(r => r.Content.EndsWith("summary", StringComparison.Ordinal) && !r.IsHistory)
            .Select(r => r.Content).ShouldBe(["committed summary"]);
        (await LoadAsync()).GetHistorySnapshot()
            .Where(e => e.IsCompactionSummary && !e.IsHistory)
            .Select(e => e.Content).ShouldBe(["committed summary"]);
    }

    [Fact]
    public async Task StaleReconcile_ChangingAnotherFieldOfFoldedRow_SavesFieldAndKeepsRowHistorical()
    {
        await SeedAsync();
        var staleAggregate = await LoadStaleAggregateAsync();
        (await CompactAsync(await LoadAsync(), "summary", preserveLast: 0)).Applied.ShouldBeTrue();

        staleAggregate.ReplaceHistory(staleAggregate.GetHistorySnapshot()
            .Select(e => e.Content?.StartsWith("turn 0 ", StringComparison.Ordinal) == true ? e with { Content = "turn 0 edited" } : e)
            .ToList());
        await _store.SaveAsync(staleAggregate);

        var edited = (await ReadRawHistoryFlagsAsync()).Where(r => r.Content == "turn 0 edited").ShouldHaveSingleItem();
        edited.IsHistory.ShouldBeTrue();
    }

    private async Task SeedAsync()
    {
        var seed = await _store.GetOrCreateAsync(Id, AgentId.From("agent"));
        seed.AddEntry(new SessionEntry { Role = MessageRole.System, Content = "old summary", IsCompactionSummary = true });
        for (var i = 0; i < 6; i++)
            seed.AddEntry(new SessionEntry { Role = i % 2 == 0 ? MessageRole.User : MessageRole.Assistant, Content = $"turn {i} " + new string('x', 400) });
        await _store.SaveAsync(seed);
    }

    private async Task<GatewaySession> LoadAsync() => (await _store.GetAsync(Id)).ShouldNotBeNull();

    // Saving evicts the store's cached instance, so the next load yields a separate aggregate.
    private async Task<GatewaySession> LoadStaleAggregateAsync()
    {
        var aggregate = await LoadAsync();
        await _store.SaveAsync(aggregate);
        (await LoadAsync()).ShouldNotBeSameAs(aggregate);
        return aggregate;
    }

    private static bool IsTurn(SessionEntry entry) => entry.Content?.StartsWith("turn ", StringComparison.Ordinal) == true;

    private async Task<SessionCompactionOutcome> CompactAsync(GatewaySession session, string summary, int preserveLast)
    {
        var compactor = Substitute.For<ISessionCompactor>();
        compactor.CompactAsync(Arg.Any<GatewaySession>(), Arg.Any<CompactionOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Success(call.Arg<GatewaySession>(), summary, preserveLast)));
        var options = Substitute.For<IOptionsMonitor<CompactionOptions>>();
        options.CurrentValue.Returns(new CompactionOptions());
        var coordinator = new SessionCompactionCoordinator(compactor, _store, Substitute.For<IAgentSupervisor>(),
            null, null, options, NullLogger<SessionCompactionCoordinator>.Instance);
        return await coordinator.CompactAsync(session.AgentId, session, CancellationToken.None,
            handlePolicy: CompactionHandlePolicy.KeepCurrent);
    }

    private static CompactionResult Success(GatewaySession session, string summary, int preserveLast)
    {
        var snapshot = session.SnapshotHistoryForCompaction();
        var folded = snapshot.Entries.Count - preserveLast;
        var compacted = snapshot.Entries.Take(folded).Select(e => e with { IsHistory = true }).ToList();
        compacted.Add(new SessionEntry { Role = MessageRole.System, Content = summary, IsCompactionSummary = true });
        compacted.AddRange(snapshot.Entries.Skip(folded));
        return CompactionResult.ForSuccess(summary, compacted, folded, preserveLast, 100, 10,
            snapshot.DestructiveVersion, snapshot.Count);
    }

    private async Task<IReadOnlyList<(string Content, bool IsHistory)>> ReadRawHistoryFlagsAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content, is_history FROM session_history WHERE session_id = $s ORDER BY id";
        command.Parameters.AddWithValue("$s", Id.Value);
        var rows = new List<(string, bool)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.IsDBNull(0) ? string.Empty : reader.GetString(0), reader.GetInt64(1) != 0));
        return rows;
    }
}
