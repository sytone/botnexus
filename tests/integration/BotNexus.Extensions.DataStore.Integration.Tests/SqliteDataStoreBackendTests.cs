using BotNexus.Extensions.DataStore;
using Shouldly;

namespace BotNexus.Extensions.DataStore.Integration.Tests;

/// <summary>
/// Tests for <see cref="SqliteDataStoreBackend"/> behaviour that depends on a database file on disk.
/// The size limit is measured against the file length, so an in-memory database never trips it.
/// </summary>
public sealed class SqliteDataStoreBackendTests : IDisposable
{
    private readonly string _dbDir = Path.Combine(Path.GetTempPath(), $"ds-test-{Guid.NewGuid():N}");
    private SqliteDataStoreBackend? _backend;

    private string DbPath => Path.Combine(_dbDir, ".store", "agent-data.db");

    public void Dispose()
    {
        _backend?.Dispose();
        SqlitePoolCleanup.ClearPoolFor(DbPath);
        if (Directory.Exists(_dbDir)) Directory.Delete(_dbDir, recursive: true);
    }

    [Fact]
    public async Task Ingest_WhenExceedsSizeLimit_ReturnsError()
    {
        // Use a very small size limit (1 byte) to force failure after any write
        _backend = new SqliteDataStoreBackend(DbPath, maxSizeBytes: 1);
        var json = """[{"id":1,"name":"Alice"}]""";

        var result = await _backend.IngestAsync("users", json);

        result.Success.ShouldBeFalse();
        (result.Error ?? string.Empty).ShouldContain("exceeds limit");
    }
}
