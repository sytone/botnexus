using BotNexus.Domain.Primitives;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Abstractions;
using BotNexus.Persistence.Sqlite;

namespace BotNexus.Gateway.Webhooks;

/// <summary>
/// SQLite-backed store for <see cref="WebhookRegistration"/> records.
/// Uses WAL mode and a write-lock semaphore for safe concurrent access.
/// </summary>
public sealed class SqliteWebhookRegistrationStore(
    string dbPath,
    IFileSystem? fileSystem = null,
    ILogger<SqliteWebhookRegistrationStore>? logger = null) : IWebhookRegistrationStore
{
    /// <summary>The schema version of the shared webhook database understood by this store.</summary>
    public const int CurrentSchemaVersion = WebhookSqliteSchema.CurrentVersion;

    private readonly SqliteStoreDatabase _db = new(dbPath, """
        CREATE TABLE IF NOT EXISTS webhook_registrations (
            id TEXT PRIMARY KEY,
            label TEXT NOT NULL,
            agent_id TEXT NOT NULL,
            pinned_conversation_id TEXT NULL,
            secret TEXT NOT NULL,
            default_response_mode TEXT NOT NULL DEFAULT 'Async',
            enabled INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL,
            last_used_at TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_webhook_registrations_agent_id
        ON webhook_registrations(agent_id);
        """, CurrentSchemaVersion, WebhookSqliteSchema.Migrations, fileSystem);
    private readonly ILogger<SqliteWebhookRegistrationStore> _logger = logger ?? NullLogger<SqliteWebhookRegistrationStore>.Instance;

    public Task InitializeAsync(CancellationToken ct = default) => _db.InitializeAsync(ct);

    public async Task<WebhookRegistration> CreateAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        var record = registration with
        {
            CreatedAt = registration.CreatedAt == default ? DateTimeOffset.UtcNow : registration.CreatedAt
        };

        return await _db.WriteAsync(async (connection, _) =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO webhook_registrations
                    (id, label, agent_id, pinned_conversation_id, secret, default_response_mode, enabled, created_at, last_used_at)
                VALUES
                    ($id, $label, $agentId, $pinnedConversationId, $secret, $defaultResponseMode, $enabled, $createdAt, $lastUsedAt)
                """;
            BindRegistration(cmd, record);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Created webhook registration '{WebhookId}' for agent '{AgentId}'.", record.Id, record.AgentId);
            return record;
        }, ct).ConfigureAwait(false);
    }

    public async Task<WebhookRegistration?> GetAsync(WebhookId webhookId, CancellationToken ct = default)
    {
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, label, agent_id, pinned_conversation_id, secret, default_response_mode, enabled, created_at, last_used_at
            FROM webhook_registrations
            WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", webhookId.Value);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRegistration(reader) : null;
    }

    public async Task<IReadOnlyList<WebhookRegistration>> ListAsync(AgentId? agentId = null, CancellationToken ct = default)
    {
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, label, agent_id, pinned_conversation_id, secret, default_response_mode, enabled, created_at, last_used_at
            FROM webhook_registrations
            WHERE $agentId IS NULL OR agent_id = $agentId
            ORDER BY created_at DESC
            """;
        cmd.Parameters.AddWithValue("$agentId", agentId.HasValue ? (object)agentId.Value.Value : DBNull.Value);

        List<WebhookRegistration> results = [];
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            results.Add(ReadRegistration(reader));
        return results;
    }

    public async Task<WebhookRegistration> UpdateAsync(WebhookRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        return await _db.WriteAsync(async (connection, _) =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE webhook_registrations
                SET label = $label,
                    default_response_mode = $defaultResponseMode,
                    enabled = $enabled
                WHERE id = $id
                RETURNING id, label, agent_id, pinned_conversation_id, secret,
                          default_response_mode, enabled, created_at, last_used_at
                """;
            cmd.Parameters.AddWithValue("$id", registration.Id.Value);
            cmd.Parameters.AddWithValue("$label", registration.Label);
            cmd.Parameters.AddWithValue("$defaultResponseMode", registration.DefaultResponseMode.ToString());
            cmd.Parameters.AddWithValue("$enabled", registration.Enabled ? 1 : 0);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException($"Webhook registration '{registration.Id}' does not exist.");

            var updated = ReadRegistration(reader);
            _logger.LogInformation("Updated webhook registration '{WebhookId}'.", registration.Id);
            return updated;
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task TouchLastUsedAsync(
        WebhookId webhookId,
        DateTimeOffset lastUsedAt,
        CancellationToken ct = default)
    {
        await _db.WriteAsync(async (connection, _) =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE webhook_registrations SET last_used_at = $lastUsedAt WHERE id = $id";
            cmd.Parameters.AddWithValue("$lastUsedAt", lastUsedAt.ToString("O"));
            cmd.Parameters.AddWithValue("$id", webhookId.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(WebhookId webhookId, CancellationToken ct = default)
    {
        await _db.WriteAsync(async (connection, _) =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM webhook_registrations WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", webhookId.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Deleted webhook registration '{WebhookId}'.", webhookId);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ConversationId?> TryPinConversationAsync(
        WebhookId webhookId,
        ConversationId conversationId,
        CancellationToken ct = default)
    {
        return await _db.WriteAsync<ConversationId?>(async (connection, _) =>
        {
            await using var cas = connection.CreateCommand();
            cas.CommandText = """
                UPDATE webhook_registrations
                SET pinned_conversation_id = $conversationId
                WHERE id = $webhookId AND pinned_conversation_id IS NULL
                """;
            cas.Parameters.AddWithValue("$conversationId", conversationId.Value);
            cas.Parameters.AddWithValue("$webhookId", webhookId.Value);
            await cas.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var read = connection.CreateCommand();
            read.CommandText = "SELECT pinned_conversation_id FROM webhook_registrations WHERE id = $webhookId";
            read.Parameters.AddWithValue("$webhookId", webhookId.Value);
            var result = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);

            if (result is null or DBNull) return null;
            return ConversationId.From((string)result);
        }, ct).ConfigureAwait(false);
    }

    private static void BindRegistration(SqliteCommand cmd, WebhookRegistration r)
    {
        cmd.Parameters.AddWithValue("$id", r.Id.Value);
        cmd.Parameters.AddWithValue("$label", r.Label);
        cmd.Parameters.AddWithValue("$agentId", r.AgentId.Value);
        cmd.Parameters.AddWithValue("$pinnedConversationId", r.PinnedConversationId.HasValue ? (object)r.PinnedConversationId.Value.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$secret", r.Secret);
        cmd.Parameters.AddWithValue("$defaultResponseMode", r.DefaultResponseMode.ToString());
        cmd.Parameters.AddWithValue("$enabled", r.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$createdAt", r.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$lastUsedAt", r.LastUsedAt.HasValue ? (object)r.LastUsedAt.Value.ToString("O") : DBNull.Value);
    }

    private static WebhookRegistration ReadRegistration(SqliteDataReader reader)
    {
        return new WebhookRegistration
        {
            Id = WebhookId.From(reader.GetString(0)),
            Label = reader.GetString(1),
            AgentId = AgentId.From(reader.GetString(2)),
            PinnedConversationId = reader.IsDBNull(3) ? null : ConversationId.From(reader.GetString(3)),
            Secret = reader.GetString(4),
            DefaultResponseMode = Enum.Parse<WebhookResponseMode>(reader.GetString(5)),
            Enabled = !reader.IsDBNull(6) && reader.GetInt32(6) != 0,
            CreatedAt = ParseDate(reader.GetString(7)),
            LastUsedAt = reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8))
        };
    }

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.UtcNow;
}
