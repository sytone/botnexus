using BotNexus.Memory;
using BotNexus.Memory.Models;
using Microsoft.Data.Sqlite;
using System.IO.Abstractions;

namespace BotNexus.Memory.Tests.TestInfrastructure;

internal sealed class MemoryStoreTestContext : IAsyncDisposable
{
    private readonly InMemorySqliteDatabase _db;

    private MemoryStoreTestContext(InMemorySqliteDatabase db, SqliteMemoryStore store)
    {
        _db = db;
        Store = store;
    }

    public string DbPath => _db.DataSource;
    public SqliteMemoryStore Store { get; }

    public static async Task<MemoryStoreTestContext> CreateAsync(Func<string, SqliteMemoryStore>? createStore = null)
    {
        var db = new InMemorySqliteDatabase();
        var store = createStore?.Invoke(db.DataSource) ?? new SqliteMemoryStore(db.DataSource, new FileSystem());
        await store.InitializeAsync();
        return new MemoryStoreTestContext(db, store);
    }

    public static MemoryEntry CreateEntry(
        string id,
        string agentId,
        string content,
        string sourceType = "conversation",
        string? sessionId = null,
        int? turnIndex = null,
        DateTimeOffset? createdAt = null,
        string? metadataJson = null,
        DateTimeOffset? expiresAt = null)
    {
        return new MemoryEntry
        {
            Id = id,
            AgentId = agentId,
            SessionId = sessionId,
            TurnIndex = turnIndex,
            SourceType = sourceType,
            Content = content,
            MetadataJson = metadataJson,
            Embedding = null,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = null,
            ExpiresAt = expiresAt,
            IsArchived = false
        };
    }

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        _db.Dispose();
    }
}