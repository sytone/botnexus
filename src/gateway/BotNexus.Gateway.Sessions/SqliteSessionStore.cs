using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentId = BotNexus.Domain.Primitives.AgentId;
using SessionId = BotNexus.Domain.Primitives.SessionId;
using ChannelKey = BotNexus.Domain.Primitives.ChannelKey;
using MessageRole = BotNexus.Domain.Primitives.MessageRole;
using SessionType = BotNexus.Domain.Primitives.SessionType;
using SessionParticipant = BotNexus.Domain.Primitives.SessionParticipant;
using ConversationId = BotNexus.Domain.Primitives.ConversationId;
using TriggerType = BotNexus.Domain.Primitives.TriggerType;
using MessageKind = BotNexus.Domain.Primitives.MessageKind;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Abstractions.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using BotNexus.Gateway.Abstractions.Concurrency;
using BotNexus.Persistence.Sqlite;
using BotNexus.Gateway.Telemetry;

namespace BotNexus.Gateway.Sessions;

/// <summary>
/// SQLite-backed session store for single-node persistent gateway sessions.
/// Uses WAL journal mode and per-session <see cref="SemaphoreSlim"/> locks so
/// concurrent agents can read and write independent sessions without blocking each other.
/// The global initialisation lock (<c>_initLock</c>) is only held during the one-time
/// schema creation; all subsequent operations use per-session granularity.
/// </summary>
public sealed partial class SqliteSessionStore : SessionStoreBase, IConversationCostReader, IBoundedSessionAppendStore, IAgentRunEvidenceStore
{
    private static readonly ActivitySource ActivitySource = new("BotNexus.Gateway");

    /// <summary>
    /// Conversation cost rollup (#2898), derived at read time by a single aggregate query over the
    /// rows that already exist. No stored counter is introduced or maintained.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The compaction count is a filtered aggregate over the <em>same</em> join as the message
    /// count, so the two numbers are read from one pass and cannot disagree about which sessions
    /// belong to the conversation.
    /// </para>
    /// <para>
    /// Sessions whose <c>conversation_id</c> is NULL are excluded rather than grouped under an
    /// empty key: an unattributed session belongs to no conversation, and a phantom row keyed on
    /// the empty string would rank against real ones.
    /// </para>
    /// <para>
    /// <c>TotalTokens</c> is left <see langword="null"/>: no per-conversation provider-usage
    /// measurement exists on this seam yet, and reporting <c>0</c> would present "not measured" as
    /// "free" (#2554).
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<ConversationCostSummary>> GetConversationCostsAsync(
        CancellationToken cancellationToken = default)
        => await RetryOnTransientAsync(async () =>
        {
            await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.conversation_id AS conversation_id,
                       COUNT(DISTINCT s.id) AS session_count,
                       COUNT(h.session_id) AS message_count,
                       COALESCE(SUM(CASE WHEN h.is_compaction_summary = 1 THEN 1 ELSE 0 END), 0) AS compaction_count
                FROM sessions s
                LEFT JOIN session_history h ON h.session_id = s.id
                WHERE s.conversation_id IS NOT NULL AND s.conversation_id <> ''
                GROUP BY s.conversation_id
                """;

            var costs = new List<ConversationCostSummary>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                costs.Add(new ConversationCostSummary(
                    reader.GetString(reader.GetOrdinal("conversation_id")),
                    (int)reader.GetInt64(reader.GetOrdinal("session_count")),
                    (int)reader.GetInt64(reader.GetOrdinal("message_count")),
                    (int)reader.GetInt64(reader.GetOrdinal("compaction_count"))));
            }

            return (IReadOnlyList<ConversationCostSummary>)costs;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>Default bound for the in-memory session cache (entries).</summary>
    public const int DefaultSessionCacheCapacity = 500;

    private readonly string _connectionString;
    private readonly SqliteWalMaintenance _walMaintenance;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    // Striped write locks: a fixed pool hashed by session id. This bounds the number
    // of sync primitives (no per-session SemaphoreSlim leak across the process
    // lifetime) and never strands a lock on an exception, since the stripe is the
    // pool's, not a per-key entry that must be removed.
    private readonly StripedAsyncLock _sessionLocks = new();
    // Bounded read-through cache: holds the hot set of materialized sessions (each
    // carries its full history) capped by LRU so a long-running gateway does not
    // retain every session ever touched. Cold reads fall through to SQLite.
    private readonly BoundedLruCache<SessionId, GatewaySession> _cache;
    // Generation capture, compare/publication and invalidation share one short synchronous
    // gate. Never hold it across SQL, awaits or session locks. A global scalar is bounded;
    // unrelated invalidations may reject a cache fill but cannot publish stale history.
    private readonly object _cachePublicationGate = new();
    private long _cacheGeneration;
    private bool _initialized;

    /// <summary>
    /// The schema version this build of the session store writes and understands (#2835).
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly SqliteSchemaMigration[] Migrations = [];

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IConversationStore _conversationStore;
    private readonly LegacyConversationResolver _legacyResolver;
    // Bounded conversation -> agent id cache (shared by hydration + stats). Same LRU
    // bound as the session cache so it cannot grow unbounded across distinct
    // conversations over the process lifetime.
    private readonly BoundedLruCache<ConversationId, AgentId> _agentIdCache;
    private readonly ILogger<SqliteSessionStore> _logger;
    private readonly ISecretRedactor? _redactor;
    private readonly StoreMetrics? _storeMetrics;

    // Deterministic test seam for #3907. It observes the immutable work item after capture and
    // may gate the write to force a concurrent mutation; production leaves it null.
    internal Func<SessionHistoryPersistenceSnapshot, CancellationToken, Task>? BeforeHistoryWriteAsync { get; set; }
    internal Func<SessionHistoryPersistenceSnapshot, CancellationToken, Task>? BeforeHistoryCommitAsync { get; set; }
    internal Func<IReadOnlyList<SessionEntry>, CancellationToken, Task>? AfterAppendHistoryCommittedAsync { get; set; }
    // Receipt transaction boundaries for deterministic cancellation/fault tests; production leaves null.
    internal Func<CancellationToken, Task>? BeforeSubAgentReceiptCommitAsync { get; set; }
    internal Func<Task>? AfterSubAgentReceiptCommitAsync { get; set; }
    internal Func<CancellationToken, Task>? BeforeLegacyAgentIdMigrationTransactionAsync { get; set; }
    internal Func<CancellationToken, Task>? BeforeLegacyAgentIdColumnDropAsync { get; set; }
    // Deterministic cache-load/publication interleaving seam; production leaves it null.
    internal Func<SessionId, CancellationToken, Task>? BeforeSessionCachePublicationAsync { get; set; }
    internal int LastHistoryRowsMutated { get; private set; }
    internal bool LastHistoryWriteReconciled { get; private set; }

    /// <summary>
    /// Initialises a new <see cref="SqliteSessionStore"/>.
    /// </summary>
    /// <param name="connectionString">SQLite connection string for the sessions database.</param>
    /// <param name="logger">Logger for diagnostic output including migration summaries.</param>
    /// <param name="conversationStore">
    /// Mandatory post-P9-I (issue #674): durable agent ownership lives on
    /// <see cref="Conversation.AgentId"/>, and the SQLite session row no longer carries an
    /// <c>agent_id</c> column. The store uses the conversation store to (a) link orphaned
    /// sessions to their agent's legacy conversation at startup, (b) hydrate
    /// <see cref="GatewaySession.AgentId"/> on every load from <see cref="Conversation.AgentId"/>
    /// (cached per <see cref="ConversationId"/>; safe because <c>Conversation.AgentId</c> is
    /// init-only per <c>ConversationAgentIdImmutabilityArchitectureTests</c>), and (c) stamp
    /// <see cref="Session.ConversationId"/> defensively at save time.
    /// </param>
    /// <param name="redactor">When provided, secrets in content are redacted before storage.</param>
    /// <param name="cacheCapacity">
    /// Maximum number of sessions (and conversation->agent mappings) retained in the
    /// in-memory caches. Older entries are evicted by LRU; cold reads fall through to
    /// SQLite. Defaults to <see cref="DefaultSessionCacheCapacity"/>.
    /// </param>
    /// <param name="providerUsageCapacity">Maximum retained attempts per session, from 1 to 10000.</param>
    public SqliteSessionStore(
        string connectionString,
        ILogger<SqliteSessionStore> logger,
        IConversationStore conversationStore,
        ISecretRedactor? redactor = null,
        int cacheCapacity = DefaultSessionCacheCapacity,
        StoreMetrics? storeMetrics = null,
        SqliteWalMaintenance? journalModeMaintenance = null,
        int providerUsageCapacity = 2048)
        : base(conversationStore)
    {
        if (providerUsageCapacity is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(providerUsageCapacity));
        _providerUsageCapacity = providerUsageCapacity;
        _connectionString = connectionString;
        _walMaintenance = journalModeMaintenance ?? new SqliteWalMaintenance();
        _logger = logger;
        _conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        _legacyResolver = new LegacyConversationResolver(conversationStore, logger: null);
        _redactor = redactor;
        _storeMetrics = storeMetrics;
        _cache = new BoundedLruCache<SessionId, GatewaySession>(cacheCapacity);
        _agentIdCache = new BoundedLruCache<ConversationId, AgentId>(cacheCapacity);
    }

    private long CaptureCacheGeneration()
    {
        lock (_cachePublicationGate)
            return _cacheGeneration;
    }

    private void InvalidateCachedSession(SessionId sessionId)
    {
        lock (_cachePublicationGate)
        {
            _cacheGeneration++;
            _cache.Remove(sessionId);
        }
    }

    private async Task PublishCachedSessionAsync(SessionId sessionId, GatewaySession session,
        long generation, CancellationToken cancellationToken)
    {
        if (BeforeSessionCachePublicationAsync is { } beforePublication)
            await beforePublication(sessionId, cancellationToken).ConfigureAwait(false);
        lock (_cachePublicationGate)
        {
            if (generation == _cacheGeneration)
                _cache.Set(sessionId, session);
        }
    }

    /// <summary>Commits a complete legacy tool migration and invalidates affected session caches.</summary>
    public LegacyToolMigrationReport MigrateLegacyToolData() =>
        LegacyToolInvocationBackfill.RunAllConnectionString(
            _connectionString,
            sessionId => InvalidateCachedSession(SessionId.From(sessionId)));

    /// <summary>Commits one bounded legacy tool-invocation normalization batch.</summary>
    public LegacyToolInvocationBackfillReport BackfillLegacyToolInvocations(int batchSize) =>
        LegacyToolInvocationBackfill.RunConnectionString(_connectionString, batchSize, commit: true);

    /// <summary>Commits one bounded cleanup batch after legacy rows have been normalized.</summary>
    public LegacyToolPayloadCleanupReport CleanupLegacyToolPayloads(int batchSize, long afterInvocationId = 0)
    {
        return LegacyToolPayloadCleanup.RunConnectionString(
            _connectionString, batchSize, afterInvocationId,
            sessionId => InvalidateCachedSession(SessionId.From(sessionId)));
    }

    /// <inheritdoc />
    public override async Task<GatewaySession?> GetAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        using var activity = ActivitySource.StartActivity("session.get", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", sessionId);
        using var metric = _storeMetrics?.Start("session", "get");

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var cacheGeneration = CaptureCacheGeneration();
        if (_cache.TryGet(sessionId, out var cached))
        {
            metric?.Complete();
            return cached;
        }

        var loaded = await LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded is not null)
            await PublishCachedSessionAsync(sessionId, loaded, cacheGeneration, cancellationToken).ConfigureAwait(false);

        metric?.Complete();
        return loaded;
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<SessionId>> ListIdsByPrefixAsync(
        AgentId agentId, string sessionIdPrefix, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIdPrefix);
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        var ownership = await _conversationStore.ListOwnershipAsync(agentId, cancellationToken).ConfigureAwait(false);
        var ownedConversationIds = ownership
            .Where(item => item.AgentId == agentId)
            .Select(item => item.ConversationId.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ownedConversationIds.Length == 0)
            return [];

        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id FROM sessions
                WHERE substr(id, 1, length($prefix)) = $prefix COLLATE BINARY
                  AND conversation_id IN (SELECT value FROM json_each($ownedConversationIds))
                """;
            command.Parameters.AddWithValue("$prefix", sessionIdPrefix);
            command.Parameters.AddWithValue("$ownedConversationIds", JsonSerializer.Serialize(ownedConversationIds));

            var ids = new List<SessionId>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                ids.Add(SessionId.From(reader.GetString(0)));
            return (IReadOnlyList<SessionId>)ids;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<int> RebindSessionsAsync(
        AgentId agentId,
        string sessionIdPrefix,
        ConversationId targetConversationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIdPrefix);
        cancellationToken.ThrowIfCancellationRequested();

        // Post-P9-I ownership is authoritative on Conversation.AgentId. Resolve that bounded ID
        // projection first, then push it into SQLite so neither unrelated sessions nor transcript
        // rows are materialized by this metadata-only migration.
        var conversations = await _conversationStore
            .ListForCitizenAsync(CitizenId.Of(agentId), cancellationToken)
            .ConfigureAwait(false);
        var ownedConversationIds = conversations
            .Where(conversation => conversation.AgentId == agentId)
            .Select(conversation => conversation.ConversationId.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ownedConversationIds.Length == 0)
            return 0;

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        var changedIds = await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions
                SET conversation_id = $targetConversationId
                WHERE substr(id, 1, length($sessionIdPrefix)) = $sessionIdPrefix
                  AND conversation_id IN (SELECT value FROM json_each($ownedConversationIds))
                  AND conversation_id <> $targetConversationId
                RETURNING id
                """;
            command.Parameters.AddWithValue("$sessionIdPrefix", sessionIdPrefix);
            command.Parameters.AddWithValue("$targetConversationId", targetConversationId.Value);
            command.Parameters.AddWithValue("$ownedConversationIds", JsonSerializer.Serialize(ownedConversationIds));

            var changed = new List<SessionId>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                changed.Add(SessionId.From(reader.GetString(0)));
            return changed;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var changedId in changedIds)
            InvalidateCachedSession(changedId);

        return changedIds.Count;
    }

    /// <inheritdoc />
    public override async Task<GatewaySession> GetOrCreateAsync(SessionId sessionId, AgentId agentId, CancellationToken cancellationToken = default)
    {
        using var activity = ActivitySource.StartActivity("session.get_or_create", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", sessionId);
        activity?.SetTag("botnexus.agent.id", agentId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var cacheGeneration = CaptureCacheGeneration();
        if (_cache.TryGet(sessionId, out var cached))
            return cached;

        var loaded = await LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded is not null)
        {
            await PublishCachedSessionAsync(sessionId, loaded, cacheGeneration, cancellationToken).ConfigureAwait(false);
            return loaded;
        }

        var session = CreateSession(sessionId, agentId, null, _redactor);
        await PublishCachedSessionAsync(sessionId, session, cacheGeneration, cancellationToken).ConfigureAwait(false);
        return session;
    }

    /// <inheritdoc />
    public override async Task SaveAsync(GatewaySession session, CancellationToken cancellationToken = default)
    {
        using var activity = ActivitySource.StartActivity("session.save", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", session.SessionId);
        activity?.SetTag("botnexus.agent.id", session.AgentId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        // Backfill before the per-session lock so the resolver's per-agent lock
        // does not interleave with concurrent saves of the same session.
        await EnsureConversationIdStampedAsync(session, cancellationToken).ConfigureAwait(false);

        var sessionLock = await AcquireSessionLockAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
        try
        {
            var history = session.CaptureHistoryForPersistence();
            if (BeforeHistoryWriteAsync is { } beforeHistoryWrite)
                await beforeHistoryWrite(history, cancellationToken).ConfigureAwait(false);

            var persistence = await RetryOnTransientAsync(async () =>
            {
                await using var connection = CreateConnection();
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await UpsertSessionAsync(connection, session, cancellationToken, transaction).ConfigureAwait(false);
                var result = await PersistHistoryAsync(
                    connection,
                    session.SessionId,
                    history,
                    cancellationToken,
                    transaction,
                    BeforeHistoryCommitAsync).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            session.AcknowledgeHistoryPersistence(history, persistence.InsertedRowIds);
            RecordHistoryMutation(activity, history, persistence);

            // Aggregate references can outlive an independent AppendEntriesAsync mutation. Never
            // repopulate the cache from the caller's snapshot after saving it: SQLite may contain
            // rows that this aggregate did not observe and deliberately did not own or delete.
            // Eviction preserves O(delta) writes while making the next read materialize the
            // authoritative union of durable rows (#3983).
            InvalidateCachedSession(session.SessionId);
        }
        finally { sessionLock.Dispose(); }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #1518: fenced post-run finalizer write. Unlike the base-interface default (which
    /// re-reads via <see cref="GetAsync"/> and then calls the unfenced save - two separate lock
    /// acquisitions), this override performs the identity re-read and the upsert under a
    /// <b>single</b> striped session lock, so a concurrent
    /// <see cref="DeleteAsync"/>/<see cref="ArchiveAsync"/> cannot slip between the check and the
    /// write. The re-read deliberately hits SQLite directly (not the in-memory cache): the cache
    /// may still hold the pre-delete session, whereas the authoritative row is what a competing
    /// delete/reset mutated. When the fence fails the cache entry for the (now rebound) session is
    /// evicted so a subsequent read does not serve the stale, resurrected view.
    /// </remarks>
    public override Task<SessionSaveOutcome> SaveAsync(
        GatewaySession session,
        SessionWriteFence fence,
        CancellationToken cancellationToken = default)
        => SaveFencedAsync(session, fence, null, cancellationToken);

    /// <inheritdoc />
    public override Task<SessionSaveOutcome> SaveCompactionAsync(
        GatewaySession session,
        SessionWriteFence fence,
        IReadOnlyList<CompactionMetadataChange> metadataChanges,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadataChanges);
        return SaveFencedAsync(session, fence, metadataChanges, cancellationToken);
    }

    private async Task<SessionSaveOutcome> SaveFencedAsync(
        GatewaySession session,
        SessionWriteFence fence,
        IReadOnlyList<CompactionMetadataChange>? metadataChanges,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var activity = ActivitySource.StartActivity("session.save.fenced", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", session.SessionId);
        activity?.SetTag("botnexus.agent.id", session.AgentId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        // Backfill before the per-session lock so the resolver's per-agent lock does not
        // interleave with concurrent saves of the same session (mirrors the unfenced SaveAsync).
        await EnsureConversationIdStampedAsync(session, cancellationToken).ConfigureAwait(false);

        var sessionLock = await AcquireSessionLockAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
        try
        {
            var persisted = await RetryOnTransientAsync(async () =>
            {
                await using var connection = CreateConnection();
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                // Re-read the authoritative row identity (conversation + status) directly from
                // SQLite in the same transaction that performs the aggregate write. A NULL result
                // means the row was deleted mid-run; a diverged conversation_id or a sealed/expired
                // status means a competing reset rebound/sealed it. Either way the fence fails.
                var snapshot = await ReadFenceSnapshotAsync(connection, session.SessionId, cancellationToken, transaction).ConfigureAwait(false);
                if (!SessionFenceEvaluator.Passes(fence, snapshot))
                {
                    activity?.SetTag("botnexus.session.fence.rebound", true);
                    return SessionSaveOutcome.Rebound;
                }
                if (fence.ExpectedContentFingerprint is { } expected)
                {
                    var current = await LoadSessionAsync(connection, session.SessionId, cancellationToken, transaction).ConfigureAwait(false);
                    if (current is null || SessionWriteFence.ContentFingerprint(current) != expected)
                        return SessionSaveOutcome.Conflict;
                }

                var history = session.CaptureHistoryForPersistence();
                if (BeforeHistoryWriteAsync is { } beforeHistoryWrite)
                    await beforeHistoryWrite(history, cancellationToken).ConfigureAwait(false);

                var persistence = await PersistHistoryAsync(
                    connection,
                    session.SessionId,
                    history,
                    cancellationToken,
                    transaction,
                    BeforeHistoryCommitAsync).ConfigureAwait(false);
                Dictionary<string, object?>? stagedMetadata = null;
                if (metadataChanges is not null)
                {
                    stagedMetadata = new Dictionary<string, object?>(session.Metadata);
                    SessionCompactionExtensions.ApplyCompactionMetadata(stagedMetadata, metadataChanges);
                }
                await UpsertSessionAsync(connection, session, cancellationToken, transaction, stagedMetadata).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                if (metadataChanges is not null)
                    SessionCompactionExtensions.ApplyCompactionMetadata(session.Metadata, metadataChanges);
                session.AcknowledgeHistoryPersistence(history, persistence.InsertedRowIds);
                RecordHistoryMutation(activity, history, persistence);
                return SessionSaveOutcome.Persisted;
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (persisted == SessionSaveOutcome.Persisted)
            {
                // A successful fenced save can still originate from an aggregate retained across
                // an independent narrow append. Evict after either outcome so the next read sees
                // every durable row rather than the caller's potentially stale snapshot (#3983).
                InvalidateCachedSession(session.SessionId);
                return SessionSaveOutcome.Persisted;
            }

            InvalidateCachedSession(session.SessionId);
            if (persisted == SessionSaveOutcome.Conflict)
                return SessionSaveOutcome.Conflict;
            _logger.LogInformation(
                "Fenced session save for {SessionId} skipped as rebound: the on-disk row was deleted, sealed, " +
                "or rebound to another conversation while the run was in flight (#1518).",
                session.SessionId);
            return SessionSaveOutcome.Rebound;
        }
        finally { sessionLock.Dispose(); }
    }

    /// <summary>
    /// Lightweight, lock-scoped read of just the fence-relevant fields (conversation_id + status)
    /// for issue #1518. Returns a synthetic <see cref="GatewaySession"/> carrying only those two
    /// values (never touches history or the conversation store) so
    /// <see cref="SessionFenceEvaluator.Passes"/> can evaluate it, or <c>null</c> when the row no
    /// longer exists. Deliberately avoids <see cref="LoadSessionAsync(SqliteConnection, SessionId, CancellationToken, SqliteTransaction?)"/>,
    /// which hydrates AgentId from the conversation store and would throw if a competing reset had
    /// already removed the conversation - the fence must observe "row gone" as a clean skip, not an
    /// exception.
    /// </summary>
    private async Task<GatewaySession?> ReadFenceSnapshotAsync(
        SqliteConnection connection,
        SessionId sessionId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT status, conversation_id
            FROM sessions
            WHERE id = $sessionId
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        var status = reader.IsDBNull(0) ? null : reader.GetString(0);
        var conversationIdValue = reader.IsDBNull(1) ? null : reader.GetString(1);

        // Build a minimal session carrying only the fence-relevant fields. AgentId is left
        // unhydrated on purpose - SessionFenceEvaluator only inspects ConversationId and Status.
        var snapshot = new GatewaySession(new Session { SessionId = sessionId }, _redactor)
        {
            Status = ParseStatus(status)
        };
        if (conversationIdValue is not null)
            snapshot.ConversationId = ConversationId.From(conversationIdValue);

        return snapshot;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #2132. Inserts <b>only</b> the new history rows: the existing <c>session_history</c>
    /// rows and the <c>metadata</c>/<c>status</c> columns of the <c>sessions</c> row are left exactly
    /// as they stand. Unlike aggregate save, this operation also cannot update lifecycle fields or
    /// reconcile an explicit destructive history mutation. The status probe and the
    /// inserts run under a single striped session lock, so a competing seal cannot slip between the
    /// conflict check and the write.
    /// </remarks>
    public override async Task<SessionAppendMutationResult> AppendEntriesAsync(
        SessionId sessionId,
        IReadOnlyList<SessionEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        using var activity = ActivitySource.StartActivity("session.append_entries", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", sessionId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);

        // Redact and key the operation batch once, before any I/O attempt. A transforming redactor
        // returns cloned entries; rebuilding that batch inside the retry would assign fresh keys after
        // an ambiguous commit and defeat the unique(session_id, persistence_key) idempotency guard.
        var redacted = RedactForAppend(entries);
        foreach (var entry in redacted)
        {
            if (entry.AgentRunId is { } runId && entry.IsToolStartRow() && entry.ToolCallId is { } providerId)
                entry.PersistenceKey = "tool-start:" + NormalizedToolKey(providerId, runId.Value);
            entry.PersistenceKey ??= Guid.NewGuid().ToString("N");
        }

        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var status = await ReadStatusAsync(connection, sessionId, cancellationToken).ConfigureAwait(false);
            if (status is null)
                return new SessionAppendMutationResult(SessionMutationOutcome.NotFound, 0);

            if (SessionMutationPolicy.IsTerminal(status.Value))
                return new SessionAppendMutationResult(SessionMutationOutcome.Conflict, 0);

            if (redacted.Count > 0)
            {
                await InsertHistoryAsync(connection, sessionId, redacted, cancellationToken).ConfigureAwait(false);
                if (AfterAppendHistoryCommittedAsync is { } afterAppendHistoryCommittedAsync)
                    await afterAppendHistoryCommittedAsync(redacted, cancellationToken).ConfigureAwait(false);
                await TouchUpdatedAtAsync(connection, sessionId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            }

            // The cached aggregate no longer reflects the row; drop it so the next read re-materialises
            // the merged transcript rather than serving a pre-append snapshot.
            InvalidateCachedSession(sessionId);
            return new SessionAppendMutationResult(SessionMutationOutcome.Applied, redacted.Count);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SessionAppendMutationResult> AppendEntriesWithinAsync(
        SessionId sessionId,
        IReadOnlyList<SessionEntry> entries,
        TimeSpan deadline,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(deadline), deadline, "The append deadline must be positive.");

        var started = Stopwatch.GetTimestamp();
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(deadline);
        var operationToken = deadlineCts.Token;

        try
        {
            await EnsureCreatedAsync(operationToken).ConfigureAwait(false);
            using var sessionLock = await AcquireSessionLockAsync(sessionId, operationToken).ConfigureAwait(false);

            var redacted = RedactForAppend(entries);
            foreach (var entry in redacted)
        {
            if (entry.AgentRunId is { } runId && entry.IsToolStartRow() && entry.ToolCallId is { } providerId)
                entry.PersistenceKey = "tool-start:" + NormalizedToolKey(providerId, runId.Value);
            entry.PersistenceKey ??= Guid.NewGuid().ToString("N");
        }

            var remaining = deadline - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                throw new OperationCanceledException(operationToken);

            // busy_timeout is the native SQLite writer-lock bound. No retry wrapper is used here:
            // once this one transaction ends, disposal/rollback has completed and no work survives
            // the method return. Clamp to at least 1ms so a positive caller deadline is honoured.
            var busyTimeoutMs = Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMilliseconds)));
            await using var connection = SqliteConnectionFactory.Create(_connectionString, busyTimeoutMs);
            await connection.OpenAsync(operationToken).ConfigureAwait(false);

            // Microsoft.Data.Sqlite transaction acquisition uses the connection's whole-second
            // DefaultTimeout and otherwise restores its 30-second default over busy_timeout. Its
            // public API cannot express a sub-second command timeout, so one second is the documented
            // maximum acquisition tolerance for a shorter requested deadline. Statement work inside
            // an acquired transaction still uses the remaining millisecond busy_timeout above.
            connection.DefaultTimeout = Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalSeconds)));
            await using var transaction = connection.BeginTransaction(deferred: false);

            var status = await ReadStatusAsync(connection, transaction, sessionId, operationToken).ConfigureAwait(false);
            if (status is null)
                return new SessionAppendMutationResult(SessionMutationOutcome.NotFound, 0);
            if (SessionMutationPolicy.IsTerminal(status.Value))
                return new SessionAppendMutationResult(SessionMutationOutcome.Conflict, 0);

            if (redacted.Count > 0)
            {
                await WriteHistoryRowsAsync(connection, transaction, sessionId, redacted, operationToken).ConfigureAwait(false);
                await TouchUpdatedAtAsync(connection, transaction, sessionId, DateTimeOffset.UtcNow, operationToken).ConfigureAwait(false);
            }

            operationToken.ThrowIfCancellationRequested();
            // Commit synchronously after the final deadline check. SQLite's native busy_timeout
            // bounds lock waiting, and Commit returning is the definitive durability boundary.
            transaction.Commit();
            InvalidateCachedSession(sessionId);
            return new SessionAppendMutationResult(SessionMutationOutcome.Applied, redacted.Count);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new BoundedSessionAppendException(
                BoundedSessionAppendFailureReason.Locked,
                $"SQLite remained locked through the {deadline.TotalMilliseconds:0}ms append deadline.",
                ex);
        }
        catch (OperationCanceledException ex) when (deadlineCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BoundedSessionAppendException(
                BoundedSessionAppendFailureReason.Deadline,
                $"The bounded session append exceeded its {deadline.TotalMilliseconds:0}ms deadline.",
                ex);
        }
    }

    private static async Task<SessionStatus?> ReadStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT status FROM sessions WHERE id = $sessionId";
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        var raw = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return raw is null ? null : ParseStatus(raw as string);
    }

    private static async Task TouchUpdatedAtAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId sessionId,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE sessions SET updated_at = $updatedAt WHERE id = $sessionId";
        command.Parameters.AddWithValue("$updatedAt", updatedAt.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #2132. Reads the current <c>metadata</c> column, merges the patch, and writes back only
    /// that column plus <c>updated_at</c> - all under one striped session lock, so two concurrent
    /// patches compose and neither one rewrites the transcript or the lifecycle status.
    /// </remarks>
    public override async Task<SessionMetadataMutationResult> PatchMetadataAsync(
        SessionId sessionId,
        IReadOnlyDictionary<string, object?> patch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        using var activity = ActivitySource.StartActivity("session.patch_metadata", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", sessionId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var readCommand = connection.CreateCommand();
            readCommand.CommandText = "SELECT metadata FROM sessions WHERE id = $sessionId";
            readCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
            var rawMetadata = await readCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (rawMetadata is null)
                return SessionMetadataMutationResult.NotFound;

            var metadataJson = rawMetadata as string;
            var metadata = string.IsNullOrWhiteSpace(metadataJson)
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(metadataJson, JsonOptions) ?? [];

            SessionMutationPolicy.ApplyMetadataPatch(metadata, patch);

            await using var writeCommand = connection.CreateCommand();
            writeCommand.CommandText = "UPDATE sessions SET metadata = $metadata, updated_at = $updatedAt WHERE id = $sessionId";
            writeCommand.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(metadata, JsonOptions));
            writeCommand.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            writeCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
            await writeCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            InvalidateCachedSession(sessionId);
            return new SessionMetadataMutationResult(SessionMutationOutcome.Applied, metadata);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Issue #2132. The compare and the set are one conditional <c>UPDATE ... WHERE status IN (...)</c>,
    /// so the check-then-write window is closed at the database level as well as by the striped lock.
    /// Only <c>status</c> and <c>updated_at</c> are written; the transcript and metadata are untouched.
    /// </remarks>
    public override async Task<SessionStatusMutationResult> TransitionStatusAsync(
        SessionId sessionId,
        IReadOnlyList<SessionStatus> expectedStatuses,
        SessionStatus newStatus,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedStatuses);
        if (expectedStatuses.Count == 0)
            throw new ArgumentException("A lifecycle transition must declare at least one expected status.", nameof(expectedStatuses));

        using var activity = ActivitySource.StartActivity("session.transition_status", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", sessionId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var current = await ReadStatusAsync(connection, sessionId, cancellationToken).ConfigureAwait(false);
            if (current is null)
                return new SessionStatusMutationResult(SessionMutationOutcome.NotFound, SessionStatus.Active, default);

            var updatedAt = DateTimeOffset.UtcNow;
            if (!SessionMutationPolicy.CanTransition(expectedStatuses, current.Value))
            {
                activity?.SetTag("botnexus.session.transition.conflict", true);
                return new SessionStatusMutationResult(SessionMutationOutcome.Conflict, current.Value, updatedAt);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE sessions SET status = $newStatus, updated_at = $updatedAt WHERE id = $sessionId AND status = $expectedStatus";
            command.Parameters.AddWithValue("$newStatus", newStatus.ToString());
            command.Parameters.AddWithValue("$updatedAt", updatedAt.ToString("O"));
            command.Parameters.AddWithValue("$sessionId", sessionId.Value);
            command.Parameters.AddWithValue("$expectedStatus", current.Value.ToString());
            var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            InvalidateCachedSession(sessionId);

            // Zero rows means the persisted status string moved between the probe and the UPDATE
            // (or is a legacy alias such as 'closed' that ParseStatus normalises). Re-read and
            // report the authoritative value rather than claiming a write that did not happen.
            if (affected == 0)
            {
                var observed = await ReadStatusAsync(connection, sessionId, cancellationToken).ConfigureAwait(false);
                return observed is null
                    ? new SessionStatusMutationResult(SessionMutationOutcome.NotFound, SessionStatus.Active, default)
                    : new SessionStatusMutationResult(SessionMutationOutcome.Conflict, observed.Value, updatedAt);
            }

            return new SessionStatusMutationResult(SessionMutationOutcome.Applied, newStatus, updatedAt);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads just the <c>status</c> column for a session, or <c>null</c> when the row does not exist.
    /// The narrow mutations (#2132) use this instead of <see cref="LoadSessionAsync(SqliteConnection, SessionId, CancellationToken, SqliteTransaction?)"/>
    /// so a conflict probe never materialises the transcript or reaches into the conversation store.
    /// </summary>
    private static async Task<SessionStatus?> ReadStatusAsync(
        SqliteConnection connection,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM sessions WHERE id = $sessionId";
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        var raw = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return raw is null ? null : ParseStatus(raw as string);
    }

    /// <summary>
    /// Bumps only the <c>updated_at</c> column so an append is visible to listing/warmup queries
    /// that order or filter on it, without rewriting any other field of the row.
    /// </summary>
    private static async Task TouchUpdatedAtAsync(
        SqliteConnection connection,
        SessionId sessionId,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET updated_at = $updatedAt WHERE id = $sessionId";
        command.Parameters.AddWithValue("$updatedAt", updatedAt.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Routes appended entries through a detached <see cref="GatewaySession"/> so they get the same
    /// write-time secret redaction the whole-aggregate save applies. Returns the redacted entries in
    /// the caller's order.
    /// </summary>
    private List<SessionEntry> RedactForAppend(IReadOnlyList<SessionEntry> entries)
    {
        if (entries.Count == 0)
            return [];

        var scratch = new GatewaySession(new Session { SessionId = SessionId.From("redaction-scratch") }, _redactor);
        scratch.AddEntries(entries);
        return [.. scratch.GetHistorySnapshot()];
    }

    /// <inheritdoc />
    public override async Task<UnresolvedCrashSentinelPage> ListUnresolvedCrashSentinelsAsync(
        int limit, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT h.session_id, s.conversation_id
                FROM session_history h
                INNER JOIN sessions s ON s.id = h.session_id
                WHERE h.is_crash_sentinel = 1
                  AND lower(trim(coalesce(s.status, 'active'))) NOT IN ('sealed', 'expired', 'closed', '2', '3')
                  AND ($cursor IS NULL OR h.session_id > $cursor)
                ORDER BY h.session_id
                LIMIT $limit
                """;
            command.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", limit + 1);
            var candidates = new List<(SessionId SessionId, ConversationId ConversationId)>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    candidates.Add((SessionId.From(reader.GetString(0)), ConversationId.From(reader.GetString(1))));
            }

            var hasMore = candidates.Count > limit;
            if (hasMore) candidates.RemoveAt(candidates.Count - 1);
            var rows = new List<UnresolvedCrashSentinelRow>(candidates.Count);
            foreach (var candidate in candidates)
            {
                var agentId = await ResolveAgentForConversationAsync(candidate.ConversationId.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(agentId))
                    rows.Add(new UnresolvedCrashSentinelRow(candidate.SessionId, AgentId.From(agentId)));
            }
            return new UnresolvedCrashSentinelPage(
                rows,
                hasMore && candidates.Count > 0 ? candidates[^1].SessionId.Value : null);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<SessionCleanupPlanPage> ListCleanupPlanAsync(
        int limit, bool includeBytes, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = BuildCleanupPlanSql(includeBytes);
            command.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", limit + 1);
            var raw = new List<(SessionId Id, ConversationId ConversationId, SessionStatus Status, DateTimeOffset UpdatedAt, int Count, long Bytes)>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var conversation = ConversationId.From(reader.GetString(1));
                    raw.Add((SessionId.From(reader.GetString(0)), conversation, ParseStatus(reader.IsDBNull(2) ? null : reader.GetString(2)),
                        DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture),
                        checked((int)reader.GetInt64(4)), reader.GetInt64(5)));
                }
            }
            var hasMore = raw.Count > limit;
            if (hasMore) raw.RemoveAt(raw.Count - 1);
            var rows = new List<SessionCleanupPlanRow>(raw.Count);
            foreach (var row in raw)
            {
                var agent = await ResolveAgentForConversationAsync(row.ConversationId.Value, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(agent))
                    rows.Add(new SessionCleanupPlanRow(row.Id, AgentId.From(agent), row.ConversationId, row.Status, row.UpdatedAt, row.Count, row.Bytes));
            }
            return new SessionCleanupPlanPage(rows, hasMore && raw.Count > 0 ? raw[^1].Id.Value : null);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildCleanupPlanSql(bool includeBytes) => includeBytes
        ? """
            WITH candidates AS (
                SELECT id, conversation_id, status, updated_at, metadata
                FROM sessions
                WHERE ($cursor IS NULL OR id > $cursor)
                ORDER BY id
                LIMIT $limit
            )
            SELECT c.id, c.conversation_id, c.status, c.updated_at,
                   COUNT(h.id) AS message_count,
                   length(CAST(COALESCE(c.metadata, '') AS BLOB))
                     + COALESCE(SUM(CASE WHEN h.id IS NULL THEN 0 ELSE 64
                       + length(CAST(COALESCE(h.content, CASE WHEN (h.message_kind='tool-result' OR h.tool_content_from_invocation=1) THEN i.result_content END, '') AS BLOB))
                       + length(CAST(COALESCE(h.tool_name, '') AS BLOB))
                       + length(CAST(COALESCE(h.tool_call_id, '') AS BLOB)) END), 0) AS bytes
            FROM candidates c
            LEFT JOIN session_history h ON h.session_id = c.id
            LEFT JOIN tool_invocations i ON i.id = h.tool_invocation_id AND i.session_id = h.session_id
            GROUP BY c.id, c.conversation_id, c.status, c.updated_at, c.metadata
            ORDER BY c.id
            """
        : """
            SELECT s.id, s.conversation_id, s.status, s.updated_at,
                   (SELECT COUNT(*) FROM session_history h WHERE h.session_id = s.id) AS message_count,
                   0 AS bytes
            FROM sessions s
            WHERE ($cursor IS NULL OR s.id > $cursor)
            ORDER BY s.id
            LIMIT $limit
            """;

    /// <inheritdoc />
    public override async Task<SessionMutationOutcome> ExpireIfMatchesAsync(
        SessionCleanupFence fence, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(fence.SessionId, cancellationToken).ConfigureAwait(false);
        var affected = await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions SET status = $newStatus, expires_at = COALESCE(expires_at, $expiresAt), updated_at = $newUpdatedAt
                WHERE id = $id AND conversation_id = $conversationId
                  AND status = $expectedStatus AND updated_at = $expectedUpdatedAt
                """;
            command.Parameters.AddWithValue("$newStatus", SessionStatus.Expired.ToString());
            command.Parameters.AddWithValue("$expiresAt", expiresAt.ToString("O"));
            command.Parameters.AddWithValue("$newUpdatedAt", expiresAt.ToString("O"));
            AddCleanupFenceParameters(command, fence);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        InvalidateCachedSession(fence.SessionId);
        return affected > 0 ? SessionMutationOutcome.Applied : SessionMutationOutcome.Conflict;
    }

    /// <inheritdoc />
    public override async Task<SessionMutationOutcome> DeleteIfMatchesAsync(
        SessionCleanupFence fence, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(fence.SessionId, cancellationToken).ConfigureAwait(false);
        var affected = await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var deleteSession = connection.CreateCommand();
            deleteSession.Transaction = (SqliteTransaction)transaction;
            deleteSession.CommandText = """
                DELETE FROM sessions WHERE id = $id AND conversation_id = $conversationId
                  AND status = $expectedStatus AND updated_at = $expectedUpdatedAt
                """;
            AddCleanupFenceParameters(deleteSession, fence);
            var deleted = await deleteSession.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (deleted > 0)
            {
                await using var deleteHistory = connection.CreateCommand();
                deleteHistory.Transaction = (SqliteTransaction)transaction;
                deleteHistory.CommandText = "DELETE FROM session_history WHERE session_id = $id";
                deleteHistory.Parameters.AddWithValue("$id", fence.SessionId.Value);
                await deleteHistory.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        InvalidateCachedSession(fence.SessionId);
        return affected > 0 ? SessionMutationOutcome.Applied : SessionMutationOutcome.Conflict;
    }

    private static void AddCleanupFenceParameters(SqliteCommand command, SessionCleanupFence fence)
    {
        command.Parameters.AddWithValue("$id", fence.SessionId.Value);
        command.Parameters.AddWithValue("$conversationId", fence.ConversationId.Value);
        command.Parameters.AddWithValue("$expectedStatus", fence.ExpectedStatus.ToString());
        command.Parameters.AddWithValue("$expectedUpdatedAt", fence.ExpectedUpdatedAt.ToString("O"));
    }

    /// <inheritdoc />
    public override async Task DeleteAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        using var activity = ActivitySource.StartActivity("session.delete", ActivityKind.Internal);
        activity?.SetTag("botnexus.session.id", sessionId);

        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);
        InvalidateCachedSession(sessionId);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var deleteHistory = connection.CreateCommand();
        deleteHistory.Transaction = (SqliteTransaction)transaction;
        deleteHistory.CommandText = "DELETE FROM session_history WHERE session_id = $sessionId";
        deleteHistory.Parameters.AddWithValue("$sessionId", sessionId.Value);
        await deleteHistory.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var deleteInvocations = connection.CreateCommand();
        deleteInvocations.Transaction = (SqliteTransaction)transaction;
        deleteInvocations.CommandText = "DELETE FROM tool_invocations WHERE session_id = $sessionId";
        deleteInvocations.Parameters.AddWithValue("$sessionId", sessionId.Value);
        await deleteInvocations.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var deleteSession = connection.CreateCommand();
        deleteSession.Transaction = (SqliteTransaction)transaction;
        deleteSession.CommandText = "DELETE FROM sessions WHERE id = $sessionId";
        deleteSession.Parameters.AddWithValue("$sessionId", sessionId.Value);
        await deleteSession.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        // No per-session lock entry to remove: the striped lock pool is fixed-size.
    }

    /// <inheritdoc />
    public override async Task ArchiveAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        // #2903: fence the run BEFORE the per-session lock. The lock only serialises store writes;
        // it does nothing to stop an agent turn that is still appending to this session. Draining
        // outside the lock is required so the final turn reaches durable storage before sealing;
        // waiting while holding the lock would deadlock the drain against its own subject.
        // A drain that times out throws and nothing is written at all.
        await DrainActiveRunForArchiveAsync(sessionId, cancellationToken).ConfigureAwait(false);

        using var sessionLock = await AcquireSessionLockAsync(sessionId, cancellationToken).ConfigureAwait(false);
        InvalidateCachedSession(sessionId);
        var cacheGeneration = CaptureCacheGeneration();

        var session = await LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is not null)
        {
            session.Status = SessionStatus.Sealed;
            session.UpdatedAt = DateTimeOffset.UtcNow;
            await PublishCachedSessionAsync(sessionId, session, cacheGeneration, cancellationToken).ConfigureAwait(false);
            await RetryOnTransientAsync(async () =>
            {
                await using var connection = CreateConnection();
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await UpsertSessionAsync(connection, session, cancellationToken).ConfigureAwait(false);
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    protected override async Task<IReadOnlyList<GatewaySession>> EnumerateSessionsAsync(CancellationToken cancellationToken)
    {
        using var metric = _storeMetrics?.Start("session", "list");
        var result = await RetryOnTransientAsync(async () =>
        {
        // EnumerateSessionsAsync reads across all sessions — safe without per-session lock under WAL
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id
            FROM sessions
            ORDER BY updated_at DESC
            """;

        // Read all ids first so the data reader is released before we hydrate rows
        // (hydration touches the conversation store, which must not run while this
        // reader holds the connection).
        var ids = new List<SessionId>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                ids.Add(SessionId.From(reader.GetString(0)));
        }

        var cacheGeneration = CaptureCacheGeneration();
        var sessions = new List<GatewaySession>(ids.Count);
        foreach (var sessionId in ids)
        {
            // #2188: one unrecoverable row (e.g. a non-null conversation_id whose
            // conversation was deleted) must never poison the whole enumeration. The
            // startup self-heal removes such rows, but external DB edits or a heal that
            // has not yet run can still surface one - skip-and-log it here so bulk reads
            // (including CronSessionStartupReconciler during host startup) degrade
            // gracefully instead of throwing.
            GatewaySession? session;
            try
            {
                session = (_cache.TryGet(sessionId, out var c1) ? c1 : null)
                    ?? await LoadSessionAsync(connection, sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (UnrecoverableSessionException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Skipping unrecoverable session '{SessionId}' during enumeration; it will be quarantined on next startup self-heal.",
                    sessionId.Value);
                continue;
            }

            if (session is not null)
            {
                await PublishCachedSessionAsync(sessionId, session, cacheGeneration, cancellationToken).ConfigureAwait(false);
                sessions.Add(session);
            }
        }

        return (IReadOnlyList<GatewaySession>)sessions;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        metric?.Complete(result.Count);
        return result;
    }

    /// <summary>
    /// Transcript-free summary read: a single metadata query over <c>sessions</c> with a
    /// <c>COUNT(*)</c> aggregate from <c>session_history</c> for <c>MessageCount</c>. Session
    /// <c>content</c> is never read, so this stays cheap regardless of how large the history
    /// table grows. Replaces the previous warmup path that loaded every session's full
    /// transcript just to build a metadata list (issue #1581).
    /// </summary>
    /// <remarks>
    /// The <paramref name="updatedAfter"/> bound is applied on parsed values rather than in
    /// SQL: timestamps are persisted via <c>DateTimeOffset.ToString("O")</c>, which preserves
    /// the original UTC offset, so a lexicographic <c>updated_at &gt;= ?</c> comparison would be
    /// wrong across rows written at different offsets. AgentId is resolved from
    /// <c>Conversation.AgentId</c> (P9-I) and cached per conversation; rows whose conversation
    /// no longer resolves to an agent are skipped — they cannot belong to an agent's visible
    /// list.
    /// <para>
    /// #2411: the read is bounded. When no time window is requested the bound is pushed into
    /// SQL as <c>ORDER BY updated_at DESC, id ASC LIMIT ? OFFSET ?</c>, so the common portal
    /// list never scans the whole session table. When a <paramref name="updatedAfter"/> window
    /// <i>is</i> requested the bound cannot go into SQL: timestamps are persisted with their
    /// original UTC offset, so the window is evaluated on parsed values in managed code and a
    /// SQL <c>LIMIT</c> would truncate before that filter ran. In that case the shared
    /// <see cref="SessionSummaryWindow"/> applies the identical slice after filtering.
    /// </para>
    /// <para>
    /// A page may come back shorter than <paramref name="limit"/> when rows are dropped for an
    /// unresolvable conversation. Those rows are not addressable by any caller, and this
    /// endpoint's consumers already post-filter by agent and status, so a short page is the
    /// pre-existing shape rather than a new one.
    /// </para>
    /// </remarks>
    public override async Task<IReadOnlyList<SessionSummary>> ListSummariesAsync(
        DateTimeOffset updatedAfter,
        int? limit = null,
        int offset = 0,
        CancellationToken cancellationToken = default)
        => await RetryOnTransientAsync(async () =>
        {
            await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.id, s.channel_type, s.session_type, s.status,
                       s.created_at, s.updated_at, s.conversation_id,
                       COALESCE(h.cnt, 0) AS message_count
                FROM sessions s
                LEFT JOIN (
                    SELECT session_id, COUNT(*) AS cnt
                    FROM session_history
                    GROUP BY session_id
                ) h ON h.session_id = s.id
                ORDER BY s.updated_at DESC, s.id ASC
                """;

            // Only push the window into SQL when nothing is dropped by the parsed-value
            // updatedAfter filter below; otherwise LIMIT would truncate before filtering.
            var boundedInSql = updatedAfter == DateTimeOffset.MinValue && limit is not null;
            if (boundedInSql)
            {
                command.CommandText += "\nLIMIT $limit OFFSET $offset";
                command.Parameters.AddWithValue("$limit", limit!.Value);
                command.Parameters.AddWithValue("$offset", Math.Max(offset, 0));
            }

            // Read raw rows first; resolving the agent per row touches the conversation
            // store and must not happen while the data reader holds the connection.
            var rows = new List<SqliteDataReaderExtensions.SessionSummaryRow>();


            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    // #1627: the summary-row ordinals live in SqliteDataReaderExtensions.MapSummaryRow.
                    // The updatedAfter bound is applied on the parsed value (not in SQL) because
                    // timestamps preserve their original UTC offset, so a lexicographic compare
                    // would be wrong across rows written at different offsets.
                    var row = reader.MapSummaryRow();
                    if (row.Updated < updatedAfter)
                        continue;
                    rows.Add(row);

                }
            }

            var summaries = new List<SessionSummary>(rows.Count);
            foreach (var row in rows)
            {
                var agentId = await ResolveAgentForConversationAsync(row.ConversationId, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(agentId))
                    continue;

                // Mirror Session.IsInteractive: a user-facing session is UserAgent-typed and
                // not delivered over the internal "cron" channel.
                var isInteractive = row.Type.Equals(SessionType.UserAgent)
                    && (!row.Channel.HasValue
                        || !string.Equals(row.Channel.Value.Value, "cron", StringComparison.OrdinalIgnoreCase));

                summaries.Add(new SessionSummary(
                    row.Id,
                    agentId,
                    row.Channel,
                    row.Status,
                    row.Type,
                    isInteractive,
                    row.Count,
                    row.Created,
                    row.Updated,
                    row.ConversationId));
            }

            // When SQL already applied the window these rows ARE the page; re-slicing with the
            // same offset would skip a second time. Otherwise apply the window here so both
            // paths expose the identical newest-first page contract.
            return boundedInSql
                ? SessionSummaryWindow.Apply(summaries, limit, 0)
                : SessionSummaryWindow.Apply(summaries, limit, offset);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Filter-then-window summary page (#2532). The agent and status predicates are part of the
    /// query, so <c>Offset</c> addresses the FILTERED set rather than the raw session table.
    /// </summary>
    /// <remarks>
    /// Where the predicate can be expressed in SQL it is:
    /// <list type="bullet">
    /// <item>Status becomes <c>lower(coalesce(status,'active')) NOT IN ('sealed','expired','closed')</c>,
    /// which reproduces <c>SqliteDataReaderExtensions.ParseStatus</c> exactly (legacy <c>closed</c> is
    /// <see cref="SessionStatus.Sealed"/>, and NULL/unknown is <see cref="SessionStatus.Active"/>).</item>
    /// <item>Agent becomes <c>conversation_id IN (...)</c>. Post-P9-I (#674) the sessions table has
    /// no <c>agent_id</c> column - ownership lives on <c>Conversation.AgentId</c> - so the agent
    /// predicate is resolved to that agent's conversation ids and pushed down as a set membership
    /// test. With that in place the <c>LIMIT</c>/<c>OFFSET</c> and a matching <c>COUNT(*)</c> can
    /// both run in SQL over precisely the rows the caller will receive.</item>
    /// </list>
    /// Two cases fall back to a managed filter over the SQL-status-filtered rows: an unfiltered
    /// (no agent) read, where rows whose conversation no longer resolves must be dropped after the
    /// conversation lookup and would otherwise corrupt a SQL count; and a non-MinValue
    /// <c>UpdatedAfter</c> window, which cannot be compared lexicographically because timestamps
    /// are persisted with their original UTC offset. Both produce the identical observable page.
    /// </remarks>
    public override async Task<SessionSummaryPage> ListSummaryPageAsync(
        SessionSummaryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var metric = _storeMetrics?.Start("session", "summary-page", recordAllocatedBytes: true);

        var result = await RetryOnTransientAsync(async () =>
        {
            await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

            // Resolve the agent predicate to a conversation-id set before opening the connection:
            // the conversation store is a separate database and must not be queried while a reader
            // holds this one.
            List<string>? conversationIds = null;
            Dictionary<string, string>? canonicalOwners = null;
            if (query.MetadataOnly)
            {
                var ownership = await _conversationStore.ListOwnershipAsync(
                    query.AgentId is { Length: > 0 } ownerFilter ? AgentId.From(ownerFilter) : null,
                    cancellationToken).ConfigureAwait(false);
                canonicalOwners = ownership.ToDictionary(c => c.ConversationId.Value, c => c.AgentId.Value, StringComparer.Ordinal);
                conversationIds = canonicalOwners.Keys.Where(id => query.ConversationIdFilter is null
                    || string.Equals(id, query.ConversationIdFilter, StringComparison.Ordinal)).ToList();
                if (conversationIds.Count == 0) return SessionSummaryPage.Empty;
            }
            else if (query.AgentId is { Length: > 0 } agentFilter)
            {
                var owned = await _conversationStore
                    .ListAsync(AgentId.From(agentFilter), cancellationToken)
                    .ConfigureAwait(false);
                conversationIds = owned.Select(c => c.ConversationId.Value).ToList();
                if (query.ConversationIdFilter is { Length: > 0 } scoped)
                    conversationIds = conversationIds.Where(id => string.Equals(id, scoped, StringComparison.Ordinal)).ToList();

                // An agent with no conversations owns no sessions. Answer without touching SQL so
                // an empty IN () is never emitted.
                if (conversationIds.Count == 0)
                    return SessionSummaryPage.Empty;
            }
            else if (query.ConversationIdFilter is { Length: > 0 } onlyConversation)
            {
                conversationIds = [onlyConversation];
            }

            if (query.ConversationIds is not null)
            {
                var eligible = query.ConversationIds.Select(id => id.Value).ToHashSet(StringComparer.Ordinal);
                conversationIds = conversationIds is null
                    ? eligible.ToList()
                    : conversationIds.Where(eligible.Contains).ToList();
                if (conversationIds.Count == 0)
                    return SessionSummaryPage.Empty;
            }

            var clauses = new List<string>();
            if (!query.IncludeInactive)
            {
                // Mirrors SqliteDataReaderExtensions.ParseStatus: NULL/unknown parses to Active, and the
                // legacy 'closed' value parses to Sealed.
                clauses.Add("lower(coalesce(s.status, 'active')) NOT IN ('sealed', 'expired', 'closed')");
            }

            var conversationParameters = new List<string>();
            if (conversationIds is not null)
            {
                for (var i = 0; i < conversationIds.Count; i++)
                    conversationParameters.Add($"$conv{i}");
                clauses.Add($"s.conversation_id IN ({string.Join(", ", conversationParameters)})");
            }

            var where = clauses.Count == 0 ? string.Empty : "WHERE " + string.Join("\n  AND ", clauses);

            // The window can only be pushed into SQL when every row the query returns is a row the
            // caller will actually see. That needs (a) no managed UpdatedAfter filter and (b) a
            // conversation-id set, so no row can be dropped later for an unresolvable agent.
            var boundedInSql = query.UpdatedAfter == DateTimeOffset.MinValue
                && conversationIds is not null
                && query.Limit is not null;

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var offset = Math.Max(query.Offset, 0);
            var totalCount = -1;
            if (boundedInSql)
            {
                await using var countCommand = connection.CreateCommand();
                countCommand.CommandText = $"SELECT COUNT(*) FROM sessions s\n{where}";
                for (var i = 0; i < conversationIds!.Count; i++)
                    countCommand.Parameters.AddWithValue(conversationParameters[i], conversationIds[i]);
                totalCount = Convert.ToInt32(
                    await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = boundedInSql
                ? BuildBoundedSummaryPageSql(where)
                : $"""
                    SELECT s.id, s.channel_type, s.session_type, s.status,
                           s.created_at, s.updated_at, s.conversation_id,
                           (SELECT COUNT(*) FROM session_history h WHERE h.session_id = s.id) AS message_count
                    FROM sessions s
                    {where}
                    ORDER BY s.updated_at DESC, s.id ASC
                    """;

            if (conversationIds is not null)
            {
                for (var i = 0; i < conversationIds.Count; i++)
                    command.Parameters.AddWithValue(conversationParameters[i], conversationIds[i]);
            }

            if (boundedInSql)
            {
                command.Parameters.AddWithValue("$limit", query.Limit!.Value);
                command.Parameters.AddWithValue("$offset", offset);
            }

            var rows = new List<SqliteDataReaderExtensions.SessionSummaryRow>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    rows.Add(reader.MapSummaryRow());
            }

            var summaries = new List<SessionSummary>(rows.Count);
            foreach (var row in rows)
            {
                var agentId = canonicalOwners is not null
                    ? canonicalOwners.GetValueOrDefault(row.ConversationId ?? "")
                    : await ResolveAgentForConversationAsync(row.ConversationId, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(agentId))
                    continue;

                summaries.Add(ToSummary(row, agentId));
            }

            if (!boundedInSql)
            {
                // Managed path: SessionSummaryWindow.ApplyQuery re-applies the whole predicate
                // (harmlessly idempotent for the clauses SQL already handled) and, critically,
                // filters before windowing.
                return SessionSummaryWindow.ApplyQuery(summaries, query);
            }

            return new SessionSummaryPage(
                summaries,
                totalCount,
                offset + summaries.Count < totalCount);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        metric?.Complete(result.Items.Count);
        return result;
    }

    /// <summary>
    /// Builds the common bounded page query so SQLite must materialize the filtered session
    /// window before it performs indexed history counts. The explicit materialization fence is
    /// intentional: without it the optimizer may flatten the CTE and recover the former
    /// corpus-wide work shape even though the outer result remains row-bounded.
    /// </summary>
    internal static string BuildBoundedSummaryPageSql(string where) => $"""
        WITH bounded_sessions AS MATERIALIZED (
            SELECT s.id, s.channel_type, s.session_type, s.status,
                   s.created_at, s.updated_at, s.conversation_id
            FROM sessions s
            {where}
            ORDER BY s.updated_at DESC, s.id ASC
            LIMIT $limit OFFSET $offset
        )
        SELECT b.id, b.channel_type, b.session_type, b.status,
               b.created_at, b.updated_at, b.conversation_id,
               (SELECT COUNT(*) FROM session_history h WHERE h.session_id = b.id) AS message_count
        FROM bounded_sessions b
        ORDER BY b.updated_at DESC, b.id ASC
        """;

    /// <summary>
    /// Projects a metadata-only session row plus its resolved agent into a
    /// <see cref="SessionSummary"/>. Shared by <see cref="ListSummariesAsync"/> and
    /// <see cref="ListSummaryPageAsync"/> so the two reads cannot disagree about
    /// <c>IsInteractive</c>.
    /// </summary>
    private static SessionSummary ToSummary(SqliteDataReaderExtensions.SessionSummaryRow row, string agentId)
    {
        // Mirror Session.IsInteractive: a user-facing session is UserAgent-typed and
        // not delivered over the internal "cron" channel.
        var isInteractive = row.Type.Equals(SessionType.UserAgent)
            && (!row.Channel.HasValue
                || !string.Equals(row.Channel.Value.Value, "cron", StringComparison.OrdinalIgnoreCase));

        return new SessionSummary(
            row.Id,
            agentId,
            row.Channel,
            row.Status,
            row.Type,
            isInteractive,
            row.Count,
            row.Created,
            row.Updated,
            row.ConversationId);
    }

    /// <summary>
    /// Returns sessions for a single conversation, using the
    /// <c>idx_sessions_conversation_created</c> index to avoid loading the
    /// full session table. Honours the same chronological-ascending /
    /// SessionId-tiebreaker contract as <see cref="SessionStoreBase.ListByConversationAsync"/>.
    /// </summary>
    public override async Task<IReadOnlyList<GatewaySession>> ListByConversationAsync(
        ConversationId conversationId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        // P9-I (#674): agent_id predicate removed — column is dropped post-migration.
        // The agentId argument is applied post-hydration via the inherited
        // SessionStoreBase contract: the hydrated AgentId comes from Conversation.AgentId
        // (resolved by HydrateAgentIdAsync) and is the authoritative owner. Note that
        // every session in a conversation has the same AgentId by construction
        // (Conversation.AgentId is init-only and shared across all its sessions), so
        // the agentId filter is effectively an assertion that the conversation belongs
        // to the requested agent — and is preserved here for API contract continuity.
        command.CommandText = """
            SELECT id
            FROM sessions
            WHERE conversation_id = $conversationId
            ORDER BY created_at ASC, id ASC
            """;
        command.Parameters.AddWithValue("$conversationId", conversationId.Value);

        var cacheGeneration = CaptureCacheGeneration();
        var sessions = new List<GatewaySession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var sessionId = SessionId.From(reader.GetString(0));
            var session = (_cache.TryGet(sessionId, out var c2) ? c2 : null)
                ?? await LoadSessionAsync(connection, sessionId, cancellationToken).ConfigureAwait(false);
            if (session is not null)
            {
                await PublishCachedSessionAsync(sessionId, session, cacheGeneration, cancellationToken).ConfigureAwait(false);
                if (agentId is null || session.AgentId == agentId)
                    sessions.Add(session);
            }
        }

        return sessions;
    }

    private async Task EnsureCreatedAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return; // double-check after acquiring lock

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            // #1436: filesystem-aware journal mode (WAL on local disk, DELETE on network
            // mounts) with bounded wal_autocheckpoint, consolidated into the shared helper.
            await _walMaintenance.ApplyJournalModeAsync(connection, connection.DataSource, cancellationToken: cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS sessions (
                    id TEXT PRIMARY KEY,
                    channel_type TEXT,
                    caller_id TEXT,
                    session_type TEXT,
                    participants_json TEXT,
                    status TEXT,
                    metadata TEXT,
                    created_at TEXT,
                    updated_at TEXT,
                    expires_at TEXT,
                    conversation_id TEXT
                );

                CREATE TABLE IF NOT EXISTS session_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    session_id TEXT,
                    role TEXT,
                    content TEXT,
                    timestamp TEXT,
                    tool_name TEXT,
                    tool_call_id TEXT,
                    is_compaction_summary INTEGER NOT NULL DEFAULT 0,
                    is_replay_banner INTEGER NOT NULL DEFAULT 0,
                    is_crash_sentinel INTEGER NOT NULL DEFAULT 0,
                    is_history INTEGER NOT NULL DEFAULT 0,
                    trigger_type TEXT,
                    message_kind TEXT,
                    persistence_key TEXT,
                    tool_invocation_id INTEGER
                );

                CREATE TABLE IF NOT EXISTS sub_agent_sessions (
                    id TEXT PRIMARY KEY,
                    parent_session_id TEXT NOT NULL,
                    parent_agent_id TEXT NOT NULL,
                    child_agent_id TEXT NOT NULL,
                    archetype TEXT,
                    started_at TEXT NOT NULL,
                    ended_at TEXT,
                    status TEXT NOT NULL DEFAULT 'Running',
                    detail_json TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_sub_agent_sessions_parent ON sub_agent_sessions(parent_session_id);
                CREATE INDEX IF NOT EXISTS idx_sub_agent_sessions_child ON sub_agent_sessions(child_agent_id);
                CREATE INDEX IF NOT EXISTS idx_session_history_session_id ON session_history(session_id);
                CREATE INDEX IF NOT EXISTS idx_sessions_created_at ON sessions(created_at);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // Migrate before creating indexes that reference additive columns. Legacy
            // session_history tables do not have is_crash_sentinel until this completes.
            await MigrateAsync(connection, cancellationToken).ConfigureAwait(false);
            await using (var crashSentinelIndex = connection.CreateCommand())
            {
                crashSentinelIndex.CommandText =
                    "CREATE INDEX IF NOT EXISTS idx_session_history_crash_sentinel ON session_history(is_crash_sentinel, session_id);";
                await crashSentinelIndex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await using (var subAgentDetailMigration = connection.CreateCommand())
            {
                subAgentDetailMigration.CommandText = "ALTER TABLE sub_agent_sessions ADD COLUMN detail_json TEXT";
                await SqliteAdditiveMigration.ExecuteAsync(subAgentDetailMigration, cancellationToken).ConfigureAwait(false);
            }
            await using (var receiptMigration = connection.CreateCommand())
            {
                receiptMigration.CommandText = "ALTER TABLE sub_agent_sessions ADD COLUMN consumed_tool_call_id TEXT";
                await SqliteAdditiveMigration.ExecuteAsync(receiptMigration, cancellationToken).ConfigureAwait(false);
            }
            await using (var spawnCallMigration = connection.CreateCommand())
            {
                spawnCallMigration.CommandText = "ALTER TABLE sub_agent_sessions ADD COLUMN spawning_tool_call_id TEXT";
                await SqliteAdditiveMigration.ExecuteAsync(spawnCallMigration, cancellationToken).ConfigureAwait(false);
                spawnCallMigration.CommandText = "CREATE INDEX IF NOT EXISTS idx_subagent_spawn_call ON sub_agent_sessions(parent_session_id, spawning_tool_call_id)";
                await spawnCallMigration.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await EnsureToolInvocationSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            await EnsureAgentRunSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            await EnsureProviderUsageSchemaAsync(connection, cancellationToken).ConfigureAwait(false);

            // P9-I (#674): the legacy idx_sessions_conversation_agent index referenced
            // the (now-dropped) agent_id column. Migration below drops the old shape
            // and recreates as (conversation_id, created_at, id). For fresh DBs this
            // CREATE INDEX IF NOT EXISTS catches the new shape immediately.
            await using var convIndexCmd = connection.CreateCommand();
            convIndexCmd.CommandText =
                "CREATE INDEX IF NOT EXISTS idx_sessions_conversation_created ON sessions(conversation_id, created_at, id);";
            await convIndexCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // P9-I (#674): orphan migration runs BEFORE the column drop because it
            // reads the legacy agent_id column. Gated on column existence so fresh DBs
            // skip the scan entirely.
            var hasAgentIdColumn = await HasColumnAsync(connection, "sessions", "agent_id", cancellationToken).ConfigureAwait(false);
            if (hasAgentIdColumn)
            {
                await MigrateOrphanedSessionsAsync(connection, _conversationStore, cancellationToken).ConfigureAwait(false);
            }

            // P9-F (#657): forward any legacy participants_json into the conversation
            // store's normalised participant set. Idempotent (INSERT OR IGNORE inside
            // AddParticipantsAsync). Runs on every startup; cheap when the legacy column
            // has aged out across deployments.
            await BackfillParticipantsToConversationsAsync(connection, _conversationStore, cancellationToken).ConfigureAwait(false);

            // #2188: self-heal sessions whose non-null conversation_id references a
            // conversation that no longer exists. Left in place, each such row throws
            // on every load and (via CronSessionStartupReconciler) can crash gateway
            // startup. Runs on every startup regardless of the legacy agent_id column,
            // since a dangling reference can be created at any time by deleting a
            // conversation while a session row survives.
            await QuarantineDanglingConversationSessionsAsync(connection, _conversationStore, cancellationToken).ConfigureAwait(false);

            // P9-I (#674): drop the legacy agent_id column and its indexes once orphan
            // migration has completed. The column is no longer the source of truth —
            // Conversation.AgentId via IAgentIdentityResolver is. We log a verification
            // summary of any row whose agent_id column disagrees with the conversation's
            // AgentId so operators can spot pre-existing data corruption. SQLite >= 3.35
            // supports ALTER TABLE DROP COLUMN directly. Microsoft.Data.Sqlite ships
            // 3.46+ so this is unconditionally available.
            if (hasAgentIdColumn)
            {
                await DropLegacyAgentIdColumnAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            connection.Apply( CurrentSchemaVersion, Migrations);

            _initialized = true;
        }
        finally { _initLock.Release(); }
    }

    private Task<IDisposable> AcquireSessionLockAsync(SessionId sessionId, CancellationToken cancellationToken)
        => _sessionLocks.AcquireAsync(sessionId, cancellationToken);

    /// <summary>
    /// Returns <c>true</c> when the named column exists on the given SQLite table.
    /// Implemented via <c>PRAGMA table_info(<paramref name="table"/>)</c> which is the
    /// portable, schema-version-independent way to introspect SQLite. Used by P9-I
    /// migration paths to gate legacy <c>agent_id</c> reads/writes/drops so fresh DBs
    /// skip the entire orphan-migration + column-drop dance.
    /// </summary>
    private static Task<bool> HasColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        CancellationToken cancellationToken)
        => HasColumnAsync(connection, table, column, transaction: null, cancellationToken);

    private static async Task<bool> HasColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        // PRAGMA does not support parameter binding for the table name in older SQLite
        // versions; interpolation is safe here because `table` is a hardcoded literal
        // controlled by callers (not user input).
        cmd.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // table_info columns: cid, name, type, notnull, dflt_value, pk
            var name = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (string.Equals(name, column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// P9-I (#674): drops the legacy <c>sessions.agent_id</c> column and the two
    /// indexes that referenced it. SQLite refuses <c>DROP COLUMN</c> on a column that
    /// is part of any index, so the dependent <c>idx_sessions_agent_id</c> and
    /// <c>idx_sessions_conversation_agent</c> indexes are dropped first. After the
    /// column drop the new conversation-routing index <c>idx_sessions_conversation_created</c>
    /// is created (the fresh-DB shape — it may already exist from the prior CREATE INDEX
    /// IF NOT EXISTS in EnsureCreatedAsync, in which case this is a no-op).
    /// </summary>
    /// <remarks>
    /// A verification scan runs first: any session whose stamped <c>conversation_id</c>
    /// resolves to a different <see cref="Conversation.AgentId"/> than the row's
    /// legacy <c>agent_id</c> column is logged as a warning. We log-and-proceed rather
    /// than fail because the new source of truth (Conversation.AgentId) is the
    /// authoritative durable value post-P9-H; the legacy column was effectively
    /// read-only and may contain stale data from pre-migration writes.
    /// </remarks>
    private async Task DropLegacyAgentIdColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (BeforeLegacyAgentIdMigrationTransactionAsync is { } beforeTransaction)
            await beforeTransaction(cancellationToken).ConfigureAwait(false);

        await using var transaction = connection.BeginTransaction(deferred: false);

        // Another process may have completed the migration after this store's outer probe.
        // Revalidate only after taking SQLite's database-wide writer lock.
        if (!await HasColumnAsync(connection, "sessions", "agent_id", transaction, cancellationToken).ConfigureAwait(false))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await VerifyAgentIdColumnConsistencyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        await using (var dropAgentIndex = connection.CreateCommand())
        {
            dropAgentIndex.Transaction = transaction;
            dropAgentIndex.CommandText = "DROP INDEX IF EXISTS idx_sessions_agent_id;";
            await dropAgentIndex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var dropConvIndex = connection.CreateCommand())
        {
            dropConvIndex.Transaction = transaction;
            dropConvIndex.CommandText = "DROP INDEX IF EXISTS idx_sessions_conversation_agent;";
            await dropConvIndex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (BeforeLegacyAgentIdColumnDropAsync is { } beforeColumnDrop)
            await beforeColumnDrop(cancellationToken).ConfigureAwait(false);

        await using (var dropColumn = connection.CreateCommand())
        {
            dropColumn.Transaction = transaction;
            dropColumn.CommandText = "ALTER TABLE sessions DROP COLUMN agent_id;";
            await dropColumn.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var newIndex = connection.CreateCommand())
        {
            newIndex.Transaction = transaction;
            newIndex.CommandText =
                "CREATE INDEX IF NOT EXISTS idx_sessions_conversation_created ON sessions(conversation_id, created_at, id);";
            await newIndex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "P9-I: dropped legacy 'sessions.agent_id' column and dependent indexes. " +
            "AgentId is now hydrated from Conversation.AgentId via IAgentIdentityResolver.");
    }

    /// <summary>
    /// Logs a warning for every row whose legacy <c>agent_id</c> column disagrees
    /// with the owning <see cref="Conversation.AgentId"/>. Read-only — never mutates
    /// rows. Skipped (and logged) when a row has a non-null <c>agent_id</c> but no
    /// resolvable conversation, which indicates pre-existing orphan data the migration
    /// could not link.
    /// </summary>
    private async Task VerifyAgentIdColumnConsistencyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var scanCmd = connection.CreateCommand();
        scanCmd.Transaction = transaction;
        scanCmd.CommandText = """
            SELECT id, agent_id, conversation_id
            FROM sessions
            WHERE agent_id IS NOT NULL
            """;

        var mismatches = 0;
        var unresolvable = 0;
        await using var reader = await scanCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var sessionId = reader.GetString(0);
            var legacyAgentId = reader.GetString(1);
            var convIdValue = reader.IsDBNull(2) ? null : reader.GetString(2);

            if (convIdValue is null)
            {
                unresolvable++;
                continue;
            }

            var conv = await _conversationStore.GetAsync(ConversationId.From(convIdValue), cancellationToken).ConfigureAwait(false);
            if (conv is null)
            {
                unresolvable++;
                continue;
            }

            if (!string.Equals(conv.AgentId.Value, legacyAgentId, StringComparison.Ordinal))
            {
                mismatches++;
                _logger.LogWarning(
                    "P9-I verification: session {SessionId} legacy agent_id={LegacyAgentId} disagrees with Conversation.AgentId={ConversationAgentId} on {ConversationId}. Conversation.AgentId wins.",
                    sessionId, legacyAgentId, conv.AgentId.Value, convIdValue);
            }
        }

        if (mismatches > 0 || unresolvable > 0)
        {
            _logger.LogWarning(
                "P9-I verification summary: {Mismatches} session(s) had a legacy agent_id that disagreed with the conversation, {Unresolvable} session(s) had no resolvable conversation. Authoritative AgentId is the conversation's.",
                mismatches, unresolvable);
        }
    }

    private static async Task MigrateAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        foreach (var migration in new[]
                 {
                     ("tool_name", "TEXT"),
                     ("tool_call_id", "TEXT"),
                     ("is_compaction_summary", "INTEGER NOT NULL DEFAULT 0"),
                     // #3046: marks a gateway-authored restart-replay banner so the projector can
                     // admit it to the LLM view on cold resume. Idempotent ALTER so pre-#3046 DBs
                     // gain the column on first open; existing rows read back as false.
                     ("is_replay_banner", "INTEGER NOT NULL DEFAULT 0"),
                     ("tool_args", "TEXT"),
                     // Distinguishes result arguments stored on the invocation from historical NULL projections.
                     ("tool_args_from_invocation", "INTEGER NOT NULL DEFAULT 0"),
                     // Explicit provenance preserves NULL-kind and historically absent content.
                     ("tool_content_from_invocation", "INTEGER NOT NULL DEFAULT 0"),
                     ("tool_is_error", "INTEGER NOT NULL DEFAULT 0"),
                     ("is_crash_sentinel", "INTEGER NOT NULL DEFAULT 0"),
                     ("is_history", "INTEGER NOT NULL DEFAULT 0"),
                     // P9-E (#645): trigger_type captures the proxy origin of a turn
                     // (Cron/Soul/Heartbeat/Memory). Idempotent ALTER guarantees existing
                     // pre-P9-E DBs gain the column on the first post-upgrade open.
                     ("trigger_type", "TEXT"),
                     // #1191: thinking content persistence for portal reload
                     ("thinking_content", "TEXT"),
                     // #2149: orthogonal typed message kind (message / subagent-completion /
                     // subagent-response). Idempotent ALTER so pre-#2149 DBs gain the column on
                     // the first post-upgrade open; a missing/NULL value reads back as the
                     // default MessageKind.Message.
                     ("message_kind", "TEXT"),
                     // #2840: optional origin attribution for an entry ("api:cron:pr-doctor"), so a
                     // message posted by a script is distinguishable from a human turn in history.
                     // Idempotent ALTER; a missing/NULL value reads back as null (no attribution).
                     ("sender_id", "TEXT"),
                     // #3907: makes append retries idempotent even when a prior commit succeeded but
                     // the caller observed a transient I/O error before receiving RETURNING id.
                     ("persistence_key", "TEXT"),
                     ("tool_invocation_id", "INTEGER"),
                     ("agent_run_id", "TEXT"),
                     ("tool_is_incomplete", "INTEGER NOT NULL DEFAULT 0")
                 })
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"ALTER TABLE session_history ADD COLUMN {migration.Item1} {migration.Item2}";
            await SqliteAdditiveMigration.ExecuteAsync(cmd, cancellationToken).ConfigureAwait(false);
        }

        await using (var persistenceKeyIndex = connection.CreateCommand())
        {
            persistenceKeyIndex.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS idx_session_history_persistence_key ON session_history(session_id, persistence_key) WHERE persistence_key IS NOT NULL";
            await persistenceKeyIndex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var migration in new[]
                 {
                     ("session_type", "TEXT"),
                     ("participants_json", "TEXT"),
                     ("conversation_id", "TEXT"),
                     ("expires_at", "TEXT")
                 })
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"ALTER TABLE sessions ADD COLUMN {migration.Item1} {migration.Item2}";
            await SqliteAdditiveMigration.ExecuteAsync(cmd, cancellationToken).ConfigureAwait(false);
        }

        await using var renameStatus = connection.CreateCommand();
        renameStatus.CommandText = """
            UPDATE sessions
            SET status = 'Sealed'
            WHERE lower(status) = 'closed'
            """;
        await renameStatus.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureToolInvocationSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS tool_invocations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                tool_call_id TEXT NOT NULL,
                tool_name TEXT,
                arguments_json TEXT,
                started_at TEXT,
                completed_at TEXT,
                status TEXT NOT NULL CHECK (status IN ('incomplete', 'success', 'error', 'unknown')),
                is_error INTEGER NOT NULL DEFAULT 0 CHECK (is_error IN (0, 1)),
                result_content TEXT,
                result_bytes INTEGER NOT NULL DEFAULT 0 CHECK (result_bytes >= 0),
                result_sha256 TEXT,
                retention_state TEXT NOT NULL DEFAULT 'hot' CHECK (retention_state IN ('hot', 'warm', 'cold', 'expired')),
                UNIQUE(session_id, tool_call_id)
            );
            CREATE INDEX IF NOT EXISTS idx_tool_invocations_session_started ON tool_invocations(session_id, started_at, id);
            CREATE INDEX IF NOT EXISTS idx_tool_invocations_retention_completed ON tool_invocations(retention_state, completed_at) WHERE completed_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_session_history_tool_invocation_id ON session_history(tool_invocation_id) WHERE tool_invocation_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_session_history_unlinked_tool_sibling ON session_history(session_id, tool_call_id, agent_run_id)
                WHERE tool_invocation_id IS NULL
                  AND (message_kind IN ('tool-start', 'tool-result')
                       OR (message_kind IS NULL AND role = 'tool'));
            CREATE INDEX IF NOT EXISTS idx_session_history_unlinked_tool_rows ON session_history(id)
                WHERE tool_invocation_id IS NULL
                  AND tool_call_id IS NOT NULL
                  AND (message_kind IN ('tool-start', 'tool-result')
                       OR (message_kind IS NULL AND role = 'tool'));

            CREATE TRIGGER IF NOT EXISTS trg_session_history_tool_invocation_insert
            BEFORE INSERT ON session_history WHEN NEW.tool_invocation_id IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM tool_invocations i WHERE i.id = NEW.tool_invocation_id AND i.session_id = NEW.session_id)
            BEGIN SELECT RAISE(ABORT, 'session_history tool invocation must belong to the same session'); END;
            CREATE TRIGGER IF NOT EXISTS trg_session_history_tool_invocation_update
            BEFORE UPDATE OF session_id, tool_invocation_id ON session_history WHEN NEW.tool_invocation_id IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM tool_invocations i WHERE i.id = NEW.tool_invocation_id AND i.session_id = NEW.session_id)
            BEGIN SELECT RAISE(ABORT, 'session_history tool invocation must belong to the same session'); END;
            CREATE TRIGGER IF NOT EXISTS trg_tool_invocation_identity_update
            BEFORE UPDATE OF id, session_id ON tool_invocations WHEN EXISTS (
                SELECT 1 FROM session_history h WHERE h.tool_invocation_id = OLD.id
                  AND (NEW.id <> OLD.id OR h.session_id <> NEW.session_id))
            BEGIN SELECT RAISE(ABORT, 'linked tool invocation identity cannot change'); END;
            CREATE TRIGGER IF NOT EXISTS trg_tool_invocation_delete
            BEFORE DELETE ON tool_invocations WHEN EXISTS (
                SELECT 1 FROM session_history h WHERE h.tool_invocation_id = OLD.id)
            BEGIN SELECT RAISE(ABORT, 'linked tool invocation cannot be deleted'); END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        foreach (var column in new[] { "agent_run_id", "provider_tool_call_id" })
        {
            await using var migration = connection.CreateCommand();
            migration.CommandText = $"ALTER TABLE tool_invocations ADD COLUMN {column} TEXT";
            await SqliteAdditiveMigration.ExecuteAsync(migration, cancellationToken).ConfigureAwait(false);
        }
        await using var runIndex = connection.CreateCommand();
        runIndex.CommandText = "CREATE INDEX IF NOT EXISTS idx_tool_invocations_session_run ON tool_invocations(session_id, agent_run_id, id)";
        await runIndex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds every session with no <c>conversation_id</c>, groups them by agent, and
    /// links each group to the agent's legacy conversation via
    /// <see cref="LegacyConversationResolver"/>. The most recently updated orphaned
    /// session becomes <see cref="Conversation.ActiveSessionId"/>.
    /// Safe to run on every startup — no-op when there are no orphaned rows.
    /// </summary>
    private async Task MigrateOrphanedSessionsAsync(
        SqliteConnection connection,
        IConversationStore conversationStore,
        CancellationToken cancellationToken)
    {
        // Collect distinct agents that have at least one orphaned session.
        await using var agentCmd = connection.CreateCommand();
        agentCmd.CommandText = """
            SELECT DISTINCT agent_id
            FROM sessions
            WHERE conversation_id IS NULL
              AND agent_id IS NOT NULL
            """;

        var agents = new List<string>();
        await using (var agentReader = await agentCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await agentReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                agents.Add(agentReader.GetString(0));
        }

        if (agents.Count == 0)
            return;

        // Use the shared resolver so startup migration, save-time stamping, and
        // load-time backfill all converge on the same legacy:{agentId} title/Initiator/Kind.
        var resolver = _legacyResolver ?? new LegacyConversationResolver(conversationStore, logger: null);
        var totalMigrated = 0;

        foreach (var agentIdValue in agents)
        {
            var agentId = AgentId.From(agentIdValue);
            var conversation = await resolver
                .ResolveAsync(agentId, LegacyResolveReason.StartupMigration, cancellationToken)
                .ConfigureAwait(false);
            var convIdValue = conversation.ConversationId.Value;

            // Find the most recently updated orphaned session for this agent.
            await using var latestCmd = connection.CreateCommand();
            latestCmd.CommandText = """
                SELECT id
                FROM sessions
                WHERE conversation_id IS NULL
                  AND agent_id = $agentId
                ORDER BY updated_at DESC
                LIMIT 1
                """;
            latestCmd.Parameters.AddWithValue("$agentId", agentIdValue);
            var latestSessionId = (string?)await latestCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            // Bulk-update all orphaned sessions for this agent.
            await using var updateCmd = connection.CreateCommand();
            updateCmd.CommandText = """
                UPDATE sessions
                SET conversation_id = $convId
                WHERE conversation_id IS NULL
                  AND agent_id = $agentId
                """;
            updateCmd.Parameters.AddWithValue("$convId", convIdValue);
            updateCmd.Parameters.AddWithValue("$agentId", agentIdValue);
            var count = await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            totalMigrated += count;

            // Point the conversation at the most recently active orphaned session via
            // the shared resolver helper — first-wins under the per-agent lock so any
            // concurrent stamping from a load-time backfill races safely.
            if (latestSessionId is not null)
            {
                await resolver.BindActiveSessionIfNoneAsync(
                    conversation,
                    SessionId.From(latestSessionId),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        _logger.LogInformation(
            "Orphaned session migration: linked {Count} session(s) across {AgentCount} agent(s) to their legacy conversations.",
            totalMigrated, agents.Count);
    }

    /// <summary>
    /// #2188 self-heal: finds sessions whose non-null <c>conversation_id</c> has no
    /// matching row in the conversation store and deletes them (row + history) with a
    /// logged summary. Such a row is unrecoverable - its owning agent can only be
    /// resolved from <see cref="Conversation.AgentId"/>, which is gone - so quarantining
    /// it prevents the fatal enumeration/startup crash described in the issue. Safe to
    /// run on every startup: a no-op when every conversation_id resolves.
    /// </summary>
    private async Task QuarantineDanglingConversationSessionsAsync(
        SqliteConnection connection,
        IConversationStore conversationStore,
        CancellationToken cancellationToken)
    {
        // Collect distinct non-null conversation ids referenced by session rows.
        await using var scanCmd = connection.CreateCommand();
        scanCmd.CommandText = """
            SELECT id, conversation_id
            FROM sessions
            WHERE conversation_id IS NOT NULL
              AND conversation_id != ''
            """;

        var rows = new List<(string SessionId, string ConversationId)>();
        await using (var reader = await scanCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (rows.Count == 0)
            return;

        // Resolve each distinct conversation once; a conversation that returns null is
        // deleted, so every session referencing it is unrecoverable.
        var resolution = new Dictionary<string, bool>(StringComparer.Ordinal);
        var danglingSessionIds = new List<string>();
        foreach (var (sessionId, convIdValue) in rows)
        {
            if (!resolution.TryGetValue(convIdValue, out var exists))
            {
                var conversation = await conversationStore
                    .GetOwnershipAsync(ConversationId.From(convIdValue), cancellationToken)
                    .ConfigureAwait(false);
                exists = conversation is not null;
                resolution[convIdValue] = exists;
            }

            if (!exists)
                danglingSessionIds.Add(sessionId);
        }

        if (danglingSessionIds.Count == 0)
            return;

        // Delete each dangling session and its history in a single transaction.
        await using var transaction = connection.BeginTransaction();
        foreach (var sessionId in danglingSessionIds)
        {
            await using var deleteHistory = connection.CreateCommand();
            deleteHistory.Transaction = transaction;
            deleteHistory.CommandText = "DELETE FROM session_history WHERE session_id = $id";
            deleteHistory.Parameters.AddWithValue("$id", sessionId);
            await deleteHistory.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var deleteInvocations = connection.CreateCommand();
            deleteInvocations.Transaction = transaction;
            deleteInvocations.CommandText = "DELETE FROM tool_invocations WHERE session_id = $id";
            deleteInvocations.Parameters.AddWithValue("$id", sessionId);
            await deleteInvocations.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var deleteSession = connection.CreateCommand();
            deleteSession.Transaction = transaction;
            deleteSession.CommandText = "DELETE FROM sessions WHERE id = $id";
            deleteSession.Parameters.AddWithValue("$id", sessionId);
            await deleteSession.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // Evict any cached copy so a later read cannot resurrect the healed row.
            InvalidateCachedSession(SessionId.From(sessionId));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogWarning(
            "Dangling-conversation self-heal (#2188): quarantined {Count} unrecoverable session(s) whose conversation no longer exists: {SessionIds}.",
            danglingSessionIds.Count,
            string.Join(", ", danglingSessionIds));
    }

    /// <summary>
    /// P9-F (#657): one-shot startup backfill that forwards legacy
    /// <c>sessions.participants_json</c> entries into the conversation store's normalised
    /// participant set. Sessions are grouped by <c>conversation_id</c> and each group is
    /// dispatched to <see cref="IConversationStore.AddParticipantsAsync"/> — idempotent
    /// (<c>INSERT OR IGNORE</c>) so safe to re-run on every startup. Sessions with a NULL
    /// <c>conversation_id</c> are skipped here because the orphan migration immediately
    /// preceding this call already stamps a legacy conversation onto them, so by the time
    /// this scan runs every row that has participants has a destination.
    /// </summary>
    private async Task BackfillParticipantsToConversationsAsync(
        SqliteConnection connection,
        IConversationStore conversationStore,
        CancellationToken cancellationToken)
    {
        await using var scanCmd = connection.CreateCommand();
        scanCmd.CommandText = """
            SELECT conversation_id, participants_json
            FROM sessions
            WHERE participants_json IS NOT NULL
              AND participants_json != ''
              AND participants_json != '[]'
              AND conversation_id IS NOT NULL
            """;

        var byConversation = new Dictionary<string, List<SessionParticipant>>(StringComparer.Ordinal);
        await using (var reader = await scanCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var convId = reader.GetString(0);
                var json = reader.GetString(1);
                List<SessionParticipant> participants;
                try
                {
                    participants = DeserializeParticipants(json);
                }
                catch (JsonException ex)
                {
                    // #1751: skip a single corrupt participants_json row rather than aborting the
                    // whole backfill scan. The other valid rows must still be forwarded.
                    _logger.LogWarning(
                        ex,
                        "Skipping corrupt participants_json while backfilling participants for conversation '{ConversationId}'.",
                        convId);
                    continue;
                }
                if (participants.Count == 0)
                    continue;

                if (!byConversation.TryGetValue(convId, out var list))
                {
                    list = [];
                    byConversation[convId] = list;
                }
                list.AddRange(participants);
            }
        }

        if (byConversation.Count == 0)
            return;

        var totalRows = 0;
        foreach (var (convIdString, participants) in byConversation)
        {
            var convId = ConversationId.From(convIdString);
            // Pre-dedupe by CitizenId. AddParticipantsAsync dedupes again, but a smaller
            // payload keeps the conversation-store transaction lighter.
            var deduped = participants
                .GroupBy(p => p.CitizenId)
                .Select(g => g.First())
                .ToList();
            await conversationStore.AddParticipantsAsync(convId, deduped, cancellationToken).ConfigureAwait(false);
            totalRows += deduped.Count;
        }

        _logger.LogInformation(
            "Participant backfill (Sqlite session store): forwarded {Count} participant entries across {ConvCount} conversation(s).",
            totalRows, byConversation.Count);
    }

    /// <summary>
    /// Defensively backfills a session whose <see cref="Session.ConversationId"/> is null
    /// at save time by stamping it with the agent's legacy conversation. This catches the
    /// narrow window between <see cref="EnsureCreatedAsync"/> startup migration completing
    /// and a caller saving a fresh orphan-shaped session (e.g. a test fixture, a code path
    /// that constructs a <see cref="Session"/> without binding it first). Without the
    /// stamp the row would land as <c>conversation_id IS NULL</c> and only be caught on the
    /// next process restart.
    /// </summary>
    /// <remarks>
    /// Mutates <paramref name="session"/> in place so the caller observes the stamped
    /// value and downstream readers see a consistent view. Returns silently when no
    /// conversation store is configured (back-compat for test composition roots that
    /// register a session store without a conversation store).
    /// </remarks>
    private async Task EnsureConversationIdStampedAsync(GatewaySession session, CancellationToken cancellationToken)
    {
        if (session.ConversationId.IsInitialized())
            return;
        if (_legacyResolver is null)
            return;

        var legacy = await _legacyResolver
            .ResolveAsync(session.AgentId, LegacyResolveReason.SaveTimeStamp, cancellationToken)
            .ConfigureAwait(false);
        session.ConversationId = legacy.ConversationId;

        // If this is the current active session, also bind it as the conversation's
        // active session pointer so the canonical reset path (DefaultConversationResetService)
        // can find it. Sealed/Suspended/Expired sessions are not bound.
        if (session.Status == SessionStatus.Active)
        {
            await _legacyResolver.BindActiveSessionIfNoneAsync(legacy, session.SessionId, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogWarning(
            "Session {SessionId} for agent {AgentId} was saved with no ConversationId; stamped legacy conversation {LegacyConversationId}.",
            session.SessionId, session.AgentId, legacy.ConversationId);
    }

    /// <summary>
    /// P9-I (#674): hydrates <see cref="GatewaySession.AgentId"/> on a loaded session
    /// from <see cref="Conversation.AgentId"/>. Replaces the deleted load-time read of
    /// the legacy <c>sessions.agent_id</c> column. Throws <see cref="InvalidOperationException"/>
    /// when <c>ConversationId</c> is unset (data corruption — the orphan migration should
    /// have stamped every row) or the conversation does not exist in the conversation
    /// store (also corruption — the conversation row was deleted out from under the
    /// session).
    /// </summary>
    /// <remarks>
    /// Uses a positive-only <see cref="BoundedLruCache{TKey,TValue}"/> cache keyed by
    /// <see cref="ConversationId"/>. The cache is safe because <see cref="Conversation.AgentId"/>
    /// is init-only (verified by <c>ConversationAgentIdImmutabilityArchitectureTests</c>).
    /// Negative results are not cached so a create-then-resolve race never observes a
    /// sticky null.
    /// </remarks>
    private async Task HydrateAgentIdAsync(GatewaySession session, CancellationToken cancellationToken)
    {
        if (!session.ConversationId.IsInitialized())
        {
            throw new UnrecoverableSessionException(
                session.SessionId.Value,
                $"Session '{session.SessionId.Value}' has an unset ConversationId after load. " +
                "Post-P9-I, every session row is guaranteed to carry a non-null conversation_id " +
                "(the orphan migration runs on every startup before this load could be served). " +
                "Either the database was modified externally or the migration failed silently — " +
                "inspect SqliteSessionStore logs at startup.");
        }

        if (_agentIdCache.TryGet(session.ConversationId, out var cached))
        {
            session.HydrateAgentId(cached);
            return;
        }

        var conversation = await _conversationStore.GetAsync(session.ConversationId, cancellationToken).ConfigureAwait(false);
        if (conversation is null)
        {
            throw new UnrecoverableSessionException(
                session.SessionId.Value,
                $"Session '{session.SessionId.Value}' references conversation '{session.ConversationId.Value}' " +
                "which does not exist in the conversation store. AgentId cannot be hydrated. " +
                "This indicates that the conversation was deleted while the session row remained — " +
                "the session is unrecoverable.");
        }

        _agentIdCache.Set(session.ConversationId, conversation.AgentId);
        session.HydrateAgentId(conversation.AgentId);
    }

    private async Task<GatewaySession?> LoadSessionAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await LoadSessionAsync(connection, sessionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<GatewaySession?> LoadSessionAsync(SqliteConnection connection, SessionId sessionId, CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var sessionCommand = connection.CreateCommand();
        sessionCommand.Transaction = transaction;
        // P9-I (#674): agent_id column removed from SELECT — AgentId is hydrated via
        // HydrateAgentIdAsync below from Conversation.AgentId. The column itself is
        // dropped from the schema by DropLegacyAgentIdColumnAsync at startup.
        sessionCommand.CommandText = """
            SELECT id, channel_type, caller_id, session_type, participants_json, status, metadata, created_at, updated_at, expires_at, conversation_id
            FROM sessions
            WHERE id = $sessionId
            """;
        sessionCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);

        await using var reader = await sessionCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        // #1627: the per-session row ordinals live in SqliteDataReaderExtensions.MapSession - the single
        // source of truth for this shape. participants_json is read-and-discarded there (P9-F);
        // a NULL conversation_id leaves Session.ConversationId at its uninitialized sentinel.
        var mapped = reader.MapSession();
        var session = new GatewaySession(mapped.Session, _redactor)
        {
            // P9-I (#674): AgentId is no longer sourced from a legacy column on the
            // session row - it's hydrated immediately below via HydrateAgentIdAsync
            // from Conversation.AgentId. We construct GatewaySession with the
            // CallerId from the row and leave AgentId to HydrateAgentId(...).
            CallerId = mapped.CallerId
        };


        await reader.DisposeAsync().ConfigureAwait(false);

        await using var historyCommand = connection.CreateCommand();
        historyCommand.Transaction = transaction;
        historyCommand.CommandText = """
            SELECT h.id, h.persistence_key, h.role,
                   COALESCE(h.content, CASE WHEN (h.message_kind='tool-result' OR h.tool_content_from_invocation=1) THEN i.result_content END) AS content,
                   h.timestamp, h.tool_name, h.tool_call_id, h.is_compaction_summary,
                   CASE WHEN h.tool_args IS NOT NULL THEN h.tool_args
                        WHEN h.message_kind='tool-start' OR h.tool_args_from_invocation=1
                        THEN i.arguments_json END AS tool_args,
                   h.tool_is_error, h.is_crash_sentinel, h.is_history, h.trigger_type, h.thinking_content,
                   h.message_kind, h.sender_id, h.is_replay_banner, h.agent_run_id, h.tool_is_incomplete
            FROM session_history h
            LEFT JOIN tool_invocations i ON i.id=h.tool_invocation_id AND i.session_id=h.session_id
            WHERE h.session_id = $sessionId
            ORDER BY h.id ASC
            """;
        historyCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);

        await using var historyReader = await historyCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<SessionEntry>();
        while (await historyReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // #1627: all 12 history-column ordinals live in SqliteDataReaderExtensions.MapHistoryEntry.
            entries.Add(historyReader.MapHistoryEntry());

        }

        // Phase 3a (#531): the full transcript is preserved in storage; the LLM-visible
        // projection is computed at runtime via IsHistory/IsCrashSentinel flags. Legacy
        // pre-Phase-3a databases may contain multiple IsCompactionSummary rows all with
        // IsHistory=false because the old code applied a load-time slice to hide them;
        // collapse those forward so only the latest summary is LLM-visible after migration.
        var persistedEntries = entries;
        entries = SessionCompaction.ApplyLegacyHistoryProjection(entries);

        if (persistedEntries.Count > 0)
            session.AddEntries(persistedEntries);
        session.MarkCurrentHistoryPersisted();

        // The legacy projection changes persisted flags. Model that migration as an explicit
        // destructive replacement so the next aggregate save reconciles it rather than appending
        // a duplicate full transcript.
        if (!persistedEntries.SequenceEqual(entries))
            session.ReplaceHistory(entries);

        // #1627: re-stamp the persisted UpdatedAt after AddEntries so adding history rows
        // does not bump it past the value loaded from the sessions row. SessionRow surfaces the
        // row's updated_at directly (mapped.UpdatedAt) so we read it without reaching through to
        // the inner record's Session.UpdatedAt - that reach-through is banned by F-9 / Phase 7.
        session.UpdatedAt = mapped.UpdatedAt;

        // P9-I (#674): hydrate AgentId from Conversation.AgentId before returning. Every
        // load path (GetAsync, GetOrCreateAsync, EnumerateSessionsAsync, ListByConversationAsync)
        // routes through this method so callers always observe a hydrated AgentId.
        await HydrateAgentIdAsync(session, cancellationToken).ConfigureAwait(false);

        return session;
    }

    private async Task UpsertSessionAsync(
        SqliteConnection connection,
        GatewaySession session,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        IReadOnlyDictionary<string, object?>? metadataOverride = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // P9-I (#674): agent_id column removed — AgentId lives on Conversation.AgentId
        // and is hydrated on load via IAgentIdentityResolver. Writing it here is a no-op
        // post-migration because the column has been ALTER TABLE DROP COLUMN'd.
        command.CommandText = """
            INSERT INTO sessions (id, channel_type, caller_id, session_type, participants_json, status, metadata, created_at, updated_at, expires_at, conversation_id)
            VALUES ($id, $channelType, $callerId, $sessionType, $participantsJson, $status, $metadata, $createdAt, $updatedAt, $expiresAt, $conversationId)
            ON CONFLICT(id) DO UPDATE SET
                channel_type = excluded.channel_type,
                caller_id = excluded.caller_id,
                session_type = excluded.session_type,
                participants_json = excluded.participants_json,
                status = excluded.status,
                metadata = excluded.metadata,
                created_at = excluded.created_at,
                updated_at = excluded.updated_at,
                expires_at = excluded.expires_at,
                conversation_id = excluded.conversation_id
            """;
        command.Parameters.AddWithValue("$id", session.SessionId.Value);
        command.Parameters.AddWithValue("$channelType", session.ChannelType.HasValue ? session.ChannelType.Value.Value : DBNull.Value);
        command.Parameters.AddWithValue("$callerId", (object?)session.CallerId ?? DBNull.Value);
        command.Parameters.AddWithValue("$sessionType", session.SessionType.Value);
        // P9-F (#657): write `[]` so the backfill scan's "non-empty" filter excludes
        // new rows. The column is retained for one phase as a rollback source.
        command.Parameters.AddWithValue("$participantsJson", "[]");
        command.Parameters.AddWithValue("$status", session.Status.ToString());
        command.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(metadataOverride ?? session.Metadata, JsonOptions));
        command.Parameters.AddWithValue("$createdAt", session.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", session.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$expiresAt", (object?)session.ExpiresAt?.ToString("O") ?? DBNull.Value);
        // Phase 9 / P9-B-2 (#627): the save-time backfill (EnsureConversationIdStampedAsync,
        // line 136) is responsible for guaranteeing a non-default ConversationId by the
        // time we reach this writer. Fail loud here instead of silently writing a NULL
        // row — a NULL row would re-introduce the orphan condition the non-null flip is
        // supposed to prevent.
        if (!session.ConversationId.IsInitialized())
            throw new InvalidOperationException(
                $"Refusing to persist session '{session.SessionId.Value}' for agent " +
                $"'{session.AgentId.Value}' with an unset ConversationId. Save-time " +
                $"backfill (EnsureConversationIdStampedAsync) should have stamped this " +
                $"before reaching the writer. Either register an IConversationStore on " +
                $"the SqliteSessionStore constructor or set ConversationId explicitly.");
        command.Parameters.AddWithValue("$conversationId", session.ConversationId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task<HistoryPersistenceResult> PersistHistoryAsync(
        SqliteConnection connection,
        SessionId sessionId,
        SessionHistoryPersistenceSnapshot snapshot,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        Func<SessionHistoryPersistenceSnapshot, CancellationToken, Task>? beforeCommit = null)
        => snapshot.RequiresReplacement
            ? ReconcileHistoryAsync(connection, sessionId, snapshot, cancellationToken, transaction, beforeCommit)
            : InsertHistoryAsync(connection, sessionId, snapshot.Entries, cancellationToken, transaction, snapshot, beforeCommit);

    private static async Task<HistoryPersistenceResult> ReconcileHistoryAsync(
        SqliteConnection connection,
        SessionId sessionId,
        SessionHistoryPersistenceSnapshot snapshot,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        Func<SessionHistoryPersistenceSnapshot, CancellationToken, Task>? beforeCommit = null)
    {
        await using var ownedTransaction = transaction is null
            ? (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        transaction ??= ownedTransaction!;

        var entries = snapshot.Entries;
        var currentPersistedIds = new HashSet<long>();
        var narrowPayloadRowIds = new HashSet<long>();
        var persistedIdsByKey = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var selectCommand = connection.CreateCommand())
        {
            selectCommand.Transaction = transaction;
            selectCommand.CommandText = """
                SELECT id, persistence_key,
                       tool_invocation_id IS NOT NULL AND
                       ((message_kind='tool-start' AND tool_args IS NULL)
                         OR (message_kind='tool-result' AND content IS NULL)
                         OR (tool_args_from_invocation=1 AND tool_args IS NULL)
                         OR (tool_content_from_invocation=1 AND content IS NULL))
                FROM session_history WHERE session_id = $sessionId
                """;
            selectCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                currentPersistedIds.Add(id);
                if (!reader.IsDBNull(2) && reader.GetInt64(2) != 0)
                    narrowPayloadRowIds.Add(id);
                if (!reader.IsDBNull(1))
                    persistedIdsByKey.Add(reader.GetString(1), id);
            }
        }

        // A committed insert can lose its acknowledgement after SQLite has made the row durable.
        // Recover that row's numeric identity from the aggregate-owned persistence key before
        // applying a later destructive snapshot. Unknown keys remain outside this aggregate's
        // authority and are deliberately preserved.
        var recoveredRowIds = new Dictionary<long, long>();
        foreach (var entry in entries)
        {
            if (entry.PersistenceId is not { } transientId
                || transientId >= 0
                || entry.PersistenceKey is not { } persistenceKey
                || !persistedIdsByKey.TryGetValue(persistenceKey, out var durableId))
            {
                continue;
            }

            recoveredRowIds.Add(transientId, durableId);
        }
        var entriesWithRecoveredIds = entries
            .Select(entry => entry.PersistenceId is { } transientId
                             && recoveredRowIds.TryGetValue(transientId, out var durableId)
                ? entry with { PersistenceId = durableId }
                : entry)
            .ToArray();

        var deletedCount = 0;
        foreach (var removedId in snapshot.RemovedPersistedIds.Where(currentPersistedIds.Contains))
        {
            await using var deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM session_history WHERE id = $id AND session_id = $sessionId";
            deleteCommand.Parameters.AddWithValue("$id", removedId);
            deleteCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
            deletedCount += await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var removedKey in snapshot.RemovedPersistenceKeys.Where(persistedIdsByKey.ContainsKey))
        {
            await using var deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM session_history WHERE persistence_key = $persistenceKey AND session_id = $sessionId";
            deleteCommand.Parameters.AddWithValue("$persistenceKey", removedKey);
            deleteCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
            deletedCount += await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // A writer that commits a new compaction summary decides the folding of the rows it
        // observed. Any other writer may be a stale aggregate and must not unfold rows.
        var writerCompacts = entriesWithRecoveredIds.Any(entry =>
            entry.IsCompactionSummary && !(entry.PersistenceId is { } id && currentPersistedIds.Contains(id)));
        var updatedCount = 0;
        foreach (var entry in entriesWithRecoveredIds.Where(entry => entry.PersistenceId is { } id && currentPersistedIds.Contains(id)))
            updatedCount += await UpdateHistoryRowAsync(connection, transaction, sessionId, entry, writerCompacts, cancellationToken).ConfigureAwait(false);

        // A positive id may have been deleted by an earlier destructive snapshot whose
        // acknowledgement lost a race. Treat such a stale identity as a new row and return an
        // old->new mapping; this makes a following reconciliation converge instead of losing it.
        var writeResult = await WriteHistoryRowsAsync(
            connection,
            transaction,
            sessionId,
            entriesWithRecoveredIds.Where(entry => entry.PersistenceId is { } id && !currentPersistedIds.Contains(id)).ToArray(),
            cancellationToken).ConfigureAwait(false);
        // Replacement can change a persisted row's tool identity or material result fields.
        // Rebuild every live link from the resulting transcript while retaining unlinked invocation
        // rows for the independent retention policy.
        await ReconcileNormalizedToolInvocationsAsync(connection, transaction, sessionId, narrowPayloadRowIds, cancellationToken).ConfigureAwait(false);

        var acknowledgedRowIds = new Dictionary<long, long>(writeResult.AcknowledgedRowIds);
        foreach (var recoveredRowId in recoveredRowIds)
            acknowledgedRowIds.Add(recoveredRowId.Key, recoveredRowId.Value);

        if (beforeCommit is not null)
            await beforeCommit(snapshot, cancellationToken).ConfigureAwait(false);
        if (ownedTransaction is not null)
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new HistoryPersistenceResult(acknowledgedRowIds, writeResult.InsertedRowCount, updatedCount, deletedCount);
    }

    private static async Task ReconcileNormalizedToolInvocationsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId sessionId,
        HashSet<long> narrowPayloadRowIds,
        CancellationToken cancellationToken)
    {
        var rows = new List<NormalizedToolHistoryRow>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT h.id, h.message_kind, h.role, h.tool_call_id, h.tool_name,
                       CASE WHEN h.tool_args IS NOT NULL THEN h.tool_args
                            WHEN h.tool_args_from_invocation=1 THEN i.arguments_json
                            WHEN h.message_kind='tool-start' THEN i.arguments_json END,
                       COALESCE(h.content, CASE WHEN (h.message_kind='tool-result' OR h.tool_content_from_invocation=1) THEN i.result_content END),
                       h.timestamp, h.tool_is_error, h.agent_run_id, h.tool_is_incomplete
                FROM session_history h
                LEFT JOIN tool_invocations i ON i.id=h.tool_invocation_id AND i.session_id=h.session_id
                WHERE h.session_id = $sessionId
                  AND h.tool_call_id IS NOT NULL
                  AND (h.message_kind IN ('tool-start', 'tool-result') OR (h.message_kind IS NULL AND h.role = 'tool'))
                ORDER BY h.id
                """;
            select.Parameters.AddWithValue("$sessionId", sessionId.Value);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var kind = reader.IsDBNull(1) ? null : reader.GetString(1);
                var role = reader.IsDBNull(2) ? null : reader.GetString(2);
                var arguments = reader.IsDBNull(5) ? null : reader.GetString(5);
                var isStart = kind == "tool-start" || (kind is null && role == MessageRole.Tool.Value && arguments is not null);
                rows.Add(new NormalizedToolHistoryRow(
                    reader.GetInt64(0),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    arguments,
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    !reader.IsDBNull(8) && reader.GetInt64(8) != 0,
                    isStart,
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetInt64(10) != 0));
            }
        }

        // Freeze the old projections before rebuilding a shared invocation. Earlier results
        // may differ from the latest result, and must not follow its payload when it changes.
        narrowPayloadRowIds.UnionWith(await MaterializeToolPayloadsAsync(connection, transaction, sessionId, cancellationToken).ConfigureAwait(false));
        await using (var unlink = connection.CreateCommand())
        {
            unlink.Transaction = transaction;
            unlink.CommandText = "UPDATE session_history SET tool_invocation_id = NULL WHERE session_id = $sessionId AND tool_invocation_id IS NOT NULL";
            unlink.Parameters.AddWithValue("$sessionId", sessionId.Value);
            await unlink.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var group in rows.GroupBy(static row => NormalizedToolKey(row.ToolCallId, row.AgentRunId), StringComparer.Ordinal))
        {
            var groupedRows = group.ToArray();
            var start = groupedRows.FirstOrDefault(static row => row.IsStart);
            var result = groupedRows.LastOrDefault(static row => !row.IsStart);
            var toolName = start?.ToolName ?? result?.ToolName;
            var arguments = start?.Arguments ?? result?.Arguments;
            var resultContent = result?.Content;
            var resultBytes = resultContent is null ? 0 : Encoding.UTF8.GetByteCount(resultContent);
            var resultSha256 = resultContent is null
                ? null
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resultContent))).ToLowerInvariant();
            var status = result?.IsIncomplete == true || start is null ? "unknown" : result is null ? "incomplete" : result.IsError ? "error" : "success";

            await using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO tool_invocations
                        (session_id, tool_call_id, tool_name, arguments_json, started_at, completed_at, status,
                         is_error, result_content, result_bytes, result_sha256, agent_run_id, provider_tool_call_id)
                    VALUES
                        ($sessionId, $toolCallId, $toolName, $argumentsJson, $startedAt, $completedAt, $status,
                         $isError, $resultContent, $resultBytes, $resultSha256, $agentRunId, $providerToolCallId)
                    ON CONFLICT(session_id, tool_call_id) DO UPDATE SET
                        tool_name = excluded.tool_name,
                        arguments_json = excluded.arguments_json,
                        started_at = excluded.started_at,
                        completed_at = excluded.completed_at,
                        status = excluded.status,
                        is_error = excluded.is_error,
                        result_content = excluded.result_content,
                        result_bytes = excluded.result_bytes,
                        result_sha256 = excluded.result_sha256
                    """;
                upsert.Parameters.AddWithValue("$sessionId", sessionId.Value);
                upsert.Parameters.AddWithValue("$toolCallId", group.Key);
                upsert.Parameters.AddWithValue("$agentRunId", (object?)groupedRows[0].AgentRunId ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$providerToolCallId", groupedRows[0].AgentRunId is null ? DBNull.Value : groupedRows[0].ToolCallId);
                upsert.Parameters.AddWithValue("$toolName", (object?)toolName ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$argumentsJson", (object?)arguments ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$startedAt", (object?)start?.Timestamp ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$completedAt", result?.IsIncomplete == true ? DBNull.Value : (object?)result?.Timestamp ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$status", status);
                upsert.Parameters.AddWithValue("$isError", result?.IsError == true ? 1 : 0);
                upsert.Parameters.AddWithValue("$resultContent", (object?)resultContent ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$resultBytes", resultBytes);
                upsert.Parameters.AddWithValue("$resultSha256", (object?)resultSha256 ?? DBNull.Value);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var link = connection.CreateCommand();
            link.Transaction = transaction;
            link.CommandText = $"""
                UPDATE session_history
                SET tool_invocation_id = (
                    SELECT id FROM tool_invocations WHERE session_id = $sessionId AND tool_call_id = $toolCallId)
                WHERE session_id = $sessionId AND id IN ({string.Join(',', groupedRows.Select(static row => row.HistoryRowId))})
                """;
            link.Parameters.AddWithValue("$sessionId", sessionId.Value);
            link.Parameters.AddWithValue("$toolCallId", group.Key);
            var linkedCount = await link.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (linkedCount != groupedRows.Length)
                throw new InvalidOperationException("The reconciled tool history rows could not be linked to their invocation.");
        }
        await NarrowToolPayloadsAsync(connection, transaction, sessionId, narrowPayloadRowIds, cancellationToken).ConfigureAwait(false);
    }

    private sealed record NormalizedToolHistoryRow(
        long HistoryRowId,
        string ToolCallId,
        string? ToolName,
        string? Arguments,
        string? Content,
        string? Timestamp,
        bool IsError,
        bool IsStart,
        string? AgentRunId,
        bool IsIncomplete);

    // Unless the writer commits its own compaction, is_history only moves 0 -> 1. A run's
    // aggregate can be older than a compaction that another instance of the same session
    // persisted mid-run; its full reconcile must not re-expose the rows (or the superseded
    // summary) that compaction folded.
    private static async Task<int> UpdateHistoryRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId sessionId,
        SessionEntry entry,
        bool writerCompacts,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE session_history SET
                role = $role,
                content = $content,
                timestamp = $timestamp,
                tool_name = $toolName,
                tool_call_id = $toolCallId,
                is_compaction_summary = $isCompactionSummary,
                tool_args = $toolArgs,
                tool_is_error = $toolIsError,
                is_crash_sentinel = $isCrashSentinel,
                is_history = CASE WHEN $writerCompacts = 1 THEN $isHistory ELSE MAX(is_history, $isHistory) END,
                trigger_type = $triggerType,
                thinking_content = $thinkingContent,
                message_kind = $messageKind,
                sender_id = $senderId,
                is_replay_banner = $isReplayBanner,
                persistence_key = $persistenceKey,
                agent_run_id = $agentRunId,
                tool_is_incomplete = $toolIsIncomplete,
                tool_invocation_id = NULL,
                tool_args_from_invocation = 0,
                tool_content_from_invocation = 0
            WHERE id = $id AND session_id = $sessionId
              AND (
                  role IS NOT $role OR
                  COALESCE(content, CASE WHEN message_kind='tool-result' OR tool_content_from_invocation=1 THEN
                      (SELECT result_content FROM tool_invocations WHERE id=tool_invocation_id AND session_id=$sessionId) END) IS NOT $content OR
                  timestamp IS NOT $timestamp OR
                  tool_name IS NOT $toolName OR
                  tool_call_id IS NOT $toolCallId OR
                  is_compaction_summary IS NOT $isCompactionSummary OR
                  CASE WHEN tool_args IS NOT NULL THEN tool_args
                       WHEN tool_args_from_invocation=1 OR message_kind='tool-start' THEN
                      (SELECT arguments_json FROM tool_invocations WHERE id=tool_invocation_id AND session_id=$sessionId) END IS NOT $toolArgs OR
                  tool_is_error IS NOT $toolIsError OR
                  is_crash_sentinel IS NOT $isCrashSentinel OR
                  is_history IS NOT CASE WHEN $writerCompacts = 1 THEN $isHistory ELSE MAX(is_history, $isHistory) END OR
                  trigger_type IS NOT $triggerType OR
                  thinking_content IS NOT $thinkingContent OR
                  message_kind IS NOT $messageKind OR
                  sender_id IS NOT $senderId OR
                  is_replay_banner IS NOT $isReplayBanner OR
                  persistence_key IS NOT $persistenceKey OR
                  agent_run_id IS NOT $agentRunId OR
                  tool_is_incomplete IS NOT $toolIsIncomplete
              )
            """;
        command.Parameters.AddWithValue("$agentRunId", (object?)entry.AgentRunId?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("$toolIsIncomplete", entry.ToolIsIncomplete ? 1 : 0);
        command.Parameters.AddWithValue("$id", entry.PersistenceId!.Value);
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        command.Parameters.AddWithValue("$role", entry.Role.Value);
        command.Parameters.AddWithValue("$content", entry.Content);
        command.Parameters.AddWithValue("$timestamp", entry.Timestamp.ToString("O"));
        command.Parameters.AddWithValue("$toolName", (object?)entry.ToolName ?? DBNull.Value);
        command.Parameters.AddWithValue("$toolCallId", (object?)entry.ToolCallId ?? DBNull.Value);
        command.Parameters.AddWithValue("$isCompactionSummary", entry.IsCompactionSummary ? 1 : 0);
        command.Parameters.AddWithValue("$toolArgs", (object?)entry.ToolArgs ?? DBNull.Value);
        command.Parameters.AddWithValue("$toolIsError", entry.ToolIsError ? 1 : 0);
        command.Parameters.AddWithValue("$isCrashSentinel", entry.IsCrashSentinel ? 1 : 0);
        command.Parameters.AddWithValue("$isHistory", entry.IsHistory ? 1 : 0);
        command.Parameters.AddWithValue("$writerCompacts", writerCompacts ? 1 : 0);
        command.Parameters.AddWithValue("$triggerType", (object?)entry.Trigger?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("$thinkingContent", (object?)entry.ThinkingContent ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$messageKind",
            entry.Kind is { } kind && !kind.Equals(MessageKind.Message) ? kind.Value : (object)DBNull.Value);
        command.Parameters.AddWithValue("$senderId", (object?)entry.SenderId ?? DBNull.Value);
        command.Parameters.AddWithValue("$isReplayBanner", entry.IsReplayBanner ? 1 : 0);
        command.Parameters.AddWithValue("$persistenceKey", (object?)entry.PersistenceKey ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends history rows for a session <b>without</b> deleting the existing ones (issue #2132).
    /// Aggregate append and targeted reconciliation share <see cref="WriteHistoryRowsAsync"/> so
    /// the 16-column INSERT shape has exactly one definition.
    /// </summary>
    private static async Task<HistoryPersistenceResult> InsertHistoryAsync(
        SqliteConnection connection,
        SessionId sessionId,
        IReadOnlyList<SessionEntry> entries,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        SessionHistoryPersistenceSnapshot? snapshot = null,
        Func<SessionHistoryPersistenceSnapshot, CancellationToken, Task>? beforeCommit = null)
    {
        await using var ownedTransaction = transaction is null
            ? (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        transaction ??= ownedTransaction!;

        var writeResult = await WriteHistoryRowsAsync(connection, transaction, sessionId, entries, cancellationToken).ConfigureAwait(false);

        if (beforeCommit is not null)
            await beforeCommit(snapshot!, cancellationToken).ConfigureAwait(false);
        if (ownedTransaction is not null)
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new HistoryPersistenceResult(
            writeResult.AcknowledgedRowIds,
            writeResult.InsertedRowCount,
            UpdatedRowCount: 0,
            DeletedRowCount: 0);
    }

    private void RecordHistoryMutation(
        Activity? activity,
        SessionHistoryPersistenceSnapshot snapshot,
        HistoryPersistenceResult result)
    {
        // Bounded-cardinality observability until #3662 adds the canonical in-process store
        // histogram. Counts are numeric activity tags; neither session nor row identity is tagged.
        activity?.SetTag("botnexus.session.history.mode", snapshot.RequiresReplacement ? "reconcile" : "append");
        activity?.SetTag("botnexus.session.history.rows.inserted", result.InsertedRowCount);
        if (!snapshot.RequiresReplacement && result.InsertedRowCount < snapshot.Entries.Count)
        {
            // Bounded duplicate-suppression diagnostic. Persistence keys identify rows without
            // exposing tool arguments, results, session ids, or provider call ids in telemetry.
            activity?.SetTag(
                "botnexus.session.history.rows.duplicate_suppressed",
                snapshot.Entries.Count - result.InsertedRowCount);
        }
        activity?.SetTag("botnexus.session.history.rows.updated", result.UpdatedRowCount);
        activity?.SetTag("botnexus.session.history.rows.deleted", result.DeletedRowCount);
        LastHistoryRowsMutated = result.InsertedRowCount + result.UpdatedRowCount + result.DeletedRowCount;
        LastHistoryWriteReconciled = snapshot.RequiresReplacement;
    }

    private sealed record HistoryPersistenceResult(
        IReadOnlyDictionary<long, long> InsertedRowIds,
        int InsertedRowCount,
        int UpdatedRowCount,
        int DeletedRowCount);

    private sealed record HistoryWriteResult(
        IReadOnlyDictionary<long, long> AcknowledgedRowIds,
        int InsertedRowCount);

    private static async Task<HistoryWriteResult> WriteHistoryRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId sessionId,
        IReadOnlyList<SessionEntry> entries,
        CancellationToken cancellationToken)
    {
        // #1628: prepare the INSERT command + its parameters ONCE instead of recreating a
        // fresh SqliteCommand and re-adding every parameter per row. Behaviour is identical
        // (same SQL, same parameter values, same order, same transaction + commit); only the
        // per-row .Value is reset inside the loop. $sessionId is constant for the whole call,
        // so it is bound once before the loop.
        await using var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText = """
            INSERT INTO session_history (session_id, role, content, timestamp, tool_name, tool_call_id, is_compaction_summary, tool_args, tool_is_error, is_crash_sentinel, is_history, trigger_type, thinking_content, message_kind, sender_id, is_replay_banner, persistence_key, agent_run_id, tool_is_incomplete, tool_args_from_invocation)
            VALUES ($sessionId, $role, $content, $timestamp, $toolName, $toolCallId, $isCompactionSummary, $toolArgs, $toolIsError, $isCrashSentinel, $isHistory, $triggerType, $thinkingContent, $messageKind, $senderId, $isReplayBanner, $persistenceKey, $agentRunId, $toolIsIncomplete, $toolArgsFromInvocation)
            ON CONFLICT(session_id, persistence_key) WHERE persistence_key IS NOT NULL DO NOTHING
            RETURNING id
            """;
        insertCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
        var pRole = insertCommand.Parameters.AddWithValue("$role", string.Empty);
        var pContent = insertCommand.Parameters.AddWithValue("$content", string.Empty);
        var pTimestamp = insertCommand.Parameters.AddWithValue("$timestamp", string.Empty);
        var pToolName = insertCommand.Parameters.AddWithValue("$toolName", DBNull.Value);
        var pToolCallId = insertCommand.Parameters.AddWithValue("$toolCallId", DBNull.Value);
        var pIsCompactionSummary = insertCommand.Parameters.AddWithValue("$isCompactionSummary", 0);
        var pToolArgs = insertCommand.Parameters.AddWithValue("$toolArgs", DBNull.Value);
        var pToolIsError = insertCommand.Parameters.AddWithValue("$toolIsError", 0);
        var pIsCrashSentinel = insertCommand.Parameters.AddWithValue("$isCrashSentinel", 0);
        var pIsHistory = insertCommand.Parameters.AddWithValue("$isHistory", 0);
        var pTriggerType = insertCommand.Parameters.AddWithValue("$triggerType", DBNull.Value);
        var pThinkingContent = insertCommand.Parameters.AddWithValue("$thinkingContent", DBNull.Value);
        // #2149: persist the orthogonal typed message kind. NULL when the entry carries the
        // default MessageKind.Message so legacy/default rows stay compact and read back as the default.
        var pMessageKind = insertCommand.Parameters.AddWithValue("$messageKind", DBNull.Value);
        // #2840: NULL when the producer supplied no attribution, which is every pre-#2840 row and
        // every ordinary channel turn.
        var pSenderId = insertCommand.Parameters.AddWithValue("$senderId", DBNull.Value);
        // #3046: gateway-authored restart-replay banner marker; 0 for every ordinary entry.
        var pIsReplayBanner = insertCommand.Parameters.AddWithValue("$isReplayBanner", 0);
        var pPersistenceKey = insertCommand.Parameters.AddWithValue("$persistenceKey", DBNull.Value);
        var pAgentRunId = insertCommand.Parameters.AddWithValue("$agentRunId", DBNull.Value);
        var pIncomplete = insertCommand.Parameters.AddWithValue("$toolIsIncomplete", 0);
        var pArgsFromInvocation = insertCommand.Parameters.AddWithValue("$toolArgsFromInvocation", 0);

        await using var existingIdCommand = connection.CreateCommand();
        existingIdCommand.Transaction = transaction;
        existingIdCommand.CommandText = "SELECT id FROM session_history WHERE session_id = $sessionId AND persistence_key = $persistenceKey";
        existingIdCommand.Parameters.AddWithValue("$sessionId", sessionId.Value);
        var existingPersistenceKey = existingIdCommand.Parameters.AddWithValue("$persistenceKey", string.Empty);

        var acknowledgedRowIds = new Dictionary<long, long>();
        var insertedRowCount = 0;
        foreach (var entry in entries)
        {
            if (entry.AgentRunId is { } runId && entry.IsToolStartRow() && entry.ToolCallId is { } providerId)
                entry.PersistenceKey = "tool-start:" + NormalizedToolKey(providerId, runId.Value);
            else if (entry.Kind == MessageKind.ToolResult && (entry.ToolName is "spawn_subagent" or "manage_subagent") && entry.ToolCallId is { } callId)
                entry.PersistenceKey = "tool-result:" + NormalizedToolKey(callId, entry.AgentRunId?.Value);
            entry.PersistenceKey ??= Guid.NewGuid().ToString("N");
            pRole.Value = entry.Role.Value;
            pContent.Value = entry.Kind == MessageKind.ToolResult && entry.ToolCallId is not null
                ? DBNull.Value : entry.Content;
            pTimestamp.Value = entry.Timestamp.ToString("O");
            pToolName.Value = (object?)entry.ToolName ?? DBNull.Value;
            pToolCallId.Value = (object?)entry.ToolCallId ?? DBNull.Value;
            pIsCompactionSummary.Value = entry.IsCompactionSummary ? 1 : 0;
            pToolArgs.Value = (entry.Kind == MessageKind.ToolStart || entry.Kind == MessageKind.ToolResult) && entry.ToolCallId is not null
                ? DBNull.Value : (object?)entry.ToolArgs ?? DBNull.Value;
            pToolIsError.Value = entry.ToolIsError ? 1 : 0;
            pIsCrashSentinel.Value = entry.IsCrashSentinel ? 1 : 0;
            pIsHistory.Value = entry.IsHistory ? 1 : 0;
            pTriggerType.Value = (object?)entry.Trigger?.Value ?? DBNull.Value;
            pThinkingContent.Value = (object?)entry.ThinkingContent ?? DBNull.Value;
            // Only persist a non-default kind; MessageKind.Message (or unset) stores as NULL.
            pMessageKind.Value = entry.Kind is { } kind && !kind.Equals(MessageKind.Message)
                ? kind.Value
                : (object)DBNull.Value;
            pSenderId.Value = (object?)entry.SenderId ?? DBNull.Value;
            pIsReplayBanner.Value = entry.IsReplayBanner ? 1 : 0;
            pPersistenceKey.Value = entry.PersistenceKey;
            pAgentRunId.Value = (object?)entry.AgentRunId?.Value ?? DBNull.Value;
            pIncomplete.Value = entry.ToolIsIncomplete ? 1 : 0;
            pArgsFromInvocation.Value = entry.Kind == MessageKind.ToolResult && entry.ToolCallId is not null && entry.ToolArgs is not null ? 1 : 0;
            var insertedId = await insertCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            long durableId;
            if (insertedId is long newId)
            {
                durableId = newId;
                insertedRowCount++;
            }
            else
            {
                existingPersistenceKey.Value = entry.PersistenceKey;
                durableId = (long)(await existingIdCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("SQLite did not return an id for the existing session history row."));
            }

            if (entry.PersistenceId is { } priorId)
                acknowledgedRowIds.Add(priorId, durableId);

            await NormalizeToolInvocationAsync(connection, transaction, sessionId, durableId, cancellationToken,
                insertedId is long ? entry : null).ConfigureAwait(false);
        }

        return new HistoryWriteResult(acknowledgedRowIds, insertedRowCount);
    }

    private static string NormalizedToolKey(string toolCallId, string? agentRunId)
        => agentRunId is null ? toolCallId : "agent-run:" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{agentRunId.Length}:{agentRunId}:{toolCallId}"))).ToLowerInvariant();

    private static async Task NormalizeToolInvocationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId sessionId,
        long historyRowId,
        CancellationToken cancellationToken,
        SessionEntry? insertedEntry = null)
    {
        string? kind;
        string? role;
        string? toolCallId;
        string? toolName;
        string? toolArgs;
        string? content;
        string? timestamp;
        bool isError;
        long? linkedInvocationId;
        string? agentRunId;
        bool incomplete;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT h.message_kind, h.role, h.tool_call_id, h.tool_name,
                       COALESCE(h.tool_args, CASE WHEN h.tool_args_from_invocation=1 THEN i.arguments_json END),
                       h.content, h.timestamp, h.tool_is_error, h.tool_invocation_id, h.agent_run_id, h.tool_is_incomplete
                FROM session_history h
                LEFT JOIN tool_invocations i ON i.id=h.tool_invocation_id AND i.session_id=h.session_id
                WHERE h.id = $historyRowId AND h.session_id = $sessionId
                """;
            select.Parameters.AddWithValue("$historyRowId", historyRowId);
            select.Parameters.AddWithValue("$sessionId", sessionId.Value);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The durable session history row could not be resolved.");
            kind = reader.IsDBNull(0) ? null : reader.GetString(0);
            role = reader.IsDBNull(1) ? null : reader.GetString(1);
            toolCallId = reader.IsDBNull(2) ? null : reader.GetString(2);
            toolName = reader.IsDBNull(3) ? null : reader.GetString(3);
            toolArgs = reader.IsDBNull(4) ? null : reader.GetString(4);
            content = reader.IsDBNull(5) ? null : reader.GetString(5);
            timestamp = reader.IsDBNull(6) ? null : reader.GetString(6);
            isError = !reader.IsDBNull(7) && reader.GetInt64(7) != 0;
            linkedInvocationId = reader.IsDBNull(8) ? null : reader.GetInt64(8);
            agentRunId = reader.IsDBNull(9) ? null : reader.GetString(9);
            incomplete = reader.GetInt64(10) != 0;
        }
        // Fresh typed rows were inserted as markers, not payload-bearing history rows.
        // On a persistence-key retry, use only the durable evidence, never the retried input.
        if (insertedEntry is not null)
        {
            toolArgs = insertedEntry.ToolArgs;
            content = insertedEntry.Content;
        }
        var isToolStart = kind == "tool-start" || (kind is null && role == MessageRole.Tool.Value && toolArgs is not null);
        var isToolResult = kind == "tool-result" || (kind is null && role == MessageRole.Tool.Value && toolArgs is null);
        if (linkedInvocationId is not null || toolCallId is null || (!isToolStart && !isToolResult))
            return;

        var normalizedKey = NormalizedToolKey(toolCallId, agentRunId);
        // Before replacing shared evidence, preserve any older marker's distinct projection.
        var narrowPayloadRowIds = await MaterializeToolPayloadsAsync(connection, transaction, sessionId, cancellationToken, normalizedKey).ConfigureAwait(false);
        if (insertedEntry?.Kind == MessageKind.ToolStart || insertedEntry?.Kind == MessageKind.ToolResult)
            narrowPayloadRowIds.Add(historyRowId);
        if (isToolStart)
        {
            await using var start = connection.CreateCommand();
            start.Transaction = transaction;
            start.CommandText = """
                INSERT INTO tool_invocations (session_id, tool_call_id, tool_name, arguments_json, started_at, status, agent_run_id, provider_tool_call_id)
                VALUES ($sessionId, $toolCallId, $toolName, $argumentsJson, $startedAt, 'incomplete', $agentRunId, $providerToolCallId)
                ON CONFLICT(session_id, tool_call_id) DO UPDATE SET
                    tool_name = CASE WHEN tool_invocations.started_at IS NULL THEN COALESCE(excluded.tool_name, tool_invocations.tool_name) ELSE tool_invocations.tool_name END,
                    arguments_json = CASE WHEN tool_invocations.started_at IS NULL THEN COALESCE(excluded.arguments_json, tool_invocations.arguments_json) ELSE tool_invocations.arguments_json END,
                    started_at = COALESCE(tool_invocations.started_at, excluded.started_at),
                    status = CASE WHEN tool_invocations.completed_at IS NULL THEN tool_invocations.status WHEN tool_invocations.is_error = 1 THEN 'error' ELSE 'success' END
                """;
            start.Parameters.AddWithValue("$sessionId", sessionId.Value);
            start.Parameters.AddWithValue("$toolCallId", normalizedKey);
            start.Parameters.AddWithValue("$agentRunId", (object?)agentRunId ?? DBNull.Value);
            start.Parameters.AddWithValue("$providerToolCallId", agentRunId is null ? DBNull.Value : toolCallId);
            start.Parameters.AddWithValue("$toolName", (object?)toolName ?? DBNull.Value);
            start.Parameters.AddWithValue("$argumentsJson", (object?)toolArgs ?? DBNull.Value);
            start.Parameters.AddWithValue("$startedAt", (object?)timestamp ?? DBNull.Value);
            await start.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var resultBytes = content is null ? 0 : Encoding.UTF8.GetByteCount(content);
            var resultSha256 = content is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
            await using var result = connection.CreateCommand();
            result.Transaction = transaction;
            result.CommandText = """
                INSERT INTO tool_invocations
                    (session_id, tool_call_id, tool_name, arguments_json, completed_at, status, is_error, result_content, result_bytes, result_sha256, agent_run_id, provider_tool_call_id)
                VALUES ($sessionId, $toolCallId, $toolName, $argumentsJson, $completedAt, 'unknown', $isError, $resultContent, $resultBytes, $resultSha256, $agentRunId, $providerToolCallId)
                ON CONFLICT(session_id, tool_call_id) DO UPDATE SET
                    tool_name = COALESCE(tool_invocations.tool_name, excluded.tool_name),
                    arguments_json = COALESCE(tool_invocations.arguments_json, excluded.arguments_json),
                    completed_at = excluded.completed_at,
                    status = CASE WHEN $incomplete = 1 OR tool_invocations.started_at IS NULL THEN 'unknown' WHEN excluded.is_error = 1 THEN 'error' ELSE 'success' END,
                    is_error = excluded.is_error,
                    result_content = excluded.result_content,
                    result_bytes = excluded.result_bytes,
                    result_sha256 = excluded.result_sha256
                """;
            result.Parameters.AddWithValue("$sessionId", sessionId.Value);
            result.Parameters.AddWithValue("$toolCallId", normalizedKey);
            result.Parameters.AddWithValue("$agentRunId", (object?)agentRunId ?? DBNull.Value);
            result.Parameters.AddWithValue("$providerToolCallId", agentRunId is null ? DBNull.Value : toolCallId);
            result.Parameters.AddWithValue("$incomplete", incomplete ? 1 : 0);
            result.Parameters.AddWithValue("$toolName", (object?)toolName ?? DBNull.Value);
            result.Parameters.AddWithValue("$argumentsJson", (object?)toolArgs ?? DBNull.Value);
            result.Parameters.AddWithValue("$completedAt", incomplete ? DBNull.Value : (object?)timestamp ?? DBNull.Value);
            result.Parameters.AddWithValue("$isError", isError ? 1 : 0);
            result.Parameters.AddWithValue("$resultContent", (object?)content ?? DBNull.Value);
            result.Parameters.AddWithValue("$resultBytes", resultBytes);
            result.Parameters.AddWithValue("$resultSha256", (object?)resultSha256 ?? DBNull.Value);
            await result.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var link = connection.CreateCommand();
        link.Transaction = transaction;
        link.CommandText = """
            UPDATE session_history SET tool_invocation_id = (
                SELECT id FROM tool_invocations WHERE session_id = $sessionId AND tool_call_id = $toolCallId),
                tool_args = CASE WHEN message_kind='tool-start' AND $freshTypedStart=1 THEN
                    CASE WHEN $arguments IS (SELECT arguments_json FROM tool_invocations WHERE session_id=$sessionId AND tool_call_id=$toolCallId)
                         THEN NULL ELSE $arguments END
                    WHEN message_kind='tool-result' THEN NULL ELSE tool_args END,
                tool_args_from_invocation = CASE WHEN message_kind='tool-result' AND $arguments IS NOT NULL
                    THEN 1 ELSE 0 END
            WHERE id = $historyRowId AND session_id = $sessionId
            """;
        link.Parameters.AddWithValue("$freshTypedStart", insertedEntry?.Kind == MessageKind.ToolStart ? 1 : 0);
        link.Parameters.AddWithValue("$arguments", (object?)toolArgs ?? DBNull.Value);
        link.Parameters.AddWithValue("$sessionId", sessionId.Value);
        link.Parameters.AddWithValue("$toolCallId", normalizedKey);
        link.Parameters.AddWithValue("$historyRowId", historyRowId);
        if (await link.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The durable tool history row could not be linked to its invocation.");
        await NarrowToolPayloadsAsync(connection, transaction, sessionId, narrowPayloadRowIds, cancellationToken).ConfigureAwait(false);
    }

    // Equality permits re-narrowing only for rows that were already normalized markers,
    // or fresh typed inserts. It is not authority to clean historical payloads: that belongs
    // exclusively to LegacyToolPayloadCleanup's stricter gates. Capture provenance inside
    // the existing transaction/scan, without another session-wide pass.
    private static async Task<HashSet<long>> MaterializeToolPayloadsAsync(
        SqliteConnection connection, SqliteTransaction transaction, SessionId sessionId,
        CancellationToken cancellationToken, string? normalizedKey = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Keep per-field provenance while materialized; re-narrowing consumes it only
        // after the shared invocation has changed. Raw values win in all interim reads.
        // Live writes seek one invocation before visiting its linked history. A nullable-key
        // OR predicate instead makes SQLite walk the entire session under the writer lock.
        var invocationFilter = normalizedKey is null ? "" : """
            AND h.tool_invocation_id=(SELECT id FROM tool_invocations WHERE session_id=$sessionId AND tool_call_id=$key)
            """;
        command.CommandText = $"""
            UPDATE session_history AS h SET
                tool_args = CASE WHEN h.message_kind='tool-start' OR h.tool_args_from_invocation=1
                    THEN COALESCE(h.tool_args, i.arguments_json) ELSE h.tool_args END,
                content = CASE WHEN h.message_kind='tool-result' OR h.tool_content_from_invocation=1 THEN COALESCE(h.content, i.result_content) ELSE h.content END
            FROM tool_invocations i
            WHERE h.session_id=$sessionId AND h.tool_invocation_id=i.id AND i.session_id=h.session_id
              {invocationFilter}
              AND ((h.message_kind='tool-start' AND h.tool_args IS NULL AND i.arguments_json IS NOT NULL)
                OR (h.tool_args_from_invocation=1 AND h.tool_args IS NULL AND i.arguments_json IS NOT NULL)
                OR ((h.message_kind='tool-result' OR h.tool_content_from_invocation=1) AND h.content IS NULL AND i.result_content IS NOT NULL))
            RETURNING id
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        if (normalizedKey is not null)
            command.Parameters.AddWithValue("$key", normalizedKey);
        var materializedRowIds = new HashSet<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            materializedRowIds.Add(reader.GetInt64(0));
        return materializedRowIds;
    }

    private static async Task NarrowToolPayloadsAsync(
        SqliteConnection connection, SqliteTransaction transaction, SessionId sessionId,
        IReadOnlyCollection<long> narrowPayloadRowIds, CancellationToken cancellationToken)
    {
        if (narrowPayloadRowIds.Count == 0)
            return;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A materialized legacy field keeps its provenance flag until this statement. Raw
        // values take precedence while materialized. Each flag grants permission only for
        // its own field; row-level eligibility must never authorize clearing the other field.
        command.CommandText = $"""
            UPDATE session_history AS h SET
                tool_args = CASE WHEN h.message_kind='tool-result' OR
                    ((h.message_kind='tool-start' OR h.tool_args_from_invocation=1) AND h.tool_args IS i.arguments_json)
                    THEN NULL ELSE h.tool_args END,
                tool_args_from_invocation = CASE WHEN h.message_kind='tool-result' AND h.tool_args IS NOT NULL THEN 1
                    WHEN h.message_kind IS NULL THEN CASE WHEN h.tool_args_from_invocation=1 AND h.tool_args IS i.arguments_json THEN 1 ELSE 0 END
                    ELSE h.tool_args_from_invocation END,
                tool_content_from_invocation = CASE WHEN h.message_kind IS NULL THEN
                    CASE WHEN h.tool_content_from_invocation=1 AND h.content IS i.result_content THEN 1 ELSE 0 END
                    ELSE h.tool_content_from_invocation END,
                content = CASE WHEN (h.message_kind='tool-result' OR h.tool_content_from_invocation=1)
                    AND h.content IS i.result_content THEN NULL ELSE h.content END
            FROM tool_invocations i
            WHERE h.session_id=$sessionId AND h.tool_invocation_id=i.id AND i.session_id=h.session_id
              AND h.id IN ({string.Join(',', narrowPayloadRowIds)})
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private SqliteConnection CreateConnection()
        => SqliteConnectionFactory.Create(_connectionString);

    // SQLite error codes that indicate a transient condition safe to retry.
    private static readonly int[] TransientSqliteErrorCodes = [5 /* BUSY */, 10 /* IOERR */];

    /// <summary>
    /// Returns true if the exception represents a transient SQLite condition safe to retry.
    /// Covers BUSY (5), IOERR (10), and the "cannot rollback" phantom transaction error.
    /// </summary>
    private static bool IsTransientSqliteException(SqliteException ex)
        => TransientSqliteErrorCodes.Contains(ex.SqliteErrorCode)
           || (ex.SqliteErrorCode == 1 && ex.Message.Contains("cannot rollback", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Executes <paramref name="operation"/> with up to <paramref name="maxAttempts"/> retries
    /// on transient SQLite errors (BUSY=5, IOERR=10, and phantom rollback errors).
    /// Waits ~50ms × 2^attempt between retries.
    /// After all retries are exhausted, wraps the last exception in
    /// <see cref="SessionStoreUnavailableException"/>.
    /// </summary>
    private static async Task<T> RetryOnTransientAsync<T>(
        Func<Task<T>> operation,
        int maxAttempts = 3,
        CancellationToken cancellationToken = default)
    {
        Exception? lastEx = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (SqliteException ex) when (IsTransientSqliteException(ex))
            {
                lastEx = ex;
                var delayMs = 50 * (1 << attempt); // 50ms, 100ms, 200ms
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        throw new SessionStoreUnavailableException(
            $"Session store unavailable after {maxAttempts} attempts.", lastEx!);
    }

    private static async Task RetryOnTransientAsync(
        Func<Task> operation,
        int maxAttempts = 3,
        CancellationToken cancellationToken = default)
        => await RetryOnTransientAsync(
            async () => { await operation().ConfigureAwait(false); return 0; },
            maxAttempts,
            cancellationToken).ConfigureAwait(false);


    private static SessionStatus ParseStatus(string? status)
        => status?.Trim().ToLowerInvariant() switch
        {
            "closed" => SessionStatus.Sealed,
            _ when Enum.TryParse<SessionStatus>(status, ignoreCase: true, out var parsed) => parsed,
            _ => SessionStatus.Active
        };


    private static List<SessionParticipant> DeserializeParticipants(string? participantsJson)
    {
        if (string.IsNullOrWhiteSpace(participantsJson))
            return [];

        return JsonSerializer.Deserialize<List<SessionParticipant>>(participantsJson, JsonOptions) ?? [];
    }


    /// <inheritdoc />
    public override async Task SaveSubAgentSessionAsync(SubAgentInfo info, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO sub_agent_sessions
                (id, parent_session_id, parent_agent_id, child_agent_id, archetype, started_at, ended_at, status, detail_json, spawning_tool_call_id)
            VALUES
                (@id, @parentSessionId, @parentAgentId, @childAgentId, @archetype, @startedAt, NULL, @status, @detail, @spawnCall)
            """;
        BindSubAgent(cmd, info);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task UpdateSubAgentSessionAsync(SubAgentInfo info, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = CreateConnection();
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        // An immediate transaction makes identity validation and the replacement one boundary.
        await using var transaction = conn.BeginTransaction(deferred: false);
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT id,parent_session_id,parent_agent_id,child_agent_id,archetype,started_at,ended_at,status,detail_json FROM sub_agent_sessions WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", info.SubAgentId);
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return;
            SubAgentAdmissionIdentity.EnsureUnchanged(reader.MapSubAgentSession(), info);
        }
        cmd.Parameters.Clear();
        cmd.CommandText = "UPDATE sub_agent_sessions SET ended_at=@endedAt, status=@status, detail_json=@detail WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", info.SubAgentId);
        cmd.Parameters.AddWithValue("@endedAt", info.CompletedAt.HasValue ? info.CompletedAt.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("@status", info.Status.ToString());
        cmd.Parameters.AddWithValue("@detail", (_redactor?.Redact(JsonSerializer.Serialize(SubAgentRetainedRun.Create(info), JsonOptions)) ?? JsonSerializer.Serialize(SubAgentRetainedRun.Create(info), JsonOptions)));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<SubAgentRunDetail?> FindSubAgentSpawnAsync(SessionId parentSessionId, string toolCallId, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,parent_session_id,parent_agent_id,child_agent_id,archetype,started_at,ended_at,status,detail_json FROM sub_agent_sessions WHERE parent_session_id=$parent AND spawning_tool_call_id=$call LIMIT 1";
        command.Parameters.AddWithValue("$parent", parentSessionId.Value);
        command.Parameters.AddWithValue("$call", toolCallId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? reader.MapSubAgentSession() : null;
    }

    /// <inheritdoc />
    public override async Task<string?> GetSubAgentResultSummaryAsync(string subAgentId, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT detail_json FROM sub_agent_sessions WHERE id=$id";
        command.Parameters.AddWithValue("$id", subAgentId);
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json is null ? null : JsonSerializer.Deserialize<SubAgentRetainedRun>(json, JsonOptions)?.FullResultSummary;
    }

    /// <inheritdoc />
    public override async Task<SubAgentRunDetail?> GetSubAgentSessionAsync(string subAgentId, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,parent_session_id,parent_agent_id,child_agent_id,archetype,started_at,ended_at,status,detail_json FROM sub_agent_sessions WHERE id=$id";
        command.Parameters.AddWithValue("$id", subAgentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? reader.MapSubAgentSession() : null;
    }

    /// <inheritdoc />
    public override async Task<string?> ConsumeSubAgentResultAsync(string subAgentId, SessionId parentSessionId,
        ConversationId? parentConversationId, SessionEntry result, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        using var sessionLock = await AcquireSessionLockAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.ToolCallId);
        if (result.Kind != MessageKind.ToolResult) throw new ArgumentException("A receipt requires an original ToolResult row.");
        var entries = RedactForAppend([result]);
        var receiptKey = NormalizedToolKey(result.ToolCallId, result.AgentRunId?.Value);
        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT status, conversation_id FROM sessions WHERE id=$parent";
            command.Parameters.AddWithValue("$parent", parentSessionId.Value);
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                    || SessionMutationPolicy.IsTerminal(Enum.Parse<SessionStatus>(reader.GetString(0), true))
                    || (parentConversationId.HasValue && (reader.IsDBNull(1) || reader.GetString(1) != parentConversationId.Value.Value)))
                    throw new InvalidOperationException("Parent session is missing, sealed or rebound; result was not consumed.");
            }
            command.CommandText = "SELECT consumed_tool_call_id FROM sub_agent_sessions WHERE id=$id AND parent_session_id=$parent";
            command.Parameters.AddWithValue("$id", subAgentId);
            var receipt = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (receipt is null) throw new UnauthorizedAccessException("Sub-agent does not belong to this parent.");
            if (receipt is string consumed)
            {
                if (consumed != receiptKey) return null;
                command.CommandText = "SELECT result_content FROM tool_invocations WHERE session_id=$parent AND tool_call_id=$call";
                command.Parameters.AddWithValue("$call", consumed);
                return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Receipt has no durable tool result.");
            }
            // Legacy history keys are not call identities. Check the indexed invocation and its
            // original result rows before normalization can overwrite an earlier result payload.
            command.Parameters.AddWithValue("$call", receiptKey);
            command.Parameters.AddWithValue("$providerCall", result.ToolCallId);
            command.Parameters.AddWithValue("$agentRunId", (object?)result.AgentRunId?.Value ?? DBNull.Value);
            command.CommandText = """
                SELECT EXISTS (
                    SELECT 1 FROM session_history
                    WHERE tool_invocation_id IS NULL AND tool_call_id IS NOT NULL
                      AND (message_kind IN ('tool-start', 'tool-result') OR (message_kind IS NULL AND role='tool'))
                      AND session_id=$parent AND tool_call_id=$providerCall AND agent_run_id IS $agentRunId
                      AND (message_kind='tool-result' OR (message_kind IS NULL AND role='tool' AND tool_args IS NULL)))
                """;
            if ((long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L) != 0)
                throw new InvalidOperationException("The original tool result is not normalized; no consumption receipt was committed.");
            command.CommandText = """
                SELECT i.result_content, i.is_error, i.completed_at, h.id,
                       COALESCE(h.content, i.result_content), h.tool_is_error
                FROM tool_invocations i
                LEFT JOIN session_history h ON h.tool_invocation_id=i.id AND h.session_id=i.session_id
                    AND (h.message_kind='tool-result'
                         OR (h.message_kind IS NULL AND h.role='tool' AND
                             COALESCE(h.tool_args, CASE WHEN h.tool_args_from_invocation=1 THEN i.arguments_json END) IS NULL))
                WHERE i.session_id=$parent AND i.tool_call_id=$call
                LIMIT 2
                """;
            var hasOriginalResult = false;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    hasOriginalResult = !reader.IsDBNull(0) || reader.GetInt64(1) != 0
                        || !reader.IsDBNull(2) || !reader.IsDBNull(3);
                    if (hasOriginalResult && (reader.IsDBNull(0) || reader.GetString(0) != entries[0].Content
                        || reader.GetInt64(1) != 0 || reader.IsDBNull(3)
                        || reader.IsDBNull(4) || reader.GetString(4) != entries[0].Content
                        || (!reader.IsDBNull(5) && reader.GetInt64(5) != 0)
                        || await reader.ReadAsync(cancellationToken).ConfigureAwait(false)))
                        throw new InvalidOperationException("The original tool result differs or is ambiguous; no consumption receipt was committed.");
                }
            }
            if (!hasOriginalResult)
                await WriteHistoryRowsAsync(connection, transaction, parentSessionId, entries, cancellationToken).ConfigureAwait(false);
            command.CommandText = "SELECT result_content FROM tool_invocations WHERE session_id=$parent AND tool_call_id=$call";
            var retainedPayload = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (retainedPayload != entries[0].Content)
                throw new InvalidOperationException("The original tool result differs; no consumption receipt was committed.");
            command.CommandText = "UPDATE sub_agent_sessions SET consumed_tool_call_id=$call WHERE id=$id";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await TouchUpdatedAtAsync(connection, transaction, parentSessionId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            if (BeforeSubAgentReceiptCommitAsync is { } beforeCommit)
                await beforeCommit(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            InvalidateCachedSession(parentSessionId);
            if (AfterSubAgentReceiptCommitAsync is { } afterCommit)
                await afterCommit().ConfigureAwait(false);
            return entries[0].Content;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private void BindSubAgent(SqliteCommand cmd, SubAgentInfo info)
    {
        cmd.Parameters.AddWithValue("@id", info.SubAgentId);
        cmd.Parameters.AddWithValue("@parentSessionId", info.ParentSessionId.Value);
        cmd.Parameters.AddWithValue("@parentAgentId", (object?)info.ParentAgentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@childAgentId", (object?)info.ChildAgentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@archetype", info.Archetype.ToString());
        cmd.Parameters.AddWithValue("@spawnCall", (object?)info.SpawningToolCallId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@startedAt", info.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("@status", info.Status.ToString());
        cmd.Parameters.AddWithValue("@detail", (_redactor?.Redact(JsonSerializer.Serialize(SubAgentRetainedRun.Create(info), JsonOptions)) ?? JsonSerializer.Serialize(SubAgentRetainedRun.Create(info), JsonOptions)));
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<SubAgentRunDetail>> ListSubAgentSessionsAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,parent_session_id,parent_agent_id,child_agent_id,archetype,started_at,ended_at,status,detail_json FROM sub_agent_sessions WHERE parent_session_id=$parentSessionId ORDER BY started_at ASC";
        command.Parameters.AddWithValue("$parentSessionId", sessionId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<SubAgentRunDetail>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) results.Add(reader.MapSubAgentSession());
        return results;
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<SubAgentRunDetail>> ListAllSubAgentSessionsAsync(
        string? status = null,
        int limit = 200,
        CancellationToken cancellationToken = default,
        string? parentSessionId = null,
        string? childAgentId = null,
        int offset = 0)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var predicates = new List<string>();
        if (!string.IsNullOrWhiteSpace(status)) predicates.Add("lower(status)=lower($status)");
        if (!string.IsNullOrWhiteSpace(parentSessionId)) predicates.Add("parent_session_id=$parentSessionId");
        if (!string.IsNullOrWhiteSpace(childAgentId)) predicates.Add("child_agent_id=$childAgentId");
        command.CommandText = $"SELECT id,parent_session_id,parent_agent_id,child_agent_id,archetype,started_at,ended_at,status,detail_json FROM sub_agent_sessions {(predicates.Count > 0 ? "WHERE " + string.Join(" AND ", predicates) : string.Empty)} ORDER BY started_at DESC, id DESC LIMIT $limit OFFSET $offset";
        if (!string.IsNullOrWhiteSpace(status)) command.Parameters.AddWithValue("$status", status);
        if (!string.IsNullOrWhiteSpace(parentSessionId)) command.Parameters.AddWithValue("$parentSessionId", parentSessionId);
        if (!string.IsNullOrWhiteSpace(childAgentId)) command.Parameters.AddWithValue("$childAgentId", childAgentId);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<SubAgentRunDetail>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(reader.MapSubAgentSession());
        return results;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// #1379 Finding 3: this is a diagnostics/counting endpoint, so it must NOT pay the
    /// full list-everything cost. The previous implementation called <c>ListAsync</c>,
    /// which materializes a <see cref="GatewaySession"/> per row through the N+1
    /// <c>LoadSessionAsync</c> path (row + history JSONL) and then runs a cross-store
    /// <c>HydrateAgentIdAsync</c> lookup per session — solely to produce three integer
    /// histograms. Instead we compute counts with a single <c>GROUP BY</c> SQL aggregate
    /// over the lightweight <c>sessions</c> table (no history, no domain objects), then
    /// resolve <c>AgentId</c> once per distinct <c>conversation_id</c> via the
    /// conversation store (cached in <c>_agentIdCache</c>). Cost drops from
    /// O(sessions × (load + hydrate)) to O(1 aggregate query + distinct-conversation lookups).
    /// <para>
    /// Post-P9-I (#674) the <c>sessions.agent_id</c> column is dropped, so the agent
    /// cannot be grouped purely in SQL — the authoritative owner is
    /// <c>Conversation.AgentId</c>. We therefore group by <c>(status, conversation_id)</c>
    /// and fold the conversation→agent mapping in memory. The optional <c>agentId</c>
    /// filter is applied against that resolved agent, preserving the prior semantics.
    /// </para>
    /// </remarks>
    public async Task<SessionStats?> GetStatsAsync(AgentId? agentId = null, CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        return await RetryOnTransientAsync(async () =>
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            // One aggregate query: per (status, conversation) session counts. Reading
            // conversation_id lets us resolve the authoritative AgentId (Conversation.AgentId)
            // without loading any GatewaySession or its history.
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT status, conversation_id, COUNT(*) AS cnt
                FROM sessions
                GROUP BY status, conversation_id
                """;

            var groups = new List<(string? Status, string? ConversationId, int Count)>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var status = reader.IsDBNull(0) ? null : reader.GetString(0);
                    var conversationId = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var count = reader.GetInt32(2);
                    groups.Add((status, conversationId, count));
                }
            }

            var byStatus = new Dictionary<string, int>();
            var byAgentCounts = new Dictionary<string, int>();
            var total = 0;

            foreach (var (status, conversationId, count) in groups)
            {
                var resolvedAgent = await ResolveAgentForConversationAsync(conversationId, cancellationToken).ConfigureAwait(false);

                // Apply the optional agent filter against the authoritative owner.
                if (agentId is not null && resolvedAgent != agentId.Value.Value)
                {
                    continue;
                }

                total += count;

                // Normalize the raw status string through the same ParseStatus mapping the
                // load path uses, so the dictionary keys are byte-for-byte equivalent to the
                // previous s.Status.ToString() projection (e.g. legacy "closed" -> "Sealed",
                // case-insensitive parse, null/unknown -> Active).
                var statusKey = ParseStatus(status).ToString();
                byStatus[statusKey] = byStatus.GetValueOrDefault(statusKey) + count;

                if (resolvedAgent is not null)
                {
                    byAgentCounts[resolvedAgent] = byAgentCounts.GetValueOrDefault(resolvedAgent) + count;
                }
            }

            var byAgent = byAgentCounts
                .Select(kvp => new AgentSessionCount(kvp.Key, kvp.Value))
                .OrderByDescending(a => a.Count)
                .ToList();

            return new SessionStats
            {
                TotalSessions = total,
                ByStatus = byStatus,
                ByAgent = byAgent,
                Compaction = new CompactionStats(0, total),
                GeneratedAt = DateTimeOffset.UtcNow
            };
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the authoritative <c>AgentId</c> string for a session's
    /// <c>conversation_id</c> via the conversation store, caching the result in
    /// <c>_agentIdCache</c> (shared with the per-session hydration path). Returns
    /// <see langword="null"/> when the conversation_id is null/blank or the
    /// conversation no longer exists (an orphaned session row) — stats must not throw
    /// on a single orphan, so such rows are counted toward totals/status but contribute
    /// no agent bucket.
    /// </summary>
    private async Task<string?> ResolveAgentForConversationAsync(string? conversationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(conversationId))
        {
            return null;
        }

        var convId = ConversationId.From(conversationId);
        if (_agentIdCache.TryGet(convId, out var cached))
        {
            return cached.Value;
        }

        var conversation = await _conversationStore.GetAsync(convId, cancellationToken).ConfigureAwait(false);
        if (conversation is null)
        {
            return null;
        }

        _agentIdCache.Set(convId, conversation.AgentId);
        return conversation.AgentId.Value;
    }
}
