using Microsoft.Data.Sqlite;

namespace BotNexus.Testing;

internal sealed class SqliteMemoryDatabase : IDisposable
{
    private readonly SqliteConnection _keeper;

    public SqliteMemoryDatabase(string name)
    {
        var dataSource = $"{name}_{Guid.NewGuid():N}";
        DataSource = dataSource;
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dataSource,
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();

        _keeper = new SqliteConnection(ConnectionString);
        _keeper.Open();
    }

    public string DataSource { get; }

    public string ConnectionString { get; }

    public void Dispose() => _keeper.Dispose();
}
