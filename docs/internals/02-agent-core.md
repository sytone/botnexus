# Agent core

The agent core is the orchestration engine of BotNexus. It manages the cycle of sending context to an LLM, parsing the response, executing tools, and repeating until the model completes its work. Everything above the [provider layer](01-providers.md) and below the [coding agent](03-coding-agent.md) lives here — state management, the turn loop, streaming accumulation, tool execution, event dispatch, and hook-based extensibility.

This document consolidates the three areas that make up the agent core: the `Agent` class and its state model, the `AgentLoopRunner` turn engine, and the `ToolExecutor` pipeline.

## Agent class — State and lifecycle

`Agent` is the top-level stateful wrapper that consumers interact with. It owns the runtime state, serializes access to the loop runner, and dispatches events to subscribers.

### Key properties

| Property | Type | Description |
|----------|------|-------------|
| `State` | `AgentState` | Mutable runtime state — tools, messages, model, streaming status |
| `Status` | `AgentStatus` | Current execution phase: `Idle`, `Running`, or `Aborting` |

### Constructor

```csharp
public Agent(AgentOptions options)
```

The constructor snapshots configuration from `AgentOptions` and initializes internal queues and locks. Options are frozen for the lifetime of the agent — runtime changes go through `AgentState`.

### Internal concurrency primitives

| Field | Type | Purpose |
|-------|------|---------|
| `_runLock` | `SemaphoreSlim(1, 1)` | Enforces single-run concurrency — only one `PromptAsync`/`ContinueAsync` executes at a time |
| `_steeringQueue` | `PendingMessageQueue` | Queue for steering messages injected mid-run |
| `_followUpQueue` | `PendingMessageQueue` | Queue for follow-up messages injected after run settles |
| `_lifecycleLock` | `object` | Protects lifecycle state (`_status`, `_cts`, `_activeRun`) |
| `_stateLock` | `object` | Protects `_state` mutations |
| `_listenersLock` | `object` | Protects listener list mutations |

### Public methods

```csharp
// Subscribe to agent events. Returns IDisposable to unsubscribe.
IDisposable Subscribe(Func<AgentEvent, CancellationToken, Task> listener)

// Start a new run with a text prompt.
Task<IReadOnlyList<AgentMessage>> PromptAsync(
    string text,
    CancellationToken cancellationToken = default)

// Start a new run with a single message.
Task<IReadOnlyList<AgentMessage>> PromptAsync(
    AgentMessage message,
    CancellationToken cancellationToken = default)

// Start a new run with multiple messages.
Task<IReadOnlyList<AgentMessage>> PromptAsync(
    IReadOnlyList<AgentMessage> messages,
    CancellationToken cancellationToken = default)

// Continue the current conversation without adding a new user message.
Task<IReadOnlyList<AgentMessage>> ContinueAsync(
    CancellationToken cancellationToken = default)

// Inject a steering message into the current run (consumed at next turn boundary).
void Steer(AgentMessage message)

// Inject a follow-up message (consumed after the current run settles).
void FollowUp(AgentMessage message)

// Signal cancellation. The agent finishes its current streaming/tool call, then stops.
async Task AbortAsync()

// Block until the agent reaches Idle status.
async Task WaitForIdleAsync(CancellationToken cancellationToken = default)

// Clear state: remove all messages, reset error, return to initial state.
void Reset()

// Queue management.
void ClearSteeringQueue()
void ClearFollowUpQueue()
void ClearAllQueues()

// Check if steering or follow-up messages are queued (Phase 4)
bool HasQueuedMessages { get; }
```

All three `PromptAsync` overloads acquire `_runLock`, set status to `Running`, enter the loop, and release the lock on exit. `ContinueAsync` does the same but skips adding a new user message.

> **Key takeaway:** `Agent` is a thin stateful shell. It serializes access, manages queues, and delegates the actual LLM interaction to `AgentLoopRunner`.

## AgentState

`AgentState` is the mutable runtime state that changes between and during runs. It lives on the `Agent.State` property.

```csharp
public class AgentState
{
    public string? SystemContext { get; set; }
    public required LlmModel Model { get; set; }
    public ThinkingLevel? ThinkingLevel { get; set; }
    public IReadOnlyList<IAgentTool> Tools { get; set; }
    public IReadOnlyList<AgentMessage> Messages { get; set; }
    public bool IsStreaming { get; }
    public AssistantAgentMessage? StreamingMessage { get; }
    public IReadOnlySet<string> PendingToolCalls { get; }
    public string? ErrorMessage { get; }
}
```

| Property | Writable? | When it changes |
|----------|-----------|-----------------|
| `SystemContext` | Yes | Set before next `PromptAsync` |
| `Model` | Yes | Set before next `PromptAsync` — hot-swap models between runs |
| `ThinkingLevel` | Yes | Set before next `PromptAsync` — controls extended reasoning |
| `Tools` | Yes | Setter copies internally to prevent external mutation |
| `Messages` | Yes | Setter copies internally; grows during runs as turns complete |
| `IsStreaming` | No | `true` between `MessageStartEvent` and `MessageEndEvent` |
| `StreamingMessage` | No | The in-progress `AssistantAgentMessage` while streaming |
| `PendingToolCalls` | No | Set of tool call IDs currently executing |
| `ErrorMessage` | No | Latest runtime error message, if any |

Changes to writable properties take effect on the next `PromptAsync` call. The agent snapshots state into an `AgentContext` at the start of each run.

> **Key takeaway:** `AgentState` is the single source of truth for what the agent knows and can do at any point in time. Mutate it freely between runs; the loop snapshots it when entering.

## AgentOptions

`AgentOptions` is the immutable configuration record passed to the `Agent` constructor. It defines wiring — how messages convert, how keys resolve, which hooks fire.

```csharp
public record AgentOptions(
    AgentInitialState? InitialState,
    LlmModel Model,
    LlmClient LlmClient,
    ProviderMessageTransformer? ProviderMessageTransformer,
    AgentContextTransformer? AgentContextTransformer,
    GetApiKeyDelegate GetApiKey,
    AgentMessageProvider? SteeringMessageProvider,
    AgentMessageProvider? FollowUpMessageProvider,
    ToolExecutionMode ToolExecutionMode,
    ToolExecutionPolicy? ToolExecutionPolicy,
    ToolResultTransformer? ToolResultTransformer,
    SimpleStreamOptions GenerationSettings,
    QueueMode SteeringMode,
    QueueMode FollowUpMode,
    string? SessionId = null,
    Action<string>? DiagnosticObserver = null,
    int? MaxRetryDelayMs = AgentLoopConfig.DefaultMaxRetryDelayMs
);
```

| Field | Purpose |
|-------|---------|
| `InitialState` | Optional initial state (system prompt, model override, tools, pre-seeded messages) |
| `Model` | Default LLM model for this agent |
| `LlmClient` | The client used to call providers (routes to correct `IApiProvider`) |
| `ProviderMessageTransformer` | Converts `AgentMessage` list → provider-level `Message` list (auto-defaults to `DefaultProviderMessageTransformer` if not provided — Phase 4) |
| `AgentContextTransformer` | Optional context window compaction — trim, summarize, or rewrite messages before each LLM call (defaults to identity passthrough if not provided — Phase 4) |
| `GetApiKey` | Resolves API key by provider name |
| `SteeringMessageProvider` | Optional delegate that produces steering messages at turn boundaries |
| `FollowUpMessageProvider` | Optional delegate that produces follow-up messages after runs |
| `ToolExecutionMode` | `Sequential` or `Parallel` tool execution |
| `ToolExecutionPolicy` | Delegate that fires before each tool executes — can block execution |
| `ToolResultTransformer` | Delegate that fires after each tool executes — can transform results |
| `GenerationSettings` | `SimpleStreamOptions` for controlling temperature, max tokens, etc. |
| `SteeringMode` | `QueueMode.All` (drain all at once) or `QueueMode.OneAtATime` (Phase 4: configurable via setter) |
| `FollowUpMode` | `QueueMode.All` or `QueueMode.OneAtATime` (Phase 4: configurable via setter) |
| `SessionId` | Optional session identifier for logging and persistence |
| `DiagnosticObserver` | Optional callback for non-fatal runtime diagnostics (e.g., swallowed listener exceptions — Phase 4) |
| `MaxRetryDelayMs` | Max delay (ms) for transient retry backoff and the ceiling applied to a server-supplied `Retry-After`. Defaults to 60,000ms (#3035); null is normalised to that same ceiling, never uncapped |

> **Key takeaway:** `AgentOptions` is set-once wiring. To change behavior at runtime, modify `AgentState` properties instead.

## AgentLoopRunner — Step by step

`AgentLoopRunner` is a static class that contains the core turn loop. It has no state of its own — everything it needs is passed in as parameters.

### Signatures

```csharp
// Start a new run: emit AgentStartEvent, add prompt messages, enter turn loop.
static async Task<IReadOnlyList<AgentMessage>> RunAsync(
    IReadOnlyList<AgentMessage> prompts,
    AgentContext context,
    AgentLoopConfig config,
    Func<AgentEvent, Task> emit,
    CancellationToken cancellationToken)

// Continue from the current context without adding a new user message.
static async Task<IReadOnlyList<AgentMessage>> ContinueAsync(
    AgentContext context,
    AgentLoopConfig config,
    Func<AgentEvent, Task> emit,
    CancellationToken cancellationToken)
```

### The loop

```
TURN LOOP:
  ┌─────────────────────────────────────────────────────────────────┐
  │ 1. Drain steering messages → add to timeline                   │
    │ 2. Transform context (AgentContextTransformer)                 │
    │ 3. Convert agent messages (ProviderMessageTransformer)          │
  │ 4. Call LLM via StreamSimple()                                 │
  │ 5. Accumulate stream → AssistantAgentMessage (StreamAccumulator)│
  │ 6. Add assistant message to timeline                           │
  │ 7. If Error/Aborted                                            │
  │    → emit TurnEnd, AgentEnd, STOP                              │
  │ 8. If ToolCalls                                                │
  │    → execute tools, add results, emit TurnEnd,                 │
  │      drain steering, GOTO step 1                               │
  │ 9. If no ToolCalls                                             │
  │    → emit TurnEnd, check follow-ups                            │
  └─────────────────────────────────────────────────────────────────┘
                            │
                            ▼
FOLLOW-UP LOOP:
  ┌─────────────────────────────────────────────────────────────────┐
  │ If follow-ups exist → drain, GOTO TURN LOOP                   │
  │ Otherwise → emit AgentEnd, STOP                                │
  └─────────────────────────────────────────────────────────────────┘
```

**Step 1 — Drain steering:** Any messages queued via `Agent.Steer()` or `SteeringMessageProvider` are pulled from the queue and appended to the timeline. This happens at the top of every turn, so steering messages are visible to the LLM on the next call.

> **Steering poll skip (Phase 5):** When `ContinueAsync()` drains queued messages, it tracks whether they came from the steering queue (`fromSteeringQueue`). If they did, `_skipInitialSteeringPollForNextRun` is set to `true`, so the next run skips the redundant initial steering poll. Follow-up messages do **not** set this flag — they always allow a steering poll before the LLM call. This prevents dropping concurrent steering messages during follow-up continuations.

**Step 2 — Transform context (Phase 5):** The `AgentContextTransformer` runs **per retry attempt**. This is where context window compaction happens — old messages can be summarized, trimmed, or removed entirely. Running per-attempt ensures that overflow compaction is visible to the transform function.

**Context transform flow (Phase 5):**
```
Attempt 1:
  → Transform context (sees full message timeline)
  → Convert to LLM format
  → Call LLM
  ✓ Success → use result

Attempt N (after ContextOverflow):
  → Compact messages (keep tail)
  → Transform context (sees compacted timeline)
  → Convert to LLM format
  → Call LLM
  ✓ Success → use result
```

Before Phase 5, the transform ran once and wasn't re-triggered on overflow recovery. Now it runs for each attempt, so custom transforms can observe context compaction if it occurs.

**Step 3 — Convert to LLM format:** `ProviderMessageTransformer` maps `AgentMessage` instances to provider-level `Message` objects. Each provider has its own message format, and this delegate handles the translation.

**Step 4 — Call LLM:** `StreamSimple()` on the `LlmClient` sends the converted context to the provider. This returns an `LlmStream` — an async enumerable of provider-level streaming events.

**Step 5 — Accumulate stream:** `StreamAccumulator` consumes the `LlmStream` and builds an `AssistantAgentMessage`. Along the way, it emits `MessageStartEvent`, `MessageUpdateEvent`, and `MessageEndEvent` to subscribers. See the [StreamAccumulator](#streamaccumulator) section for the full event mapping.

**Step 6 — Add to timeline:** The completed assistant message is appended to `AgentState.Messages`.

**Step 7 - Terminal conditions:** If the assistant's `FinishReason` is `Error` or `Aborted`, the loop takes an early-return branch: it emits `TurnEndEvent` and `AgentEndEvent` and stops immediately, without dispatching tools or auditing claims. `Refusal` and `Sensitive` are **not** on this branch. A refused or content-filtered turn is a model/safety outcome rather than an infrastructure failure, so it settles through the ordinary turn-completion path (step 9) and is recorded with its own stop reason; it still cannot continue the run, because tool dispatch is gated on `ToolUse`. (#3296 - this doc previously described `Refusal` and `Sensitive` as terminal, which the runner has never implemented.)

**Step 8 — Tool calls:** If the assistant message contains `ToolCalls`, the `ToolExecutor` runs them (see [Tool execution pipeline](#tool-execution-pipeline)). Results are appended to the timeline. Steering messages are drained again, and the loop repeats from step 1.

**Step 9 — Natural completion:** If no tool calls and no terminal condition, the turn ends naturally. The runner checks the follow-up queue. If follow-ups exist, they're drained and a new turn loop begins. Otherwise, `AgentEndEvent` fires and the run completes.

> **Key takeaway:** The loop is a simple state machine — call LLM, check result, execute tools if needed, repeat. Steering messages inject context between turns; follow-ups restart the loop after it settles.

## StreamAccumulator

`StreamAccumulator` is a static class that consumes provider-level streaming events and converts them into agent-level events, while building the final `AssistantAgentMessage`.

```csharp
public static async Task<AssistantAgentMessage> AccumulateAsync(
    LlmStream stream,
    Func<AgentEvent, Task> emit,
    CancellationToken cancellationToken,
    List<AgentMessage>? contextMessages = null)
```

The optional `contextMessages` parameter enables **streaming partial tracking** — when provided, the accumulator adds a partial `AssistantAgentMessage` to the list on `StartEvent`, updates it in-place on each delta, and replaces it with the final message on completion. This matches pi-mono behavior where `context.messages` contains the partial during streaming.

### Event mapping

| Provider event | Agent event emitted | Key data |
|----------------|---------------------|----------|
| `StartEvent` | `MessageStartEvent` | Initializes the message snapshot (NOT added to state.Messages — Phase 4 change) |
| `TextDeltaEvent` | `MessageUpdateEvent` | `ContentDelta` = text chunk, `IsThinking` = false |
| `ThinkingDeltaEvent` | `MessageUpdateEvent` | `ContentDelta` = thinking chunk, `IsThinking` = true |
| `ToolCallStartEvent` | `MessageUpdateEvent` | `ToolCallId`, `ToolName` from provider state |
| `ToolCallDeltaEvent` | `MessageUpdateEvent` | `ArgumentsDelta` = partial JSON arguments |
| `ToolCallEndEvent` | `MessageUpdateEvent` | Final tool call info |
| `DoneEvent` | `MessageEndEvent` | Streaming complete, `FinishReason` set, message added to state.Messages |
| `ErrorEvent` | `MessageEndEvent` | `FinishReason` = `Error`, error details captured |

Additional provider events (`TextStartEvent`, `TextEndEvent`, `ThinkingStartEvent`, `ThinkingEndEvent`) also emit `MessageUpdateEvent` with `ContentDelta` = null, marking structural boundaries in the stream.

The accumulator maintains a running snapshot of the `AssistantAgentMessage` as deltas arrive. Each `MessageUpdateEvent` carries the current snapshot plus the incremental delta, so subscribers can render either progressively or from the snapshot.

> **Phase 4 change:** `MessageStartEvent` no longer adds the assistant message to `state.Messages` during streaming. The message is only added when `MessageEndEvent` fires. This prevents duplicate messages when streaming is interrupted or replayed, and ensures event ordering consistency.

> **Phase 5 change:** `AccumulateAsync` now accepts an optional `contextMessages` list. When provided, the partial message is added on `StartEvent` and updated in-place during streaming, so context transforms and mid-stream queries see the partial. On `DoneEvent`/`ErrorEvent`, the partial is replaced with the final message. This was the fix for AGENT-003.

> **Key takeaway:** `StreamAccumulator` is a pure transform — provider stream in, agent events out. It produces exactly one `MessageStartEvent`, zero or more `MessageUpdateEvent`s, and exactly one `MessageEndEvent` per LLM call.

## Tool execution pipeline

`ToolExecutor` is a static class that runs tool calls from an assistant message. The pipeline has five stages regardless of execution mode.

### Pipeline stages

```
Tool Lookup (case-insensitive by Name)
    → PrepareArgumentsAsync (validate/transform arguments)
        → ToolExecutionPolicy (can block execution)
            → ExecuteAsync (run the tool)
            → ToolResultTransformer (can transform result)
                    → ToolResultAgentMessage
```

### ToolExecutor signature

```csharp
public static async Task<IReadOnlyList<ToolResultAgentMessage>> ExecuteAsync(
    AgentContext context,
    AssistantAgentMessage assistantMessage,
    AgentLoopConfig config,
    Func<AgentEvent, Task> emit,
    CancellationToken cancellationToken)
```

### Sequential execution

Tools execute one at a time in the order they appear in the assistant message. For each tool:

1. Emit `ToolExecutionStartEvent` (with raw arguments)
2. Look up tool by name (case-insensitive)
3. Call `PrepareArgumentsAsync` — validate and transform raw arguments
4. Call `ToolExecutionPolicy` — if it returns `Block = true`, skip execution and produce an error result
5. Call `ExecuteAsync` — run the tool
6. Call `ToolResultTransformer` — optionally transform the result
7. Emit `ToolExecutionEndEvent`
8. Build `ToolResultAgentMessage`

Events are emitted in deterministic order matching the assistant message.

### Parallel execution

Parallel mode executes tools concurrently, but with an important constraint: **preparation is always sequential**.

1. **Preparation phase (sequential):** For each tool in order, look up the tool, call `PrepareArgumentsAsync`, and call `ToolExecutionPolicy`. Emit `ToolExecutionStartEvent` for all tools.
2. **Execution phase (concurrent):** All prepared tools execute simultaneously via `Task.WhenAll`.
3. **Finalization phase (ordered):** `ToolExecutionEndEvent`s are emitted in the original assistant message order, regardless of which tool finished first.

Sequential preparation prevents race conditions in argument validation. Ordered finalization ensures deterministic event streams.

> **Key takeaway:** The tool pipeline is always: lookup → prepare → before-hook → execute → after-hook → result. Parallel mode only parallelizes the `ExecuteAsync` step.

## IAgentTool interface

Every tool the agent can invoke implements `IAgentTool`:

```csharp
public interface IAgentTool
{
    // Unique tool name. Used for case-insensitive lookup when the LLM calls a tool.
    string Name { get; }

    // Human-readable label for display in UIs and logs.
    string Label { get; }

    // JSON Schema definition sent to the LLM so it knows the tool's parameters.
    Tool Definition { get; }

    // Validate and transform raw LLM arguments before execution.
    // Called before ToolExecutionPolicy. Use this to normalize paths,
    // resolve defaults, or reject invalid input.
    Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default);

    // Execute the tool. Returns content (text/images) and optional metadata.
    // onUpdate callback enables progress reporting for long-running tools.
    Task<AgentToolResult> ExecuteAsync(
        string toolCallId,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default,
        AgentToolUpdateCallback? onUpdate = null);

    // Optional: return a text snippet injected into the system prompt.
    // Use for dynamic context (e.g., current working directory, environment info).
    string? GetPromptSnippet() => null;

    // Optional: return guideline strings appended to the system prompt.
    // Use for tool-specific instructions the LLM should follow.
    IReadOnlyList<string> GetPromptGuidelines() => [];
}
```

### Method details

| Method | Required? | Purpose |
|--------|-----------|---------|
| `Name` | Yes | Identity — the LLM uses this string to call the tool |
| `Label` | Yes | Display name for events and logging |
| `Definition` | Yes | JSON Schema that tells the LLM what parameters the tool accepts |
| `PrepareArgumentsAsync` | Yes | Pre-execution validation and argument normalization |
| `ExecuteAsync` | Yes | The actual tool implementation |
| `GetPromptSnippet` | No (default: null) | Dynamic system prompt injection |
| `GetPromptGuidelines` | No (default: []) | Static guidelines appended to the system prompt |

> **Key takeaway:** Implement `IAgentTool` to add any capability to the agent. The LLM sees `Definition` to know what's available, calls tools by `Name`, and the pipeline handles the rest.

## Before/After hooks

Hooks let you intercept tool execution without modifying tool implementations. They're set on `AgentOptions` and apply to all tools.

### ToolExecutionPolicy

```csharp
public delegate Task<ToolExecutionDecision?> ToolExecutionPolicy(
    ToolExecutionContext context,
    CancellationToken cancellationToken);

public record ToolExecutionContext(
    AssistantAgentMessage AssistantMessage,
    ToolCallContent ToolCallRequest,
    IReadOnlyDictionary<string, object?> ValidatedArgs,
    AgentContext AgentContext);

public record ToolExecutionDecision(bool Block, string? Reason = null);
```

Return `null` to allow execution. Return `new ToolExecutionDecision(Block: true, Reason: "...")` to block the tool — the agent receives an error result with your reason.

**Example — Block dangerous commands:**

```csharp
var options = new AgentOptions(
    // ... other fields ...
    ToolExecutionPolicy: async (context, ct) =>
    {
        if (context.ToolCallRequest.Name == "bash" &&
            context.ValidatedArgs.TryGetValue("command", out var cmd) &&
            cmd?.ToString()?.Contains("rm -rf") == true)
        {
            return new ToolExecutionDecision(Block: true, Reason: "Destructive command blocked.");
        }
        return null; // allow
    },
    // ...
);
```

### ToolResultTransformer

```csharp
public delegate Task<ToolResultTransformResult?> ToolResultTransformer(
    ToolResultTransformContext context,
    CancellationToken cancellationToken);

public record ToolResultTransformContext(
    AssistantAgentMessage AssistantMessage,
    ToolCallContent ToolCallRequest,
    IReadOnlyDictionary<string, object?> ValidatedArgs,
    AgentToolResult Result,
    bool IsError,
    AgentContext AgentContext);

public record ToolResultTransformResult(
    IReadOnlyList<AgentToolContent>? Content = null,
    object? Details = null,
    bool? IsError = null);
```

Return `null` to pass the result through unchanged. Return a `ToolResultTransformResult` to replace the content, details, or error status.

**Example — Truncate large results:**

```csharp
ToolResultTransformer: async (context, ct) =>
{
    var text = context.Result.Content.FirstOrDefault()?.Value ?? "";
    if (text.Length > 10_000)
    {
        return new ToolResultTransformResult(
            Content: [new AgentToolContent(AgentToolContentType.Text, text[..10_000] + "\n[truncated]")]);
    }
    return null; // pass through
}
```

> **Key takeaway:** `ToolExecutionPolicy` gates execution (allow/block); `ToolResultTransformer` transforms results. Both are optional and apply globally to all tools.

## Event system

The agent emits a structured stream of events during every run. Subscribe via `Agent.Subscribe()` to observe progress, render UI, log activity, or drive external integrations.

> **Phase 4 note:** Listener exceptions on failure/abort paths are now logged via `DiagnosticObserver` instead of being swallowed. This improves observability when listening to agent events.

### Event lifecycle

```
AgentStartEvent
│
├── TurnStartEvent
│   ├── MessageStartEvent (user prompt)
│   └── MessageEndEvent
│   ├── MessageStartEvent (assistant response)
│   │   ├── MessageUpdateEvent (content delta)
│   │   ├── MessageUpdateEvent (content delta)
│   │   ├── MessageUpdateEvent (tool call start)
│   │   └── MessageUpdateEvent (tool call arguments)
│   └── MessageEndEvent
│   ├── ToolExecutionStartEvent
│   │   ├── ToolExecutionUpdateEvent (progress, if any)
│   │   └── ToolExecutionEndEvent
│   ├── ToolExecutionStartEvent
│   │   └── ToolExecutionEndEvent
│   └── TurnEndEvent
│
├── TurnStartEvent (next turn with tool results)
│   └── ... (repeat)
│
└── AgentEndEvent
```

### Event reference

| Event | When emitted | Key properties |
|-------|-------------|----------------|
| `AgentStartEvent` | First event of every run | `Timestamp` |
| `AgentEndEvent` | Final event — agent becomes idle after listeners settle | `Messages`, `Timestamp` |
| `TurnStartEvent` | Before each LLM call | `Timestamp` |
| `TurnEndEvent` | After assistant message and tool results are finalized | `Message` (AssistantAgentMessage), `ToolResults`, `Timestamp` |
| `MessageStartEvent` | When a message begins processing | `Message`, `Timestamp` |
| `MessageUpdateEvent` | Streaming incremental update | `Message` (snapshot), `ContentDelta`, `IsThinking`, `ToolCallId`, `ToolName`, `ArgumentsDelta`, `FinishReason`, `InputTokens`, `OutputTokens`, `Timestamp` |
| `MessageEndEvent` | When a message finishes processing | `Message`, `Timestamp` |
| `ToolExecutionStartEvent` | Before argument validation, before `ExecuteAsync` | `ToolCallId`, `ToolName`, `Args` (raw, unvalidated), `Timestamp` |
| `ToolExecutionUpdateEvent` | Reserved for progress updates during execution | `ToolCallId`, `ToolName`, `Args`, `PartialResult`, `Timestamp` |
| `ToolExecutionEndEvent` | After execution and after-hooks complete | `ToolCallId`, `ToolName`, `Result`, `IsError`, `Timestamp` |

All events inherit from:

```csharp
public abstract record AgentEvent(AgentEventType Type, DateTimeOffset Timestamp);
```

> **Key takeaway:** Events form a strict hierarchy: Agent → Turn → Message/ToolExecution. Subscribe once and pattern-match on event type to handle everything.

## Steering and follow-up messages

Steering and follow-up messages let external code inject context into the agent's conversation without starting a new run.

### Steering messages

Steering messages are consumed **during** a run, at turn boundaries. They're added to the timeline before the next LLM call.

```csharp
// Inject from outside the run:
agent.Steer(new UserMessage("Focus on error handling, ignore styling."));
```

Or supply a delegate in `AgentOptions.SteeringMessageProvider` that's called automatically at each turn boundary.

**When they fire:** At step 1 of the turn loop — before context transformation and LLM call.

### Follow-up messages

Follow-up messages are consumed **after** a run settles (no more tool calls, no terminal condition). They restart the turn loop with new context.

```csharp
// Inject from outside the run:
agent.FollowUp(new UserMessage("Now write tests for the code you just produced."));
```

Or supply `AgentOptions.FollowUpMessageProvider` for automatic follow-ups.

**When they fire:** At step 9 of the turn loop — after the model finishes naturally with no tool calls.

### QueueMode

Both queues support two drain modes:

```csharp
public enum QueueMode
{
    OneAtATime,    // Drain one message per loop iteration (default: enum value 0)
    All,           // Drain all queued messages at once
}
```

`QueueMode.All` is commonly used for steering — all pending messages are added to the timeline in a single drain. `QueueMode.OneAtATime` drains one message per turn, which gives the LLM a chance to respond to each message individually. Both must be specified explicitly in `AgentOptions`.

**Example — Guided multi-step workflow:**

```csharp
var agent = new Agent(new AgentOptions(
    // ...
    SteeringMode: QueueMode.OneAtATime,
    FollowUpMode: QueueMode.All,
    // ...
));

// Queue a series of follow-up instructions before starting:
agent.FollowUp(new UserMessage("Step 1: Read the existing code."));
agent.FollowUp(new UserMessage("Step 2: Refactor for testability."));
agent.FollowUp(new UserMessage("Step 3: Add unit tests."));

await agent.PromptAsync("I need to improve the auth module.");
```

> **Key takeaway:** Steering injects context mid-run (between turns). Follow-ups restart the loop after completion. Use `QueueMode` to control whether messages drain all at once or one per turn.

## Abort and error handling

### AbortAsync

`AbortAsync()` signals cancellation to the running loop:

```csharp
await agent.AbortAsync();
```

The cancellation token propagates to the LLM stream and tool execution. The loop exits with `StopReason.Aborted`, emitting `TurnEndEvent` and `AgentEndEvent`. The agent status transitions: `Running` → `Aborting` → `Idle`.

### LLM errors

If the provider stream emits an `ErrorEvent`, the `StreamAccumulator` converts it to a `MessageEndEvent` with `FinishReason = Error`. The loop checks this at step 7 and exits — no tool execution, no follow-ups.

### Tool errors

Exceptions thrown during `ExecuteAsync` are caught and converted to an error `AgentToolResult` with `IsError = true`. The error message is included in the `ToolResultAgentMessage` sent back to the LLM, which can then decide how to proceed (retry, apologize, or try a different approach).

### Policy and transformer errors

Exceptions in `ToolExecutionPolicy` fail closed: execution is blocked and an error tool result explains the failure. Exceptions in `ToolResultTransformer` leave the completed tool result unchanged. These boundaries retain their existing failure behavior after renaming.

### Concurrency

Single-run concurrency is enforced by `_runLock` (`SemaphoreSlim(1, 1)`). If you call `PromptAsync` while a run is active, the second call throws `InvalidOperationException`. `AbortAsync` + `WaitForIdleAsync` is the pattern for preempting a running agent:

```csharp
await agent.AbortAsync();
await agent.WaitForIdleAsync();
await agent.PromptAsync("Start fresh with a new approach.");
```

> **Key takeaway:** LLM errors stop the loop, tool errors are reported to the LLM, policy failures block execution, and concurrent access is serialized.

## Code example: creating a simple agent with custom tools

```csharp
using System.Text.Json;
using BotNexus.Agent.Core;
using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;

// 1. Define a custom tool
public class CalculatorTool : IAgentTool
{
    public string Name => "calculator";
    public string Label => "Calculator";

    public Tool Definition => new Tool(
        Name: "calculator",
        Description: "Evaluate a mathematical expression.",
        Parameters: JsonSerializer.Deserialize<JsonElement>("""
        {
            "type": "object",
            "properties": {
                "expression": { "type": "string", "description": "Math expression to evaluate" }
            },
            "required": ["expression"]
        }
        """));

    public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        if (!arguments.ContainsKey("expression"))
            throw new ArgumentException("Missing 'expression' argument.");
        return Task.FromResult(arguments);
    }

    public async Task<AgentToolResult> ExecuteAsync(
        string toolCallId,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default,
        AgentToolUpdateCallback? onUpdate = null)
    {
        var expr = arguments["expression"]?.ToString() ?? "";
        // Simple evaluation (in production, use a proper math parser)
        var result = $"Result of '{expr}' = 42"; // placeholder

        return new AgentToolResult(
            Content: [new AgentToolContent(AgentToolContentType.Text, result)]);
    }

    public string? GetPromptSnippet() => null;
    public IReadOnlyList<string> GetPromptGuidelines() =>
        ["Use the calculator tool for any math operations. Always show your work."];
}

// 2. Configure and create the agent
var model = new LlmModel(
    Id: "gpt-4.1",
    Name: "GPT-4.1",
    Api: "openai-completions",
    Provider: "github-copilot",
    BaseUrl: "https://api.githubcopilot.com",
    Reasoning: false,
    Input: ["text"]);

var options = new AgentOptions(
    InitialState: new AgentInitialState(
        SystemContext: "You are a helpful math assistant. Use the calculator tool for computations.",
        Tools: [new CalculatorTool()]),
    Model: model,
    LlmClient: llmClient,
    ProviderMessageTransformer: contextConverter.ConvertAsync,
    AgentContextTransformer: (messages, ct) => Task.FromResult(messages),
    GetApiKey: (provider, ct) => Task.FromResult<string?>(apiKey),
    SteeringMessageProvider: null,
    FollowUpMessageProvider: null,
    ToolExecutionMode: ToolExecutionMode.Sequential,
    ToolExecutionPolicy: null,
    ToolResultTransformer: null,
    GenerationSettings: new SimpleStreamOptions(),
    SteeringMode: QueueMode.All,
    FollowUpMode: QueueMode.All);

var agent = new Agent(options);

// 3. Subscribe to events
agent.Subscribe(async (evt, ct) =>
{
    switch (evt)
    {
        case MessageUpdateEvent update when !update.IsThinking && update.ContentDelta != null:
            Console.Write(update.ContentDelta);
            break;
        case ToolExecutionStartEvent toolStart:
            Console.WriteLine($"\n[Calling tool: {toolStart.ToolName}]");
            break;
        case ToolExecutionEndEvent toolEnd:
            Console.WriteLine($"[Tool result: {toolEnd.Result.Content.FirstOrDefault()?.Value}]");
            break;
        case AgentEndEvent:
            Console.WriteLine("\n[Done]");
            break;
    }
});

// 4. Run the agent
var messages = await agent.PromptAsync("What is 15 * 28 + 73?");
```

> **Key takeaway:** Building an agent is: define tools → create `AgentOptions` → instantiate `Agent` → subscribe to events → call `PromptAsync`. The loop handles the rest.

## Delegate signatures reference

All delegate types are defined in `BotNexus.Agent.Core.Configuration.Delegates`:

```csharp
// Convert agent messages to provider-level messages.
public delegate Task<IReadOnlyList<Message>> ProviderMessageTransformer(
    IReadOnlyList<AgentMessage> messages,
    CancellationToken cancellationToken);

// Transform context before LLM call (compaction, summarization, filtering).
public delegate Task<IReadOnlyList<AgentMessage>> AgentContextTransformer(
    IReadOnlyList<AgentMessage> messages,
    CancellationToken cancellationToken);

// Resolve API key for a provider.
public delegate Task<string?> GetApiKeyDelegate(
    string provider,
    CancellationToken cancellationToken);

// Produce contextual messages (used for steering and follow-up).
public delegate Task<IReadOnlyList<AgentMessage>> AgentMessageProvider(
    CancellationToken cancellationToken);

// Intercept before tool execution (can block).
public delegate Task<ToolExecutionDecision?> ToolExecutionPolicy(
    ToolExecutionContext context,
    CancellationToken cancellationToken);

// Intercept after tool execution (can transform result).
public delegate Task<ToolResultTransformResult?> ToolResultTransformer(
    ToolResultTransformContext context,
    CancellationToken cancellationToken);
```

| Delegate | Input | Output | Nullable return? |
|----------|-------|--------|------------------|
| `ProviderMessageTransformer` | Agent messages | Provider messages | No |
| `AgentContextTransformer` | Agent messages | Transformed agent messages | No |
| `GetApiKeyDelegate` | Provider name | API key string | Yes (null = no key) |
| `AgentMessageProvider` | — | Message list | No |
| `ToolExecutionPolicy` | `ToolExecutionContext` | `ToolExecutionDecision` | Yes (null = allow) |
| `ToolResultTransformer` | `ToolResultTransformContext` | `ToolResultTransformResult` | Yes (null = pass through) |

> **Key takeaway:** Delegates are the extension points of `AgentOptions`. They let you customize message conversion, context management, key resolution, and tool interception without subclassing.

---

## See also

- **[Architecture overview](../architecture/overview.md)** — High-level system architecture
- **[Provider system](01-providers.md)** — LLM communication, streaming protocol, and `LlmStream` details
- **[Coding agent](03-coding-agent.md)** — How `CodingAgent` builds on top of the agent core with built-in tools and session management
- **[Building your own](04-building-your-own.md)** — Step-by-step tutorials for creating custom agents and tools
