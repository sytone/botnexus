# Persistence Seam Testing

How to prove an aggregate cannot silently lose an update, and the checklist to run before
shipping a new persistence feature. Introduced by issue #2130.

## Why this exists

The webhook conversation-pin regression shipped green. The controller had tests — against a
**mocked** store. The SQLite store had tests — **in isolation**. Neither half could see the seam
between them, and the bug lived exactly there: the controller read a conversation, something
pinned it, and the controller then wrote its pre-pin snapshot back and silently unpinned it.

A mock cannot regress a guarantee that lives in SQL. If the invariant you care about is
implemented by a `WHERE version = $expected` clause or an `INSERT OR IGNORE`, a test double
re-implements the invariant instead of testing it.

## The shape of a lost update

Three steps, in this order:

1. a caller **reads** an aggregate, producing a detached snapshot;
2. an independent, narrower operation **commits** a change to part of that aggregate;
3. the caller **writes** its snapshot back, carrying the pre-change value.

Step 2 must be *observed* to happen between 1 and 3, or the test proves nothing.

## Write classification

Before writing a seam test, classify every mutation entry point on the store. A lost update is
only possible where a broad write can interleave with an independent narrower one, so the
classification tells you which pairs are worth testing.

| Classification | Meaning | Lost-update risk |
| --- | --- | --- |
| `Create` | Inserts a new aggregate; fails if it exists | None |
| `FullReplace` | Rewrites every caller-owned column from a snapshot | **High** — this is the hazard |
| `NarrowPatch` | Writes only the columns it owns | Low; but it is the *victim* of a `FullReplace` |
| `Merge` | Additive, idempotent collection merge | None by construction |
| `CompareAndSwap` | Conditional on the revision the snapshot was read at | Guarded |
| `Fenced` | Guarded by an external lease/session token | Guarded |

Keep the inventory **executable**, not prose. `ConversationWriteInventoryTests` reflects over
`IConversationStore` and fails when a new mutation entry point appears without a classification.
A markdown table drifts silently; a reflection test does not.

### Conversations aggregate (worked example)

Conversation extension metadata is accessed through `CreateMetadata`, `TryReadMetadata`,
`UpdateMetadata`, `UpsertMetadata`, `DeleteMetadata`, and `SnapshotMetadata`, rather than a
mutable dictionary. Reads distinguish a missing key from an explicit null, and snapshots detach
nested collection values. File and SQLite persistence retain the existing metadata JSON object
shape. These domain metadata operations are distinct from the store's `PatchMetadataAsync`,
which patches conversation fields.

| Entry point | Class | Owns |
| --- | --- | --- |
| `CreateAsync` | Create | the new row |
| `SaveAsync` | FullReplace + CAS | title, purpose, status, active session, metadata, instructions, canvas **html**, todo, pending prompt, overrides, pin columns, and the **entire** binding set |
| `PinAsync` | NarrowPatch | `is_pinned`, `pinned_at` |
| `ArchiveAsync` | NarrowPatch | `status`, `active_session_id` |
| `TouchAsync` | NarrowPatch | `updated_at` only — deliberately does **not** bump the revision |
| `PatchMetadataAsync` / `PatchOverrideAsync` | NarrowPatch | only fields marked set |
| `AddParticipantsAsync` | Merge | `conversation_participants` — **not** written by `SaveAsync` at all |
| `Add`/`Remove`/`MoveBindingAsync` | NarrowPatch | one binding row |
| `*CanvasState*` | NarrowPatch | the `canvas_state` side table (distinct from `canvas_html`) |

Two guarantees of different strength appear here, and the distinction matters:

- **Revision CAS** protects fields `SaveAsync` *does* write. A stale save is refused with
  `ConversationConcurrencyException`.
- **Structural separation** protects state `SaveAsync` cannot write at all (participants, canvas
  state). Those survive even when the interleaved save is legitimately *accepted*.

### Sessions aggregate (worked example)

Sessions separate the **deliberately unguarded session-row upsert** from history persistence.
`SaveAsync` still uses unconditional `INSERT … ON CONFLICT DO UPDATE` for the caller-owned
session columns: pre-run write-ahead saves (the user message, the crash sentinel) rely on it to
create the row. There is no revision column to compare against, so post-run finalizers still
need the fenced overload to protect lifecycle fields.

History no longer undergoes a whole-transcript delete/reinsert on each save (#3907). Ordinary
saves append only the captured unpersisted delta. Explicit destructive history mutations use
identity-based reconciliation: they update known rows and may delete only previously observed
row IDs recorded as removed, leaving a concurrent append outside that deletion authority. See
[`SqliteSessionStore.SaveAsync` and `PersistHistoryAsync`](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Sessions/SqliteSessionStore.cs)
and the executable
[`SessionWriteInventoryTests`](https://github.com/Sytone/botnexus/blob/main/tests/persistence/BotNexus.Persistence.Seam.Tests/Sessions/SessionWriteInventoryTests.cs).

| Entry point | Class | Owns |
| --- | --- | --- |
| `GetOrCreateAsync` | Create | constructs only; nothing reaches SQLite until a save |
| `SaveAsync(session)` | FullReplace | caller-owned **session-row columns** remain unguarded; history uses append/targeted reconciliation, not whole-transcript replacement |
| `SaveAsync(session, fence)` | Fenced | same session columns and history delta, gated on `SessionFenceEvaluator.Passes` over a lock-scoped re-read |
| `AppendEntriesAsync` | NarrowPatch | new `session_history` rows + `updated_at`; refused against a terminal row |
| `PatchMetadataAsync` | Merge | `metadata` + `updated_at`, read-merge-written under one lock |
| `TransitionStatusAsync` | CompareAndSwap | `status` + `updated_at`, via `UPDATE … WHERE status = $expected` |
| `DeleteAsync` | NarrowPatch | removes the row and its history |
| `ArchiveAsync` | NarrowPatch (logical mutation) | seals status + advances `updated_at` via an authoritative row upsert after draining the run and re-loading **inside** the lock (#2903); history is untouched |
| `SaveSubAgentSessionAsync`/`UpdateSubAgentSessionAsync` | Create / NarrowPatch | `sub_agent_sessions` side table |

`ArchiveAsync` is classified as `NarrowPatch` for its logical mutation, **not** because it issues
a status-only SQL `UPDATE`. It drains the active run before taking the lock, then reloads the
session under that lock, changes status and `updated_at`, and calls `UpsertSessionAsync` without
persisting history. A drain timeout throws before any archive write.

The protections have distinct scopes:

- **Narrowing** (#2132) — append, metadata-patch and status-transition paths target their own
  state (plus `updated_at`), so they compose instead of clobbering. This is what callers should
  reach for when they only add turns or only edit metadata.
- **History delta/reconciliation** (#3907) — an accepted stale unfenced save preserves a
  concurrently appended history row. This does not guard the broad session-row upsert or make
  stale lifecycle writes safe.
- **Fencing** (#1518) — the post-run finalizer overload re-reads `(status, conversation_id)`
  straight from SQLite under the *same* striped lock it then writes under, and returns `Rebound`
  when the row was deleted, sealed by a competing reset, or rebound to another conversation while
  the run was in flight.

[`SessionLostUpdateSeamTests.StaleUnfencedSave_PreservesAConcurrentAppend`](https://github.com/Sytone/botnexus/blob/main/tests/persistence/BotNexus.Persistence.Seam.Tests/Sessions/SessionLostUpdateSeamTests.cs)
now asserts both that the stale unfenced save is **accepted** and that the concurrent turn
**survives**, verified through a fresh store. It supersedes the original characterisation of
transcript erasure; it does not assert that the session-row upsert has gained a guard.

The original sessions seam coverage shipped in
[PR #3452](https://github.com/Sytone/botnexus/pull/3452), including recorded proven-red evidence
for removing the fence-token check. That historical fence-mutation evidence is distinct from
the current append-preservation assertion; updating this guide does not constitute a new test
or mutation run.

### Cron aggregate (worked example)

Cron has no broad `UpdateAsync`/full-row replacement entry point. The current source contract is
`UpdateDefinitionAsync`, a `NarrowPatch` over caller-authored definition columns. Scheduler
bookkeeping, run-history rows and the conversation reservation remain separate writes.

| Entry point | Class | Owns |
| --- | --- | --- |
| `CreateAsync` | Create | one new `cron_jobs` row; the store initializes store-owned timestamps |
| `UpdateDefinitionAsync` | NarrowPatch | definition columns, plus a store-owned schedule-activation stamp when schedule/time-zone inputs change |
| `SetNextRunAtAsync` / `SetBackoffUntilAsync` | NarrowPatch | one scheduler bookkeeping column each |
| `RecordRunFinalizationAsync` | NarrowPatch | `last_run_at`, `last_run_status`, `last_run_error` |
| `TrySetConversationIdAsync` | CompareAndSwap | `conversation_id`, only while it is null |
| `RecordRunStartAsync` | Create | one `cron_runs` row and the job's `last_run_*` bookkeeping |
| `TryRecordMissedRunAsync` | Merge | one idempotent missed-run history row per scheduled occurrence |
| `RecordRunSessionAsync` / `RecordRunCompleteAsync` | NarrowPatch | owned columns of one run-history row |
| `DeleteAsync` / `PurgeRunsOlderThanAsync` | NarrowPatch | predicate-selected job/run rows |

The executable `CronWriteInventoryTests` reflects over `ICronStore`, asserts a non-empty exact
mutation set in both directions, and rejects stale inventory rows. This deliberately classifies
`UpdateDefinitionAsync`; there is no obsolete broad `UpdateAsync` to document or test.

`CronLostUpdateSeamTests` uses the real `SqliteCronStore` and `LostUpdateScenario<CronJob>` to take
a detached job snapshot, commit run finalization or conversation CAS through an independent store,
then apply a stale definition update. Both writes compose: the definition edit is accepted while
the concurrently committed bookkeeping or conversation winner survives. Verification uses a fresh
store against the same on-disk database, and no step relies on a sleep.

### Webhook registrations and runs

Webhook registration edits are narrow patches, not full-row replacements. Definition changes own
only `label`, `default_response_mode`, and `enabled`; first-use bookkeeping and conversation pinning
remain independent writes. Run updates similarly exclude immutable request identity and intent.

| Entry point | Class | Owns |
| --- | --- | --- |
| registration `CreateAsync` | Create | one new registration row |
| registration `UpdateAsync` | NarrowPatch | label, default response mode, enabled |
| `TouchLastUsedAsync` | NarrowPatch | `last_used_at` only |
| `TryPinConversationAsync` | CompareAndSwap | `pinned_conversation_id`, only while null |
| registration `DeleteAsync` | NarrowPatch | one selected registration row |
| run `CreateAsync` | Create | one new run row |
| run `UpdateAsync` | NarrowPatch | mutable execution outcome columns; immutable request fields are excluded |
| `PurgeOlderThanAsync` | NarrowPatch | predicate-selected terminal run rows |

`WebhookWriteInventoryTests` reflects over both store interfaces and requires a non-empty exact
classification in both directions. `WebhookLostUpdateSeamTests` takes a detached registration
snapshot, commits either the conversation CAS or last-used bookkeeping through an independent real
SQLite store, and then applies a stale registration edit. The accepted edit must preserve the
concurrently committed state when read through a fresh store.

## The harness

`tests/persistence/BotNexus.Persistence.Seam.Tests` provides two reusable pieces:

**`SeamGate`** — a single-shot rendezvous for ordering two concurrent arms. Its timeout is a
**deadlock detector, not a synchroniser**: firing it means the test is mis-wired, and it throws
`SeamDeadlockException` naming the gate rather than hanging.

**`LostUpdateScenario<T>`** — encodes read → concurrent mutation → stale write → verify. It
awaits the mutation to completion before the stale write, so "the mutation had already committed"
is a fact of the test rather than a hope about scheduling.

```csharp
var result = await new LostUpdateScenario<Conversation>()
    .ReadSnapshot(() => store.GetAsync(id))
    .ThenConcurrently(() => store.ArchiveAsync(id))
    .ThenStaleWrite(s => { s.Title = "renamed"; return store.SaveAsync(s); })
    .VerifyBy(() => fixture.CreateStore().GetAsync(id))   // FRESH store — see below
    .RunAsync();

result.Outcome.ShouldBe(StaleWriteOutcome.Rejected);
result.Committed!.ActiveSessionId.ShouldBeNull();
```

The harness deliberately **asserts nothing itself**. Which field must survive is per-seam domain
knowledge; a harness that guessed it would quietly weaken assertions.

## Rules

1. **Real store, real database file.** No mocks at the seam under assertion.
2. **Never order steps with a sleep.** `Task.Delay` makes an interleaving *likely*; on a loaded CI
   agent it degrades into a coin flip. Use gates.
3. **Verify through a fresh store instance.** The writing store has an in-process cache and will
   happily answer the verification read from memory — which is exactly the state a broken
   implementation would also report.
4. **Assert the observable, not the mechanism.** "The pin is still set" survives a refactor;
   "`Version == 3`" does not, and passes vacuously more often.
5. **Assert the loser was told.** A guard that refuses silently is indistinguishable from data
   loss to the caller. Assert the exception *and* the committed state.
6. **Assert the refusal is recoverable.** Re-read, re-apply intent, retry — and prove both the
   retried edit *and* the concurrent change are present afterwards. A guard that only refuses is
   an outage.
7. **Prove non-vacuity by mutation.** Break the guard in the code under test, watch the seam test
   go red, then revert. Never commit the mutation.

## Checklist for a new persistence feature

- [ ] Every mutation entry point is classified, in an executable inventory.
- [ ] Each field is labelled caller-owned, store-owned, or independently mutable.
- [ ] Any `FullReplace` write is guarded by CAS, a fence, or narrowed into a patch.
- [ ] State that must never be clobbered lives structurally outside the broad write.
- [ ] A deterministic lost-update seam test exists for every broad-vs-narrow pair.
- [ ] The refusal path is asserted, and so is the retry path.
- [ ] The test project is under `tests/` so `tests/dirs.proj` discovers it and the gate runs it.

## Scope today

Conversations, **sessions**, **cron jobs/runs**, and **webhook registrations/runs**. Configuration
writers remain uninventoried and untested, and issue #3327 also tracks an architecture test that
flags new broad aggregate updates in high-risk services. Each domain ships as its own PR; #2130
closes only when all of them are covered.


## Governed agent proposal ledger

`IAgentProposalStore` is the repository-owned durable queue and audit boundary for governed agent
create/update proposals. Each row carries the target `AgentId`, the **complete** proposed
`AgentDescriptor` JSON, justification, proposer and proposal timestamp, plus pending/approved/rejected
review state. Review events are stored in an append-only child table.

`SqliteAgentProposalStore` follows the shared SQLite contract: connections come from
`SqliteConnectionFactory` (per-open busy timeout), journal mode comes from filesystem-aware
`SqliteWalMaintenance`, and schema version 1 is recorded through `SqliteSchemaMigrator`. The gateway
registers the ledger as `agent-proposals.sqlite` under `BotNexusHome.DataPath`, the writable runtime
data location.

The only terminal mutation is a compare-and-swap update guarded by `WHERE status = 'pending'`.
Updating the proposal and appending its audit event share one transaction, so repeated or concurrent
reviews return the first stored decision and cannot replace it. This store deliberately has no agent
registry, configuration writer, or config-store dependency: persistence is not approval application,
and applying an approved descriptor belongs to the lifecycle layer.
