using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Tests.Sessions;

/// <summary>
/// Regression tests for <see cref="SqliteSessionStore"/> ConversationId persistence.
/// </summary>
public sealed class SqliteSessionStoreConversationIdTests : IDisposable
{
    private readonly SqliteMemoryDatabase _database = new(nameof(SqliteSessionStoreConversationIdTests));
    private readonly InMemoryConversationStore _conversations = new();

    public void Dispose() => _database.Dispose();

    private SqliteSessionStore CreateStore(IConversationStore? conversationStore = null)
        => new(_database.ConnectionString, NullLogger<SqliteSessionStore>.Instance, conversationStore ?? _conversations);

    [Fact]
    public async Task SaveAsync_WithConversationId_PersistedAndReloadedAfterStoreRebuild()
    {
        var sessionId = SessionId.From("test-session-persist-conv");
        var agentId = AgentId.From("agent-persist-test");
        var conversationId = ConversationId.Create();
        // P9-I (#674): the conversation must exist before AgentId hydration runs on reload.
        await _conversations.CreateAsync(new Conversation
        {
            ConversationId = conversationId,
            AgentId = agentId
        });

        // Save a session with ConversationId stamped
        var store1 = CreateStore();
        var session = await store1.GetOrCreateAsync(sessionId, agentId);
        session.Session.ConversationId = conversationId;
        await store1.SaveAsync(session);

        // Create a brand-new store (no cache) pointing at the same DB
        var store2 = CreateStore();
        var reloaded = await store2.GetAsync(sessionId);

        reloaded.ShouldNotBeNull();
        reloaded!.Session.ConversationId.IsInitialized().ShouldBeTrue();
        reloaded.Session.ConversationId.ShouldBe(conversationId);
    }

    [Fact]
    public async Task SaveAsync_UnsetConversationId_BackfillsLegacyOnRoundTrip()
    {
        // Phase 9 / P9-B-2 (#627): Session.ConversationId is non-nullable. Unset values
        // are stamped by the legacy resolver on save and the UPDATE in BackfillLoadedSessionAsync
        // makes the row indexed-queryable. Round-trips as a real ConversationId.
        var sessionId = SessionId.From("test-session-no-conv");
        var agentId = AgentId.From("agent-no-conv");

        var store1 = CreateStore();
        var session = await store1.GetOrCreateAsync(sessionId, agentId);
        await store1.SaveAsync(session);

        var store2 = CreateStore();
        var reloaded = await store2.GetAsync(sessionId);

        reloaded.ShouldNotBeNull();
        reloaded!.Session.ConversationId.IsInitialized().ShouldBeTrue(
            "Unset ConversationId must be backfilled by the legacy resolver on save (#627).");
    }

    [Fact]
    public async Task EnumerateSessions_IncludesConversationId()
    {
        var sessionId = SessionId.From("test-session-enumerate-conv");
        var agentId = AgentId.From("agent-enumerate");
        var conversationId = ConversationId.Create();
        // P9-I (#674): the conversation must exist before AgentId hydration runs on reload.
        await _conversations.CreateAsync(new Conversation
        {
            ConversationId = conversationId,
            AgentId = agentId
        });

        var store1 = CreateStore();
        var session = await store1.GetOrCreateAsync(sessionId, agentId);
        session.Session.ConversationId = conversationId;
        await store1.SaveAsync(session);

        var store2 = CreateStore();
        var all = await store2.ListAsync();
        var found = all.FirstOrDefault(s => s.SessionId == sessionId);

        found.ShouldNotBeNull();
        found!.Session.ConversationId.IsInitialized().ShouldBeTrue();
        found.Session.ConversationId.ShouldBe(conversationId);
    }
}
