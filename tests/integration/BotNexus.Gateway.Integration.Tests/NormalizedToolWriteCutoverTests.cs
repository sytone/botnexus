using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// File-backed cutover case split from the unit-project class: it holds an open writer transaction
/// while maintenance reads, which needs WAL journaling on a physical database.
/// </summary>
public sealed class NormalizedToolWriteCutoverTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), nameof(NormalizedToolWriteCutoverTests), Guid.NewGuid().ToString("N"));
    private readonly InMemoryConversationStore _conversations = new();
    private string ConnectionString => $"Data Source={Path.Combine(_directory, "sessions.db")};Pooling=False";
    public NormalizedToolWriteCutoverTests() => Directory.CreateDirectory(_directory);
    private SqliteSessionStore Store() => new(ConnectionString, NullLogger<SqliteSessionStore>.Instance, _conversations);

    [Fact]
    public async Task Maintenance_EmptyBatchesDoNotRequestWriterLock()
    {
        var store = Store();
        var session = await store.GetOrCreateAsync(SessionId.From("cutover"), AgentId.From("agent"));
        await store.SaveAsync(session);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var writer = connection.BeginTransaction();
        store.BackfillLegacyToolInvocations(10).ScannedRows.ShouldBe(0);
        store.CleanupLegacyToolPayloads(10).CleanedInvocations.ShouldBe(0);
    }

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolForConnectionString(ConnectionString);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
