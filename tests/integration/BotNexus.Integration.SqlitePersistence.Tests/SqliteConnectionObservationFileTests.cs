using System.Data;
using BotNexus.Persistence.Sqlite;
using Microsoft.Data.Sqlite;

namespace BotNexus.Integration.SqlitePersistence.Tests;

public sealed class SqliteConnectionObservationFileTests
{
    [Fact]
    public void Observation_failed_provider_open_without_open_event_is_not_counted()
    {
        var before = SqliteConnectionFactory.GetConnectionObservation();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".missing.db"),
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString();
        using var connection = SqliteConnectionFactory.Create(connectionString);
        Should.Throw<SqliteException>(() => connection.Open());
        connection.State.ShouldBe(ConnectionState.Closed);
        SqliteConnectionFactory.GetConnectionObservation().ShouldBe(before);
    }
}
