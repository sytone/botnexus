using BotNexus.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Nav;

/// <summary>
/// SQLite-backed <see cref="INavOrderStore"/>. Persists per-user portal nav-order overrides to a
/// database file so they survive gateway restarts and roam with the user, mirroring the tool store
/// pattern (#2232). Only overrides are stored; the effective list layers overrides on top of the
/// built-in defaults from <see cref="NavOrderDefaults"/>.
/// </summary>
public sealed class SqliteNavOrderStore(
    string dbPath,
    IFileSystem? fileSystem = null,
    ILogger<SqliteNavOrderStore>? logger = null) : INavOrderStore
{
    /// <summary>The schema version this build of the nav-order store understands.</summary>
    public const int CurrentSchemaVersion = 1;

    private readonly SqliteStoreDatabase _db = new(dbPath, """
        CREATE TABLE IF NOT EXISTS nav_order (
            nav_key TEXT PRIMARY KEY,
            sort_order INTEGER NOT NULL
        );
        """, CurrentSchemaVersion, [], fileSystem);
    private readonly ILogger<SqliteNavOrderStore> _logger = logger ?? NullLogger<SqliteNavOrderStore>.Instance;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken ct = default) => _db.InitializeAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<NavItemOrder>> ListAsync(CancellationToken ct = default)
    {
        var overrides = await ReadOverridesAsync(ct).ConfigureAwait(false);

        // Layer stored overrides on top of the built-in defaults so every built-in key always
        // appears exactly once, sorted by its effective order.
        var effective = NavOrderDefaults.Defaults
            .Select(pair => new NavItemOrder(
                pair.Key,
                overrides.TryGetValue(pair.Key, out var stored) ? stored : pair.Value))
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return effective;
    }

    /// <inheritdoc />
    public async Task SetOrderAsync(string key, int order, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await _db.WriteAsync(async (connection, _) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO nav_order (nav_key, sort_order)
                VALUES ($key, $order)
                ON CONFLICT(nav_key) DO UPDATE SET sort_order = excluded.sort_order
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$order", order);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Set nav order override '{NavKey}' = {Order}.", key, order);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ResetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await _db.WriteAsync(async (connection, _) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM nav_order WHERE nav_key = $key";
            command.Parameters.AddWithValue("$key", key);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Reset nav order override '{NavKey}' to default.", key);
        }, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, int>> ReadOverridesAsync(CancellationToken ct)
    {
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT nav_key, sort_order FROM nav_order";

        Dictionary<string, int> overrides = new(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            overrides[reader.GetString(0)] = reader.GetInt32(1);

        return overrides;
    }

}
