using Microsoft.Data.Sqlite;
using Xunit.Abstractions;
using BotNexus.Gateway.Tests.Sessions;

namespace BotNexus.Gateway.Integration.Tests.Sessions;

/// <summary>
/// File-backed observing-VFS cases split from the unit-project class: they open (or fail to open) a
/// physical main database so main-file and scratch-file lifetimes can be told apart.
/// </summary>
public sealed class TemporaryFileLogicalFootprintVfsTests(ITestOutputHelper output)
{
    [Fact]
    public void NativeVfs_FailedMainOpen_LeavesNoFileOrScratchLifetime()
    {
        using var vfs = new TemporaryFileLogicalFootprintVfs();
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.db");
        Should.Throw<SqliteException>(() => vfs.OpenConnection(missing));
        vfs.ActiveConnectionCount.ShouldBe(0);
        vfs.OpenFileCount.ShouldBe(0);
        vfs.ScratchOpenCount.ShouldBe(0);
        vfs.EnsureValid();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeVfs_LiveOwnedConnection_RefusesEarlyDisposalAndClosesIdempotently(bool memory)
    {
        var path = memory ? ":memory:" : Path.Combine(Path.GetTempPath(), $"vfs-lease-{Guid.NewGuid():N}.db");
        using var vfs = new TemporaryFileLogicalFootprintVfs();
        try
        {
            var originalDefault = vfs.DefaultVfsPointer;
            var lease = vfs.OpenConnection(path);
            try
            {
                vfs.ActiveConnectionCount.ShouldBe(1);
                if (memory) vfs.OpenFileCount.ShouldBe(0);
                Should.Throw<InvalidOperationException>(vfs.Dispose).Message.ShouldContain("active_connections=1");
                // Rejected disposal must leave callbacks/library usable, not just roots.
                using (var command = lease.Connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA temp_store=FILE; PRAGMA cache_size=-64; PRAGMA threads=0; CREATE TABLE p(id INTEGER PRIMARY KEY, value TEXT); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<512) INSERT INTO p SELECT i,hex(zeroblob(8192)) FROM n;";
                    command.ExecuteNonQuery();
                    command.CommandText = "SELECT value FROM p ORDER BY -id";
                    using var reader = command.ExecuteReader();
                    var rows = 0;
                    while (reader.Read()) rows++;
                    rows.ShouldBe(512);
                    Should.Throw<InvalidOperationException>(lease.Dispose).Message.ShouldContain("reader");
                    vfs.ActiveConnectionCount.ShouldBe(1);
                }
                vfs.ScratchOpenCount.ShouldBeGreaterThan(0);
                vfs.DefaultVfsPointer.ShouldBe(originalDefault);
                using var ordinary = new SqliteConnection("Data Source=:memory:;Pooling=False");
                ordinary.Open();
                vfs.ReadConnectionVfsPointer(ordinary).ShouldBe(originalDefault);
                vfs.ReadConnectionVfsPointer(lease.Connection).ShouldNotBe(originalDefault);
            }
            finally { lease.Dispose(); }
            lease.Dispose();
            vfs.ActiveConnectionCount.ShouldBe(0);
            vfs.OpenFileCount.ShouldBe(0);
            Should.Throw<ObjectDisposedException>(() => _ = lease.Connection);
            vfs.Dispose();
            vfs.Dispose();
            Should.Throw<ObjectDisposedException>(() => vfs.OpenConnection(":memory:"));
        }
        finally { if (!memory) File.Delete(path); }
    }

    [Theory]
    [InlineData(512)]
    [InlineData(2048)]
    public void NativeVfs_PayloadSorter_ObservesSpillAndClosesEveryHandle(int count)
    {
        var path = Path.Combine(Path.GetTempPath(), $"scratch-observer-{Guid.NewGuid():N}.db");
        using var vfs = new TemporaryFileLogicalFootprintVfs();
        try
        {
            using (var lease = vfs.OpenConnection(path))
            {
                var connection = lease.Connection;
                vfs.VerifySameNativeLibrary(connection);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA temp_store=FILE; PRAGMA main.cache_size=-64; PRAGMA threads=0; CREATE TABLE payloads(id INTEGER PRIMARY KEY, value TEXT NOT NULL);";
                    command.ExecuteNonQuery();
                    command.CommandText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<$count) INSERT INTO payloads SELECT i,$payload FROM n";
                    command.Parameters.AddWithValue("$count", count);
                    command.Parameters.AddWithValue("$payload", new string('x', 16384));
                    command.ExecuteNonQuery();
                }
                using (var settings = connection.CreateCommand())
                {
                    settings.CommandText = "PRAGMA temp_store";
                    Convert.ToInt64(settings.ExecuteScalar()).ShouldBe(1);
                    settings.CommandText = "PRAGMA main.cache_size";
                    Convert.ToInt64(settings.ExecuteScalar()).ShouldBe(-64);
                    settings.CommandText = "PRAGMA threads";
                    Convert.ToInt64(settings.ExecuteScalar()).ShouldBe(0);
                }
                // Seeding writes main DB/journal only, never classified as scratch.
                vfs.ScratchOpenCount.ShouldBe(0);
                vfs.Reset();
                var handle = connection.Handle ?? throw new InvalidOperationException("Connection is not open.");
                SQLitePCL.raw.sqlite3_db_status(handle, 13, out _, out _, 1).ShouldBe(SQLitePCL.raw.SQLITE_OK);
                var rows = 0;
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT value FROM payloads ORDER BY -id";
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) rows++;
                }
                rows.ShouldBe(count);
                vfs.EnsureValid();
                vfs.ScratchOpenCount.ShouldBeGreaterThan(0);
                SQLitePCL.raw.sqlite3_db_status(handle, 13, out var writeBytes, out var highwater, 0).ShouldBe(SQLitePCL.raw.SQLITE_OK);
                highwater.ShouldBe(0);
                writeBytes.ShouldBeGreaterThan(17 * (4 * 16384 + 4096));
                vfs.PeakOpenTemporaryLogicalBytes.ShouldBeGreaterThan(17L * (4 * 16384 + 4096));
                vfs.CurrentOpenTemporaryLogicalBytes.ShouldBe(0);
                vfs.ScratchCloseCount.ShouldBe(vfs.ScratchOpenCount);
                output.WriteLine($"corpus={count}; version={SQLitePCL.raw.sqlite3_libversion_number()}; peak_open_temporary_logical_bytes={vfs.PeakOpenTemporaryLogicalBytes}; scratch_opens={vfs.ScratchOpenCount}; cumulative_temporary_write_bytes={writeBytes}; flags={string.Join(',', vfs.ScratchFlags)}");
            }
            vfs.OpenFileCount.ShouldBe(0);
            vfs.EnsureValid();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
