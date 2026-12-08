# System Context Assembly and Refresh

For contributors tracing or extending context generation. This page explains how BotNexus resolves
instruction producers into versioned snapshots, orders them, and refreshes active context without
replacing chronological history. Read [Agent execution](agent-execution.md) for handle and session
ownership, and [LLM request lifecycle](llm-request-lifecycle.md) for provider transport.

**Main branch:** source-verified at `667623f` on `main`, including the December 6, 2026 context
migration. This describes that source, not a released version or an upgraded running platform.

## What is context, and what is a turn?

The model request has three separate inputs: **system context** (the text assembled here),
**chronological messages** (user input, assistant output and tool results), and **structured tool
schemas**. A refresh changes the current system text and effective schemas together. It does not
append another copy of the instructions to conversation history.

| Term | Boundary in this implementation |
| --- | --- |
| Handle | A live agent instance with its own file and section-snapshot caches. It can serve multiple interactions. |
| Interaction | An admitted user request, steering message or follow-up. It can require many provider requests and tool batches. |
| Provider turn | One model-generation cycle inside the agent loop. It can return final text or tool calls. |
| Tool batch | The calls produced by one assistant response, followed by their results and required persistence. Context refresh waits until the batch completes, not until each individual tool finishes. |
| Provider retry | Another transport/generation attempt inside the same provider turn. It does not admit a fresh interaction or re-read all context sources. |

The loop's `TurnStartEvent` therefore does not mean "a new user request." Use the explicit
`Interaction` and `ToolBatch` refresh boundaries when reasoning about freshness.

## Generation lifecycle

```text
Gateway startup: discover compiled sections and freeze instruction-variant registry
  |
Create handle: resolve descriptor, workspace and effective execution settings
  -> assemble authorized tools from all sources -> apply conversation narrowing
  -> create handle-local context session -> initial system-context composition
  |
Admit user request / steering / follow-up
  |
Before next model generation:
  -> compaction opportunity (after preceding tool-result persistence)
  -> reapply narrowing to original eligible tool set
  -> refresh sources and compose coherent system context + effective schemas
  -> add admitted messages -> build provider request
  |
  +-> provider retries: reuse this boundary's system context and schemas
  |
  +-> assistant tool calls -> execute batch -> persist results
  |     -> next generation boundary above (ToolBatch unless new input admitted)
  |
  +-> final response -> completion policy / follow-up or end interaction
```

`InProcessIsolationStrategy` owns tool assembly and the versioned session.
`AgentLoopRunner.RunLoopAsync` invokes `PromptContextProvider` before generation, after the
compaction opportunity. The provider returns `AgentSystemContext`, pairing system text and tools;
the core replaces those two inputs without discarding history or resetting tool-result consumption
leases. A completion-policy continuation also returns through this boundary; it is not necessarily
a new interaction.

### When sources are checked

| Event | Sources checked | Reuse / publication |
| --- | --- | --- |
| Process startup / new deployment | Compiled section and instruction-variant declarations | Registries freeze once. Editing source code requires a new build and process; reflection does not run per turn. |
| Handle construction | Selected workspace/world files, conversation/scope, memory, contributors and hooks, after effective tools resolve | Creates isolated caches and an initial composition. The first generation also passes through the interaction boundary. |
| First generation of a request; admitted steering or follow-up | Re-read selected files, including variant selection; re-fetch conversation state and scope, selected memory and hook contributions | Force file reads even if last-write time and length did not change. Identical section revisions still reuse rendered snapshots. |
| Next generation after a completed tool batch, or internal continuation without new input | Re-fetch conversation/scope, memory and hooks; check selected files and narrowing overlay | Reuse file text if its last-write time and length match. Re-render only sections with changed dependencies, or no revision contract. |
| An individual tool finishes while its batch is still running | No independent system-context publication | Wait for the complete batch and required result persistence. Parallel calls do not each trigger a refresh. |
| Provider retry in the same generation | No new source-refresh pass | Reuse the coherent boundary context. Retry-specific message/result projection is separate from system-context composition. |
| File edited while model streams or tools execute | No immediate publication and no filesystem watcher | Observed at the next safe boundary. An edit preserving both timestamp and byte length can remain invisible between tool batches until the next interaction forces a read. |
| Explicit `ContextSnapshotCache.Invalidate(id)` | Evicts that rendered snapshot only | Does not read files or rebuild on the notifying path; next composition resolves it. It is not a file-cache invalidation API. |
| Compaction / cold resume | Restore retained summary and typed exchanges; active composition then uses the normal boundary | Refresh does not erase the summary or turn tool results into new instructions. A new handle gets new caches. |

**Static does not mean sent only once.** Each provider request uses the current system context.
Application caching avoids source reads or rendering; it is not an instruction-delivery schedule.
Neither the marker nor deterministic text proves a provider cache hit.

### Static, source-dependent and volatile content

"Stable" below means placed before the application cache marker. Such content can still change
when its actual inputs change. Dynamic placement does not require the bytes to change every turn.

| Content / producer | Placement and expected volatility | What can change its emitted content? |
| --- | --- | --- |
| Platform operating contract and safety (`core`, `safety`) | Stable; compiled | New deployed producer code. Tool/mode dependencies can invalidate the snapshot even when rendering stays identical. |
| Operator `WORLD.md`, including the selected model variant | Stable; source-dependent | File creation, deletion, variant availability or content edit observed under the file-read rules above. |
| `AGENTS.md`, `SOUL.md`, `IDENTITY.md`, `TOOLS.md`, `USER.md`, other ordinary selected files | Stable agent context; source-dependent | Selected file/variant changes. `USER.md` is withheld in shared scope. `TOOLS.md` is guidance, not a tool allowlist. |
| `BOOTSTRAP.md` / selected variant | Stable agent context; one-shot lifecycle | Initial handle composition retains it; a later composition consumes it when write policy allows deletion. It remains in the originating tool chain and disappears at the next interaction if consumed. A read-only bootstrap cannot be consumed. |
| Descriptor `SystemContext` (`extra-instructions`) | Stable; captured handle input | A different descriptor supplied to a new handle/build. Re-reading workspace files is not descriptor hot reload. |
| Time-zone / voice preferences (`time-zone`, `voice`) | Stable; caller inputs | Different `SystemContextParams`. The production workspace path does not populate every optional preference parameter. Time-zone text is not a live clock. |
| Tool/model/transport guidance | Stable; depends on capabilities | Changed effective tool names, mode, channel/capabilities or model/provider inputs. Narrowing is reapplied at boundaries; tools outside the handle's original eligible set are not discovered by refresh. |
| Runtime (`runtime`), authorized senders, model aliases | Dynamic; often unchanged during a handle | Changed supplied runtime/owner/alias inputs. Model/provider/thinking settings are resolved at handle creation, not re-resolved by every context refresh. |
| Consolidated `MEMORY.md` and selected daily notes (`memory-context`) | Dynamic; owner-private evidence | File changes or new provider-selected memory at boundaries, subject to memory configuration and scope. No revision contract is assumed for memory providers. |
| Skill catalog / preloaded skill text and other before-build hook text | Dynamic Skills blocks | Hooks run at each boundary; their output can change. Refresh reruns hooks, not a guarantee that every extension's own internal cache is invalidated. |
| Conversation identity/title/purpose (`conversation-context`) | Dynamic; live store state | Persisted conversation changes, resolved again at boundaries. |
| Conversation instructions (`conversation-instructions`) | Dynamic; live store state | Persisted instruction edits, including edits made by tools in the preceding batch. |
| Conversation todo / recurring-run working state (`conversation-todo`) | Dynamic; live store state | Persisted todo edits and supplied run boundary. The recurring-run timestamp comes from the session's creation time. |
| Explicit Conversation files / `HEARTBEAT.md` if selected (`dynamic-project-context`) | Dynamic; source-dependent | File selection and content changes. `HEARTBEAT.md` is not in the default selected-file list. |
| Heartbeat instructions (`heartbeat`) | Dynamic placement; descriptor-derived | Captured heartbeat configuration. It is not a timer that rebuilds context between provider calls. |
| Extension contributors | Defined placement, otherwise dynamic Conversation in the gateway | `ShouldInclude` and `GetContribution` run on composition; only standalone contributors render. Revision-less contributions resolve fresh. |
| User/assistant messages, tool results and compacted summary | Separate from section-snapshot composition | Message admission, tool execution, persistence, compaction and resume. Tool-result budgeting/projection is a separate loop concern. |

The `ContextRefresh` flags are **producer metadata**, not an independent scheduler. Today the
gateway calls composition at the boundaries above, and `ContextPipeline` checks every eligible
producer. Snapshot reuse is governed by cache identity, definition, source revision and wrapper,
not by skipping a section merely because its flags omit a boundary.

### Revisions, privacy and limitations

There are two caches: `ContextFileCache` reuses file **text**, while `ContextSnapshotCache` reuses
rendered **sections**. Built-in source revisions frame mode, channel, effective tool names,
runtime capabilities and each producer's declared dependencies. A custom producer must include
all rendering inputs; returning `null` opts out of revision-based rendering reuse. A checksum
describes emitted text, while a source revision describes inputs; neither appears in instructions.

Workspace and scope are part of snapshot cache identity. Conversation state is reloaded before
file selection, and a newly shared conversation withholds `USER.md`, `MEMORY.md` and daily notes.
Context-file hooks run before the final private-file filter. This controls newly assembled system
text, not retroactive removal of private material from already-sent messages or retained history.

Refresh fails rather than publishing a new stale-context success when a source cannot be read,
changes repeatedly during a read, declares an invalid budget, or exceeds its section byte ceiling.
The file reader checks each file before and after reading, retrying once; this is **not** a
transactional snapshot of all files and stores together. No new global token ceiling is introduced.

The active-refresh contract applies to `IVersionedContextBuilder`. A legacy `IContextBuilder`
retains creation-time behavior. Likewise, descriptor/configuration reload, rebuilding the original
tool inventory and provider-specific caching are outside the file/section refresh mechanism.

## December 2026 change review

The documentation and secondary source audit cover the following changes already on `main`.
The audit was performed against `667623f`, not against an installed platform.

| Commit | Context-related change |
| --- | --- |
| `6870167` | Versioned producer definitions, stable/dynamic composition, per-handle snapshots and active refresh after effective-tool resolution. |
| `da630c9` | Instruction-file identity exposed as an extension method. |
| `c4608fa` | Empty snapshots omitted; fresh line-oriented formatting preserved. |
| `8ccec04` | Self-contained section classes and startup discovery, with context terminology changes. |
| `c76d09c` | Current-time guidance references the existing `get_datetime` tool. |
| `bd6a3e4` | Owned context fields renamed, with legacy aliases at transport boundaries. |
| `c4f8ce9` | Instruction content preserved and regression fixtures migrated. |
| `5286cb2`, `f23cfbf`, `667623f` | Adjacent compaction/durable-result and cold-resume evidence fixes, inspected where they interact with context refresh and retained summaries. |
| `92e4c7a` | Merge bringing the context work together with the other main-branch changes; not a separate feature. |

### Findings at the audited revision

The independent read-only review found three actionable correctness gaps. They are tracked
separately rather than silently changing runtime behavior in this documentation update. Each
finding is source-confirmed, **not an executed reproduction**. Follow the issues for fix status;
this table records the audited revision, not the state of later releases.

| Finding | Impact and boundary | Required regression coverage |
| --- | --- | --- |
| [Legacy compaction flush key no longer binds](https://github.com/sytone/botnexus/issues/5213) | `MemoryFlushOptions.PromptText` became `ContextText`, but production `ConfigurationBinder` does not apply the JSON alias resolver. Existing custom `gateway:compaction:memoryFlush:promptText` settings fall back to default instructions; the stored value is not deleted. Default-only installations are unaffected. | Bind an existing key through the canonical configuration provider and assert the exact text reaches `PreCompactionMemoryFlusher`; pin precedence when both spellings exist. |
| [Session command tool lookup stays at creation-time state](https://github.com/sytone/botnexus/issues/5211) | Refresh updates provider schemas, while the handle's `_toolsByName` remains frozen. A restored `skills` tool can remain unavailable to `/skills`. Commands can also retain removed tools, but whether user commands should obey model-facing narrowing needs an explicit contract; this is not an authorization-bypass claim. | Change restrictions in both directions, then compare provider tools, diagnostics and `ResolveTool`, including the command path. |
| [Null and empty tool lists share an incomplete source revision](https://github.com/sytone/botnexus/issues/5212) | `ToolNames = null` enables the legacy cron guidance fallback while `[]` does not. Reusing the same snapshot cache across those inputs can retain the wrong branch. Normal gateway sessions supply nonnull lists; exposure is the composable API. | Compare cached and uncached compositions for both null-to-empty and empty-to-null transitions. |

The source audit covered dependency revisions, privacy/cache partitioning, refresh admission,
tool narrowing, field aliases/null precedence, diagnostics, provider context mapping and retained
compaction summaries. It did not establish runtime performance, provider cache savings or deployed
behavior, and did not execute tests or start a gateway. Existing tests provide useful coverage but
do not pin the three scenarios above. Successful builds alone do not rule out these defects.

## Overview

BotNexus uses `SystemContextBuilder` and `ContextPipeline` to assemble system context from versioned sections and contributors. A prompt is user-entered input; after admission it becomes part of conversation context. This enables:

- Modular context construction
- Dynamic context injection
- Environment-specific customization
- Extension-based context contributions
- Caching-aware boundaries

## Naming and compatibility boundaries

Owned assembly types and members use `SystemContext`, including agent descriptors,
customizations, live diagnostics, memory context requests and skill context builders.
User-entered prompts and third-party protocol names retain their established meaning.

API and extension-manifest readers accept the former `systemPrompt` and
`systemPromptOverride` fields. Canonical `systemContext` and `systemContextOverride`
values win regardless of field order, including an explicitly supplied `null`.
`ContextFieldAliases` supplies this behavior through serialization metadata; domain
records do not carry duplicate alias members or mutable parsing state.

APIs emit canonical fields and transitional legacy aliases. The
`/context/system-context` route is canonical; `/context/system-prompt` remains an alias.
Diagnostic aliases represent the same bytes and tokens, not additional context, and
must not be added together. Agent tools accept canonical context fields and legacy
aliases with the same precedence. Plugin manifests emit canonical names.

Configuration consumers remain behind `IAgentConfigurationSource` and
`IAgentConfigurationWriter`; this migration does not select a backend, read a generated
JSON projection, or finish the SQLite-default cutover. JSON remains a transport for
API payloads and extension manifests, and a serialization format for existing SQLite
proposal rows. The proposal reader accepts legacy context fields in those rows.
Existing inline-context persistence restrictions are unchanged. CLI template exports
retain their legacy field spelling so existing template readers remain compatible.

## Architecture

```text
IContextSection[] → Definition + source revision → Snapshot cache → ContextPipeline
     ↑
IContextContributor[]

core → world → agent → capability | runtime → memory → skills → conversation
                                cache boundary

History, structured tool schemas and execution authorization remain separate.
```

**Key Components:**

- `IContextSection`: A meaningful producer with definition, eligibility, revision and rendering
- `ContextSectionDefinition`: ID/name, owner, kind, scope, visibility, placement, order, refresh and budget
- `ContextSectionSnapshot`: Immutable resolved lines, dependency revision, checksum and UTF-8 size
- `ContextSnapshotCache`: Handle-local reuse and explicit section invalidation
- `ContextSection`: Shared metadata, eligibility and revision behavior for built-in producers
- `ContextSectionRegistry`: Startup-only discovery of compiled concrete section classes
- `IContextContributor`: Extension-based context contributions
- `ContextResolutionContext`: Runtime environment and parameters
- `ContextPipeline`: Eligibility/privacy checks, snapshot resolution and deterministic assembly
- `SystemContextBuilder`: Gateway-specific builder (uses `ContextPipeline`)

## IContextSection Interface

```csharp
public interface IContextSection
{
    int Order { get; }
    ContextSectionDefinition? Definition => null;
    string? GetSourceRevision(ContextResolutionContext context) => null;

    /// Stable identifier for override resolution and diagnostics.
    /// Null indicates an anonymous section that cannot be overridden.
    string? SectionId => null;
    
    bool ShouldInclude(ContextResolutionContext context);
    
    IReadOnlyList<string> Build(ContextResolutionContext context);
}
```

**Responsibilities:**

- Declare placement, then relative ordering within that placement
- Provide a stable `SectionId` for override resolution (optional, default interface member)
- Conditional inclusion based on context
- Generate context lines
- Include every rendering dependency in the source revision. Returning `null` requests fresh
  resolution on every composition; it must not be replaced with a guessed constant.

Built-in producers each have a class file in
[Sections](../../src/gateway/BotNexus.Gateway.Context/Sections).
They inherit `ContextSection`, declare their metadata locally, and override only their own content,
dependencies and eligibility. Gateway startup freezes `ContextSectionRegistry.Shared` using the same
compiled-assembly discovery convention as the instruction-variant registry. Adding a concrete
parameterless section class requires no registration or central ordering-table edits. Discovery
rejects duplicate identities and invalid constructors; it does not silently drop broken producers.
Subsequent interactions reuse the frozen instances, not reflection scans. Legacy extension sections remain
supported; without a definition/revision they cannot claim stable snapshot reuse.

`ContextPipeline.Compose` returns a manifest with `StablePrefix`, `DynamicContext` and `Text`.
`SystemContextBuilder.Compose` exposes the gateway manifest for diagnostics. Checksums and revisions
are never inserted into model-visible instructions. A producer can invalidate a changed section with
`ContextSnapshotCache.Invalidate(id)`; this does not rebuild on the notifying path. Composition and
invalidation are owned by the serialized handle boundary. Built-in workspace sources are polled at
safe boundaries; they do not currently subscribe to change notifications.

An optional `MaxBytes` is a UTF-8 ceiling for serialized content, including the wrapper and excluding
empty lines omitted by serialization. Checksums describe that same emitted content. Duplicate IDs, invalid budgets and
oversized required content fail explicitly; the composer does not silently truncate instructions.
Producers resolving to no content, including only empty lines, are omitted from the manifest.
Legacy line-oriented callers still receive fresh formatting when empty-line positions change.
No new global token ceiling or tokenizer is introduced.

**Example Section:**

```csharp
public sealed class IdentitySection() : ContextSection(
    "example-identity", "Example identity", 100, ContextPlacement.Agent,
    owner: "agent-owner", scope: ContextScope.Agent)
{
    protected override bool IsEligible(ContextResolutionContext context)
        => !context.IsMinimal;
    
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        return
        [
            "# Identity",
            "",
            "You are a helpful AI coding assistant running inside BotNexus.",
            $"Your current workspace is: {context.WorkspaceDir}",
            ""
        ];
    }
}
```

## IContextContributor Interface

```csharp
public interface IContextContributor
{
    ContextSectionKind? Target { get; }  // null = standalone block
    int Priority { get; }

    bool ShouldInclude(ContextResolutionContext context);

    ContextContribution GetContribution(ContextResolutionContext context);
}

public record ContextContribution
{
    public ContextSectionDefinition? Definition { get; init; }
    public IReadOnlyList<string> Lines { get; init; }
    public string? SectionHeading { get; init; }
    public int? Order { get; init; }  // Override priority
}
```

**Use Cases:**

- Extensions contributing tool documentation
- Skills adding context-specific instructions
- Memory systems injecting agent history
- MCP servers adding capability descriptions

The repository intentionally has no built-in `IContextContributor` implementation. The interface is
the dynamic-extension seam; an extension registers its own implementation in DI. Only standalone
contributors (`Target == null`) render today. See the source-backed extension example in
[Extension Prompt Contributions](#extension-prompt-contributions).

## ContextResolutionContext

Runtime parameters passed to all sections and contributors:

```csharp
public record ContextResolutionContext
{
    public string WorkspaceDir { get; init; }
    public string CacheIdentity { get; init; }
    public bool IsShared { get; init; }
    public IReadOnlyList<ContextFile> ContextFiles { get; init; }
    public IReadOnlySet<string> AvailableTools { get; init; }
    public bool IsMinimal { get; init; }
    public string? Channel { get; init; }
    public IDictionary<string, object?> Extensions { get; init; }
}

public record ContextFile(string Path, string Content);
```

**Extension Dictionary:**

Generic container for passing additional data:

```csharp
context.Extensions = new Dictionary<string, object?>
{
    ["gatewayData"] = gatewayPromptData,
    ["skills"] = skillsList,
    ["memoryContext"] = memoryEntries,
    ["mcpServers"] = mcpServerList
};
```

## ContextPipeline

Composes eligible `IContextSection`s and standalone `IContextContributor`s. Definitions own placement
and within-placement ordering; ties retain registration order. Owner-private producers are excluded
before resolution in shared scope. Gateway legacy contributions without definitions use dynamic
conversation placement; standalone pipeline consumers retain the legacy capability placement.

```csharp
public sealed class ContextPipeline
{
    public ContextPipeline Add(IContextSection section);
    public ContextPipeline AddContributors(IEnumerable<IContextContributor> contributors);
    public string Build(ContextResolutionContext context);
    public IReadOnlyList<string> BuildLines(ContextResolutionContext context);
    public ContextComposition Compose(ContextResolutionContext context);
}
```

See [ContextPipeline.cs](../../src/gateway/BotNexus.Gateway.Context/ContextPipeline.cs)

**Ordering Strategy:**

1. Sort by declared placement
2. Sort by within-placement `Order` (or legacy contribution priority)
3. Tie-break by insertion order
4. Serialize stable and dynamic snapshots with one application cache marker

## SystemContextBuilder (Gateway)

Gateway context assembler. `None` retains the one-line identity response without a marker.
Other modes use explicit producer definitions. The small core and safety contract precede world
guidelines and agent descriptors; selected capability guidance completes the stable prefix.
Runtime facts, consolidated and daily memory, hook/skill context, conversation instructions and
todo state follow the marker. Descriptor `ExtraSystemContext` is agent-wide and stays with persona.
Placement is not instruction authority and cannot authorize a tool operation.

See [SystemContextBuilder.cs](../../src/gateway/BotNexus.Gateway.Context/SystemContextBuilder.cs)

**SystemContextParams:**

```csharp
public record SystemContextParams
{
    public required string WorkspaceDir { get; init; }
    public string? ExtraSystemContext { get; init; }
    public IReadOnlyList<string>? ToolNames { get; init; }
    public string? UserTimezone { get; init; }
    public IReadOnlyList<ContextFile>? ContextFiles { get; init; }
    public IReadOnlyList<IContextContributor>? ContextContributors { get; init; }
    public string? HeartbeatPrompt { get; init; }
    public string? DocsPath { get; init; }
    public IReadOnlyList<string>? WorkspaceNotes { get; init; }
    public string? TtsHint { get; init; }
    public SystemContextMode SystemContextMode { get; init; } = SystemContextMode.Full;
    public ContextRuntimeInfo? Runtime { get; init; }
    public IReadOnlyList<string>? ModelAliasLines { get; init; }
    public string? OwnerIdentity { get; init; }
    public bool ReasoningTagHint { get; init; }
    public string? ReasoningLevel { get; init; }
}
```

## Gateway-Specific Sections

The examples below illustrate possible section content, not current literal renderer output or
authoritative sort keys. Refer to the section definitions for current placement and eligibility.

### Built-in producer inventory

The discovered classes in [Sections](../../src/gateway/BotNexus.Gateway.Context/Sections) own the
authoritative definitions. Placement sorts before numeric `Order`; a low Conversation order can
never move ahead of Core. This inventory includes conditional producers, not a promise that every
request contains every section.

| Placement | Section IDs (within-placement order) | Content |
| --- | --- | --- |
| Core | `core` (0), `safety` (40) | Platform identity, operating contract and safety. |
| World | `world-context` (180) | Selected operator/world files. |
| Agent | `time-zone` (120), `voice` (160), `agent-context` (180), `extra-instructions` (220) | Supplied preferences, selected agent files and descriptor context. |
| Capability | `tooling` (10), `tool-enforcement` (30), `shell-efficiency` (35), `cli` (42), `skills-guidance` (55), `subagent-scoping` (57), `memory-guidance` (60), `self-update` (70), `workspace` (90), `docs` (100), `model-guidance` (135), `model-awareness` (136), `reply-tags` (140), `conversations` (145), `messaging` (150), `canvas` (155), `reasoning` (170), `silent-replies` (190) | Effective tool/model protocols and workspace guidance. `reply-tags` is currently ineligible. |
| Runtime | `model-aliases` (80), `user-identity` (110), `runtime` (240) | Supplied effective execution facts; owner identity is private. |
| Memory | `memory-context` (0) | Selected consolidated/daily memory; owner-private. |
| Skills | Host hook contributions (`hook-prepend-*`, `hook-append-*`) | Hook-produced skill/extension text; no compiled built-in section in this placement. |
| Conversation | `conversation-context` (125), `conversation-instructions` (127), `conversation-todo` (128), `dynamic-project-context` (210), `heartbeat` (230) | Live working state and selected dynamic files. |

### Illustrative section content

The historical sketches below are not literal output, current section IDs or sort orders.
Use the inventory and lifecycle tables above when tracing the production request.

### Identity Section (illustrative)

```markdown
# Identity

You are a helpful AI coding assistant running inside BotNexus.
Your current workspace is: /home/user/projects/my-project

## Runtime Environment

- Operating System: Linux
- Architecture: x64
- Shell: bash
- Channel: signalr
- Model: claude-sonnet-4
```

### Workspace Section (illustrative)

```markdown
# Workspace

Your workspace directory is `/home/user/projects/my-project`.

## Directory Structure

```
/home/user/projects/my-project/
├── src/
│   ├── main.ts
│   └── utils.ts
├── tests/
│   └── main.test.ts
├── package.json
└── README.md
```text
```

### Tools Section (illustrative)

```markdown
# Available Tools

You have access to the following tools:

## File Operations

- `read`: Read files or list directory contents with line numbers
- `write`: Write a complete file from scratch or overwrite existing
- `edit`: Make surgical edits using string replacement

## Execution

- `exec`: Execute shell commands in the workspace

## Search

- `grep`: Search for patterns across files using regex
- `glob`: Find files matching glob patterns

## Gateway

- `sessions`: Manage session history and metadata
- `agent_converse`: Talk to other registered agents

Use tools when needed. Always validate paths and commands.
```

### Context Files Section (illustrative)

Injects project-specific documentation:

```markdown
# Project Context

## architecture.md

[Full content of architecture.md]

## README.md

[Full content of README.md]
```

**Context File Discovery:**

Prompt-file selection normally loads the canonical workspace instruction files in this order: `AGENTS.md`, `SOUL.md`, `TOOLS.md`, `BOOTSTRAP.md`, `IDENTITY.md`, `USER.md`, and `MEMORY.md`.

When `memory.promptInjection` is `none`, `WorkspaceContextBuilder` filters memory prompt files from the selected set, including an explicitly selected `MEMORY.md` or model-specific memory variant. Daily-memory injection follows the same memory setting. Conversation scope independently withholds owner-private files (`USER.md`, `MEMORY.md`, and daily memory notes) from shared conversations.

See [WorkspaceContextBuilder.cs](../../src/gateway/BotNexus.Gateway/Agents/WorkspaceContextBuilder.cs)

### Guidelines Section (illustrative)

```markdown
# Guidelines

## File Operations

- Use `read` before making changes to understand current state
- Use `edit` for surgical changes to existing files
- Use `write` only when creating new files or complete rewrites
- Always validate file paths before operations

## Command Execution

- Prefer safe, idempotent commands
- Avoid destructive operations without confirmation
- Use appropriate shell for the platform (bash on Linux, PowerShell on Windows)

## Code Quality

- Follow existing code style and conventions
- Write clear, self-documenting code
- Add comments only when necessary for clarification
- Test your changes before declaring done
```

### Examples Section (illustrative)

```markdown
# Examples

## Reading a file

Use the `read` tool to view file contents:

<example>
User: "Show me the main.ts file"
Assistant: I'll read that file for you.

<tool_call>
{
  "name": "read",
  "arguments": { "path": "src/main.ts" }
}
</tool_call>
</example>

## Making an edit

Use the `edit` tool for targeted changes:

<example>
User: "Change the port from 3000 to 8080"
Assistant: I'll update the port configuration.

<tool_call>
{
  "name": "edit",
  "arguments": {
    "path": "src/main.ts",
    "old_str": "const PORT = 3000;",
    "new_str": "const PORT = 8080;"
  }
}
</tool_call>
</example>
```

## Context Modes

**SystemContextMode Enum:**

```csharp
public enum SystemContextMode
{
    Full,      // All eligible sections
    Minimal,   // Producer-specific reduced guidance
    None       // Bare identity only, no cache marker
}
```

**Usage:**

- `Full`: Default for interactive agents (coding assistants, etc.)
- `Minimal`: Available to callers needing producer-specific reduced guidance
- `None`: For highly constrained agents (e.g., function-calling only)

Eligibility belongs to each producer; Minimal is not a global instruction-size ceiling.
The production `WorkspaceContextBuilder` currently supplies `Full`.

## Cache Boundaries

The composer preserves a deterministic eligible prefix. Provider cache support is separate from
application snapshot reuse; the marker alone does not guarantee a cache hit or alter a provider API.

**Cache Boundary Marker:**

```csharp
ContextComposition.CacheBoundary // "<!-- BOTNEXUS_CACHE_BOUNDARY -->"
```

**Placement Strategy:**

```text
[Stable content - rarely changes]
<!-- BOTNEXUS_CACHE_BOUNDARY -->
[Dynamic content - changes frequently]
```

**Example:**

```markdown
# Core and safety
...
# World and agent files (including SOUL.md)
...
# Selected capability guidance
...

<!-- BOTNEXUS_CACHE_BOUNDARY -->

# Runtime and selected memory
...

# Skills and conversation working state
...
```

**Caching boundaries:**

- Application snapshots avoid rerendering unchanged producers.
- Stable serialization can support provider prefix caching, including the provider's separate tool schemas.
- Provider caching generally reduces processing cost/latency, not submitted message bytes.
- No live cache-hit or cost improvement is established by string/checksum tests.

## Active-handle refresh

See [Generation lifecycle](#generation-lifecycle) for cadence, the volatility matrix and limitations.
`WorkspaceContextBuilder` implements `IVersionedContextBuilder`. The isolation strategy creates a
handle-local `IContextPromptSession` **after** workspace, registry, memory, provider and contributor
tools have been assembled and the conversation narrowing overlay applied. This same effective
tool list supplies capability awareness. Each later refresh reapplies narrowing to the original
eligible set; it cannot add a capability outside that set.

| Boundary | Work |
| --- | --- |
| Handle construction | Initial composition; per-handle caches, no cross-session private-content reuse |
| Admitted request/steering/follow-up | Re-read selected files; resolve live conversation instructions/todo/scope |
| Completed tool batch/internal continuation | Check filesystem revisions; resolve live conversation, selected memory and hooks |
| Provider retry | Reuse the coherent boundary snapshot; do not reread every source per attempt |
| Compaction/resume | Preserve the retained summary and typed exchanges; refreshed prompt does not replace history |

Between tool batches, file reuse checks last-write time and length. New interactions force reads
even when an editor preserves both metadata values. A source that changes repeatedly while read
fails explicitly. Memory providers and legacy hooks without revision contracts are resolved at
boundaries rather than assumed static.

Context files can declare World, Agent, Memory or Conversation placement independently of their
filenames. Other zones require dedicated section producers and fail explicitly in gateway file
assembly instead of silently becoming agent or conversation context.

`AgentOptions.PromptContextProvider` publishes prompt and effective schemas atomically, after the
preceding tool batch and before generation. Failures propagate instead of using stale instructions.
The core does not replace chronological messages or reset tool-result consumption leases on a
prompt refresh. Consumed bootstrap instructions remain available for their originating tool chain,
then disappear at the next admitted interaction. Private files are withheld before rendering when
the live participant set becomes shared, even if the initial handle was private.

Before-prompt prepend/append hook text is mapped to owned dynamic skill-context blocks, retaining
its mutual order without prepending ahead of platform policy. Context-file hooks still run before
privacy filtering. Legacy `IContextBuilder` implementations keep their creation-time behavior; hosts
must implement the versioned contract to participate in active refresh.

## Prompt Section Overrides

`FileContextOverrideResolver` exists as a standalone resolver, but the production composer does not
call it. The filename rules below describe that resolver, **not** an active deployment hot-reload
feature. This migration does not wire a new filesystem policy override.

### IContextOverrideResolver

```csharp
public interface IContextOverrideResolver
{
    IReadOnlyList<string>? TryResolveOverride(string sectionId, string? modelFamily = null);
}
```

The `FileContextOverrideResolver` reads overrides from markdown files:

```text
~/.botnexus/prompts/
  system/
    {sectionId}.md              — section-level override (any model)
    model/
      {family}.md               — model-family-specific guidance
```

**Override resolution:**

1. If `sectionId` is in the non-overridable list (`safety`, `runtime-data`, `runtime-info`, `identity`), return null
2. For `model-guidance` with a known family, check `system/model/{family}.md` first
3. Fall back to `system/{sectionId}.md`

When explicitly invoked, the standalone resolver reads fresh on each call. Editing these files
does not change the active production prompt.

### Non-Overridable Sections

The following section IDs cannot be overridden (safety-critical or runtime data):

- `safety`
- `runtime-data`
- `runtime-info`
- `identity`

### Built-in Section IDs

| Section ID | Order | Description |
|-----------|-------|-------------|
| `tool-enforcement` | 30 | Tool calling rules and constraints |
| `shell-efficiency` | 35 | Shell scripting best practices |
| `skills-guidance` | 55 | Skills loading and creation guidance (conditional: only when skills tools available) |
| `subagent-scoping` | 57 | Sub-agent dispatch scoping: stage budgets, staged sequencing, snapshot/commit discipline (conditional: only when `spawn_subagent` is available) |
| `model-guidance` | 135 | Per-model-family behavioral defaults, resolved through the [prompt-variant ladder](#attribute-declared-instruction-variants) |

### Attribute-Declared Instruction Variants

Per-model instruction sets are **declared**, not switched on (#2433). A section annotates static
members with `[ContextVariant]`, and `ContextVariantRegistry` discovers them by reflection **once**,
freezing the result into an immutable lookup. Nothing on the prompt-build path reflects - prompt
assembly runs on every turn of every agent, so a type scan there would be a permanent per-turn cost.

```csharp
[ContextVariant(ModelGuidanceSection.Id)]                                  // default / agnostic
[ContextVariant(ModelGuidanceSection.Id, Family = "gpt")]                   // family
[ContextVariant(ModelGuidanceSection.Id, Family = "gpt", Version = "5")]    // exact 5.0 (unchanged)
[ContextVariant(ModelGuidanceSection.Id, Family = "gpt", Version = "6", MatchMajorVersion = true)] // all 6.x
[ContextVariant(ModelGuidanceSection.Id, Family = "gpt", Version = "6-1")]  // exact 6.1
[ContextVariant(ModelGuidanceSection.Id, Family = "gpt", Replace = true)]   // escape hatch
```

The annotated member must be a static parameterless method or a static readable property returning
`IReadOnlyList<ContextRule>`. A `ContextRule` is an instruction line plus a **stable id**.

**Resolution ladder** - least specific first, each rung overlaying the one below it:

```text
default  ->  family  ->  opted-in family + major version  ->  exact family + version
```

`MatchMajorVersion = true` opts a declaration into major-version matching. It requires a family
and a major-only `Version` token, such as `"6"`; missing versions and minor-version spellings such
as `"6-1"` are rejected. Without the opt-in, `Version = "6"` still means exact 6.0, preserving
existing declarations. Major and exact declarations can coexist: a GPT-6.1 model receives the
6.x overlay before an exact 6.1 overlay. Suffixes and version separators are interpreted by the
existing `ModelFamilyVersion` parser, not by a model-name prefix check. GPT-60 does not match 6.x.

`model_profile` uses the registry's resolved declaration sequence to report the same ladder,
including `gpt@6.*` for the major overlay and `gpt@6.1` for an exact overlay.

**Overlay is the default.** A variant may reword a rule (same id), add one (new id), or drop one
(`ContextRule.Remove(id)`), so there is one source of truth for shared intent and a family does not
re-state - and drift from - rules it agrees with. An overlaid rule keeps its inherited position, so
overlaying never silently reorders the instructions around it.

**`Replace = true`** discards everything beneath the rung instead, for a family that genuinely needs
a different rule set. It lives at the declaration site so the choice is visible to whoever reads the
instruction text.

**The `default` rung is mandatory.** A section that declares any family variant but no default fails
at freeze time. This is what removes the previous fail-open: `ModelGuidanceSection` used to `switch`
on the detected family with `_ => []`, so any model the switch had never heard of silently received
**zero** behavioural guidance. An unrecognised model now gets the conservative default.

**What each rung currently carries.** The rungs are not symmetric, and deliberately so - a family
rung exists to correct an observed behaviour of that family, not to give every family an equal share
of the instruction text.

| Rung | Rules |
|---|---|
| default (mandatory) | verify with a tool rather than recall; read a file before describing it; state uncertainty; check tool output before assuming success; progress at least every ten tool calls and at phase boundaries |
| `claude` | prefer targeted edits over whole-file writes; keep edit match windows small; use extended thinking |
| `gpt` | tool-schema fidelity; retry circuit breaker |
| `gpt@6.*` | authorized follow-through; material clarification and approval boundaries; skill-conflict transparency; persona-aware writing; bounded delegation; proportionate verification |
| `gemini` | absolute paths; workspace-root-relative references |

The GPT rung was empty until #3375, on the reasoning that the verification rules it once carried had
become the shared default. A controlled A/B evaluation of a GPT model against a Claude model - same
task, same system prompt, equivalent engineering output - showed three operational divergences that
the default does not address: a parameter transferred from a similar tool's schema, the same edit
retried three times because a changing match count made each attempt look locally different, and one
assistant message across 163 tool calls. The GPT-specific rules name the tool-schema and retry
loopholes directly: a changed match count, whitespace, or anchor is the same strategy retried.
Subsequent #3668 behavior measurements found 20 tool calls between messages on Default and Claude
versus 10 on GPT with the same serving model and task. The countable narration boundary therefore
lives in the shared default (#4579), inherited once by GPT, Claude, Gemini and unknown families;
"when it helps" cannot bound a run of individually-routine calls.

`Family` and `Version` use the same lowercase token grammar as the override file suffixes
(alphanumerics, `-` between tokens), and `Version` is parsed by `ModelFamilyVersion` - the one
sanctioned family/version parser in the tree (#2374). Malformed declarations - a duplicate
`(section, family, version, match scope)` key, a version with no family, an invalid major-match
declaration, a duplicate or blank rule id, a removal on the default rung - are rejected while
freezing, not silently ignored at resolve time.

#### GPT-6 behavioral guidance

The GPT-6 overlay is adapted from [OpenAI's Astra prompting guide](https://github.com/openai/codex/blob/008bbd5884122dc95aaece19ecfe0fc6a59dcf36/codex-rs/skills/src/assets/samples/openai-docs/references/prompting-guide.md).
It is internal prompt text, not model training or a change to provider request settings. It
encourages completing authorized work, preparing concrete results before asking blocking questions,
explaining relevant skill conflicts, following the agent's persona, delegating bounded independent
work through available tools, and completing required checks without unnecessary repetition.
Inherited truthfulness, schema discipline, safety requirements, and explicit approval gates remain
in force. A real blocker must still be reported.

Parsed GPT major version 6 receives this overlay, including Astra and minor/suffix variants. Other
major versions, unknown models, and other families retain their existing guidance. The effective
runtime model selects the overlay through normal system-context construction; context mode `None`
retains its existing minimal behavior. Selecting a model does not create tools or provider capabilities.

Regression tests establish selection, precedence, inherited-rule preservation, and prompt inclusion.
They do not establish improved LLM performance. Evaluate representative tasks with unchanged
reasoning settings before drawing behavioral conclusions; measure task completion, unnecessary
clarification, tool failures/retries, evidence quality, and approval compliance.

Built-in declarations are frozen at process startup and changes take effect when the operator
deploys a new build. The standalone filesystem override resolver retains replacement semantics,
but is not wired into production composition; no version-specific filenames are added under
`prompts/system/model/` by this change.
Workspace instruction-file variants still select a single file rather than overlaying stable rule IDs.

The gateway's `SystemContextBuilder` registers further named section definitions, including the
`<conversations>` capability guidance at within-placement order 145 (conditional: only when
the agent's tool list contains `conversation`) and the `<canvas>` guidance at order 155 (conditional:
only when the agent's tool list contains `canvas`). The canvas section states when the canvas is the
right output surface and when a file is — it does not restate the canvas tool's mechanics, which the
tool description already carries.

The `<conversations>` section states five platform facts an agent otherwise has to rediscover by
accident: conversations run concurrently and are **not** serialised against each other; the agent can
create one itself with `conversation new` and start a turn with a `speak_as: user` opening message
(no cron job or sub-agent required); `conversation list` answers "what am I already doing" across the
agent's own conversations; conversations are durable across sessions and compaction, unlike the
session-scoped sub-agent registry; and every conversation is the same agent identity, with
`spawn_subagent` remaining the separate-worker primitive. It renders immediately before `<messaging>`
(order 150), which cross-references it when the `conversation` tool is present.

### LambdaContextSection

A convenience class for creating sections with a delegate, optional `SectionId`, and optional inclusion predicate:

```csharp
public static LambdaContextSection Create() =>
    new(SectionOrder, static _ => Lines, sectionId: Id, shouldIncludeFunc: HasSkillTools);
```

## Model Family Detection

`ModelFamilyDetector.GetModelFamily(modelId, providerId)` identifies the model family from a model identifier string, falling back to the provider identity when the id alone does not resolve. Used by `ModelGuidanceSection` to select per-family prompt defaults.

Recognized families: `claude`, `gpt`, `gemini`, `copilot`, `deepseek`, `qwen`, `llama`.

Detection is case-insensitive and matches on common prefixes and substrings. The model id is consulted first and always wins when it resolves. When it does not, a provider that serves exactly one family (`anthropic`, `openai`, `azure-openai-responses`, `google`, `deepseek`, `github-copilot` and its transport ids) resolves the family instead — otherwise a model served under a vanity id carrying no family substring would silently lose its guidance. Providers serving several vendors (for example `openrouter` or `huggingface`) prove nothing about the family and are deliberately absent. Unrecognized models return `"unknown"` and receive no model-specific guidance.

`SystemContextBuilder` passes the model id and provider id through `ContextResolutionContext.Extensions` under `ModelGuidanceSection.ModelIdExtensionKey` (`modelId`) and `ModelGuidanceSection.ProviderIdExtensionKey` (`providerId`).

## Extension Prompt Contributions

An extension can register an `IContextContributor` in the host DI container. `WorkspaceContextBuilder`
receives the complete `IEnumerable<IContextContributor>`, passes it through
`SystemContextParams.ContextContributors`, and `SystemContextBuilder` calls
`ContextPipeline.AddContributors`. This production collection path was added in #3667; before it,
registered contributors were constructed but silently ignored.

Only standalone contributors (`Target == null`) render today. The pipeline calls `ShouldInclude`, obtains
the `ContextContribution`, and orders the block by `ContextContribution.Order` when supplied or by the
contributor's `Priority` otherwise. A non-null `Target` is reserved for attaching to a named
`ContextSectionKind`, but targeted rendering is not implemented yet.

```csharp
public sealed class ExtensionPromptContributor : IContextContributor
{
    public ContextSectionKind? Target => null;
    public int Priority => 350;

    public bool ShouldInclude(ContextResolutionContext context)
        => context.AvailableTools.Contains("extension_tool");

    public ContextContribution GetContribution(ContextResolutionContext context)
        => new()
        {
            SectionHeading = "Extension guidance",
            Lines = ["Use `extension_tool` for extension-owned operations."]
        };
}
```

## Dynamic Prompt Building in Gateway

**WorkspaceContextBuilder (IContextBuilder):**

Discovers selected context files, applies privacy filtering, resolves live conversation state and
hook additions, then delegates all system-text assembly to the versioned composer.

See [WorkspaceContextBuilder.cs](../../src/gateway/BotNexus.Gateway/Agents/WorkspaceContextBuilder.cs)

## Gateway prompt composition

`WorkspaceContextBuilder` is the production entry point. It discovers workspace context, applies the
owner-private conversation-scope boundary, resolves DI-registered contributors, and delegates the final
assembly to `SystemContextBuilder`. The builder uses `BotNexus.Gateway.Context.ContextPipeline`; the retired
`BotNexus.CodingAgent` project is not a second active prompt implementation.

## Summary

**Key Architectural Decisions:**

1. **Pipeline-based composition**: Modular, extensible prompt building
2. **Ordered sections**: Predictable prompt structure via `Order` property
3. **Conditional inclusion**: Sections can opt out based on context (minimal mode, channel, etc.)
4. **Extension contributions**: Plugins can inject prompt content
5. **Context file discovery**: Automatic project documentation inclusion
6. **Cache boundaries**: Support for provider-level prompt caching
7. **Runtime parameterization**: Dynamic values (workspace, tools, timezone) injected at build time

**Performance characteristics:** Prompt construction and context discovery are not assigned fixed latency,
cache-hit, or token-reduction guarantees. Measure them in the target deployment rather than treating local
observations as capacity commitments.

**Best Practices:**

1. Declare stable or dynamic `Placement` explicitly; `Order` only sorts within a placement
2. Include every rendering dependency in the source revision, or return `null` for fresh resolution
3. Keep sections focused and single-purpose
4. Use `IContextContributor` for extension-based additions
5. Leverage `IsMinimal` to reduce token usage for sub-agents
6. Place cache boundary between stable and dynamic content

## Source and regression-test map

These are source references, not a claim that tests or a live deployment were executed for this
documentation update.

| Contract | Implementation / existing regression coverage |
| --- | --- |
| Refresh boundaries, history and failure propagation | [AgentLoopRunner](../../src/agent/BotNexus.Agent.Core/Loop/AgentLoopRunner.cs), `RunLoopAsync`; [AgentLoopRunnerContextCompactionTests](../../tests/agent/BotNexus.Agent.Core.Tests/Loop/AgentLoopRunnerContextCompactionTests.cs), including `RunAsync_RefreshesPromptAfterCompletedToolsWithoutReplacingHistory` and `RunAsync_WhenPromptRefreshFails_DoesNotUseStaleInstructions`. |
| Effective tools and atomic context publication | [InProcessIsolationStrategy](../../src/gateway/BotNexus.Gateway/Isolation/InProcessIsolationStrategy.cs), `CreateAsync` and its `PromptContextProvider`; [versioned builder contract](../../src/gateway/BotNexus.Gateway.Contracts/Agents/IVersionedContextBuilder.cs). |
| File reads, consumed bootstrap and memory | [WorkspaceContextBuilder](../../src/gateway/BotNexus.Gateway/Agents/WorkspaceContextBuilder.cs), `PromptSession`, `BuildPromptAsync`, `LoadContextFilesAsync`, `LoadDailyMemoryAsync`; [ContextFileCache](../../src/gateway/BotNexus.Gateway/Agents/ContextFileCache.cs); [WorkspaceContextBuilderTests](../../tests/gateway/BotNexus.Gateway.Tests/WorkspaceContextBuilderTests.cs), `PromptSession_UsesEffectiveToolsAndRefreshesChangedFiles` and `PromptSession_RetainsConsumedBootstrapUntilTheNextInteraction`. |
| Ordering, privacy, revisions and byte ceilings | [ContextPipeline](../../src/gateway/BotNexus.Gateway.Context/ContextPipeline.cs), [ContextComposition and caches](../../src/gateway/BotNexus.Gateway.Context/ContextComposition.cs), [ContextSection](../../src/gateway/BotNexus.Gateway.Context/ContextSection.cs), [ContextFileOrdering](../../src/gateway/BotNexus.Gateway.Context/ContextFileOrdering.cs); [VersionedSystemContextTests](../../tests/gateway/BotNexus.Gateway.Tests/Agents/VersionedSystemContextTests.cs) and [ContextCompositionTests](../../tests/gateway/BotNexus.Gateway.Context.Tests/ContextCompositionTests.cs). |
| Startup-only producer discovery | [ContextSectionRegistry](../../src/gateway/BotNexus.Gateway.Context/ContextSectionRegistry.cs) and [ContextSectionDiscoveryTests](../../tests/gateway/BotNexus.Gateway.Context.Tests/ContextSectionDiscoveryTests.cs). |
