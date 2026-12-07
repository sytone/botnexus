using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Conversations;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Sessions.Tests;

public sealed class AmbiguousToolRecoveryTests
{
    private static SessionEntry User(string text) => new() { Role = MessageRole.User, Content = text };

    private static SessionEntry Start(int number, AgentRunId? run = null) => new()
    {
        Role = MessageRole.Tool, Kind = MessageKind.ToolStart, ToolCallId = "duplicate", ToolName = "exec",
        AgentRunId = run, ToolArgs = $"{{\"command\":\"raw-args-{number}\"}}", Content = $"raw-start-{number}"
    };

    private static SessionEntry Result(int number, AgentRunId? run = null) => new()
    {
        Role = MessageRole.Tool, Kind = MessageKind.ToolResult, ToolCallId = "duplicate", ToolName = "exec",
        AgentRunId = run, ToolArgs = $"{{\"command\":\"raw-result-args-{number}\"}}",
        Content = $"raw-result-{number}", ToolIsError = true
    };

    [Theory]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(3, 3)]
    public void Recover_OverlappingStarts_PreservesEveryRowWithoutClaimingAPairing(int starts, int results)
    {
        var history = new List<SessionEntry> { User("original") };
        history.AddRange(Enumerable.Range(1, starts).Select(number => Start(number)));
        history.AddRange(Enumerable.Range(1, results).Select(number => Result(number)));
        history.Add(User("continue"));

        var detected = SessionContextProjector.DetectAbandonedTurn(history);
        detected.HasAbandonedTurn.ShouldBeTrue();
        detected.AbandonedEntryCount.ShouldBe(starts + results);
        var (recovered, count) = SessionContextProjector.RecoverAbandonedToolCalls(history);

        count.ShouldBe(starts + results);
        var originalRows = history.Where(entry => entry.Role == MessageRole.Tool).ToArray();
        var auditRows = recovered.Where(entry => entry.Role == MessageRole.Tool).ToArray();
        auditRows.Length.ShouldBe(originalRows.Length);
        for (var index = 0; index < originalRows.Length; index++)
        {
            auditRows[index].ShouldBe(originalRows[index] with { IsHistory = true });
            originalRows[index].IsHistory.ShouldBeFalse();
        }
        var notes = recovered.Where(entry => entry.Role == MessageRole.Assistant).ToArray();
        notes.Length.ShouldBe(starts + results);
        notes.ShouldAllBe(entry => entry.SenderId == "gateway:interrupted-tool-recovery"
            && entry.ToolCallId == null && entry.ToolArgs == null && entry.ToolIsIncomplete);
        for (var index = 0; index < originalRows.Length; index++)
        {
            notes[index].Content.ShouldContain("ambiguous", Case.Insensitive);
            notes[index].Content.ShouldContain("untrusted", Case.Insensitive);
            notes[index].Content.ShouldContain(originalRows[index].ToolArgs ?? "missing args");
            notes[index].Content.ShouldContain(originalRows[index].Content);
            notes[index].Content.ShouldNotContain("no result was recorded", Case.Insensitive);
            notes[index].Content.ShouldNotContain("No matching start exists", Case.Insensitive);
        }
        notes.Where((_, index) => index >= starts).ShouldAllBe(entry => entry.Content.Contains("True", StringComparison.Ordinal));
        SessionContextProjector.GetToolCallSpans(recovered).ShouldBeEmpty();
        SessionContextProjector.ProjectForLiveContext(recovered).ShouldNotContain(entry => entry.Role == MessageRole.Tool);
        SessionContextProjector.ProjectForResume(recovered).Where(entry => entry.Role == MessageRole.Assistant).ShouldBe(notes);
        var (again, repeated) = SessionContextProjector.RecoverAbandonedToolCalls(recovered);
        repeated.ShouldBe(0);
        again.ShouldBeSameAs(recovered);
    }

    [Fact]
    public void Detect_CurrentTurnOverlap_DoesNotBlockOrArchiveActiveEvidence()
    {
        var history = new[] { User("current"), Start(1), Start(2), Result(1) };
        SessionContextProjector.DetectAbandonedTurn(history).HasAbandonedTurn.ShouldBeFalse();
        var (recovered, count) = SessionContextProjector.RecoverAbandonedToolCalls(history);
        count.ShouldBe(0);
        recovered.ShouldBeSameAs(history);
    }

    [Fact]
    public void Recover_OverlapAcrossInboundBoundary_OnlyArchivesEarlierRows()
    {
        var history = new[] { User("old"), Start(1), User("current"), Start(2), Result(1) };
        var (recovered, count) = SessionContextProjector.RecoverAbandonedToolCalls(history);
        count.ShouldBe(1);
        recovered.Single(entry => entry.Content == "raw-start-1").IsHistory.ShouldBeTrue();
        recovered.Single(entry => entry.Content == "raw-start-2").ShouldBeSameAs(history[3]);
        recovered.Single(entry => entry.Content == "raw-result-1").ShouldBeSameAs(history[4]);
    }

    [Fact]
    public void Recover_OldOverlap_DoesNotArchiveDifferentRunOrCompletedIdentityReuse()
    {
        var oldRun = AgentRunId.From("old");
        var otherRun = AgentRunId.From("other");
        var history = new[]
        {
            User("old"), Start(1, oldRun), Start(2, oldRun), Result(1, oldRun),
            Start(3, oldRun), Result(2, oldRun), Start(4, otherRun), Result(3, otherRun), User("current")
        };
        var (recovered, count) = SessionContextProjector.RecoverAbandonedToolCalls(history);
        count.ShouldBe(3);
        foreach (var entry in history.Skip(4).Take(4))
            recovered.Single(row => row.Content == entry.Content).ShouldBeSameAs(entry);
        SessionContextProjector.GetToolCallSpans(recovered).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Recover_SaveReloadAndColdResume_PreservesAuditAndIsIdempotent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-5206", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connection = $"Data Source={Path.Combine(directory, "sessions.db")};Pooling=False";
            var conversations = new InMemoryConversationStore();
            var store = new SqliteSessionStore(connection, NullLogger<SqliteSessionStore>.Instance, conversations);
            var sessionId = SessionId.From("ambiguous-session");
            var session = await store.GetOrCreateAsync(sessionId, AgentId.From("agent"));
            var conversationId = ConversationId.From("ambiguous-conversation");
            session.ConversationId = conversationId;
            await conversations.CreateAsync(new Conversation
            {
                ConversationId = conversationId, AgentId = AgentId.From("agent"), ActiveSessionId = sessionId
            });
            var history = new[] { User("old"), Start(1), Start(2), Result(1), User("continue") };
            session.ReplaceHistory(history);
            var snapshot = session.SnapshotHistoryForCompaction();
            var (recovered, count) = SessionContextProjector.RecoverAbandonedToolCalls(snapshot.Entries);
            count.ShouldBe(3);
            session.TryReplaceHistoryFromSnapshot(recovered, snapshot.DestructiveVersion, snapshot.Count)
                .ShouldNotBe(HistoryReplaceOutcome.Aborted);
            await store.SaveAsync(session);

            var coldStore = new SqliteSessionStore(connection, NullLogger<SqliteSessionStore>.Instance, conversations);
            var loaded = (await coldStore.GetAsync(sessionId)).ShouldNotBeNull();
            loaded.History.Where(entry => entry.Role == MessageRole.Tool).ShouldAllBe(entry => entry.IsHistory);
            loaded.History.Single(entry => entry.Kind == MessageKind.ToolResult).Content.ShouldBe("raw-result-1");
            var resumed = SessionContextProjector.ProjectForResume(loaded.History);
            resumed.ShouldNotContain(entry => entry.Role == MessageRole.Tool);
            resumed.Count(entry => entry.SenderId == "gateway:interrupted-tool-recovery").ShouldBe(3);
            SessionContextProjector.RecoverAbandonedToolCalls(loaded.History).RecoveredCount.ShouldBe(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
