# Session Stores and Persistence

This document describes BotNexus's session storage architecture, including persistence strategies, query patterns, and lifecycle management.

## Overview

Sessions are persisted via `ISessionStore`, which supports two backend implementations:

- **InMemorySessionStore**: Non-durable, for testing and development
- **SqliteSessionStore**: SQLite database, production default

All implementations share common query patterns and lifecycle operations.

## Read provider attempts separately from session history

For developers comparing model calls, `SqliteSessionStore` also implements `IProviderUsageStore`. This optional .NET interface is not a transcript field, a new HTTP route or the [provider quota API](../api/provider-usage.md). Use `ReadProviderUsageAsync(sessionId, limit, cursor)` for each session you own. Start with a null cursor and a limit from 1 to 250. Read newest first and pass `NextCursor` unchanged until it is null. Each page is a separate read. While any provider usage writer is registered, reads for **all sessions** in the store are provisional (`IsIncomplete` is true), even when the queue is empty. For a final comparison, wait until all writers retire cleanly, then check for other gaps. Count session-level coverage flags and losses once, not once per page.

Each `Items` entry is one `ProviderAttemptUsage`, not one turn or one streaming update:

| Fields | Meaning |
| --- | --- |
| `AttemptId`, `RecordedAt` | Unique observation ID and UTC observation time. Rewriting a retained ID does not add a second row. A retry has a new ID. |
| `SessionId`, `ParentSessionId`, `RunId` | Owner and optional correlation. Read child sessions separately. Match their parent and count each attempt once. Do not assume a child shares its parent's run ID. |
| `Provider`, `ModelId`, `Purpose`, `Outcome` | Catalog labels where available; foreground, delegated, compaction, auxiliary or summary work; succeeded, failed, cancelled or incomplete. A failure can still have usage. |
| `Reported` | Optional provider counters before billing adjustments. `Input`, `Output`, `CacheRead`, `CacheWrite`, `Reasoning` and `TotalTokens` are nullable. Null means unknown; zero is a measurement. Do not add reasoning to output or reconstruct missing totals. |

Use `Reported.PromptTokens` rather than adding every counter. For Chat Completions and Responses, `InputIncludesCache` is true: prompt or input tokens already include cache tokens. For Messages (including Anthropic and Copilot Messages), input excludes cache reads and creation. The helper adds the reported disjoint buckets to input. Missing buckets remain unknown, so that sum can be partial. Repeated cumulative stream snapshots update the same attempt; do not sum them. Cache fields vary by transport. A reported cached count need not mean a billed discount.

`IsIncomplete` warns about gaps such as legacy or empty history, missing core measurements, cancellation, loss or eviction. It does not certify optional counters. `LostCount` tracks known dropped observations; `EvictedCount` tracks retention (default 2,048 attempts per session). The gateway queues writes without blocking inference. A crash, unavailable owner or failed loss write may leave no durable count. Uninstrumented calls and stores without this capability provide no evidence. Deleting a session removes its observations and coverage state.

Keep correlation IDs local. Publish aggregates, not prompts, responses, headers, credentials, endpoints or raw rows. The existing provider request and duration metrics use provider, model and outcome; token metrics use provider, model and direction. They are not a per-session ledger.

### Reproduce a matched synthetic comparison

Use [Running tests](running-tests.md) and inspect `ProviderUsageReportTests` in `BotNexus.Gateway.Integration.Tests`. The fixtures use local parsers, not live accounts. `Compare_MatchedDispatches_UsesAdapterReadsAndCountsEachAttemptOnce` emits `Synthetic: true`, a shared `Workload`, a route label and `Before` and `After` aggregates for each adapter.

The test records the adapter enum (not a URL), round and logical call at dispatch. A separate observer for each call numbers its attempts. `AttemptId` joins this local evidence to reopened rows; it does not identify a retry group. Neither row order nor a shared run proves a retry. The ledger alone cannot distinguish the two inclusive routes.

Exclude the warmup. Match both measured rounds by route, call and attempt position, checking provider, model, ownership, purpose and outcome. Reject unknown or mismatched routes, missing or duplicate attempts, unfinished pages, incomplete coverage, loss, eviction, missing cache splits and invalid counters. Divide the sum of read tokens by the sum of positive prompt tokens. Keep the raw `Reported` counters unchanged.

| Adapter | Baseline wire counters | Read tokens / prompt tokens |
| --- | --- | --- |
| Chat Completions | 1,000 input includes 400 cached, of which 100 are writes | (400 − 100) / 1,000 = 30% |
| Responses | 1,000 input includes 400 reads and 100 separate writes | 400 / 1,000 = 40% |
| Messages | 500 input, 400 reads and 100 writes are disjoint | 400 / (500 + 400 + 100) = 40% |

Each measured round has one failed call with a successful retry, an independent failure and success, compaction and delegation. Count all six attempts once, including overhead. Only the retry changes to 500 cached tokens on the second side; Messages reduces uncached input to 400 to keep the same prompt size.

### Interpret partial diagnostics

`ReadProviderUsageAsync_MatchedRounds_ReportsOnlyAttributedMeasurements` emits a separate diagnostic example. Missing cache counters prevent a complete comparison even when `Incomplete` is false.

1. Both sides use provider `fixture`, model `fixture-model`, the same synthetic prompt, temperature 0, maximum output 128 and no tools. Each side runs one excluded warmup and two measured rounds in separate sessions.
2. Each round replays a failed foreground attempt, its successful retry, compaction and a delegated call. Only the retry's synthetic cached count changes, from 20 to 80. The fixture uses the Responses parser, stream retry boundary and client observer, then appends directly to SQLite and reopens it. It does not test queue timing, real cache warmup or model quality.
3. Compare the following expected values. Each group reports `Attempts`, `Prompt` and `Output` in that order. Groups partition `All`; do not add them to it. The two attempts share one dispatch observer. Production rows have no retry link, so a success after a failure alone does not prove a retry.

| Report field | Before | After |
| --- | --- | --- |
| `All` | 8 / 600 / 40 | 8 / 600 / 40 |
| `FailedForeground` | 2 / 200 / 0 | 2 / 200 / 0 |
| `Retry` | 2 / 200 / 20 | 2 / 200 / 20 |
| `Compaction` | 2 / 120 / 10 | 2 / 120 / 10 |
| `Delegated` | 2 / 80 / 10 | 2 / 80 / 10 |
| `CacheKnownAttempts` | 6 | 6 |
| `CacheRead` / `CacheKnownPrompt` | 120 / 480 | 240 / 480 |
| `CacheReadRatio` | 0.25 | 0.50 |
| `CacheWrite`, `ProviderTotal` | null, null | null, null |
| `Incomplete`, `Lost`, `Evicted` | false, 0, 0 | false, 0, 0 |

This partial ratio divides summed Responses cache reads by summed positive prompt tokens **on the same attempts with known reads**. Delegation reports zero reads and counts; compaction reports none and is excluded from both sums. No eligible denominator means a null ratio. Group token sums are null if a required counter is missing. These numbers check accounting only. They show neither real savings nor cost, latency or quality improvements.

## ISessionStore Interface

```csharp
public interface ISessionStore
{
    // Core CRUD
    Task<GatewaySession?> GetAsync(SessionId sessionId, CancellationToken ct = default);
    Task<GatewaySession> GetOrCreateAsync(SessionId sessionId, AgentId agentId, CancellationToken ct = default);
    Task SaveAsync(GatewaySession session, CancellationToken ct = default);
    Task<SessionSaveOutcome> SaveAsync(GatewaySession session, SessionWriteFence fence, CancellationToken ct = default);
    Task DeleteAsync(SessionId sessionId, CancellationToken ct = default);

    // Atomic mutations (read-modify-write under the store's own lock)
    Task<SessionAppendMutationResult> AppendEntriesAsync(...);
    Task<SessionMetadataMutationResult> PatchMetadataAsync(...);
    Task<SessionStatusMutationResult> TransitionStatusAsync(...);

    // Queries
    Task<IReadOnlyList<GatewaySession>> ListAsync(AgentId? agentId = null, CancellationToken ct = default);
    Task<IReadOnlyList<SessionSummary>> ListSummariesAsync(...);
    Task<SessionSummaryPage> ListSummaryPageAsync(...);
    Task<IReadOnlyList<GatewaySession>> ListByChannelAsync(...);
    Task<IReadOnlyList<GatewaySession>> ListByConversationAsync(...);
    Task<IReadOnlyList<GatewaySession>> GetExistenceAsync(...);
    Task<SessionStats?> GetStatsAsync(AgentId? agentId = null, CancellationToken ct = default);

    // Lifecycle
    Task ArchiveAsync(SessionId sessionId, CancellationToken ct = default);

    // Sub-agent session records
    Task SaveSubAgentSessionAsync(SubAgentInfo info, CancellationToken ct = default);
    Task UpdateSubAgentSessionAsync(...);
    Task<IReadOnlyList<SubAgentSessionSummary>> ListSubAgentSessionsAsync(...);
    Task<IReadOnlyList<SubAgentSessionSummary>> ListAllSubAgentSessionsAsync(...);
}
```

See [ISessionStore.cs](../../src/gateway/BotNexus.Gateway.Contracts/Sessions/ISessionStore.cs)
for the authoritative signatures and per-member contracts.

### The fenced save overload

`SaveAsync(session, fence, ct)` is the write path the gateway's post-run finalizer uses. It
persists **only if** the on-disk row still matches the run identity captured in the
`SessionWriteFence` at run start. When the row was deleted, sealed by a competing reset, or
rebound to a different conversation while the run was in flight, the write is skipped and
`SessionSaveOutcome.Rebound` is returned rather than resurrecting or clobbering the row.
The unfenced `SaveAsync` keeps unconditional create-or-update semantics for
pre-run write-ahead saves that must be able to create the row.

The default implementation re-reads via `GetAsync` and applies the fence before delegating.
Stores that can do the re-read and the write under a single lock - the SQLite store - override
it to close the check-then-write window atomically.

## GatewaySession Model

```csharp
public class GatewaySession
{
    public SessionId SessionId { get; set; }
    public AgentId AgentId { get; set; }
    public SessionType SessionType { get; set; }
    public SessionStatus Status { get; set; }
    
    public ChannelKey? ChannelType { get; set; }
    public string? CallerId { get; set; }
    
    public List<SessionParticipant> Participants { get; set; } = [];
    public List<SessionEntry> History { get; set; } = [];
    public Dictionary<string, object?> Metadata { get; set; } = [];
    
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}
```

**SessionEntry:**

```csharp
public record SessionEntry
{
    public MessageRole Role { get; init; }       // User, Assistant, System
    public string Content { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public Dictionary<string, object?>? Metadata { get; init; }
}
```

**SessionParticipant:**

```csharp
public record SessionParticipant
{
    public ParticipantType Type { get; init; }  // User, Agent, System
    public string Id { get; init; }             // connectionId or agentId
    public string? Role { get; init; }          // "initiator", "target", etc.
}
```

## SessionStoreBase

Abstract base class implementing the query, mutation, and lifecycle logic that is identical
across every backing store, so a concrete store only implements storage access. Its abstract
members are `GetAsync`, `GetOrCreateAsync`, `SaveAsync`, `DeleteAsync`, `ArchiveAsync`, and the
protected `EnumerateSessionsAsync`. Everything else - the fenced `SaveAsync` overload, the three
atomic mutations (`AppendEntriesAsync`, `PatchMetadataAsync`, `TransitionStatusAsync`), the
summary/paging/channel/conversation queries, and the sub-agent session records - is `virtual`,
so a store overrides only what it can do better (the SQLite store overrides the fenced save and
the mutations to close the check-then-write window under one lock).

It also owns the **archive drain**: `ConfigureArchiveDrain(runDrain, drainTimeout)` lets the
gateway supply a drain so `ArchiveAsync` waits for an in-flight run to finish before sealing,
bounded by `DefaultArchiveDrainTimeout` (30 seconds).

See [SessionStoreBase.cs](../../src/gateway/BotNexus.Gateway.Sessions/SessionStoreBase.cs)

## InMemorySessionStore

**Characteristics:**

- Non-durable (lost on restart)
- Fast (in-process dictionary)
- Suitable for testing and development
- No concurrency safety across processes

Uses `ConcurrentDictionary<string, GatewaySession>` for O(1) lookups. Non-durable — all data lost on restart. Suitable for testing and development.

See [InMemorySessionStore.cs](../../src/gateway/BotNexus.Gateway.Sessions/InMemorySessionStore.cs)

## FileSessionStore

The file-backed implementation stores history as JSONL plus a small metadata sidecar. Ordinary saves append only the unpersisted history tail to the JSONL file, so adding one turn does not serialize and recreate the existing transcript. Explicit destructive history mutations, such as compaction projection or sentinel removal, rewrite the JSONL file from the reconciled in-memory history because a line-oriented file has no stable row-update primitive. Whole-session deletion and archival remain explicit lifecycle operations.

See [FileSessionStore.cs](../../src/gateway/BotNexus.Gateway.Sessions/FileSessionStore.cs)

## SqliteSessionStore

**Characteristics:**

- Durable and performant
- Indexed queries (fast filtering)
- Transactional updates
- Production-ready
- Single-file database

**Schema:**

```sql
CREATE TABLE IF NOT EXISTS sessions (
    id TEXT PRIMARY KEY,
    agent_id TEXT NOT NULL,
    channel_type TEXT,
    caller_id TEXT,
    session_type TEXT NOT NULL DEFAULT 'user-agent',
    participants_json TEXT,
    status TEXT NOT NULL DEFAULT 'active',
    metadata TEXT,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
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
    is_crash_sentinel INTEGER NOT NULL DEFAULT 0,
    is_history INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX idx_sessions_agent_id ON sessions(agent_id);
CREATE INDEX idx_sessions_status ON sessions(status);
CREATE INDEX idx_sessions_session_type ON sessions(session_type);
CREATE INDEX idx_sessions_created_at ON sessions(created_at);
```

**Key behaviors:** Parameterized queries throughout, conflict-targeted upserts for the session row, JSON serialization for complex fields (`participants_json`, `metadata`), lazy schema initialization via `EnsureCreatedAsync`, and ISO 8601 date formatting. Session history lives in the separate `session_history` table and is append-oriented: an ordinary aggregate save inserts only the unpersisted tail. Explicit destructive mutations such as compaction projection or crash-sentinel cleanup reconcile rows by their durable `session_history.id`, preserving unchanged row identities and deleting only rows that were explicitly removed. Whole-session history deletion is reserved for deleting the session itself or repairing a dangling session whose owning conversation no longer exists. The existing `session.save` activity reports bounded `append`/`reconcile` mode plus numeric inserted, updated, and deleted row counts; no session or row identifier is added as a mutation tag.

### History entry flags

The `session_history` table stores the full transcript — *nothing is ever deleted by compaction*. Three boolean flags determine how the runtime interprets each entry:

| Flag | Set when | Effect |
| --- | --- | --- |
| `is_compaction_summary` | Compactor inserts the synthetic summary entry that folds older turns | Sent to the LLM as a `system` message so the model still has the compressed context |
| `is_crash_sentinel` | Gateway is mid-turn at shutdown and writes a placeholder so the next start can recover | Excluded from the LLM context projection and from any future summarisation prompt |
| `is_history` | Compactor marks summarised entries — they remain in the store for the transcript but are hidden from the LLM | Excluded from the LLM context projection; not eligible for re-summarisation on later compaction cycles |

On load, `SessionCompaction.ApplyLegacyHistoryProjection` collapses pre-Phase-3a databases forward — any session that has multiple `is_compaction_summary=true` rows with `is_history=false` (the old code applied a load-time slice to hide older summaries) gets all-but-latest summary flipped to `is_history=true` in memory, and the new state persists on the next save. The migration is idempotent.

See [SqliteSessionStore.cs](../../src/gateway/BotNexus.Gateway.Sessions/SqliteSessionStore.cs)

## Existence Queries

**ExistenceQuery:**

```csharp
public record ExistenceQuery
{
    public AgentId? AgentId { get; init; }
    public SessionType? SessionType { get; init; }
    public SessionStatus? Status { get; init; }
    public ChannelKey? ChannelType { get; init; }
    public DateTimeOffset? CreatedAfter { get; init; }
    public DateTimeOffset? CreatedBefore { get; init; }
    public int? Limit { get; init; }
}
```

**Query Implementation:**

Builds dynamic SQL from `ExistenceQuery` filters — each non-null property adds a parameterized `WHERE` clause. Results ordered by `updated_at DESC` with optional `LIMIT`.

See [SqliteSessionStore.cs](../../src/gateway/BotNexus.Gateway.Sessions/SqliteSessionStore.cs)

**Example Queries:**

```csharp
var agentId = AgentId.From("my-agent");

// Find all active UserAgent sessions the agent owns or participates in
var activeQuery = new ExistenceQuery
{
    SessionType = SessionType.UserAgent,
    Status = SessionStatus.Active
};
var sessions = await _sessionStore.GetExistenceAsync(agentId, activeQuery, ct);

// Find that agent's soul sessions created in the last 7 days
var soulQuery = new ExistenceQuery
{
    SessionType = SessionType.Soul,
    CreatedAfter = DateTimeOffset.UtcNow.AddDays(-7),
    Limit = 100
};
var recentSoulSessions = await _sessionStore.GetExistenceAsync(agentId, soulQuery, ct);
```

## Session Cleanup

**Automatic Cleanup:**

There is no store-level bulk-expiry method. Cleanup is driven entirely by
`SessionCleanupService`, which enumerates sessions and calls `DeleteAsync` per session for the
rows that qualify.

**SessionCleanupService:**

A `BackgroundService` that wakes on `CheckInterval` and calls `RunCleanupOnceAsync`. Each pass
**skips any session with an agent run in flight** (logged, retried next pass) and then deletes:

- sessions idle beyond `SessionTtl`;
- closed sessions older than `ClosedSessionRetention`, when configured;
- cron sessions whose run did no work, older than `CronNoopRetention`.

Each deletion emits a `SessionLifecycleEventType.Deleted` event. A failed iteration is logged as
a warning and retried on the next interval rather than terminating the service.

See [SessionCleanupService.cs](../../src/gateway/BotNexus.Gateway/SessionCleanupService.cs)

**SessionCleanupOptions:**

```csharp
public sealed class SessionCleanupOptions
{
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan SessionTtl { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan? ClosedSessionRetention { get; set; }
    public TimeSpan? CronNoopRetention { get; set; } = TimeSpan.FromDays(7);
}
```

## Session Warmup

**ISessionWarmupService:**

Prepares sessions for client consumption (filtering, sorting, hydration):

```csharp
public interface ISessionWarmupService
{
    Task<IReadOnlyList<SessionSummary>> GetAvailableSessionsAsync(
        CancellationToken ct = default);
}
```

**SessionSummary:**

```csharp
public record SessionSummary
{
    public string SessionId { get; init; }
    public string AgentId { get; init; }
    public string SessionType { get; init; }
    public string Status { get; init; }
    public string? ChannelType { get; init; }
    public int MessageCount { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
```

Queries all registered agents, filters to visible sessions (Active/Suspended, UserAgent/Soul, non-expired), and projects to lightweight `SessionSummary` records sorted by `UpdatedAt` descending.

See [SessionWarmupService.cs](../../src/gateway/BotNexus.Gateway/Sessions/SessionWarmupService.cs)

## Summary

**Storage Strategies:**

| Store | Durability | Performance | Concurrency | Use Case |
|-------|-----------|-------------|-------------|----------|
| InMemory | None | Fastest | Single process | Testing, dev |
| SQLite | Durable | Fast | Multi-process | Production |

**Key Architectural Decisions:**

1. **Abstract interface**: Pluggable storage backends
2. **SessionStoreBase**: Common logic in base class
3. **GetOrCreate pattern**: Auto-create sessions on demand
4. **Indexed queries**: Fast filtering via SQL indexes
5. **JSON serialization**: Flexible schema for metadata and history
6. **Automatic cleanup**: Background service removes expired sessions
7. **Session warmup**: Pre-computed summaries for client consumption

**Performance Characteristics:**

- **Get**: O(1) for in-memory, O(log N) for SQLite (indexed)
- **List by agent**: O(log M) for SQLite (where M = sessions per agent)
- **Query**: O(N) for in-memory, O(log N) for SQLite (with indexes)
- **Save**: O(1) for in-memory, O(log N) for SQLite

**Best Practices:**

1. Use SQLite for production deployments
2. Enable WAL mode for better concurrency
3. Index frequently queried fields (agent_id, status, session_type)
4. Run cleanup service to prevent unbounded growth
5. Use session warmup to avoid N+1 queries in UI

### Single-copy tool arguments and results

For SQLite contributors, the durable tool execution record is `tool_invocations`.
`session_history` keeps conversation messages and ordered tool markers linked by
`tool_invocation_id`. Normal tool arguments and result bodies belong on the invocation,
not on both history markers. In-memory `SessionEntry` projections can still contain the
arguments and results needed by providers, history views and exports.

A result marker whose arguments were moved to its invocation records
`tool_args_from_invocation = 1`. Reads reconstruct those arguments through the link.
An unmarked historical result with `tool_args = NULL` continues to mean that the result
projection had no arguments. These cases are different; do not infer argument presence
from the invocation link alone. Arguments are execution input owned by the invocation; a result carrying different
arguments is a producer defect, not independent post-execution evidence. The linked
invocation's arguments are canonical. Unique historical result bodies remain intact
when they cannot be reconstructed from the authoritative invocation.

Append, retry and explicit history replacement must preserve this storage shape. Before
changing a shared invocation, the store preserves older distinct result bodies; exact
copies can then be reduced to references again in the same transaction.

### Bulk historical migration

After the startup delay, the SQLite worker performs a set-based SQL pass rather than
restarting 100-row discovery batches. In one transaction it populates missing execution
records, links history rows, clears redundant payloads, and records completion in
`legacy_tool_bulk_migration`. Errors roll back the data and completion record together.
Completion is versioned. Version 1 populates and links missing execution records.
Version 2 also removes exact duplicate fields from already-linked legacy rows whose
`message_kind` is NULL. A database with version 1 already complete runs only the cleanup
upgrade: it does not repopulate executions, relink history, or replace the original
completion record. Data changes and the version 2 record commit together. A failure
rolls back both, and a later attempt can retry. Once version 2 completes, later
restarts skip the pass. Manual bounded maintenance APIs remain available for
compatibility; the automatic worker uses the bulk pass.

Legacy arguments and content are checked independently against the linked invocation
in the same session. Only exact copies are cleared. Distinct start arguments and
result bodies remain in history. The `tool_args_from_invocation` and
`tool_content_from_invocation` flags record which absent fields must be reconstructed.
They preserve NULL message kinds and distinguish removed copies from historically
absent fields. History reads, bounded scans, byte accounting, and later writes use
these flags. The upgrade does not infer a start/result label from payload presence.

SQL joins and byte equality protect unique result bodies. The pass does not hydrate
payloads into managed objects or reread each row for a second verification. It covers
successful, failed and interrupted executions, including rows whose result body was
already moved but arguments remained in history. Run-scoped execution keys keep reused
provider call IDs separate.

The bulk transaction holds SQLite's writer slot until commit. On a large installation,
allow time and storage for the write-ahead log and temporary rollup tables; other writers
may wait. This is a one-time migration, not a periodic full-corpus audit. It does not
remove messages or run a vacuum.

Logical deduplication makes freed SQLite pages available for reuse. It does not promise
that the database file shrinks immediately. Physical file reclamation is a separate
maintenance operation requiring writer coordination, capacity checks and recovery
protection. Do not run an uncoordinated full vacuum against a live gateway database.
