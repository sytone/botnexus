using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using BotNexus.Gateway.Tests.Sessions;
using Xunit.Abstractions;
using static BotNexus.Gateway.Tests.ToolInvocationSchemaProbes;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// File-backed half of the unit-project <c>ToolInvocationSchemaTests</c>: these cases measure
/// SQLite's temporary-file spill (cumulative temp writes and simultaneous logical EOF through the
/// observing VFS), which needs a physical main database rather than the in-memory memdb VFS.
/// </summary>
public sealed class ToolInvocationSchemaTests : IDisposable
{
    private readonly string _directoryPath = Path.Combine(AppContext.BaseDirectory, nameof(ToolInvocationSchemaTests), Guid.NewGuid().ToString("N"));
    private readonly InMemoryConversationStore _conversations = new();
    private string DatabasePath => Path.Combine(_directoryPath, "sessions.db");
    private string ConnectionString => $"Data Source={DatabasePath};Pooling=False";

    private readonly ITestOutputHelper _output;

    public ToolInvocationSchemaTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_directoryPath);
    }

    private SqliteSessionStore CreateStore() => new(ConnectionString, NullLogger<SqliteSessionStore>.Instance, _conversations);
    private async Task<SqliteConnection> OpenAsync() { var connection = new SqliteConnection(ConnectionString); await connection.OpenAsync(); return connection; }

    public void Dispose() { SqlitePoolCleanup.ClearPoolForConnectionString(ConnectionString); if(Directory.Exists(_directoryPath)) Directory.Delete(_directoryPath,true); }
    [Theory]
    [InlineData(512)]
    [InlineData(2048)]
    public async Task CleanupLegacyToolPayloads_CandidateReaderBoundsTemporaryWriteBytes(int invocationCount)
    {
        const int batchSize = 17;
        const int payloadBytes = 16384;
        const int cacheKibibytes = 64;
        // Allow multiple payload copies and record overhead per candidate, but never a
        // corpus-sized allowance. The largest seed has only 64 MiB of stored payloads.
        const long writeBudget = batchSize * (4L * payloadBytes + 4096);
        var store = CreateStore();
        var session = await store.GetOrCreateAsync(SessionId.From("scratch-cost"), AgentId.From("agent"));
        await store.SaveAsync(session);
        await using var connection = await OpenAsync();
        var handle = connection.Handle ?? throw new InvalidOperationException("SQLite connection must be open.");
        var sqliteVersion = SQLitePCL.raw.sqlite3_libversion_number();
        _output.WriteLine($"sqlite_version={sqliteVersion}, corpus={invocationCount}, window={batchSize}, payload_bytes={payloadBytes}, write_budget={writeBudget}");
        sqliteVersion.ShouldBe(3053003, "exercise the pinned SQLite 3.53.3 native library");

        // Probe support before allocating the corpus; unsupported native verbs fail, not skip.
        _ = ReadTemporaryWriteBytes(handle, reset: true);
        ReadTemporaryWriteBytes(handle).ShouldBe(0);
        await using (var configure = connection.CreateCommand())
        {
            // These settings belong only to this unpooled connection. main.cache_size
            // controls the external sorter's PMA threshold (subject to SQLite's minimum).
            // Do not use a nonexistent sorter pragma or process-global temp directory.
            configure.CommandText = $"PRAGMA temp_store=FILE; PRAGMA main.cache_size=-{cacheKibibytes}; PRAGMA threads=0;";
            await configure.ExecuteNonQueryAsync();
        }
        (await ScalarLongAsync(connection, "PRAGMA temp_store")).ShouldBe(1);
        (await ScalarLongAsync(connection, "PRAGMA main.cache_size")).ShouldBe(-cacheKibibytes);
        (await ScalarLongAsync(connection, "PRAGMA threads")).ShouldBe(0);
        _output.WriteLine($"temp_store=1, main_cache_kibibytes={cacheKibibytes}, sorter_threads=0");

        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                WITH RECURSIVE sequence(value) AS (
                    SELECT 1 UNION ALL SELECT value + 1 FROM sequence WHERE value < $count)
                INSERT INTO tool_invocations(session_id,tool_call_id,arguments_json,status,is_error,result_content,retention_state)
                SELECT 'scratch-cost','call-' || value,'{}','success',0,$payload,'hot' FROM sequence;
                INSERT INTO session_history(session_id,role,content,timestamp,tool_call_id,tool_args,message_kind,tool_invocation_id)
                SELECT session_id,'tool','start','a',tool_call_id,'{}','tool-start',id
                FROM tool_invocations ORDER BY id DESC;
                INSERT INTO session_history(session_id,role,content,timestamp,tool_call_id,message_kind,tool_invocation_id)
                SELECT session_id,'tool',$payload,'b',tool_call_id,'tool-result',id
                FROM tool_invocations ORDER BY id DESC;
                """;
            seed.Parameters.AddWithValue("$count", invocationCount);
            seed.Parameters.AddWithValue("$payload", new string('x', payloadBytes));
            await seed.ExecuteNonQueryAsync();
        }

        // Positive control: a computed order key prevents index-order streaming, and
        // returning content carries the payload into the whole-corpus sorter. Drain it
        // without retaining payloads in managed memory; a row count alone proves no spill.
        _ = ReadTemporaryWriteBytes(handle, reset: true);
        ReadTemporaryWriteBytes(handle).ShouldBe(0);
        var controlRows = 0;
        await using (var control = connection.CreateCommand())
        {
            control.CommandText = """
                SELECT content FROM session_history
                WHERE message_kind='tool-result'
                ORDER BY -tool_invocation_id
                """;
            await using var reader = await control.ExecuteReaderAsync();
            while (await reader.ReadAsync()) controlRows++;
        }
        var controlWriteBytes = ReadTemporaryWriteBytes(handle);
        var controlDiagnostic = $"sqlite_version={sqliteVersion}, corpus={invocationCount}, control_rows={controlRows}, control_write_bytes={controlWriteBytes}, write_budget={writeBudget}";
        _output.WriteLine(controlDiagnostic);
        controlRows.ShouldBe(invocationCount, controlDiagnostic);
        controlWriteBytes.ShouldBeGreaterThan(writeBudget,
            "the payload sorter must actually spill, proving the temporary-write observer is live; " + controlDiagnostic);

        // sqlite3_db_status returns the pre-reset value. Verify both that value and a
        // fresh zero before measuring only the exact production ReadCandidateWindow.
        ReadTemporaryWriteBytes(handle, reset: true).ShouldBe(controlWriteBytes, controlDiagnostic);
        ReadTemporaryWriteBytes(handle).ShouldBe(0, controlDiagnostic);
        var readWindow = typeof(LegacyToolPayloadCleanup).GetMethod("ReadCandidateWindow",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        readWindow.ShouldNotBeNull();
        var window = readWindow.Invoke(null, [connection, batchSize, 0L]);
        var firstWindowWriteBytes = ReadTemporaryWriteBytes(handle);
        var candidates = window as System.Collections.ICollection
            ?? throw new InvalidOperationException("Candidate reader must return a collection.");
        var diagnostic = $"sqlite_version={sqliteVersion}, corpus={invocationCount}, window={batchSize}, control_write_bytes={controlWriteBytes}, first_window_write_bytes={firstWindowWriteBytes}, write_budget={writeBudget}";
        _output.WriteLine(diagnostic);
        candidates.Count.ShouldBe(batchSize, diagnostic);
        firstWindowWriteBytes.ShouldBeLessThanOrEqualTo(writeBudget,
            "candidate discovery must bound temporary-file write bytes independently of corpus size; " + diagnostic);

        _ = ReadTemporaryWriteBytes(handle, reset: true);
        ReadTemporaryWriteBytes(handle).ShouldBe(0, diagnostic);
        window = readWindow.Invoke(null, [connection, batchSize, (long)invocationCount - 1]);
        var cursorWriteBytes = ReadTemporaryWriteBytes(handle);
        var finalCandidates = window as System.Collections.ICollection
            ?? throw new InvalidOperationException("Candidate reader must return a collection.");
        var cursorDiagnostic = $"corpus={invocationCount}, cursor={invocationCount - 1}, cursor_write_bytes={cursorWriteBytes}, write_budget={4L * payloadBytes + 4096}";
        _output.WriteLine(cursorDiagnostic);
        finalCandidates.Count.ShouldBe(1, cursorDiagnostic);
        cursorWriteBytes.ShouldBeLessThanOrEqualTo(4L * payloadBytes + 4096,
            "the cursor must not spill payloads from earlier candidates; " + cursorDiagnostic);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(2048)]
    public async Task CleanupLegacyToolPayloads_CandidateReaderBoundsTemporaryLogicalHighwater(int invocationCount)
    {
        const int batchSize = 17;
        const int payloadBytes = 16384;
        const int cacheKibibytes = 64;
        // Simultaneous logical EOF is independent of cumulative temporary writes and
        // physical allocation. Both allowances depend on the window, never the corpus.
        const long candidateBudget = 4L * payloadBytes + 4096; // 69,632 bytes.
        const long windowBudget = batchSize * candidateBudget; // 1,183,744 bytes.
        var store = CreateStore();
        var session = await store.GetOrCreateAsync(SessionId.From("logical-scratch-cost"), AgentId.From("agent"));
        await store.SaveAsync(session);
        using var observer = new TemporaryFileLogicalFootprintVfs();
        using (var lease = observer.OpenConnection(DatabasePath))
        {
            // Trusted borrow: all commands/readers and native observations stay inside
            // this lease. Only the lease owns connection disposal; no raw resources escape.
            var connection = lease.Connection;
            observer.VerifySameNativeLibrary(connection);
            var handle = connection.Handle ?? throw new InvalidOperationException("SQLite connection must be open.");
            var sqliteVersion = SQLitePCL.raw.sqlite3_libversion_number();
            sqliteVersion.ShouldBe(3053003, "exercise the pinned SQLite 3.53.3 native library");
            _ = ReadTemporaryWriteBytes(handle, reset: true);
            ReadTemporaryWriteBytes(handle).ShouldBe(0);
            await using (var configure = connection.CreateCommand())
            {
                configure.CommandText = $"PRAGMA temp_store=FILE; PRAGMA main.cache_size=-{cacheKibibytes}; PRAGMA threads=0;";
                await configure.ExecuteNonQueryAsync();
            }
            (await ScalarLongAsync(connection, "PRAGMA temp_store")).ShouldBe(1);
            (await ScalarLongAsync(connection, "PRAGMA main.cache_size")).ShouldBe(-cacheKibibytes);
            (await ScalarLongAsync(connection, "PRAGMA threads")).ShouldBe(0);
            _output.WriteLine($"sqlite_version={sqliteVersion}, corpus={invocationCount}, window={batchSize}, payload_bytes={payloadBytes}, temp_store=1, main_cache_kibibytes={cacheKibibytes}, sorter_threads=0");

            await using (var seed = connection.CreateCommand())
            {
                seed.CommandText = """
                    WITH RECURSIVE sequence(value) AS (
                        SELECT 1 UNION ALL SELECT value + 1 FROM sequence WHERE value < $count)
                    INSERT INTO tool_invocations(session_id,tool_call_id,arguments_json,status,is_error,result_content,retention_state)
                    SELECT 'logical-scratch-cost','call-' || value,'{}','success',0,$payload,'hot' FROM sequence;
                    INSERT INTO session_history(session_id,role,content,timestamp,tool_call_id,tool_args,message_kind,tool_invocation_id)
                    SELECT session_id,'tool','start','a',tool_call_id,'{}','tool-start',id
                    FROM tool_invocations ORDER BY id DESC;
                    INSERT INTO session_history(session_id,role,content,timestamp,tool_call_id,message_kind,tool_invocation_id)
                    SELECT session_id,'tool',$payload,'b',tool_call_id,'tool-result',id
                    FROM tool_invocations ORDER BY id DESC;
                    """;
                seed.Parameters.AddWithValue("$count", invocationCount);
                seed.Parameters.AddWithValue("$payload", new string('x', payloadBytes));
                await seed.ExecuteNonQueryAsync();
            }

            observer.EnsureValid();
            observer.CurrentOpenTemporaryLogicalBytes.ShouldBe(0);
            observer.ScratchCloseCount.ShouldBe(observer.ScratchOpenCount);
            observer.Reset();
            _ = ReadTemporaryWriteBytes(handle, reset: true);
            ReadTemporaryWriteBytes(handle).ShouldBe(0);
            observer.PeakOpenTemporaryLogicalBytes.ShouldBe(0);
            var controlRows = 0;
            await using (var control = connection.CreateCommand())
            {
                // Deliberately non-index order, carrying payload through a real sorter.
                // This is a spill control, not a copy of the production candidate SQL.
                control.CommandText = """
                    SELECT content FROM session_history
                    WHERE message_kind='tool-result'
                    ORDER BY -tool_invocation_id
                    """;
                await using var reader = await control.ExecuteReaderAsync();
                while (await reader.ReadAsync()) controlRows++;
            }
            observer.EnsureValid();
            var controlWrites = ReadTemporaryWriteBytes(handle);
            var controlPeak = observer.PeakOpenTemporaryLogicalBytes;
            var controlDiagnostic = $"phase=spill-control, sqlite_version={sqliteVersion}, corpus={invocationCount}, window={batchSize}, cursor=none, rows={controlRows}, cumulative_temporary_write_bytes={controlWrites}, peak_open_temporary_logical_bytes={controlPeak}, current_open_temporary_logical_bytes={observer.CurrentOpenTemporaryLogicalBytes}, scratch_opens={observer.ScratchOpenCount}, scratch_closes={observer.ScratchCloseCount}, flags={string.Join(',', observer.ScratchFlags)}, budget={windowBudget}";
            _output.WriteLine(controlDiagnostic);
            controlRows.ShouldBe(invocationCount, controlDiagnostic);
            observer.ScratchOpenCount.ShouldBeGreaterThan(0, controlDiagnostic);
            controlPeak.ShouldBeGreaterThan(windowBudget,
                "the logical EOF observer must detect a real whole-corpus spill; " + controlDiagnostic);
            controlWrites.ShouldBeGreaterThan(windowBudget,
                "the independent cumulative-write counter must detect the same spill; " + controlDiagnostic);
            observer.CurrentOpenTemporaryLogicalBytes.ShouldBe(0, controlDiagnostic);
            observer.ScratchCloseCount.ShouldBe(observer.ScratchOpenCount, controlDiagnostic);

            var readWindow = typeof(LegacyToolPayloadCleanup).GetMethod("ReadCandidateWindow",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            readWindow.ShouldNotBeNull();
            var statements = new List<string>();
            var priorWrites = controlWrites;
            foreach (var (cursor, expectedRows, budget) in new[]
            {
                (0L, batchSize, windowBudget),
                ((long)invocationCount - 1, 1, candidateBudget),
                ((long)invocationCount, 0, candidateBudget)
            })
            {
                // Reset only after every scratch file has closed. Prove a clean epoch
                // separately for logical residency and the cumulative-write counter.
                observer.EnsureValid();
                observer.CurrentOpenTemporaryLogicalBytes.ShouldBe(0);
                observer.ScratchCloseCount.ShouldBe(observer.ScratchOpenCount);
                observer.Reset();
                observer.PeakOpenTemporaryLogicalBytes.ShouldBe(0);
                observer.ScratchOpenCount.ShouldBe(0);
                observer.ScratchCloseCount.ShouldBe(0);
                ReadTemporaryWriteBytes(handle, reset: true).ShouldBe(priorWrites);
                ReadTemporaryWriteBytes(handle).ShouldBe(0);

                object? window;
                SQLitePCL.raw.sqlite3_trace(handle,
                    new SQLitePCL.strdelegate_trace((_, sql) => statements.Add(sql)), null);
                try
                {
                    // Execute the actual private reader, never a copied SQL approximation.
                    window = readWindow.Invoke(null, [connection, batchSize, cursor]);
                }
                finally
                {
                    SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null);
                }
                var candidates = window as System.Collections.ICollection
                    ?? throw new InvalidOperationException("Candidate reader must return a collection.");
                observer.EnsureValid();
                var writes = ReadTemporaryWriteBytes(handle);
                var peak = observer.PeakOpenTemporaryLogicalBytes;
                var diagnostic = $"phase=actual-reader, sqlite_version={sqliteVersion}, corpus={invocationCount}, window={batchSize}, cursor={cursor}, rows={candidates.Count}, cumulative_temporary_write_bytes={writes}, peak_open_temporary_logical_bytes={peak}, current_open_temporary_logical_bytes={observer.CurrentOpenTemporaryLogicalBytes}, scratch_opens={observer.ScratchOpenCount}, scratch_closes={observer.ScratchCloseCount}, flags={string.Join(',', observer.ScratchFlags)}, budget={budget}";
                _output.WriteLine(diagnostic);
                candidates.Count.ShouldBe(expectedRows, diagnostic);
                peak.ShouldBeLessThanOrEqualTo(budget,
                    "candidate discovery must bound simultaneous temporary logical EOF before payload aggregation; " + diagnostic);
                writes.ShouldBeLessThanOrEqualTo(budget,
                    "cumulative temporary writes remain a separate bounded metric; " + diagnostic);
                observer.CurrentOpenTemporaryLogicalBytes.ShouldBe(0, diagnostic);
                observer.ScratchCloseCount.ShouldBe(observer.ScratchOpenCount, diagnostic);
                priorWrites = writes;
            }

            // Explain only after all measured epochs; use the exact traced production
            // statements, so diagnostics cannot silently drift to a test-owned query.
            statements.Count.ShouldBe(3);
            foreach (var statement in statements)
            {
                var plan = await ReadStringsAsync(connection, "EXPLAIN QUERY PLAN " + statement, ordinal: 3);
                _output.WriteLine($"sqlite_version={sqliteVersion}, corpus={invocationCount}, actual production statement: {statement}; plan: {string.Join("; ", plan)}");
            }
        }
        observer.ActiveConnectionCount.ShouldBe(0);
        observer.OpenFileCount.ShouldBe(0);
        observer.EnsureValid();
    }

    private long ReadTemporaryWriteBytes(SQLitePCL.sqlite3 handle, bool reset = false)
    {
        // SQLITE_DBSTATUS_TEMPBUF_SPILL=13 reports cumulative temporary-file WRITE
        // BYTES, not peak allocation or page counts; its high-water value is always 0.
        // https://www.sqlite.org/c3ref/c_dbstatus%20options.html
        // The managed raw binding uses 32-bit outputs (SQLite masks to 31 bits).
        // Keep this fixture's cumulative writes far below 2 GiB to avoid truncation.
        const int temporaryBufferSpill = 13;
        var rc = SQLitePCL.raw.sqlite3_db_status(handle, temporaryBufferSpill,
            out var current, out var highwater, reset ? 1 : 0);
        var diagnostic = $"dbstatus_verb={temporaryBufferSpill}, rc={rc}, current_write_bytes={current}, highwater={highwater}, reset={(reset ? 1 : 0)}";
        _output.WriteLine(diagnostic);
        rc.ShouldBe(SQLitePCL.raw.SQLITE_OK, "the pinned native library must support the temporary-write counter; " + diagnostic);
        highwater.ShouldBe(0, diagnostic);
        current.ShouldBeGreaterThanOrEqualTo(0, diagnostic);
        return current;
    }
}
