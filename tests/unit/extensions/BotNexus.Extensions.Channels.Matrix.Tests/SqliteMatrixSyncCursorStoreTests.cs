namespace BotNexus.Extensions.Channels.Matrix.Tests;

public sealed class SqliteMatrixSyncCursorStoreTests : IDisposable
{
    private readonly InMemorySqliteDatabase _db = new();

    [Fact]
    public async Task SetAsync_ThenGetAsync_ReturnsTheLatestTokenPerAccount()
    {
        var store = new SqliteMatrixSyncCursorStore(_db.DataSource);

        (await store.GetAsync("agent", "main")).ShouldBeNull();

        await store.SetAsync("agent", "main", "s1");
        await store.SetAsync("agent", "main", "s2");
        await store.SetAsync("agent", "other", "o1");

        (await store.GetAsync("agent", "main")).ShouldBe("s2");
        (await store.GetAsync("agent", "other")).ShouldBe("o1");
    }

    public void Dispose() => _db.Dispose();
}
