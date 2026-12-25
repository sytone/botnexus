using System.IO.Abstractions;
using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite;

/// <summary>
/// The connection lifecycle shared by single-file BotNexus stores (#5263): creates the parent
/// directory, applies the filesystem-aware journal mode, runs the store's idempotent DDL and enforces
/// its schema version exactly once, then hands out connections and serialises writes.
/// </summary>
/// <remarks>
/// Stores compose this rather than inheriting from it so each keeps its own interface, SQL and row
/// mapping; only the plumbing that used to be copied verbatim between them lives here. Stores with
/// bespoke initialization (additive migrations, cross-process races, identity guards beyond the
/// connection factory) keep their own lifecycle.
/// </remarks>
public sealed class SqliteStoreDatabase
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly string _schemaSql;
    private readonly int _schemaVersion;
    private readonly IReadOnlyList<SqliteSchemaMigration> _migrations;
    private readonly IFileSystem _fileSystem;
    private readonly SqliteWalMaintenance _walMaintenance;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile bool _initialized;

    /// <summary>
    /// Describes a store database. Nothing touches the disk until the first
    /// <see cref="InitializeAsync"/>, <see cref="OpenAsync"/> or <see cref="WriteAsync{T}"/>.
    /// </summary>
    /// <param name="dbPath">The database file, or a named shared in-memory source in tests.</param>
    /// <param name="schemaSql">Idempotent DDL (<c>CREATE ... IF NOT EXISTS</c>) run on every first open.</param>
    /// <param name="schemaVersion">The schema version this build of the store understands.</param>
    /// <param name="migrations">The store's forward-only migrations up to <paramref name="schemaVersion"/>.</param>
    /// <param name="fileSystem">Filesystem used for directory creation and network-path detection.</param>
    public SqliteStoreDatabase(
        string dbPath,
        string schemaSql,
        int schemaVersion,
        IReadOnlyList<SqliteSchemaMigration> migrations,
        IFileSystem? fileSystem = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaSql);
        ArgumentNullException.ThrowIfNull(migrations);
        // Every operation opens a fresh connection, so a private in-memory database would lose its
        // schema as soon as initialization closed; only named shared sources survive between opens.
        if (IsPrivateInMemory(dbPath))
            throw new ArgumentException(
                "A private in-memory database does not outlive its connection; use a named shared source such as file:/name?vfs=memdb.",
                nameof(dbPath));
        _dbPath = dbPath;
        _connectionString = $"Data Source={dbPath};Mode=ReadWriteCreate";
        _schemaSql = schemaSql;
        _schemaVersion = schemaVersion;
        _migrations = migrations;
        _fileSystem = fileSystem ?? new FileSystem();
        _walMaintenance = new SqliteWalMaintenance(fileSystem);
    }

    /// <summary>
    /// Creates and versions the schema on first call; later calls return immediately. Safe to call
    /// concurrently. Throws <see cref="SqliteSchemaVersionMismatchException"/> for a store written by
    /// a newer build, and retries on the next call after any failure.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized)
            return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
                return;

            var directory = _fileSystem.Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(directory) && !SqliteDataSource.IsInMemory(_connectionString))
                _fileSystem.Directory.CreateDirectory(directory);

            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await _walMaintenance.ApplyJournalModeAsync(connection, _dbPath, cancellationToken: ct).ConfigureAwait(false);

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = _schemaSql;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            connection.Apply(_schemaVersion, _migrations);
            _initialized = true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Returns an open connection to the initialized store for reads, or for writes that need no
    /// serialisation. The caller owns and disposes it.
    /// </summary>
    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        return await OpenConnectionAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a fresh connection while holding the store's write lock, so
    /// writes from one process never contend for SQLite's busy timeout with each other.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        await InitializeAsync(ct).ConfigureAwait(false);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await work(connection, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc cref="WriteAsync{T}"/>
    public Task WriteAsync(Func<SqliteConnection, CancellationToken, Task> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return WriteAsync(async (connection, token) =>
        {
            await work(connection, token).ConfigureAwait(false);
            return true;
        }, ct);
    }

    private static bool IsPrivateInMemory(string dbPath)
    {
        var source = dbPath.Trim();
        return source.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || (source.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase)
                && !source.Contains("cache=shared", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = SqliteConnectionFactory.Create(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
