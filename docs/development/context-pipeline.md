# System Context Assembly and Refresh

This document describes how BotNexus resolves instruction producers into versioned snapshots,
orders them, and refreshes active context without replacing chronological history.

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

### Identity Section (Order: 100)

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

### Workspace Section (Order: 200)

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

### Tools Section (Order: 300)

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

### Context Files Section (Order: 400)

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

### Guidelines Section (Order: 500)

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

### Examples Section (Order: 600)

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

## Prompt Modes

**SystemContextMode Enum:**

```csharp
public enum SystemContextMode
{
    Full,      // Complete prompt with all sections
    Minimal,   // Condensed prompt (skip examples, verbose guidelines)
    None       // Bare minimum identity only
}
```

**Usage:**

- `Full`: Default for interactive agents (coding assistants, etc.)
- `Minimal`: For sub-agents with specific tasks (reduce token usage)
- `None`: For highly constrained agents (e.g., function-calling only)

**Conditional Sections:**

```csharp
public bool ShouldInclude(ContextResolutionContext context)
{
    if (context.IsMinimal && this is ExamplesSection)
        return false;  // Skip examples in minimal mode
    
    return true;
}
```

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
# Identity
...
# Workspace
...
# Tools
...

<!-- BOTNEXUS_CACHE_BOUNDARY -->

# Context Files
[Dynamically injected project docs - changes per session]

# Current Task
[User-specific instructions - changes per prompt]
```

**Caching boundaries:**

- Application snapshots avoid rerendering unchanged producers.
- Stable serialization can support provider prefix caching, including the provider's separate tool schemas.
- Provider caching generally reduces processing cost/latency, not submitted message bytes.
- No live cache-hit or cost improvement is established by string/checksum tests.

## Active-handle refresh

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
deploys a new build. Existing filesystem prompt-section overrides retain their separate replacement
semantics; no version-specific filenames are added under `prompts/system/model/` by this change.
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

1. Use low `Order` values for stable content (cache-friendly)
2. Use high `Order` values for dynamic content (session-specific)
3. Keep sections focused and single-purpose
4. Use `IContextContributor` for extension-based additions
5. Leverage `IsMinimal` to reduce token usage for sub-agents
6. Place cache boundary between stable and dynamic content
