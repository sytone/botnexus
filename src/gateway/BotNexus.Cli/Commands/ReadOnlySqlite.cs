using Microsoft.Data.Sqlite;

namespace BotNexus.Cli.Commands;

/// <summary>
/// Opens a BotNexus database for CLI inspection without any write side effects.
/// </summary>
/// <remarks>
/// Deliberately bypasses <c>SqliteConnectionFactory</c>: its open policy verifies store identity,
/// enforces foreign-key integrity and writes a validation receipt beside the database, none of which a
/// diagnostic read may do against a live or damaged store.
/// </remarks>
internal static class ReadOnlySqlite
{
    /// <summary>Returns an open read-only connection to <paramref name="path"/>; the caller disposes it.</summary>
    public static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
