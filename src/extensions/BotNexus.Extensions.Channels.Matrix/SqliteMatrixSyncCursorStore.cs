using System.Globalization;
using BotNexus.Persistence.Sqlite;
using Microsoft.Data.Sqlite;

namespace BotNexus.Extensions.Channels.Matrix;

/// <summary>
/// SQLite-backed <see cref="IMatrixSyncCursorStore"/> (#3595). One row per
/// <c>(agent_id, account_name)</c> holding the account's last fully-processed <c>next_batch</c>
/// token.
/// </summary>
/// <remarks>
/// Lifecycle (directory, journal mode, DDL, schema version, write serialisation) is the shared
/// <see cref="SqliteStoreDatabase"/> (#5263).
/// </remarks>
public sealed class SqliteMatrixSyncCursorStore : IMatrixSyncCursorStore
{
    /// <summary>
    /// The schema version this build writes and understands. Bump it in the same commit as a schema
    /// change and add the matching step to <see cref="Migrations"/>.
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Ordered forward-only migrations. Empty at version 1: this is the store's baseline rather than
    /// a replay of history that was never recorded.
    /// </summary>
    private static readonly SqliteSchemaMigration[] Migrations = [];

    private readonly SqliteStoreDatabase _db;

    /// <summary>
    /// Creates a store persisting to <paramref name="dbPath"/>. The parent directory is created on
    /// first use, so a fresh install needs no provisioning step.
    /// </summary>
    /// <param name="dbPath">Absolute path of the SQLite database file.</param>
    public SqliteMatrixSyncCursorStore(string dbPath)
    {
        _db = new SqliteStoreDatabase(dbPath, """
            CREATE TABLE IF NOT EXISTS matrix_sync_cursor (
                agent_id TEXT NOT NULL,
                account_name TEXT NOT NULL,
                since_token TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (agent_id, account_name)
            );
            """, CurrentSchemaVersion, Migrations);
    }

    /// <inheritdoc />
    public async Task<string?> GetAsync(string agentId, string accountName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);

        await using var connection = await _db.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT since_token FROM matrix_sync_cursor
            WHERE agent_id = $agent AND account_name = $account;
            """;
        command.Parameters.AddWithValue("$agent", agentId);
        command.Parameters.AddWithValue("$account", accountName);

        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is string token && !string.IsNullOrWhiteSpace(token) ? token : null;
    }

    /// <inheritdoc />
    public async Task SetAsync(string agentId, string accountName, string sinceToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sinceToken);

        await _db.WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO matrix_sync_cursor (agent_id, account_name, since_token, updated_at)
                VALUES ($agent, $account, $token, $now)
                ON CONFLICT(agent_id, account_name) DO UPDATE SET
                    since_token = $token,
                    updated_at = $now;
                """;
            command.Parameters.AddWithValue("$agent", agentId);
            command.Parameters.AddWithValue("$account", accountName);
            command.Parameters.AddWithValue("$token", sinceToken);
            command.Parameters.AddWithValue(
                "$now",
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }
}
