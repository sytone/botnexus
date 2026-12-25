using BotNexus.Cli.Commands;
using Microsoft.Data.Sqlite;

namespace BotNexus.Cli.Integration.Tests.Commands;

/// <summary>
/// The CLI's diagnostic opener must treat the path as data and never create or alter a store.
/// </summary>
public sealed class ReadOnlySqliteTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("botnexus-readonly-sqlite-").FullName;

    [Fact]
    public void Open_PathContainingSemicolon_OpensThatFile()
    {
        var path = Path.Combine(_directory, "a;Mode=Memory.db");
        using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            seed.Open();
            using var create = seed.CreateCommand();
            create.CommandText = "CREATE TABLE marker (id INTEGER);";
            create.ExecuteNonQuery();
        }

        using var connection = ReadOnlySqlite.Open(path);
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'marker';";
            Convert.ToInt64(query.ExecuteScalar()).ShouldBe(1);
        }

        // Release only this test's pooled handle so the temp directory can be deleted.
        SqliteConnection.ClearPool(connection);
    }

    [Fact]
    public void Open_MissingDatabase_ThrowsWithoutCreatingAnything()
    {
        var path = Path.Combine(_directory, "missing.db");

        Should.Throw<SqliteException>(() => ReadOnlySqlite.Open(path));

        Directory.EnumerateFileSystemEntries(_directory).ShouldBeEmpty();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
