using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;

namespace BotNexus.Gateway.Integration.Tests.Sessions;

/// <summary>
/// File-database capacity capture split from the unit-project class; it needs a physical main
/// database so page metadata and volume probing reflect a real file.
/// </summary>
public sealed class SqliteCapacityDiagnosticsTests
{
    [Fact]
    public void Capture_FileDatabaseAndUnavailableVolume_PreservesMetadataAndUnknownTemp()
    {
        var path = Path.Combine(Path.GetTempPath(), $"capacity-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE fixture(value BLOB); PRAGMA temp_store=FILE";
            command.ExecuteNonQuery();
            var calls = 0;
            var observation = SqliteCapacityDiagnostics.Capture(connection, _ =>
            {
                calls++;
                throw new IOException("sensitive path");
            });
            calls.ShouldBe(1);
            (observation.PageCount > 0).ShouldBeTrue();
            observation.TempStore.ShouldBe(1);
            observation.MainVolumeAvailableBytes.ShouldBeNull();
            observation.TempVolumeAvailableBytes.ShouldBeNull();
            observation.PageLimitObserved.ShouldBeFalse();
        }
        finally { File.Delete(path); }
    }
}
