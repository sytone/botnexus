using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite;

/// <summary>
/// The one rule for whether a SQLite connection string names a database file. Stores consult it
/// before file-only work - creating the parent directory, choosing a journal mode, registering for
/// WAL checkpoints, or demanding durability - so an in-memory database is never mistaken for a path.
/// </summary>
public static class SqliteDataSource
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="connectionString"/> has no database file:
    /// <c>:memory:</c>, <c>Mode=Memory</c>, an empty data source (SQLite's private temporary
    /// database), or a <c>file:</c> URI that selects <c>vfs=memdb</c> or <c>mode=memory</c>.
    /// </summary>
    /// <remarks>
    /// A named <c>memdb</c> URI such as <c>file:/name?vfs=memdb</c> is the shape tests use to share
    /// one in-memory database across connections with ordinary file-style locking.
    /// </remarks>
    public static bool IsInMemory(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.Memory)
            return true;

        var source = builder.DataSource.Trim();
        if (source.Length == 0 || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return false;

        var queryStart = source.IndexOf('?');
        var path = queryStart < 0 ? source[5..] : source[5..queryStart];
        if (path.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            return true;

        return queryStart >= 0 && source[(queryStart + 1)..].Split('&').Any(parameter =>
            parameter.Equals("vfs=memdb", StringComparison.OrdinalIgnoreCase)
            || parameter.Equals("mode=memory", StringComparison.OrdinalIgnoreCase));
    }
}
