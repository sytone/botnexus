using System.Text.Json;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Conversations.Tests;

/// <summary>
/// Regression coverage for the #5216 conversation metadata boundary at the persistence edges.
/// These tests deliberately inspect the persisted JSON rather than only the hydrated aggregate so
/// a private backing field cannot accidentally change the legacy metadata object shape.
/// </summary>
public sealed class ConversationMetadataPersistenceRegressionTests
{
    [Fact]
    public async Task FileStore_ReadsLegacyMetadataJson_AndWritesTheSameMetadataObjectShape()
    {
        var fileSystem = new MockFileSystem();
        const string path = "/conversations/agent-file/legacy-file.json";
        fileSystem.AddFile(path, new MockFileData("""
            {
              "conversationId": "legacy-file",
              "agentId": "agent-file",
              "title": "Legacy conversation",
              "status": 0,
              "createdAt": "2026-01-02T03:04:05.0000000+00:00",
              "updatedAt": "2026-01-02T03:04:05.0000000+00:00",
              "metadata": {
                "legacy": "value",
                "explicitNull": null,
                "nested": { "items": ["one", 2, null] }
              }
            }
            """));

        var store = new FileConversationStore(
            "/conversations", NullLogger<FileConversationStore>.Instance, fileSystem);

        var loaded = await store.GetAsync(ConversationId.From("legacy-file"));

        loaded.ShouldNotBeNull();
        loaded!.TryReadMetadata("legacy", out var legacy).ShouldBeTrue();
        legacy.ShouldBeOfType<JsonElement>().GetString().ShouldBe("value");
        loaded.TryReadMetadata("explicitNull", out var explicitNull).ShouldBeTrue();
        explicitNull.ShouldBeNull();
        loaded.TryReadMetadata("missing", out _).ShouldBeFalse();

        await store.SaveAsync(loaded);

        using var persisted = JsonDocument.Parse(fileSystem.File.ReadAllText(path));
        var metadata = persisted.RootElement.GetProperty("metadata");
        metadata.ValueKind.ShouldBe(JsonValueKind.Object);
        metadata.GetProperty("legacy").GetString().ShouldBe("value");
        metadata.GetProperty("explicitNull").ValueKind.ShouldBe(JsonValueKind.Null);
        metadata.GetProperty("nested").GetProperty("items").GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task SqliteStore_ReadsLegacyMetadataJson_AndRoundTripsNullAndNestedShape()
    {
        using var fixture = new StoreFixture();
        var seedStore = fixture.CreateStore();
        var conversation = NewConversation("legacy-sqlite", "SQLite legacy");
        await seedStore.CreateAsync(conversation);

        const string legacyJson = "{\"legacy\":\"value\",\"explicitNull\":null,\"nested\":{\"items\":[\"one\",2,null]}}";
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE conversations SET metadata = $metadata WHERE id = $id;";
            command.Parameters.AddWithValue("$metadata", legacyJson);
            command.Parameters.AddWithValue("$id", conversation.ConversationId.Value);
            (await command.ExecuteNonQueryAsync()).ShouldBe(1);
        }
        SqlitePoolCleanup.ClearPoolForConnectionString(fixture.ConnectionString);

        var freshStore = fixture.CreateStore();
        var loaded = await freshStore.GetAsync(conversation.ConversationId);

        loaded.ShouldNotBeNull();
        loaded!.TryReadMetadata("legacy", out var legacy).ShouldBeTrue();
        legacy!.ToString().ShouldBe("value");
        loaded.TryReadMetadata("explicitNull", out var explicitNull).ShouldBeTrue();
        explicitNull.ShouldBeNull();
        loaded.TryReadMetadata("missing", out _).ShouldBeFalse();

        await freshStore.SaveAsync(loaded);

        await using var verifyConnection = new SqliteConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = "SELECT metadata FROM conversations WHERE id = $id;";
        verify.Parameters.AddWithValue("$id", conversation.ConversationId.Value);
        var raw = (await verify.ExecuteScalarAsync()).ShouldBeOfType<string>();
        using var persisted = JsonDocument.Parse(raw);
        var metadata = persisted.RootElement;
        metadata.ValueKind.ShouldBe(JsonValueKind.Object);
        metadata.GetProperty("legacy").GetString().ShouldBe("value");
        metadata.GetProperty("explicitNull").ValueKind.ShouldBe(JsonValueKind.Null);
        metadata.GetProperty("nested").GetProperty("items").GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task SqliteStore_RejectsStaleMetadataSave_AndPreservesTheWinningMetadata()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var conversation = NewConversation("metadata-conflict", "Conflict");
        conversation.UpsertMetadata("state", "before");
        await store.CreateAsync(conversation);

        var stale = await store.GetAsync(conversation.ConversationId);
        stale.ShouldNotBeNull();
        var winner = await fixture.CreateStore().GetAsync(conversation.ConversationId);
        winner.ShouldNotBeNull();
        winner!.UpsertMetadata("state", "winner");
        await fixture.CreateStore().SaveAsync(winner);

        stale!.UpsertMetadata("state", "stale");
        var conflict = await Should.ThrowAsync<ConversationConcurrencyException>(
            () => store.SaveAsync(stale));
        conflict.ConversationId.ShouldBe(conversation.ConversationId.Value);

        var committed = await fixture.CreateStore().GetAsync(conversation.ConversationId);
        committed.ShouldNotBeNull();
        committed!.TryReadMetadata("state", out var state).ShouldBeTrue();
        state!.ToString().ShouldBe("winner");
    }

    [Fact]
    public async Task SqliteStore_CachedMetadataSnapshots_DoNotShareMutations()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var conversation = NewConversation("metadata-cache", "Cache");
        conversation.UpsertMetadata("state", "original");
        await store.CreateAsync(conversation);

        var first = await store.GetAsync(conversation.ConversationId);
        first.ShouldNotBeNull();
        first.UpsertMetadata("state", "changed");

        var second = await store.GetAsync(conversation.ConversationId);
        second.ShouldNotBeNull();
        second.TryReadMetadata("state", out var state).ShouldBeTrue();
        state.ShouldBe("original");
    }

    private static Conversation NewConversation(string id, string title)
        => new()
        {
            ConversationId = ConversationId.From(id),
            AgentId = AgentId.From("metadata-agent"),
            Title = title
        };
}
