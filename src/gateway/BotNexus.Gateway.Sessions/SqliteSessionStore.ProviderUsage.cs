using System.Diagnostics;
using BotNexus.Accounting;
using BotNexus.Persistence.Sqlite;
using Microsoft.Extensions.Logging;
using BotNexus.Domain.Primitives;
using Microsoft.Data.Sqlite;

namespace BotNexus.Gateway.Sessions;

public sealed partial class SqliteSessionStore : IProviderUsageStore
{
    private readonly int _providerUsageCapacity;

    private const string CreateWriterTable = """
        CREATE TABLE IF NOT EXISTS provider_usage_writers (
            writer_id TEXT PRIMARY KEY,
            process_id INTEGER NOT NULL,
            started_ticks INTEGER NOT NULL
        );
        """;

    private static async Task EnsureProviderUsageSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        // Only newly inserted sessions have known coverage. Pre-migration rows have no state;
        // their first append creates incomplete state without reading or rewriting history.
        command.CommandText = CreateWriterTable + """
            CREATE TABLE IF NOT EXISTS provider_usage_state (
                session_id TEXT PRIMARY KEY,
                evicted INTEGER NOT NULL DEFAULT 0,
                lost INTEGER NOT NULL DEFAULT 0,
                incomplete INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS provider_attempt_usage (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                attempt_id TEXT NOT NULL UNIQUE,
                recorded_ticks INTEGER NOT NULL,
                parent_id TEXT, run_id TEXT, provider TEXT, model_id TEXT,
                purpose INTEGER NOT NULL, outcome INTEGER NOT NULL,
                inclusive INTEGER, input INTEGER, output INTEGER, cache_read INTEGER,
                cache_write INTEGER, reasoning INTEGER, total INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_provider_usage_session_sequence
                ON provider_attempt_usage(session_id, sequence);
            CREATE TRIGGER IF NOT EXISTS start_session_provider_usage AFTER INSERT ON sessions
            BEGIN
                INSERT INTO provider_usage_state(session_id) VALUES(NEW.id) ON CONFLICT DO NOTHING;
            END;
            CREATE TRIGGER IF NOT EXISTS delete_session_provider_usage AFTER DELETE ON sessions
            BEGIN
                DELETE FROM provider_attempt_usage WHERE session_id = OLD.id;
                DELETE FROM provider_usage_state WHERE session_id = OLD.id;
            END;
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await RecoverProviderUsageWritersAsync(connection, ct).ConfigureAwait(false);
    }

    // A writer can lose a queued observation before its owner is known. While it is open,
    // reads are provisional. On an unclean exit only sessions already present at recovery
    // inherit that uncertainty; no synthetic attempt or count is added.
    private const int MaxProviderUsageWriters = 128;
    private const string MarkCoverageGap = "UPDATE provider_usage_state SET incomplete = 1 WHERE incomplete = 0";

    private SqliteConnection CreateWriterConnection()
    {
        var connection = SqliteConnectionFactory.Create(_connectionString, 2000);
        connection.DefaultTimeout = 2;
        return connection;
    }

    /// <inheritdoc />
    public void BeginProviderUsageWriter(Guid writerId)
    {
        // Dispatch needs a committed marker, not session migrations or transcript backfill.
        // Leave full initialization (including ordinary restart recovery) to first store use.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var process = Process.GetCurrentProcess();
        using var connection = CreateWriterConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = CreateWriterTable;
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT INTO provider_usage_writers(writer_id, process_id, started_ticks)
            SELECT $writer, $pid, $started WHERE (SELECT count(*) FROM provider_usage_writers) < $limit;
            """;
        command.Parameters.AddWithValue("$writer", writerId.ToString("N"));
        command.Parameters.AddWithValue("$pid", process.Id);
        command.Parameters.AddWithValue("$started", process.StartTime.ToUniversalTime().Ticks);
        command.Parameters.AddWithValue("$limit", MaxProviderUsageWriters);
        deadline.Token.ThrowIfCancellationRequested();
        if (command.ExecuteNonQuery() == 1) return;

        // A run of crashes before first store use must not permanently exhaust admission.
        // Retry the atomic capped insert once; a competing writer may claim the freed slot.
        RecoverProviderUsageWritersAsync(connection, deadline.Token).GetAwaiter().GetResult();
        deadline.Token.ThrowIfCancellationRequested();
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Provider accounting writer registration failed.");
    }

    /// <inheritdoc />
    public async Task EndProviderUsageWriterAsync(Guid writerId, bool confirmed, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = CreateWriterConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var bootstrap = connection.CreateCommand();
        bootstrap.CommandText = CreateWriterTable;
        await bootstrap.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await RetireWriterAsync(connection, writerId.ToString("N"), confirmed, recovering: false, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task RecoverProviderUsageWritersAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT writer_id, process_id, started_ticks FROM provider_usage_writers";
        var abandoned = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (WriterExited(reader.GetInt32(1), reader.GetInt64(2))) abandoned.Add(reader.GetString(0));
            }
        }
        foreach (var writer in abandoned)
            await RetireWriterAsync(connection, writer, confirmed: false, recovering: true, ct).ConfigureAwait(false);
    }

    private static bool WriterExited(int pid, long started)
    {
        // Local SQLite host. Allow for rounding of process start time across OS queries.
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited || process.StartTime.ToUniversalTime().Ticks - started > TimeSpan.TicksPerSecond;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; } // Liveness unknown: retain the marker.
    }

    private static async Task RetireWriterAsync(SqliteConnection connection, string writer, bool confirmed,
        bool recovering, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM provider_usage_writers WHERE writer_id = $writer";
        command.Parameters.AddWithValue("$writer", writer);
        var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        // A competing opener may have recovered this marker already. A failed registration,
        // however, still needs to mark existing sessions on an explicit uncertain drain.
        if (!confirmed && (removed == 1 || !recovering))
        {
            command.Parameters.Clear();
            // A marker can predate the entire ledger. Check under the same write lock as
            // deletion: absent state means no session can yet claim complete coverage.
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'provider_usage_state'";
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
            {
                command.CommandText = MarkCoverageGap;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        transaction.Commit();
    }

    /// <inheritdoc />
    public async Task<ProviderUsageWriteResult> AppendProviderUsageAsync(ProviderAttemptUsage attempt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        cancellationToken.ThrowIfCancellationRequested();
        if (attempt.SessionId is not { } owner) return ProviderUsageWriteResult.SessionUnavailable;
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(SessionId.From(owner), cancellationToken).ConfigureAwait(false);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$session", owner);
            command.CommandText = """
                SELECT 1 FROM sessions WHERE id = $session
                    AND lower(trim(coalesce(status,'active'))) NOT IN ('sealed','expired','closed','2','3');
                """;
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                return ProviderUsageWriteResult.SessionUnavailable;

            command.CommandText = """
                INSERT INTO provider_attempt_usage(session_id, attempt_id, recorded_ticks, parent_id, run_id,
                    provider, model_id, purpose, outcome, inclusive, input, output, cache_read, cache_write, reasoning, total)
                VALUES($session, $attempt, $ticks, $parent, $run, $provider, $model, $purpose, $outcome,
                    $inclusive, $input, $output, $read, $write, $reasoning, $total)
                ON CONFLICT(attempt_id) DO NOTHING;
                """;
            void Bind(string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            var usage = attempt.Reported;
            Bind("$attempt", attempt.AttemptId.ToString("N"));
            Bind("$ticks", attempt.RecordedAt.UtcTicks);
            Bind("$parent", attempt.ParentSessionId);
            Bind("$run", attempt.RunId);
            Bind("$provider", attempt.Provider);
            Bind("$model", attempt.ModelId);
            Bind("$purpose", (int)attempt.Purpose);
            Bind("$outcome", (int)attempt.Outcome);
            Bind("$inclusive", usage?.InputIncludesCache);
            Bind("$input", usage?.Input);
            Bind("$output", usage?.Output);
            Bind("$read", usage?.CacheRead);
            Bind("$write", usage?.CacheWrite);
            Bind("$reasoning", usage?.Reasoning);
            Bind("$total", usage?.TotalTokens);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                return ProviderUsageWriteResult.Duplicate;

            command.Parameters.Clear();
            Bind("$session", owner);
            Bind("$capacity", _providerUsageCapacity);
            command.CommandText = """
                DELETE FROM provider_attempt_usage WHERE session_id = $session AND sequence <= (
                    SELECT sequence FROM provider_attempt_usage WHERE session_id = $session
                    ORDER BY sequence DESC LIMIT 1 OFFSET $capacity
                );
                """;
            var removed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            command.Parameters.Clear();
            Bind("$session", owner);
            Bind("$removed", removed);
            Bind("$missing", usage?.PromptTokens is null || usage?.Output is null or < 0 || attempt.Provider is null
                || attempt.ModelId is null || attempt.Outcome is ProviderAttemptOutcome.Incomplete or ProviderAttemptOutcome.Cancelled);
            command.CommandText = """
                INSERT INTO provider_usage_state(session_id, evicted, incomplete) VALUES($session, $removed, 1)
                ON CONFLICT(session_id) DO UPDATE SET evicted = evicted + $removed, incomplete = incomplete OR $missing;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return ProviderUsageWriteResult.Stored;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> RecordProviderUsageLossAsync(SessionId sessionId, int count,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (await TryRecordLossAsync(sessionId, count, cancellationToken).ConfigureAwait(false)) return true;
        }
        catch (Exception)
        {
            await MarkUnconfirmedLossAsync(sessionId).ConfigureAwait(false);
            throw;
        }
        await MarkUnconfirmedLossAsync(sessionId).ConfigureAwait(false);
        return false;
    }

    private async Task MarkUnconfirmedLossAsync(SessionId sessionId)
    {
        // Independent of the failed transaction, deadline and lost-column triggers. Never
        // retry an ambiguous increment or create a missing database, session or state row.
        try
        {
            var options = new SqliteConnectionStringBuilder(_connectionString) { DefaultTimeout = 2 };
            if (options.Mode == SqliteOpenMode.ReadOnly) return;
            if (options.Mode == SqliteOpenMode.ReadWriteCreate) options.Mode = SqliteOpenMode.ReadWrite;
            await using var connection = SqliteConnectionFactory.Create(options.ToString(), 2000);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await connection.OpenAsync(deadline.Token).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = MarkCoverageGap + " AND session_id = $session";
            command.Parameters.AddWithValue("$session", sessionId.Value);
            await command.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception) { _logger.LogWarning("Could not mark provider usage coverage incomplete"); }
    }

    private async Task<bool> TryRecordLossAsync(SessionId sessionId, int count, CancellationToken cancellationToken)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO provider_usage_state(session_id, lost, incomplete)
            SELECT id, $count, 1 FROM sessions WHERE id = $session
            ON CONFLICT(session_id) DO UPDATE SET lost = lost + $count, incomplete = 1;
            """;
        command.Parameters.AddWithValue("$session", sessionId.Value);
        command.Parameters.AddWithValue("$count", count);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async Task<ProviderUsagePage> ReadProviderUsageAsync(SessionId sessionId, int limit, long? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 250) throw new ArgumentOutOfRangeException(nameof(limit));
        if (cursor is <= 0) throw new ArgumentOutOfRangeException(nameof(cursor));
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: true);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$session", sessionId.Value);
            command.CommandText = """
                SELECT evicted, incomplete OR EXISTS (SELECT 1 FROM provider_usage_writers), lost
                FROM provider_usage_state WHERE session_id = $session;
                """;
            long evicted = 0;
            long lost = 0;
            var incomplete = true;
            await using (var state = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await state.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    evicted = state.GetInt64(0);
                    lost = state.GetInt64(2);
                    incomplete = state.GetBoolean(1) || evicted > 0 || lost > 0;
                }
            }

            command.CommandText = """
                SELECT sequence, attempt_id, recorded_ticks, parent_id, run_id, provider, model_id,
                       purpose, outcome, inclusive, input, output, cache_read, cache_write, reasoning, total
                FROM provider_attempt_usage WHERE session_id = $session AND sequence < $before
                ORDER BY sequence DESC LIMIT $take;
                """;
            command.Parameters.AddWithValue("$before", cursor ?? long.MaxValue);
            command.Parameters.AddWithValue("$take", limit + 1);
            var items = new List<ProviderAttemptUsage>(limit);
            long? next = null;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                long last = 0;
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (items.Count == limit)
                    {
                        next = last;
                        break;
                    }
                    last = reader.GetInt64(0);
                    items.Add(ReadAttempt(reader, sessionId));
                }
            }
            transaction.Commit();
            return new ProviderUsagePage(items, next, evicted, lost, incomplete || (cursor is null && items.Count == 0));
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static ProviderAttemptUsage ReadAttempt(SqliteDataReader reader, SessionId owner)
    {
        string? Label(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        int? Count(int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);
        var usage = reader.IsDBNull(9) ? null : new ReportedUsage(reader.GetBoolean(9), Count(10),
            Count(11), Count(12), Count(13), Count(14), Count(15));
        return new ProviderAttemptUsage(Guid.ParseExact(reader.GetString(1), "N"),
            new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero), owner.Value, Label(3), Label(4), Label(5),
            Label(6), (ProviderUsagePurpose)reader.GetInt32(7), (ProviderAttemptOutcome)reader.GetInt32(8), usage);
    }
}
