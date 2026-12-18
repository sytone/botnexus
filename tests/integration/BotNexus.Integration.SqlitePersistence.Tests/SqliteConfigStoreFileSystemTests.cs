using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;

namespace BotNexus.Integration.SqlitePersistence.Tests;

public sealed class SqliteConfigStoreFileSystemTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"botnexus-config-store-{Guid.NewGuid():N}.db");

    private SqliteConfigStore CreateStore() => new($"Data Source={_databasePath}");

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolFor(_databasePath);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task CreatingTheStore_NarrowsTheDatabaseFileToOwnerOnly()
    {
        await CreateStore().WriteDocumentAsync(JsonNode.Parse(
            """{ "providers": { "openai": { "apiKey": "test-api-key" } } }""")!.AsObject());

        File.Exists(_databasePath).ShouldBeTrue("the store must have created its database file");
        SecureFilePermissions.IsReadableByOthers(new FileSystem(), _databasePath).ShouldBeFalse(
            "config.db holds every provider API key and channel bot token, so it must be owner-only " +
            "just like config.json (#2392, #3414). If this fails, the RestrictToOwner call has been " +
            "removed from SqliteConfigStore and enabling the config store silently writes a " +
            "world-readable copy of every platform secret.");
    }

    [Fact]
    public async Task WritingToTheStore_NarrowsTheWalAndShmSidecars()
    {
        var store = CreateStore();
        await store.WriteDocumentAsync(JsonNode.Parse(
            """{ "providers": { "openai": { "apiKey": "test-api-key" } } }""")!.AsObject());
        await store.ApplyChangesAsync(new ConfigChangeSet(
            [new ConfigEntry("providers.openai.apiKey", ConfigValueState.Value, "\"test-api-key-rotated\"")],
            []));

        var fileSystem = new FileSystem();
        var inspected = 0;
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = _databasePath + suffix;
            if (!File.Exists(sidecar))
                continue;

            inspected++;
            SecureFilePermissions.IsReadableByOthers(fileSystem, sidecar).ShouldBeFalse(
                $"'{Path.GetFileName(sidecar)}' carries recently written configuration pages, so it " +
                "must be owner-only alongside config.db itself (#3414).");
        }

        inspected.ShouldBeGreaterThan(
            0,
            "Non-vacuity: WAL mode is enabled by the store, so at least one sidecar must exist after " +
            "two writes. If none do, this test is asserting nothing.");
    }
}
