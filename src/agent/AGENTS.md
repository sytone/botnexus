# Agent Projects Rules

## Dependency boundary

Projects in `src/agent/` must not add dependencies outside this folder. The agent layer defines the core agent runtime and LLM provider abstractions. The gateway, extensions, and other layers depend on the agent layer, not the other way around.

The sole existing exception is `BotNexus.Agent.Providers.Core` →
`BotNexus.Domain.Wire`, a dependency-free leaf exposing the secret-redaction seam
used by provider error handling. Do not broaden this exception to other projects
or move host behavior into Wire. Architecture tests fence this exact edge and
separately require Wire to remain dependency-free.

**Allowed dependencies:**
- Other projects within `src/agent/` (e.g., providers reference `Agent.Providers.Core`)
- NuGet packages

**Prohibited dependencies:**
- `src/gateway/` — the agent layer does not know about the gateway
- `src/extensions/` — extensions depend on agents, not vice versa
- `src/common/` — if agent needs shared utilities, they belong in `Agent.Core`
- `src/domain/` — domain primitives are consumed via NuGet-style or must be pulled into Agent.Core if needed

## Project structure

| Project | Purpose |
|---------|---------|
| `BotNexus.Agent.Core` | Core agent runtime — loop, tools, extension points, types, configuration |
| `BotNexus.Agent.Providers.Core` | Shared provider abstractions — `LlmClient`, models, streaming |
| `BotNexus.Agent.Providers.OpenAI` | OpenAI Responses API provider |
| `BotNexus.Agent.Providers.Anthropic` | Anthropic Messages API provider |
| `BotNexus.Agent.Providers.Copilot` | GitHub Copilot provider |
| `BotNexus.Agent.Providers.OpenAICompat` | OpenAI-compatible endpoint provider (vLLM, SGLang, etc.) |
| `BotNexus.Agent.Providers.IntegrationMock` | Deterministic provider for integration, UI, and concurrency tests — returns scripted, key-based responses |

## Core organization and extension contracts

These rules are mandatory for changes to `BotNexus.Agent.Core`:

- Organize public extension contracts by responsibility under `ExtensionPoints/`:
	`Messages/`, `ProviderExecution/`, `ToolExecution/`, `ToolResults/`, and
	`RunCompletion/`. Keep orchestration in `Loop/`, configuration records in
	`Configuration/`, and general runtime data in `Types/`. Existing resilience
	contracts remain in `Loop/` until a dedicated refactor moves them.
- Put each independently consumed public extension contract (delegate, context,
	decision, result, or enum) in its own matching file. Keep its default
	implementation beside that family. Do not add a core `Hooks/` bucket or a
	`Delegates.cs` collection. Namespaces must match project-relative directories.
- Follow single responsibility and interface segregation: one contract answers
	one question or performs one operation. Do not combine unrelated capabilities
	in broad interfaces or create pass-through adapters to satisfy a layout rule.
- Keep a named delegate for a narrow, stateless, single-operation seam. Use a
	narrow interface when state, lifetime, or multiple cohesive operations require
	it. Do not turn existing delegates into interfaces or raw `Func<>`/`Action<>`
	during a layout refactor; do not add raw callbacks for named domain responsibilities.
- The loop owns execution, control-flow decisions, and mutable agent state.
	Policies return decisions, transformers return data, and observers report facts.
	Informational diagnostic callbacks must use the shared diagnostic dispatcher:
	isolate each multicast subscriber's exceptions (including subscriber cancellation)
	without recursively reporting through the failing sink. Do not swallow operation
	cancellation or apply diagnostic isolation to authoritative callbacks. The current
	`ToolExecutionDecisionObserver` also supports host write-ahead accounting; its
	exception behavior must remain unchanged until that responsibility is separated.
	Reuse an existing policy point when its question and contracts fit. Before adding
	contributors, follow the family-specific ordering, aggregation, failure, and
	evidence rules in [Extension-point composition](../../docs/development/agent-core-extension-points.md#define-composition-per-policy-family).
- Contexts and events express immutable intent, but records and `IReadOnlyList<>`
	are shallow: referenced objects can still be mutable. Do not claim deep
	immutability or mutate shared agent state through a context.
- Preserve public signatures, optional defaults, null semantics, cancellation,
	timeout/error behavior, and diagnostic strings in structural refactors. Never
	reorder public positional record parameters, including `AgentOptions`,
	`AgentLoopConfig`, contexts, decisions, and results.
- Group new declarations and configuration documentation by responsibility and
	execution order. Preserve existing positional order and stable invocation order;
	visual grouping must not change either contract.
- XML documentation must describe contractual null/default meaning, cancellation,
	errors, timeouts, and side effects. Keep historical issue narratives in issues
	or developer documentation, not as a substitute for the current contract.
- Behavior changes require failing tests first, then implementation and remote
	authoritative validation under the root rules. Mirror focused unit tests under
	the same family; keep cross-cutting security scenarios in `Security/`.

`AgentExtensionLayoutArchitectureTests` checks public extension declarations with
the C# syntax parser, including matching files, namespaces, responsibility folders,
and retired buckets. `AgentProjectBoundaryArchitectureTests` checks declared project
references, including conditional references and ancestor `Directory.Build.*`
inputs. References must use literal paths; explicit imports fail closed until their
build-input graph is covered. Conditional C# branches are checked across symbol
combinations (bounded to eight symbols per file; extend the inspector beyond that).
Extend their synthetic regression
cases when changing organization rules; do not replace them with formatting regexes
or freeze an exhaustive type inventory. `AgentToolUpdateCallback` remains an exact
runtime-data exception under `Types/`; it does not authorize other callbacks there.

## Adding a new provider

1. Create `src/agent/BotNexus.Agent.Providers.{Name}/`
2. Reference only `BotNexus.Agent.Providers.Core` (sibling project)
3. Implement `IApiProvider` (from `BotNexus.Agent.Providers.Core.Registry`) — declare an `Api` string that uniquely identifies the wire contract (e.g. `"openai-completions"`, `"anthropic-messages"`, `"integration-mock"`)
4. Contribute everything the host needs from the provider through contracts in
   `BotNexus.Agent.Providers.Core`, implemented in the provider package. Every provider contract
   derives from the `IProviderContract` marker; the gateway and CLI discover each public
   implementation from DI by scanning provider assemblies, so **never edit core, gateway, API or
   Portal code to add one**, and a new contract needs no scanner edit. The container activates each
   implementation, so it may take provider-neutral host ports through its constructor, except for a
   contract deriving from IStatelessProviderContract (the catalogue and service contributors): the CLI
   activates those without the gateway's ports, so discovery rejects one without a public
   parameterless constructor.
   - `IApiProviderContributor` (`Composition`) returns the provider's `IApiProvider` transports.
   - `IModelCatalogContributor` (`Registry`) contributes the model catalogue. Set `Precedence` to
     decide which provider an unqualified model id resolves to: contributors register in ascending
     `Precedence`, `ModelCatalogComposer` reserves each discovery provider's key at its
     contributor's position (so a discovery-only instance such as a GHE.com Copilot tenant ranks
     with its package, not after every static catalogue), and `ModelRegistry.FindModel` returns the
     first match in that order. Claim any provider-key alias from the catalogue contributor with
     `ModelRegistry.RegisterProviderAlias`.
   - `IProviderServiceContributor` (`ProviderServices`) offers provider-hosted services, for example
     the `web-search-mcp` endpoint that WebTools' `search.provider: "provider"` setting uses.
   - `IProviderAccountUsageSource` (`AccountUsage`) reports account quota. The API serves every source
     through the neutral `/api/providers/quota` and `/api/providers/usage/details` routes, and the
     Portal renders them without knowing the provider.
   - `IProviderAuthContributor` (`Authentication`) owns the provider's authentication rules: instance
     ownership, alias keys, the authority host a stored sign-in is bound to, token refresh, the token
     its account APIs accept and the execution-metadata keys it stamps (which the host strips from
     caller metadata on every call). It returns an `IProviderAuthPolicy` for each instance it claims. The gateway's credential manager,
     configuration validator, reload guard and configuration writers consume only that contract. It
     derives from `IDeployedProviderContract`, so only provider packages deployed with the host
     contribute it, never extensions, because configuration is validated before extensions load
     (#5298 tracks extension-contributed auth).
   - `IEmbeddingProviderFactory` (`Embeddings`) builds an embeddings provider for its wire protocol.
   - `IProviderHostClaim` declares the API hosts the provider serves, and `IRateLimitHeaderDialect`
     (`RateLimits`) any vendor-specific rate-limit headers. `IProviderTenantBoundary` declares
     instances that must stay inside one tenant's authority.
   - When the provider's models are sent through another package's shared wire transport (OpenAI or
     Anthropic), add the headers its service requires with `IProviderRequestHeaderContributor`
     (`RequestHeaders`) rather than teaching that transport the provider's name.
   - When every model an instance serves belongs to one model family, declare it with
     `IProviderModelFamilyHint` (`ModelFamilies`) so prompt guidance still applies to vanity model ids.
   - When an endpoint the provider knows needs Chat Completions wire quirks (no developer role, a
     different token-limit field or thinking format), declare them with
     `IChatCompletionsCompatDefaults` (`Compatibility`); at most one package may recognise a given
     endpoint. Declare a maximum tool-call id length with `IToolCallIdLengthLimit` (`Streaming`).
   - `IProviderModule` (`Composition`) registers services the provider needs for itself, such as a
     dedicated HTTP client through `IProviderModuleBuilder.AddProviderHttpClient`. The host attaches
     its diagnostics, retry, logging and usage handlers to that client. Most providers need no module.
     It is not a marker contract: the host applies each module once rather than resolving it.

   One host-side step remains a known deviation from the root
   [Design Quality](../../AGENTS.md#design-quality) rule, tracked by epic #5291: hosts scan only the
   provider assemblies they ship, so `BotNexus.Gateway.Api.csproj` (and `BotNexus.Cli.csproj` when
   the CLI needs the catalogue) take one `<ProjectReference>` to the package so its assembly is
   deployed beside the host. Keep it to a single line and put all provider logic in the provider
   package.
5. Do not reference gateway, extension, or domain projects
6. If the provider needs `botnexus provider` commands, create a thin
   `src/agent/BotNexus.Agent.Providers.{Name}.Cli/` package that references the provider package and
   `BotNexus.Agent.Providers.Core.Cli`. Implement the contracts the provider needs:
   `IProviderCliContributor` (subcommands such as `login`, `models` or `test`),
   `IProviderSetupContributor` (its `provider setup` flow), `IProviderAddContributor` (its
   `provider add` form), `IProviderAuthDisplayContributor` (its `provider list` auth column) and
   `IProviderActivationNotice` (the post-save message). Reach the console, home directory,
   configuration and OAuth credentials only through the ports in `ProviderCliPorts`, never through
   gateway or CLI types. `BotNexus.Cli.csproj` references every `BotNexus.Agent.Providers.*.Cli`
   package by wildcard and `ProviderCommand` discovers the contributors from DI, so no CLI file
   changes. The provider package itself stays free of `System.CommandLine` and Spectre.Console.

The root [Design Quality](../../AGENTS.md#design-quality) rule that provider-specific code stays in
its package is enforced by `ProviderLeakRatchetArchitectureTests`. It counts concrete-provider
references in production code outside the provider packages and `<ProjectReference>`s to concrete
provider packages from non-test project files under `src/`. Its per-file baseline is shrink-only
while epic #5291 moves the remaining references into their packages.
