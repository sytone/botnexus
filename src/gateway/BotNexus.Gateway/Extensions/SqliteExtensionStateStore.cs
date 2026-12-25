using Microsoft.Data.Sqlite;
using System.IO.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BotNexus.Persistence.Sqlite;

namespace BotNexus.Gateway.Extensions;

/// <summary>
/// SQLite-backed implementation of <see cref="Abstractions.Extensions.IExtensionStateStore"/>.
/// Uses WAL mode and a write lock for concurrent safety.
/// </summary>
public sealed class SqliteExtensionStateStore(
    string dbPath,
    IFileSystem? fileSystem = null,
    ILogger<SqliteExtensionStateStore>? logger = null)
    : Abstractions.Extensions.IExtensionStateStore
{
    /// <summary>The schema version this build of the extension-state store understands.</summary>
    public const int CurrentSchemaVersion = 1;

    private readonly SqliteStoreDatabase _db = new(dbPath, """
        CREATE TABLE IF NOT EXISTS extension_state (
            extension_id TEXT NOT NULL,
            key TEXT NOT NULL,
            value TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY (extension_id, key)
        );
        """, CurrentSchemaVersion, [], fileSystem);
    private readonly ILogger<SqliteExtensionStateStore> _logger = logger ?? NullLogger<SqliteExtensionStateStore>.Instance;

    public Task InitializeAsync(CancellationToken ct = default) => _db.InitializeAsync(ct);

    public async Task<string?> GetAsync(string extensionId, string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT value
            FROM extension_state
            WHERE extension_id = $extensionId AND key = $key
            """;
        command.Parameters.AddWithValue("$extensionId", extensionId);
        command.Parameters.AddWithValue("$key", key);

        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? null : (string)result;
    }

    public async Task SetAsync(string extensionId, string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        await _db.WriteAsync(async (connection, _) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO extension_state (extension_id, key, value, updated_at)
                VALUES ($extensionId, $key, $value, $updatedAt)
                ON CONFLICT(extension_id, key) DO UPDATE SET
                    value = excluded.value,
                    updated_at = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$extensionId", extensionId);
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string extensionId, string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await _db.WriteAsync(async (connection, _) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM extension_state
                WHERE extension_id = $extensionId AND key = $key
                """;
            command.Parameters.AddWithValue("$extensionId", extensionId);
            command.Parameters.AddWithValue("$key", key);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(string extensionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);

        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT key
            FROM extension_state
            WHERE extension_id = $extensionId
            ORDER BY key
            """;
        command.Parameters.AddWithValue("$extensionId", extensionId);

        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            keys.Add(reader.GetString(0));

        return keys;
    }

    public async Task ClearAsync(string extensionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);

        await _db.WriteAsync(async (connection, _) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM extension_state
                WHERE extension_id = $extensionId
                """;
            command.Parameters.AddWithValue("$extensionId", extensionId);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            _logger.LogInformation("Cleared all state for extension '{ExtensionId}'.", extensionId);
        }, ct).ConfigureAwait(false);
    }

}
