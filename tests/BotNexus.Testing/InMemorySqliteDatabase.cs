using Microsoft.Data.Sqlite;

namespace BotNexus.Testing;

/// <summary>
/// A named, shareable SQLite database that lives in memory for the lifetime of this object (#5259).
/// </summary>
/// <remarks>
/// <para>
/// Unit tests used to give every store a real temp file, paying for directory creation, file locks,
/// WAL side files and pool-clearing teardown that has nothing to do with the behaviour under test.
/// This type uses SQLite's <c>memdb</c> VFS instead: every connection opened with the same
/// <c>file:/name?vfs=memdb</c> source shares one database, while different names are isolated, and
/// locking behaves like a file (a second writer waits on <c>busy_timeout</c> rather than failing with
/// shared-cache <c>SQLITE_LOCKED</c>).
/// </para>
/// <para>
/// The database persists while any connection is open, so a keeper connection is held from
/// construction to <see cref="Dispose"/>. That makes "close and reopen" or "restart the store"
/// scenarios work unchanged: open as many stores or connections against <see cref="DataSource"/>
/// or <see cref="ConnectionString"/> as the test needs and they all see the same data.
/// </para>
/// <para>
/// Tests that need a physical file (WAL, file identity, lock files, size limits, backups) belong in
/// a <c>tests/integration/&lt;Project&gt;.Integration.Tests</c> project instead.
/// </para>
/// </remarks>
internal sealed class InMemorySqliteDatabase : IDisposable
{
    private readonly SqliteConnection _keeper;

    /// <summary>
    /// Creates and opens a new, uniquely named in-memory database.
    /// </summary>
    public InMemorySqliteDatabase()
    {
        DataSource = $"file:/bn-{Guid.NewGuid():N}?vfs=memdb";
        ConnectionString = $"Data Source={DataSource};Pooling=False";
        _keeper = new SqliteConnection(ConnectionString);
        _keeper.Open();
    }

    /// <summary>
    /// The data source to hand to stores that take a database path; they append their own options.
    /// </summary>
    public string DataSource { get; }

    /// <summary>
    /// An unpooled connection string for stores that take a connection string and for ad-hoc
    /// seeding or inspection connections in the test itself.
    /// </summary>
    public string ConnectionString { get; }

    /// <summary>
    /// Opens a new connection to this database. The caller owns and disposes it.
    /// </summary>
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        return connection;
    }

    /// <summary>
    /// Releases pooled handles the stores opened, then closes the keeper so the memory is freed.
    /// </summary>
    public void Dispose()
    {
        // Stores built from DataSource use pooled connections whose idle handles would otherwise keep
        // the database alive; clear only the pools keyed on this database's spellings.
        foreach (var connectionString in new[]
                 {
                     $"Data Source={DataSource}",
                     $"Data Source={DataSource};Mode=ReadWriteCreate",
                     $"Data Source={DataSource};Mode=ReadOnly",
                     new SqliteConnectionStringBuilder { DataSource = DataSource }.ToString(),
                     new SqliteConnectionStringBuilder { DataSource = DataSource, Mode = SqliteOpenMode.ReadWriteCreate }.ToString(),
                     new SqliteConnectionStringBuilder { DataSource = DataSource, Mode = SqliteOpenMode.ReadOnly }.ToString(),
                 })
        {
            using var owned = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(owned);
        }

        _keeper.Dispose();
    }
}
