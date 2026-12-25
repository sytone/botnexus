# Conversation-scoped event emission

Every event the gateway emits that concerns a conversation must **name** that conversation in its
payload. This page records the emit-site audit and the invariant it established.

## The invariant

> A conversation-scoped event carries a non-empty `ConversationId`, sourced from the resolved
> `ConversationSessionResolution`. A channel that has no conversation yet obtains one from the
> gateway before emitting.

The id is resolved server-side long before emission: `GatewayHost.ResolveConversationSessionAsync`
produces a `ConversationSessionResolution` with a concrete `ConversationId`, which is stamped onto
`session.ConversationId`. Every conversation-scoped emit site reads it from there. Nothing
downstream re-derives it.

### Why "name it" rather than "let the receiver work it out"

An event that arrives without a conversation id is not dropped and does not error. The receiver
attributes it to whatever conversation is currently active, so a stream chunk, tool pill or
steering pill belonging to conversation B renders inside conversation A. The user sees a UI
glitch, not a routing fault, and there is no log line to correlate. Correct attribution has to be
decided by the only party that actually knows the answer — the gateway.

## Emit-site audit

Every gateway-side emit site for a conversation-scoped event, and whether it set a conversation id
before the invariant was enforced.

| # | Emit site | Event(s) | Set an id before? | Source of the id now |
|---|---|---|---|---|
| 1 | `GatewayHost` streaming `OnEventAsync` stamp | all `AgentStreamEvent` types | Yes | `session.ConversationId` (from the resolution) |
| 2 | `GatewayHost.HandleUserInputRequiredAsync` | `UserInputRequired` | Yes — `conversationId` parameter | `session.ConversationId` |
| 3 | `GatewayHost.SendAskUserToBindingAsync` (observer bindings) | `UserInputRequired` | Yes — via `ChannelStreamTarget` | `session.ConversationId` |
| 4 | `GatewayHost` SignalR observer fan-out | all `AgentStreamEvent` types | Yes — per-observer `ChannelStreamTarget` | `session.ConversationId` |
| 5 | `GatewayHost.HandleSteeringAsync` → `SteeringInjected` | steering feedback | **No** | `session.ConversationId`, passed in explicitly |
| 6 | `GatewayHost.HandleSteeringAsync` → `SteeringQueued` | steering feedback | **No** | `session.ConversationId`, passed in explicitly |
| 7 | `SteeringSignalRBridge.ForwardToSignalRAsync` | `SteeringFeedback` | Partially — fell back to the session id as a group key | `GatewayActivity.ConversationId` (required) |
| 8 | `SignalRChannelAdapter.SendStreamEventAsync` | all `AgentStreamEvent` types | Passthrough | event id, else target id; refuses when neither is set |
| 9 | `SignalRCanvasNotifier` | `CanvasUpdated`, `CanvasStateChanged` | Yes — required parameter | caller |
| 10 | `SignalRTodoNotifier` | `TodoUpdated` | Yes — required parameter | caller |
| 11 | `SignalRConversationChangeNotifier` | `ConversationChanged` | Yes — required parameter | caller |
| 12 | `SubAgentSignalRBridge` | sub-agent lifecycle | Yes — stamped | caller |

Sites 5, 6 and 7 were the gaps. Sites 1–4 already carried the id; site 8 is the boundary where the
invariant is now enforced.

Agent-level events — registration, agent lifecycle, `AgentsChanged` — are deliberately excluded.
They are not conversation-scoped and correctly have no conversation.

### Site 7 in detail

`SteeringSignalRBridge` used to substitute the **session** id as a conversation group key when the
activity event carried no conversation id:

```csharp
var conversationKey = !string.IsNullOrWhiteSpace(evt.ConversationId)
    ? evt.ConversationId
    : evt.SessionId;                     // removed
```

No client ever joins `conversation:{sessionId}` — connections subscribe by conversation id. The
send therefore *looked* delivered while reaching nobody, and the feedback surfaced in the client's
active conversation instead. Now that sites 5 and 6 stamp the resolved id, the synonym is dead
weight and the bridge refuses (loudly) rather than addressing a group nobody is in.

## Minting when a channel has no conversation

`GatewayHost.EnsureConversationForEmissionAsync` runs immediately after the resolution is applied
to the session, and only when `session.ConversationId` is still the uninitialized sentinel. It
mints through `ConversationFactory.CreateForChannel` with a server-generated id — the same seam the
REST `POST /conversations` endpoint uses — so ids are still minted server-side and clients never
supply one.

It is deliberately **not** a fallback to an "active" or "last used" conversation. A fresh
conversation is an honest answer; somebody else's conversation is the misattribution this
invariant exists to prevent.

## What is not covered here

- **Outbound send resolution.** Channels addressed by `ChannelAddress` with no route legitimately
  rely on `DefaultConversationDispatcher.ResolveExistingConversationAsync` → `ResolveByBindingAsync`.
  That path is unchanged.
- **Portal-side fallbacks.** The `?? agent.ActiveConversationId` fallbacks in the portal's
  `GatewayEventHandler` are now provably unreachable for conversation-scoped events, but their
  removal belongs to the portal route-ownership arc, not here.

## REST binding-removal facts and reconciliation

For developers integrating conversation lifecycle consumers, REST binding removal is a bounded
part of [issue #2088](https://github.com/Sytone/botnexus/issues/2088), not completion of the whole
lifecycle migration. `ConversationsController.RemoveBinding` preserves the client write guard and
uses the store's transactional single-binding delete. A rejected or failed store mutation emits
no success fact. A successful removal keeps the existing `binding_removed` audit entry and emits
`ConversationBindingRemovedEvent` instead of calling the legacy change notifier.

The fact carries the agent and conversation identifiers, an immutable value snapshot of the
removed binding, and an immutable snapshot of the remaining bindings reloaded after commit.
The latter is an observation of durable state after deletion, not an atomic deletion result;
concurrent mutations may already be reflected in it. If the removed binding was absent from the
pre-delete read, or the conversation no longer exists after deletion, the controller cannot
publish a complete removal fact and does not invent one.

Event delivery is best effort, not a durable outbox. Publisher rejection or an exception does
not undo the committed delete or change the successful response; the controller logs a warning.
Consumers must refresh conversation state from the store or conversation API after a missed
notification or reconnect. Do not restore a removed binding from an old client snapshot, and do
not retry a successful delete solely because its notification was missed. The durable store is
the authority; an event is a post-commit notification, not proof of exactly-once delivery.

`ConversationsControllerRemoveBindingEventTests` exercises real in-memory and SQLite stores,
checks durable deletion through a fresh SQLite store, and pins snapshot detachment, post-commit
consumption, publisher failure isolation, and absence of legacy notifications.


## REST override-update facts

For developers integrating lifecycle consumers, `ConversationsController.SetOverride` and
`ClearOverride` are another bounded part of [issue #2088](https://github.com/Sytone/botnexus/issues/2088).
They retain the existing client write guard, validation, narrow transactional override patch,
audit entries, and HTTP response. After the store returns the committed aggregate, they use
`PublishConversationUpdatedBestEffortAsync` instead of the legacy change notifier. A null store
result or store exception emits no success event.

`ConversationUpdatedEvent` carries the committed agent and conversation identifiers, `UpdatedAt`
as `OccurredAt`, and detached immutable binding snapshots. `ChangedFields` follows metadata PATCH:
compare the pre-read values with the store-returned values, within the patch's write set, in the
order `ModelOverride`, `ThinkingOverride`, `ContextWindowOverride`, `ToolOverrideJson`,
`CompactionTokenCeiling`. Setting always patches the first three fields, including nulls;
tools are patched only when `ApplyToolOverride` is true, and the compaction ceiling is patched
only when `ApplyCompactionTokenCeiling` is true (a null ceiling resets it). Clearing patches all
five to null. Ceiling-only changes use the same event and field-selection contract as the other
overrides; opting out preserves the ceiling and does not report it. Unchanged values are omitted;
when no values differ, no event is published. The pre-read is not an atomic before-image, so
these field names are a reconciliation hint, not a complete concurrent-change history.

Delivery uses the existing best-effort seam, not an outbox. Publisher rejection or an exception
does not roll back the overrides or change the successful response. Consumers must refresh from
durable conversation state after a missed notification or reconnect.
`ConversationsControllerOverrideEventTests` covers real in-memory and SQLite stores, fresh-store
SQLite reads, post-commit consumption, snapshot detachment, deterministic field selection,
audit preservation, and store/publisher failure boundaries. This override slice does not migrate
pin, move, or auto-title producers, and does not change compaction-ceiling behavior.

## REST pin/unpin producer facts

For developers integrating lifecycle consumers, `ConversationsController.Pin` and `Unpin` are a
producer-only part of [issue #2088](https://github.com/Sytone/botnexus/issues/2088). They retain the
client write guards, narrow `PinAsync` write, and successful HTTP 204 response. Because `PinAsync`
returns no aggregate, each action captures the pre-write `IsPinned` value and reloads the
conversation after the write. A missing post-write conversation returns HTTP 404; a failed write
or read emits no success fact.

When the observed boolean differs from the reloaded value, the action uses
`PublishConversationUpdatedBestEffortAsync` alongside the legacy change notifier as a transitional
compatibility measure. The `ConversationUpdatedEvent` carries the reloaded agent and conversation identifiers, `UpdatedAt`
as `OccurredAt`, detached immutable binding snapshots, and exactly `IsPinned` in `ChangedFields`.
An unchanged boolean emits no event, even if the store refreshes pin timestamps. The pre-read and
reload are observations, not an atomic before/after result; concurrent changes can affect them.
The field name is a reconciliation hint, not an exactly-once change history.

Publisher rejection or an exception does not undo the committed pin state or change the successful
response. Delivery is best effort, not a durable outbox. Consumers must reload durable conversation
state after a missed notification or reconnect. `ConversationsControllerPinEventTests` covers both
actions with real in-memory and SQLite stores and the real publisher, fresh SQLite reads during
consumption and afterward, detached snapshots, timestamps, narrow-field preservation, no-op and
guard behavior, and store/publisher failures. Every successful HTTP 204 operation also calls the
legacy change notifier once with `updated` and the owning agent and conversation identifiers,
after the typed-event publication or no-op branch. This includes unchanged pin state and typed
publisher rejection or exceptions. Rejected guards, store failures, and missing post-write state
call neither notification path.

This does not establish end-to-end Portal delivery: `SignalRChannelAdapter.OnConversationEventAsync`
currently ignores facts that are not `ConversationAgentEvent`, including `ConversationUpdatedEvent`.
The consumer remains unchanged, so the legacy notification is retained to preserve existing live
invalidation until consumers migrate to typed update facts. Move, auto-title, other lifecycle
producers, and the wider #2088 migration are outside this slice.


## REST binding-move producer facts

For developers integrating lifecycle consumers, `ConversationsController.MoveBinding` adds a
producer-only pair of existing binding facts for issue #2088. After the transactional
`MoveBindingAsync` succeeds and the existing `binding_moved` audit call completes, the controller
reloads each conversation separately. It publishes `ConversationBindingRemovedEvent` for the
source if the binding is absent, then `ConversationBindingAddedEvent` for the target if the
binding is present. A failed store write or rejected request emits neither success fact.

The removed binding snapshot comes from the pre-move source read. The added binding snapshot
comes from the reloaded target. Both carry the existing event contract's binding identity,
channel type, adapter ID, address, binding mode, and threading mode. Display prefix and bound-at timestamp remain part of
the unchanged store/HTTP binding behavior, not this event payload. Each fact carries its owning agent and conversation identifiers,
that conversation's reloaded `UpdatedAt` as `OccurredAt`, and a detached immutable snapshot of
its complete reloaded binding set. The source set excludes the moved binding; the target set
includes it.

These reloads are post-commit observations, not an atomic before/after pair. A concurrent move,
removal, or attachment can already be visible. A missing conversation or a binding presence
inconsistent with the expected side suppresses that side's fact rather than inventing state.
Publication is attempted source-first, but the real publisher orders only within one conversation;
consumers must not assume delivery order across the two conversations.

Reload exceptions, publisher exceptions, and publisher rejection are isolated per side. They do
not undo the committed move, change the HTTP 200 response, suppress the other side's attempt, or
suppress the two existing legacy `updated` notifications (source, then target). Delivery is best
effort, not a durable outbox or an exactly-once move history. After reconnect or a missed fact,
consumers must reload authoritative conversation state rather than replay an old binding set or
retry an already successful move.

This slice changes no consumer and makes no end-to-end Portal delivery claim. Both legacy
notifications remain unchanged for compatibility. `ConversationsControllerMoveBindingEventTests`
uses real in-memory and SQLite stores and the real publisher, fresh SQLite-store reads inside
the sink, and tests detached snapshots, both sides, guards, write failures, and per-side
publication/reload failure isolation.

## Auto-title producer facts

For developers integrating lifecycle consumers, both provisional and final/refinement saves in
`ConversationAutoTitleService` add the existing `ConversationUpdatedEvent` after `SaveAsync`
completes. `GatewayHost` passes its existing publisher; the service's final constructor parameter
is optional for legacy callers. The guards, model/auth calls, save behavior, and legacy `updated`
notification remain unchanged. This is a producer-only #2088 slice, not a consumer migration or
an end-to-end Portal delivery claim.

`ChangedFields` contains `Title` when the ordinal title value changes, followed by `Metadata`
when the provisional metadata entry changes. Removing an existing false/null entry also counts;
replacing a string flag with a boolean counts, while an existing JSON boolean true does not.
An unchanged title and flag emits no typed fact, but still performs the original save and legacy
notification. Other metadata is not part of this write set.

Because `SaveAsync` returns no aggregate and stores update timestamps on copies, the service
reloads after saving. The fact uses the reloaded owning identifiers, `UpdatedAt` as `OccurredAt`,
and detached `ConversationBindingSnapshot.FromMany` bindings, with the default system origin
`ConversationEventOrigin.None`. The pre-save comparison and reload are not an atomic before/after
pair: concurrent writes may already be visible. Fields are reconciliation hints, not a complete
change history. Missing post-save state suppresses the fact rather than inventing a snapshot.

Reload failure, publisher rejection, or publisher exceptions do not undo a successful save or
suppress the legacy notification. Guards, missing pre-save state, model failures, empty model
output, and failed saves emit no success fact. Delivery remains best effort, not a durable outbox;
consumers must reload authoritative conversation state after reconnect or a missed notification.
`ConversationAutoTitleEventTests` covers both paths with real memory/SQLite stores and the real
publisher, fresh SQLite reads inside the sink, detached snapshots, deterministic field selection,
no-op writes, and failure isolation.
