using Microsoft.Data.Sqlite;
using Moq;

namespace BotNexus.Persistence.Sqlite.Tests;

/// <summary>
/// Journal-mode decisions that need no database file; the file-backed WAL behaviour lives in
/// BotNexus.Persistence.Sqlite.Integration.Tests.
/// </summary>
public sealed class SqliteWalMaintenanceTests
{
    [Fact]
    public void JournalModeResult_MismatchedEffectiveMode_SurfacesNotApplied()
    {
        // In-memory databases cannot enter WAL - SQLite reports "memory". Verify the result's
        // Applied flag correctly reports the mismatch that drives the warning log path.
        var result = new JournalModeResult(
            RequestedMode: "wal",
            EffectiveMode: "memory",
            IsNetworkPath: false,
            WalAutocheckpoint: 1000);

        result.Applied.ShouldBeFalse();
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=file:/bn-wal-test?vfs=memdb")]
    public async Task ApplyJournalMode_InMemoryDatabase_KeepsMemoryJournalWithoutConsultingThePath(string connectionString)
    {
        // An in-memory database has no file to journal: requesting WAL would only be reported as a
        // failed mode, and the path argument is not a file the network detector could judge.
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var detector = new Mock<INetworkPathDetector>(MockBehavior.Strict);
        var helper = new SqliteWalMaintenance(detector.Object);

        var result = await helper.ApplyJournalModeAsync(connection, connection.DataSource);

        result.RequestedMode.ShouldBe("memory");
        result.EffectiveMode.ShouldBe("memory");
        result.Applied.ShouldBeTrue();
        result.WalAutocheckpoint.ShouldBeNull();
    }
}
