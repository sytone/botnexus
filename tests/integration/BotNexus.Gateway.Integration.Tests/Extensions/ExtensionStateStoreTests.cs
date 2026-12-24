using BotNexus.Gateway.Extensions;
using Microsoft.Data.Sqlite;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Integration.Tests.Extensions;

/// <summary>
/// File-backed coverage for <see cref="SqliteExtensionStateStore"/>: initialization must create the
/// database's parent directory on disk, which an in-memory database cannot observe.
/// </summary>
public sealed class ExtensionStateStoreTests
{
    [Fact]
    public async Task Sqlite_InitializeAsync_CreatesDirectoryAndTable()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), "botnexus-ext-state-tests", Guid.NewGuid().ToString("N"));
        var dbPath = Path.Combine(tempDirectory, "extension-state.db");
        try
        {
            var store = new SqliteExtensionStateStore(dbPath, new FileSystem());
            await store.InitializeAsync();

            Assert.True(Directory.Exists(tempDirectory));

            await using var connection = new SqliteConnection($"Data Source={dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";

            var tables = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));

            Assert.Contains("extension_state", tables);
        }
        finally
        {
            SqlitePoolCleanup.ClearPoolFor(dbPath);
            try
            {
                if (Directory.Exists(tempDirectory))
                    Directory.Delete(tempDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; the unique temp path prevents cross-test contamination.
            }
        }
    }
}
