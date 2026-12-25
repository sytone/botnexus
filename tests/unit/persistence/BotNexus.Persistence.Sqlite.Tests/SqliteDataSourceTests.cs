namespace BotNexus.Persistence.Sqlite.Tests;

public sealed class SqliteDataSourceTests
{
    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=")]
    [InlineData("Data Source=store.db;Mode=Memory")]
    [InlineData("Data Source=file:/bn-test?vfs=memdb")]
    [InlineData("Data Source=file:/bn-test?vfs=memdb;Mode=ReadWriteCreate")]
    [InlineData("Data Source=file:shared?mode=memory&cache=shared")]
    [InlineData("Data Source=file::memory:")]
    public void IsInMemory_RecognisesEverySpellingWithoutADatabaseFile(string connectionString)
        => SqliteDataSource.IsInMemory(connectionString).ShouldBeTrue();

    [Theory]
    [InlineData("Data Source=store.db")]
    [InlineData("Data Source=C:\\data\\memory.db;Mode=ReadWriteCreate")]
    [InlineData("Data Source=/var/lib/botnexus/memdb.db")]
    [InlineData("Data Source=file:/var/lib/botnexus/store.db?cache=private")]
    public void IsInMemory_RejectsDatabaseFiles(string connectionString)
        => SqliteDataSource.IsInMemory(connectionString).ShouldBeFalse();
}
