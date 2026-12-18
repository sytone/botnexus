using Microsoft.Data.Sqlite;

namespace BotNexus.Testing;

internal sealed class SqliteMemoryDatabase : IDisposable
{
    private readonly SqliteConnection _keeper;

    public SqliteMemoryDatabase(string name)
    {
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"{name}_{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();

        _keeper = new SqliteConnection(ConnectionString);
        _keeper.Open();
    }

    public string ConnectionString { get; }

    public void Dispose() => _keeper.Dispose();
}
