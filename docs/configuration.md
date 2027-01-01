# BotNexus Configuration Guide

BotNexus uses a hierarchical, dictionary-based configuration model with a unified home directory at `~/.botnexus/` (or `BOTNEXUS_HOME`). Use the `botnexus` CLI to read and change configuration; it applies the same commands whether the active backend is the existing JSON file or the SQLite configuration store.

> **SQLite filename migration:** BotNexus-owned databases now use `.sqlite`. On first access, access to a lone legacy `.db` database blocks while BotNexus validates it, creates and validates a temporary SQLite backup with committed WAL data, promotes the canonical database, and archives the legacy database plus sidecars under `sqlite-archive/`. No interactive input is required. If both active names already exist, BotNexus fails closed because it cannot determine that they represent the same data.

## Table of Contents

1. [Quick Start](#quick-start)
2. [Configuration Hierarchy](#configuration-hierarchy)
3. [Primary Deployment: ~/.botnexus/](#primary-deployment-botnexus)
4. [Project Defaults: appsettings.json](#project-defaults-appsettingsjson)
5. [Configuration Sections](#configuration-sections)
6. [Prompt Templates](#prompt-templates)
7. [Backups and restore](#backups-and-restore)
8. [JSON Schema Validation](#json-schema-validation)
9. [Hot Reload](#hot-reload)
10. [Extension Configuration](#extension-configuration)
11. [Environment Variable Overrides](#environment-variable-overrides)
12. [Security Best Practices](#security-best-practices)
13. [Examples](#examples)

---

## Quick Start

### Using the CLI (Recommended)

Use the CLI as the stable configuration interface. It reads and writes the active backend, so these commands work for existing JSON-backed homes and SQLite-backed homes without changing the workflow:

```powershell
# Initialize the BotNexus home
botnexus init

# Set up a provider (interactive wizard)
botnexus provider setup

# Read and update individual settings by dotted path
botnexus config get gateway.listenUrl
botnexus config set gateway.listenUrl http://localhost:8080
botnexus config set agents.defaults.memory.enabled true

# Create and inspect agents through their purpose-built commands
botnexus agent add myagent --provider copilot --model gpt-4.1
botnexus agent list

# Check the selected configuration backend and validate the result
botnexus config store status
botnexus validate
```

Values are type-checked against the platform configuration model before they are written. Use `true` or `false` for Boolean values and dotted paths such as `agents.myagent.model` for nested settings. Commands which manage a complete resource, such as `provider setup` and `agent add`, should be preferred over assembling that resource property by property.

The `botnexus provider setup` wizard walks you through provider selection, authentication (OAuth for Copilot, API key for OpenAI/Anthropic), and default model selection. See [CLI Reference](cli-reference.md) for all available commands.


::: warning CLI coverage during JSON retirement
`botnexus config set` can mutate only paths represented by the typed platform model. Some extension-owned or legacy raw subtrees documented on this page are not discoverable through that model and therefore cannot yet be authored with `config set`; the CLI refuses those paths rather than writing inert configuration. Those gaps must be closed before the JSON backend is retired. Where a translated command list omits a field shown in the surrounding reference table, use the extension's purpose-built command if one exists; otherwise that field is part of the remaining CLI-surface work, not an invitation to keep editing JSON indefinitely.
:::

### Legacy manual configuration (`~/.botnexus/config.json`)

Direct JSON editing remains supported during the storage transition, but it is no longer the recommended operator interface. The CLI commands above work with both JSON and SQLite today, avoiding a second migration in scripts and runbooks when JSON-backed configuration is retired.

On first run, BotNexus creates a minimal default config:

```json
{
  "$schema": "https://raw.githubusercontent.com/sytone/botnexus/main/docs/botnexus-config.schema.json",
  "version": 1,
  "providers": {},
  "agents": {},
  "channels": {}
}
```

To add your first provider, run the interactive setup wizard:

```powershell
botnexus provider setup
```

Or add it manually to the `providers` section.

### Canonical document shape and location {#canonical-shape}

These two facts govern **every** JSON sample on this page, and are verified against the
configuration-binding source rather than against another doc page:

| | Canonical form | Verified against |
|---|---|---|
| **Shape** | Flat top-level document, `camelCase` keys, **no** `BotNexus` wrapper | `AddPlatformConfiguration` binds `PlatformConfig` at the configuration **root** (`services.AddOptions<PlatformConfig>().Bind(configuration)`), and `PlatformConfigLoader.Load` deserializes the file straight into `PlatformConfig`. |
| **Location** | `~/.botnexus/config.json` | `BotNexusHome.ResolveHomePath` / `CliPaths.ResolveTarget` |

**A `BotNexus` wrapper is not an accepted alternative — it binds nothing.** `PlatformConfig` has no
`BotNexus` property, and the binder is rooted at the document top level, so keys nested under a
`"BotNexus": { ... }` object are silently ignored and every setting falls back to its default. This is
the silent-failure mode the shape rule exists to prevent: the file parses, the gateway starts, and
nothing you wrote takes effect.

Key **casing** is a different matter and is forgiving: binding is case-insensitive
(`PropertyNameCaseInsensitive = true`, plus `IConfiguration`'s own case-insensitive lookup), so
`"gateway"` and `"Gateway"` both bind. **`camelCase` is nonetheless the canonical and recommended
form** — it matches the CLI's dotted-key contract (`botnexus config get gateway.listenUrl`), the
generated JSON schema, and the document `botnexus init` writes. Use it.

> The one place the token `BotNexus` legitimately appears as a config key is `appsettings.json`'s
> `BotNexus:ConfigPath`, which is a host bootstrap **pointer to** `config.json`. It is not part of the
> `config.json` document, and it takes no other keys beneath it.

### Config path resolution order

The first match wins:

1. `--target <PATH>` (CLI commands) or `BotNexus:ConfigPath` in `appsettings.json` (gateway host)
2. `BOTNEXUS_HOME` environment variable → `$BOTNEXUS_HOME/config.json`
3. Default: `~/.botnexus/config.json` — i.e. `%USERPROFILE%\.botnexus\config.json` on Windows,
   `$HOME/.botnexus/config.json` on macOS/Linux

The path is the **same on every platform**; there is no Windows-specific `%LOCALAPPDATA%` config
location. (`%LOCALAPPDATA%\BotNexus` is where the release installer puts **binaries** — see
[Getting Started](getting-started.md) — not configuration.) `BOTNEXUS_DATA_DIR` separately relocates
writable runtime state (`sessions/`, `logs/`, `tokens/`, `agents/`, `extensions/`, `backups/`) away
from the config root, which is what makes a read-only config mount workable in containers.

An example of the canonical shape:

```bash
botnexus config set version 1
botnexus config set providers.github-copilot.enabled true
botnexus config set providers.github-copilot.apiKey auth:github-copilot
botnexus config set providers.github-copilot.defaultModel gpt-4o
botnexus config set providers.openai.enabled true
botnexus config set providers.openai.apiKey sk-...
botnexus config set providers.openai.defaultModel gpt-4o-mini
```

**`ProviderConfig` fields:**

| Field | Type | Description |
|---|---|---|
| `enabled` | `bool` | Whether this provider is active. Disabled providers are hidden from the API. Defaults to `true`. |
| `apiKey` | `string?` | API key value, or `auth:<name>` to reference an OAuth entry in `auth.json`. |
| `baseUrl` | `string?` | Base URL override for OpenAI-compatible endpoints, or catalog file path for `integration-mock`. |
| `streamIdleTimeoutMs` | `int?` | Maximum idle time between streaming response chunks. Omit for the 30,000 ms default, set a positive override per provider, or set `0` to disable the deadline. |
| `defaultModel` | `string?` | Default model id used when an agent does not specify one. |
| `models` | `string[]?` | Allowed model ids. `null` means all registered models; `[]` means none. |
| `input` | `string[]?` | Explicit input modalities (e.g. `["text","image"]`) for models registered from `models`. `null`/`[]` infers modalities from the model family; an explicit declaration always wins. Declare it for vision-capable models whose ID does not let the family be inferred; otherwise they are treated as text-only and images are dropped. |
| `api` | `string?` | Wire-contract identifier. One of `openai-completions` (default), `openai-responses`, `anthropic-messages`, `integration-mock`. Required when the provider speaks a non-OpenAI-completions contract. |
| `chat` | `object?` | Chat-capability settings. See [Per-capability provider configuration](#per-capability-provider-configuration). |
| `embeddings` | `object?` | Embeddings-capability settings. See [Per-capability provider configuration](#per-capability-provider-configuration). |

### Per-capability provider configuration

Everything model-shaped on `ProviderConfig` used to mean *chat*: `defaultModel`, `models`, `api`,
`input`, `reasoning`, `contextWindow`. That left a provider serving both chat and embeddings with
exactly one `defaultModel` slot for two unrelated model ids — an embedding model was not merely
awkward to express, it was **unrepresentable**.

Capability settings now live in nested objects. Provider-level fields (`enabled`, `apiKey`, `baseUrl`,
`streamIdleTimeoutMs`) stay where they are:

```bash
botnexus config set providers.my-ollama.enabled true
botnexus config set providers.my-ollama.baseUrl http://localhost:11434
botnexus config set providers.my-ollama.chat.api openai-completions
botnexus config set providers.my-ollama.chat.defaultModel llama3.1
botnexus config set providers.my-ollama.chat.models '["llama3.1"]'
botnexus config set providers.my-ollama.embeddings.api openai-embeddings
botnexus config set providers.my-ollama.embeddings.model nomic-embed-text
botnexus config set providers.my-ollama.embeddings.dimensions 768
botnexus config set providers.github-copilot.enabled true
```

**`chat` fields** — each is the nested replacement for the flat field of the same name:
`api`, `defaultModel`, `models`, `input`, `reasoning`, `supportsExtraHighThinking`,
`supportsExtendedContextWindow`, `contextWindow`.

**`embeddings` fields:**

| Field | Type | Description |
|---|---|---|
| `api` | `string?` | API identifier serving the embeddings endpoint (for example `openai-embeddings`). |
| `model` | `string` | Embedding model identifier. **Required** when an `embeddings` object is present. |
| `dimensions` | `int?` | Vector dimensionality. Must be greater than zero when specified. |

#### Capability resolution

The **presence of a capability object is the config-side declaration** — there is no separate
`capabilities` array. A provider's effective capability set is:

```text
effective = code-declared  ∪  config-declared      (then narrowed by `enabled`)
```

- A provider whose code declares embeddings keeps that declaration with no config at all.
- A provider with **no** code-side embeddings declaration but a configured `embeddings` object
  resolves as embeddings-capable. This is what makes a local Ollama-style endpoint declarable
  without a code change.
- `enabled: false` removes **every** capability the provider declares, from either side. A disabled
  provider is not partially available.

Narrowing runs after the union, never inside it — the same precedent `ConfigModelFilter` sets, where
the model allowlist narrows a registry result rather than constructing one.

> A config-side `capabilities` key that *restricts* a provider is deliberately **not** part of this.
> Adding a capability and removing one are different semantics; conflating them into one key is how
> a declaration quietly becomes a permission check.

#### Compatibility and deprecation

The flat chat fields are **retained and still work**. An existing `config.json` binds and resolves
the same chat model it always did, with no edit required.

Resolution is **per field**, not per object: if you move `defaultModel` into `chat` but leave `api`
flat, both still resolve. A half-migrated document is a working document.

Each flat chat field still in use emits a startup **warning** (not an error) naming its nested
replacement path:

```text
providers.my-ollama.defaultModel is deprecated; move it to
providers.my-ollama.chat.defaultModel. The flat field still applies until it is removed in a
later release.
```

When the nested value is present it wins over the flat twin.

---

## Configuration Hierarchy

BotNexus follows a **defaults → overrides** pattern. The CLI is the management interface; JSON and SQLite are storage backends beneath it:

1. **Defaults** — Built-in constants in code (e.g., `Model = "gpt-4o"`)
2. **Environment variables** — Supply settings not present in the persistent platform configuration (see [Environment Variable Overrides](#environment-variable-overrides))
3. **Persistent platform configuration** — `config.json`, `config.sqlite`, or both during migration; when both contain a key, the SQLite value wins
4. **Named agent overrides** — Per-agent customization in the `agents` dictionary

**Example:**
```text
Provider default (providers.copilot.chat.defaultModel) = "gpt-4o"
  ↓
Named agent override (agents.planner.model) = "gpt-4-turbo"
  ↓
**Final result:** GPT-4 Turbo for the "planner" agent
```

Named agents are keyed directly under `agents`; there is no `agents.named` wrapper. The reserved
`agents.defaults` entry is parsed and validated, but named agents do not currently inherit its
values. Configure every effective agent value on that named agent until the defaults redesign in
[#3503](https://github.com/Sytone/botnexus/issues/3503) is complete.

---

## Primary Deployment: ~/.botnexus/

BotNexus resolves its home from `~/.botnexus/` or `BOTNEXUS_HOME`. Manage the configuration in that home through the CLI; the active persistent backend may be `config.json`, `config.sqlite`, or both while an installation is migrating.

On startup, BotNexus creates the required home structure. During the transition it can contain:

```text
~/.botnexus/
├── config.json        # legacy JSON backend; optional for a store-backed home
├── config.sqlite      # SQLite configuration backend, when enabled
├── extensions/
│   ├── providers/
│   ├── channels/
│   └── tools/
├── tokens/
├── sessions.sqlite
└── logs/
```

## Project Defaults: appsettings.json

`src/gateway/BotNexus.Gateway.Api/appsettings.json` remains a default/fallback value. ASP.NET Core default config sources load first, then `~/.botnexus/config.json` is loaded and overrides those defaults.

### Configuration Binding

The composed configuration root is materialized as `PlatformConfig`; there is no enclosing
`BotNexus` section. JSON, SQLite, environment, and provider overlays are composed first, then the
options pipeline binds and post-configures the root object. `PlatformConfigLoader` supplies the
same deserialize, migration, and validation contract for direct reads.

## Configuration Sections

### Navigating the Configuration page

The web Configuration page derives its section and subsection navigation from the configuration schema. When a section has multiple `x-ui-group` groups, each group appears as an addressable subsection at `/configuration/<section>/<subsection>`. Fields without a group appear under **General**. Sections with only one subsection omit the redundant subsection navigation.

Changing sections or subsections keeps the same in-progress edit buffer and does not itself mark configuration as changed. **Save Changes**, **Validate**, and **Reload** continue to apply to the whole configuration page, not only the visible subsection.

### Gateway: tool result budget

`gateway.maxToolResults` limits executed tool results in one agent run. The default is **128**; the supported range is **1–1,000,000**. Zero, negative values, non-integers and values outside that range are rejected, not treated as unlimited. This is separate from `gateway.toolOutputBudget`, which limits bytes in each result.

The runtime checks the budget after the whole tool batch finishes. If a parallel batch crosses the limit, all sibling results and prior errors remain in the transcript. Terminal evidence reports the configured limit, actual executed count and overshoot. Steering, progress resets, context compaction, follow-ups and completion-policy continuations cannot replenish the budget within the same run.

At the limit, the runtime attempts at most one summary with tools absent and tool choice disabled. The budget finalizer shares a 30-second deadline across asynchronous completed-turn notifications and summary work, with at most 1,024 output tokens. Provider invocation and callbacks must return promptly: this deadline cannot interrupt synchronous code before it returns a stream or task. Tool calls returned as structured calls or leaked text never execute. A failed, cancelled, timed-out, filtered or completion-claiming summary still ends **Parked**, with typed `ToolResultBudget` evidence and unresolved work retained. Semantic non-progress remains a separate stop and keeps its six-result threshold.

Review the retained results before explicitly starting a new run with new direction. A new run receives a fresh budget; it does not automatically retry or replay earlier side effects. In embedded integrations, set `AgentOptions.MaxToolResults` or `AgentLoopConfig.MaxToolResults`. The production host uses its existing platform configuration/settings pipeline.

### Root: PlatformConfig

| JSON property | Bound type | Default | Description |
|---------------|------------|---------|-------------|
| `version` | `int` (`PlatformVersion`) | `1` | Configuration schema version for forward compatibility |
| `worldId` | `string` (GUID) | generated | Stable identity of this BotNexus world. Generated and persisted on first gateway start; see [World identity](#world-identity) |
| `world` | `WorldSettingsConfig` | `null` | World-scoped extension configuration |
| `gateway` | `GatewaySettingsConfig` | `null` | Gateway, security, extension-loader, compaction, shell, and related runtime settings |
| `agents` | `Dictionary<string, AgentDefinitionConfig>` | `null` | Named agent definitions plus the reserved `defaults` entry extracted during post-configuration |
| `providers` | `Dictionary<string, ProviderConfig>` | `null` | Provider-instance configuration |
| `extensionRepositories` | `Dictionary<string, ExtensionRepositoryRegistration>` | `null` | Registered extension source repositories |
| `channels` | `Dictionary<string, ChannelConfig>` | `null` | Channel configuration keyed by channel name |
| `apiKey` | `string` | `null` | Legacy top-level gateway API key |
| `cron` | `CronConfig` | `null` | Scheduler settings and optional seed jobs |
| `promptTemplates` | `Dictionary<string, PromptTemplateConfig>` | `null` | Named prompt templates |
| `workspace` | `WorkspacePortalConfig` | `null` | Workspace and Portal display settings |
| `FeatureManagement` | `Dictionary<string, JsonElement>` | `null` | Feature flags; PascalCase is intentional and required by Microsoft.FeatureManagement |

---

### World identity {#world-identity}

Every BotNexus home carries a `worldId` — a GUID that identifies *this installation*.

```json
{
  "worldId": "9c3a7c1e-4d2b-4f18-9f0a-2c5b6d7e8f90"
}
```

- **Generated once, automatically.** If `config.json` has no `worldId`, the gateway generates one on
  start, persists it, and logs the creation at information level. A home that already has one is left
  untouched — the file is not rewritten at all.
- **Per home, not per machine.** Two gateways run against two different homes on the same box have two
  different world IDs. That is the entire point: it is what lets a store say *"you are not my world"*.
- **Do not copy it between installations.** Cloning a home and keeping its `worldId` makes two worlds
  indistinguishable again.
- **Resolved once and injected.** Runtime code takes the `WorldId` dependency; nothing re-reads the
  `worldId` key from configuration. An architecture fitness test enforces this, because two independent
  derivations of the same value can agree with each other while both being wrong.

To see which world a process believes it is in, run `botnexus doctor` — the **World identity** section
prints the resolved world ID alongside the resolved home path.

---

### Cron: scheduler concurrency

Each scheduler tick collects every due job and executes them concurrently. Because most schedules land on
the hour, many jobs come due on the same tick, and every concurrent `agent-prompt` job is a billed model
turn plus a provider HTTP connection. `CronOptions.MaxConcurrentJobs` bounds how many due jobs run at once.

> **Bound in code, not from `config.json`.** Only `enabled`, `tickIntervalSeconds` and `jobs` are
> copied out of the `cron` section into the scheduler's options. `maxConcurrentJobs` is a
> `CronOptions` value configured through the standard .NET options pipeline (environment variables
> or an `appsettings` provider), so adding `"maxConcurrentJobs"` to the `cron` block of
> `config.json` has no effect today. It is documented here because it governs observable
> scheduler behaviour.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `CronOptions.MaxConcurrentJobs` | int | `5` | Maximum number of due jobs the scheduler executes concurrently on a single tick. Jobs beyond the cap **queue and run as slots free** - none are dropped. A value of `0` or less degrades to the default of `5` rather than to unbounded fan-out. |

**Tradeoff.** A low cap protects provider rate limits, cost and box CPU on a saturated tick, but it also
*delays* the later jobs on that tick: with 40 due jobs and a cap of 5, the last job does not start until
seven earlier batches have finished. If your jobs are long-running and latency-sensitive, raise the cap;
if you see provider `429`s or box contention around synchronised schedule boundaries, lower it.

This aggregate cap is independent of the scheduler's per-job lock, which separately prevents two runs of
the *same* job from overlapping. Raising `MaxConcurrentJobs` never allows a single job to run twice
concurrently.

---

### Cron: webhook blocked hosts

A cron job's `webhookUrl` is a gateway egress target, so it is validated against the shared SSRF
policy before the job is stored. That policy blocks *address classes* structurally - loopback,
RFC-1918, link-local/IMDS and cloud metadata - but it cannot classify an internal service that sits
on a **publicly-resolving hostname**. `webhookBlockedHosts` is how an operator blocks those by name.

```bash
botnexus config set cron.webhookBlockedHosts '["internal-api.example.com","admin.example.com"]'
```

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `cron.webhookBlockedHosts` | string[] | `[]` | Hostnames refused as cron webhook targets, in addition to the always-blocked address ranges. Matched **exactly and case-insensitively** against the URL host; no wildcards, no suffix matching. |

- **Enforced at authoring time, on both surfaces.** A blocked host is rejected when a job is created
  or updated through the API (HTTP 400), and a config-declared job naming one is skipped with a
  warning rather than materialised. It is not a delivery-time check - the job never reaches the store.
- **Empty means unchanged.** With no list configured the behaviour is byte-for-byte what it was
  before: address-class rejection still fires, and a valid URL still round-trips unreshaped.
- **Exact match only.** `internal-api.example.com` does not block `sub.internal-api.example.com`.
  List each host you mean to block.

> This list covers cron webhook authoring only. `web_fetch` and the browser tools have their own
> `additionalBlockedHosts` settings; configure each surface you want blocked.

---

### Feature flags (`FeatureManagement`)

Feature flags live in the `FeatureManagement` section of `config.json` and bind through
`Microsoft.FeatureManagement`. Note the section name is **PascalCase**, unlike the rest of the
file - that is the section name the binder reads.

`FeatureManagement` is a modelled property on `PlatformConfig`, so it appears in the generated
[schema](botnexus-config.schema.json) and is accepted by start-up validation. This matters because
the schema root is `additionalProperties: false`: an *unrecognised* top-level key is fatal, not
ignored. The PascalCase name is pinned with an explicit `[JsonPropertyName]` and is deliberately
exempted from the camelCase normalisation applied to every other key - camelCasing it produced
`NoAdditionalPropertiesAllowed: #/featureManagement` and a gateway that would not start. The flag names *inside* the section are likewise preserved verbatim, because
`Microsoft.FeatureManagement` matches them exactly; rewriting `ConfigStoreShadowMigration` to
`configStoreShadowMigration` would silently unbind the flag while leaving the file looking correct.

Prefer `botnexus config set` or the `FeatureManagement__<Flag>` environment-variable form over
hand-editing: both produce the correct section name and casing, and the environment form is not
subject to `config.json` schema validation at all.

Every flag the platform declares is declared exactly once, as data, in `feature-flags.json` at the
repository root. A Roslyn source generator (`tools/BotNexus.SourceGenerators`) turns that file into
the `FeatureFlags` inventory at compile time, which is what lets the tooling tell an
unrecognised flag from a real one. Because the inventory is generated rather than hand-maintained,
a flag cannot be declared in two places, misspelled at a call site, or exist without an owner and a
description: a duplicate or a missing required field fails the build with diagnostic `BNFF001`, and
a misspelled flag at a call site is an undefined member rather than a silent `false`.

To add a flag, add an entry to `feature-flags.json` and rebuild - there is no second place to edit:

```json
{
  "featureName": "MyNewFlag",
  "description": "What turning this on changes, in operator terms.",
  "owner": "your-github-handle",
  "dateAdded": "2026-08-14",
  "defaultState": false,
  "dateRetired": null
}
```

Setting `dateRetired` marks the flag `[Obsolete]`, so every remaining call site becomes a build
warning until the gated code is removed. A live flag older than 90 days raises `BNFF003` naming the
flag and its owner, prompting a retire-or-renew decision; set `"ignoreFlagAge": true` for a flag
that is genuinely meant to endure. The current inventory:

| Flag | Default | Effect |
|------|---------|--------|
| `GatewayDevOriginEnforcement` | off | Enforces the browser `Origin` header on keyless (dev-mode) requests, protecting the auto-granted `gateway-dev` admin identity from DNS-rebind and CSRF. See [Dev-Mode Origin Guard](./features/dev-origin-guard.md). |

#### Reading and writing flags

```bash
botnexus config get FeatureManagement.GatewayDevOriginEnforcement
botnexus config set FeatureManagement.GatewayDevOriginEnforcement true
```

#### Absence is an unstated decision, not a setting

A flag missing from `config.json` is not distinguishable, by reading the file, from one that was
deliberately turned off - both evaluate identically at runtime. `botnexus doctor config` therefore
reports every declared flag that is absent and can seed it with its documented default:

```bash
botnexus doctor config          # report absent flags
botnexus doctor config --yes    # seed them explicitly
```

Seeding is behaviour-preserving: the value written is the default that was already being applied
implicitly. An existing value - including a deliberate `false`, and including the richer
`EnabledFor` filter form - is never overwritten.

`doctor config` also reports any key under `FeatureManagement` that matches no declared flag. This
is usually a typo: a misspelled `GatewayDevOriginEnforcment` evaluates as *absent*, so the feature
silently stays at its default while the setting appears to have been applied. Such keys are
reported but never removed automatically, since one may belong to an extension.

When a declared flag is absent at evaluation time, the gateway logs a warning once at startup
naming the flag and the default applied, so the effective state is observable without reading
source.

---

### Configuration store (SQLite)

A SQLite-backed configuration store can sit alongside `config.json` at `config.sqlite` in the same
directory. Use `botnexus config get`, `botnexus config set`, and the purpose-built provider and agent
commands to manage configuration. Do not hand-edit a generated compatibility projection to repair
drift between backends.

**Current read behavior:** the runtime configuration pipeline adds compatibility JSON first and
SQLite second. SQLite wins for keys it supplies; a key missing from SQLite can still come from JSON.
This is not yet a SQLite-only runtime cutover. A populated store can therefore differ from the
configuration the runtime obtains by combining both sources.

| State | Runtime behavior |
|-------|------------------|
| No `config.sqlite` | File-only platform configuration. |
| `config.sqlite` present | SQLite values override matching JSON keys; JSON can supply missing keys. |

A settings snapshot is not a parity check. It reads through the canonical writer: a populated SQL
store supplies that document, with a JSON fallback when no populated store document is available.
It does not capture the full blended runtime configuration.

Each committed SQLite mutation advances a revision in the same transaction as its changed keys. A
running gateway checks that revision once per second and reloads one complete store snapshot when it
advances, so `IOptionsMonitor` consumers observe canonical writes without a restart. Repeated checks
of the same revision are coalesced. If a newer snapshot cannot be read or materialised, the gateway
keeps the last-known-good values and retries on a later check; JSON file activity is not used as the
SQLite reload authority.

#### Enabling and inspecting the store

Create a store explicitly, then restart the gateway for the newly created store to take effect:

```bash
botnexus config store enable
botnexus config store status
```

`enable` imports the **raw** JSON document rather than a bound object, preserving explicit `null`
values separately from missing keys. `status` reports whether a store exists and its entry count.
An empty store contributes no keys, so JSON can still supply all values. Neither a status report
nor a successful ordinary edit proves that the two complete documents agree. Targeted edits apply
their changes to registered backends while preserving unrelated drift.

#### Checking and reconciling complete documents

These commands do not retire compatibility JSON or change the runtime read order.

Start with read-only inspection:

```bash
botnexus config store parity
botnexus config store reconcile
```

`parity` independently reads the complete SQL and compatibility documents. Its fixed output contains
status, backend availability, and aggregate difference counts, not configuration keys, values,
paths, hashes, or exception details. It does not initialize, migrate, repair, or reconcile stores.
Parity inspection and reconciliation preview use SQLite read-only access to include committed
write-ahead-log (WAL) data. They do not change configuration values, schema, or revision; migrate
stores; or narrow permissions. SQLite may create or update WAL/shared-memory (SHM) coordination
bookkeeping, so read-only inspection does not promise unchanged sidecar bytes. The two backends
are not read as one atomic snapshot; concurrent writes can change the result.

Inspection is bounded: compatibility JSON is limited to 4 MiB (4,194,304 bytes), SQL to 10,000 rows
and 4 MiB of aggregate UTF-8 key-path and value data, and document depth to 32. Oversized or overly
deep input is unreadable for parity and refused for reconciliation. These are inspection limits,
not general configuration-write limits; other validation limits also apply. See
[CLI reference](cli-reference.md#config-store) for the limit details.

| Exit code | Meaning |
|-----------|---------|
| `0` | `clean`: both documents were readable and equivalent. |
| `2` | `drift`: both were readable and differed. |
| `1` | `unreadable`: at least one backend could not be inspected safely. |
| `3` | Not compared: `disabled`, `absent`, or `sql-only`. Parity is not established. |

`sql-only` means SQL was readable but the compatibility document was absent. It does **not** mean
`clean`, and is not evidence that deleting either backend is safe.

`reconcile` previews a complete union without changing configuration. Shared leaf conflicts keep
the SQL value. Compatibility-only fields, including unknown fields and explicit nulls, are imported
when the complete result can be represented and validated safely. Unsafe shapes, ambiguous keys,
unsupported schema, or failed safety checks cause refusal rather than a best-effort merge.

Before applying, make independent, recoverable backups of both backends. Configuration can contain
secrets: protect those backups and do not paste their contents into reports. A JSON-only backup is
not a backup of SQL-only values. Use a SQLite-aware backup procedure that includes committed
write-ahead-log data; copying only the main database file while it is active is not sufficient.

After reviewing the preview and securing those backups, explicitly request persistence:

```bash
botnexus config store reconcile --apply
botnexus config store parity
```

Apply rechecks the backend state and validates the complete candidate through the canonical guarded
writer. A stale or unsafe candidate is refused. Writes to JSON and SQLite are **not one cross-store
transaction**. An I/O failure or interruption can leave partial persistence; inspect parity and
backend availability before deciding how to recover or retry. Do not assume a failed command rolled
back both stores.

#### Before disabling a backend or retiring compatibility data

`botnexus config store disable` deletes the SQLite store without a confirmation prompt. It does not
first reconcile or export SQL-only values. After restart, configuration comes from the remaining
JSON file. Do not treat deletion as a safe rollback: SQL-only values and differing SQL values can be
lost from the active configuration.

Before any intentional backend removal, resolve drift through the supported reconciliation path,
check parity again while configuration is stable, and retain independently recoverable backups.
A clean comparison is only evidence about those documents at inspection time; it does not prove a
backup can be restored or authorize JSON retirement. The future SQLite-first target is separate
from the current blended runtime behavior. These commands do not perform that cutover.

> **Removed flags.** `ConfigStoreAuthoritative` was replaced by provider order, and
> `ConfigStoreShadowMigration` and its old verification harness were removed. Those flags
> are not controls for the explicit parity and reconciliation commands described above.

---

### Agents: agent definitions and `agents.defaults`

The `agents` section is a dictionary keyed by **agent id**. One reserved key, `defaults`, holds the
declared world-level defaults; every other key defines a named agent. `PlatformConfigAgentSource` uses each agent's configuration without merging that defaults block. Declaring a default does not prove it reaches the runtime descriptor; see the [heartbeat inheritance limitation](cron-and-scheduling.md#heartbeat-ownership-and-configuration).

```bash
botnexus config set agents.defaults.toolIds '["read","write","shell"]'
botnexus config set agents.defaults.toolTimeoutSeconds 300
botnexus config set agents.assistant.displayName Assistant
botnexus config set agents.assistant.provider copilot
botnexus config set agents.assistant.model gpt-4.1
botnexus config set agents.assistant.toolIds '["read","write","web_search"]'
botnexus config set agents.assistant.enabled true
```

#### `agents.defaults` properties

Backed by `AgentDefaultsConfig`. These are the declared keys, not a guarantee of effective runtime inheritance. The source limitation described above applies.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `toolIds` | array | `null` | Default tool ids inherited by agents that do not set their own `toolIds` |
| `toolTimeoutSeconds` | int? | `300` | Default per-tool timeout in seconds. Five minutes accommodates tools that wait on another agent while still bounding genuinely stuck calls |
| `memory` | object | `null` | Default memory configuration inherited by agents |
| `heartbeat` | object | `null` | Declared defaults object; see [current heartbeat ownership and inheritance limits](cron-and-scheduling.md#heartbeat-ownership-and-configuration) before relying on it |
| `fileAccess` | object | `null` | Default file access policy inherited by agents |

#### Inheritance policies

Every per-agent property declares how it behaves when the same property is set at more than one
layer. The declaration lives on the property itself as `[ConfigInheritance(...)]` and is enforced by
an architecture test, so a new property cannot be added without stating its layering behaviour.

This matters because the failure it prevents is silent. Before the declaration existed, a property
nobody remembered to handle in the merge code simply took the agent-local value and discarded the
inherited one, and nothing distinguished that from a property that was deliberately agent-local. An
operator would set a default, see it ignored, and have no error to read.

| Policy | Behaviour | Choose it when |
|--------|-----------|----------------|
| `ScalarOverride` | Child value replaces the parent value | A single value stands alone - a number, string, bool, or enum |
| `DeepMerge` | Nested object merged member-by-member | A child should be able to set one member of a block and inherit the rest |
| `ReplaceAsUnit` | Whole value replaced atomically | The value is only coherent as a complete set, so a partial merge would be wrong or unsafe |
| `KeyedMerge` | Dictionary merged by key | Each key is an independently-owned subtree |
| `LocalOnly` | Never inherited | The property identifies this specific instance; a shared value would be wrong by construction |
| `RuntimeOnly` | Not operator-authored | The runtime populates it, so layering never applies |
| `Custom` | Named strategy | Nothing above describes it; requires a strategy name |

`LocalOnly`, `RuntimeOnly` and `Custom` must record a justification or strategy name, because each
asserts a deliberate exception that a future reader cannot verify from the policy name alone.

**Security boundaries use `ReplaceAsUnit`, and the reason is not style.** `fileAccess`, `toolPolicy`,
`sessionAccess` and `conversationAccess` each bound what an agent may reach. If they were deep-merged,
an agent's deliberately narrow allowlist would be unioned with a broader inherited one and the agent
would end up with access neither layer authorised. The drift is silently permissive, which is the
worst direction for it to fail. The same reasoning applies to `shellCommand`: it is an ordered argv
array, and merging two command lines element-wise yields an executable with arguments from neither.

`isolationOptions` is `ReplaceAsUnit` for a related reason - the block is interpreted by whichever
strategy `isolationStrategy` names, so merging options written for one strategy into another produces
a combination no operator ever authored.

::: tip Declaration, not implementation
A policy states what *should* happen. The merge engine reads it to decide what *does* happen.
Where the two disagree, that is a defect in the engine, not a reason to relabel the property.
:::

#### How the layers resolve

The shared inheritance engine executes the declared policies against a stack of layers, lowest
precedence first. For agents that stack is `agents.defaults`, then the individual agent block.

The engine reads the **raw configuration document**, not a bound object. That is not an
implementation detail: binding to a typed object collapses "the key was absent" and "the key was set
to `null`" into an identical null field, and those two mean opposite things.

| In the child layer | Means | Result |
|---|---|---|
| Key absent | "inherit from the layer above" | The parent's value is used |
| Key present, value `null` | "suppress the inherited value" | No value, and the parent's is *not* restored |
| Key present with a value | "override" | The child's value is used |

This distinction is preserved end to end, including through the SQLite configuration store, because a
relational `NULL` column cannot express it either.

**Explicit falsy values are decisions, not absences.** `false`, `0`, `""`, `[]` and `{}` set in a
child layer all override an inherited value. A merge written as `child ?? parent`, or one that skips
a value equal to its type default, silently discards every one of them - an operator who sets
`enabled: false` gets the inherited `true` and no error.

**Inherited values are never copied into the child.** The engine does not write to any input layer
and never materialises a value no layer supplied. Two consequences matter: an inherited secret stays
in the layer that owns it rather than being duplicated into each agent block, and a child that
inherits a value keeps tracking that value when the default later changes, instead of being frozen
against the value that happened to be current when it was last saved.

#### Provenance and validation

The engine records which layer supplied each effective property. That drives the inherited/override
indicators in the configuration UI, and it changes what a validation error can tell you:

```
heartbeat.intervalMinutes (from layer 'agents.defaults'): must be greater than zero
```

Without the layer name, an operator reads that the property is invalid, inspects their own agent
block, finds nothing wrong, and is stuck - because the offending value came from the shared defaults
layer. Naming both coordinates turns the hunt into a single edit.

#### Per-agent properties

Backed by `AgentDefinitionConfig`. Every key below is a real, bound property. The `Declared policy`
column records the intended defaults redesign, but it is not active runtime inheritance: current
`PlatformConfigAgentSource` uses each named agent block exactly as authored. Code defaults still
apply where the property description says so.

| Property | Type | Default | Declared policy (not active) | Description |
|----------|------|---------|----------|-------------|
| `provider` | string | `null` | `ScalarOverride` | Provider name (for example `copilot`) |
| `displayName` | string | `null` | `LocalOnly` | Human-readable display name shown for this agent in clients |
| `emoji` | string | `null` | `LocalOnly` | Optional emoji shown alongside the agent name |
| `description` | string | `null` | `LocalOnly` | Description of the agent's purpose. Human-owned - written once at registration and never rewritten by the agent |
| `summary` | string | `null` | `LocalOnly` | Agent-maintained account of what the agent is *currently* doing. Written by the agent itself through `update_agent`, and only for its own id - a cross-agent summary write is refused with a policy denial. Length is bounded by `gateway.agentSummary.maxLength` (default 500); a longer summary is refused rather than truncated. When unset the field is omitted from every projection entirely |
| `model` | string | `null` | `ScalarOverride` | Model identifier (for example `gpt-4.1`) |
| `allowedModels` | array | `null` | `ReplaceAsUnit` | Model ids this agent may use. Null or an empty list means unrestricted within the provider allowlist. A non-empty list also governs per-run and per-conversation overrides: `/model` and the conversation override API reject models outside it, and an older forbidden stored override is ignored at runtime in favor of the agent default |
| `toolIds` | array | `null` | `ReplaceAsUnit` | Tool identifiers this agent has access to |
| `toolTimeoutSeconds` | int? | inherits | `ScalarOverride` | Per-tool timeout in seconds for this agent |
| `subAgents` | array | `null` | `ReplaceAsUnit` | Agent ids this agent can call as sub-agents |
| `subAgentRoles` | array | `null` | `ReplaceAsUnit` | Role names this agent can converse with (role-based grants for `agent_converse`) |
| `isolationStrategy` | string | `null` | `ScalarOverride` | Isolation strategy name (for example `in-process`) |
| `isolationOptions` | object | `null` | `ReplaceAsUnit` | Strategy-specific isolation options |
| `cacheRetention` | string | `null` | `ScalarOverride` | Prompt-caching retention policy. Null means the provider default (short) |
| `thinking` | string? | `null` | `ScalarOverride` | Agent-level default reasoning level (see the canonical [ThinkingLevel values](internals/07-thinking-levels.md#thinkinglevel-enum)). Agent layer of the three-layer model/thinking/context override stack; `null` inherits the model default. An unsupported value causes the agent to be skipped at config load with a warning |
| `contextWindow` | int? | `null` | `ScalarOverride` | Agent-level default context-window size in tokens. Same override stack; validated against the model's advertised sizes |
| `maxConcurrentSessions` | int? | `null` | `ScalarOverride` | Maximum concurrent sessions for this agent |
| `metadata` | object | `null` | `KeyedMerge` | Agent-level metadata |
| `enabled` | bool | `true` | `ScalarOverride` | Whether this agent is enabled and available for routing |
| `kind` | string | `Named` | `LocalOnly` | Only `Named` is accepted from config. `SubAgent` is rejected - sub-agents are runtime-only |
| `memory` | object | `null` | `DeepMerge` | Memory system configuration for this agent |
| `soul` | object | `null` | `DeepMerge` | Soul session lifecycle configuration |
| `heartbeat` | object | `null` | `DeepMerge` | Heartbeat polling configuration |
| `dateTimeInjection` | object | `null` | `DeepMerge` | Datetime injection override for this agent |
| `sessionAccess` | object | `null` | `ReplaceAsUnit` | Session access configuration for this agent's session tool |
| `conversationAccess` | object | `null` | `ReplaceAsUnit` | Conversation access configuration for this agent's conversation tool |
| `fileAccess` | object | `null` | `ReplaceAsUnit` | File access policy for this agent's file tools |
| `shellCommand` | array | `null` | `ReplaceAsUnit` | Custom shell command array overriding the gateway-level shell. Element `[0]` is the executable; the agent's command string is appended last |
| `skills` | object | enabled | See skills guide | Core skills settings; also supported under `agents.defaults.skills`. See [Core skills](./extensions/skills.md) for gates and automatic legacy migration |
| `extensions` | object | `null` | `KeyedMerge` | Configuration for optional extensions, keyed by extension id |
| `toolPolicy` | object | `null` | `ReplaceAsUnit` | Tool policy overrides for this agent |

See [Agent Settings Reference](./user-guide/configuration.md#agent-settings-reference) in the user guide
for the nested `memory.*`, `soul.*`, `sessionAccess.*`, `toolPolicy.*` and `fileAccess.*` keys.

> **No `named` sub-dictionary, and no iteration limits.** Agents are keyed directly under `agents`;
> there is no `agents.named` wrapper. There is likewise no `maxToolIterations`, `maxRepeatedToolCalls`,
> `contextWindowTokens`, `enableMemory`, `disallowedTools`, `disabledSkills`, `systemContext`, `systemPrompt`,
> `workspace`, `timezone` or `cronJobs` key on an agent - none of those bind to anything. Use
> `toolIds` to grant tools (an omitted tool is simply not granted), `toolPolicy.denied` to block one
> outright, `agents.<id>.skills` for skills, `soul.timezone` for the agent's
> timezone, `memory.enabled` for memory, `contextWindow` for the window size, and the top-level `cron`
> section for scheduled jobs.

#### Agent loop safety limits

Per-turn tool execution is bounded by the per-tool timeout above (`toolTimeoutSeconds`, default 300 s),
which is the only agent-loop limit exposed through `config.json`. Cross-agent runaway protection is
separate and lives under the agent-exchange budget (turn budgets, daily caps and a loop-detection
cooldown), not under `agents`.

---

### Providers: `Dictionary<string, ProviderConfig>`

Dictionary mapping provider-instance names to `ProviderConfig` objects. Keys are case-insensitive model-registry identities; they are not extension folder names. Built-in LLM providers are registered directly in `Program.cs`.

```json
{
  "providers": {
    "github-copilot": { "apiKey": "auth:github-copilot" },
    "openai": { "apiKey": "auth:openai" },
    "anthropic": { "apiKey": "auth:anthropic" },
    "my-compatible-endpoint": {
      "baseUrl": "http://localhost:8000/v1",
      "apiKey": "auth:compatible-endpoint",
      "chat": {
        "api": "openai-compat",
        "models": ["my-model"]
      }
    }
  }
}
```

The provider-instance key is what an agent stores in `agents.<id>.provider`. `api` selects the registered wire contract; it does not name an account. `apiKey` can hold a literal credential or an `auth:<entry>` reference. Keep credentials under providers, not agents.

Named compatible endpoints can coexist because each entry explicitly supplies its endpoint, credential reference, API contract and model list. That does not make arbitrary names complete instances of a built-in provider. In particular, Copilot login, discovery and diagnostics target the canonical `github-copilot` instance. See [GitHub Copilot accounts and aliases](providers/github-copilot.md#accounts-provider-instances-and-the-copilot-alias).

#### ProviderConfig: Common Properties

The current common fields are `enabled`, `apiKey`, `baseUrl`, `streamIdleTimeoutMs`, and the nested `chat` and `embeddings` capability objects. Deprecated flat chat fields remain readable during migration and are listed in the [canonical field table](#canonical-shape), but nested capability fields take precedence per field. Retired authentication-mode, API-base, provider-timeout, retry-count, and OAuth-client-id fields are not properties on the current `ProviderConfig`.

#### Copilot Provider: Supported Models

The Copilot provider exposes **31 registered models** organized by API format. The table below is
generated from the built-in registrations in `CopilotModelCatalog.cs` (Copilot provider package); `botnexus provider list --provider
github-copilot` prints the same set from the live registry, which is the authority if the two ever
disagree. **Extra-high** marks a model that accepts the `xhigh` thinking level.

##### Claude Models (Anthropic Messages API)
| Model ID | Name | Reasoning | Extra-high | Context | Max Output | Input Types |
|---|---|---|---|---|---|---|
| `claude-haiku-4.5` | Claude Haiku 4.5 | **Yes** | No | 144K | 32K | text, image |
| `claude-opus-4.5` | Claude Opus 4.5 | **Yes** | No | 160K | 32K | text, image |
| `claude-opus-4.6` | Claude Opus 4.6 | **Yes** | **Yes** | 200K | 64K | text, image |
| `claude-opus-4.8` | Claude Opus 4.8 | **Yes** | **Yes** | 200K | 64K | text, image |
| `claude-opus-5` | Claude Opus 5 | **Yes** | **Yes** | 200K | 64K | text, image |
| `claude-sonnet-4` | Claude Sonnet 4 | **Yes** | No | 216K | 16K | text, image |
| `claude-sonnet-4.5` | Claude Sonnet 4.5 | **Yes** | No | 144K | 32K | text, image |
| `claude-sonnet-4.6` | Claude Sonnet 4.6 | **Yes** | No | 200K | 32K | text, image |

##### GPT Models (OpenAI Completions API)
| Model ID | Name | Reasoning | Extra-high | Context | Max Output | Input Types |
|---|---|---|---|---|---|---|
| `gpt-4o` | GPT-4o | No | No | 128K | 4K | text, image |
| `gpt-4.1` | GPT-4.1 | No | No | 128K | 16K | text, image |

##### GPT-5 Models (OpenAI Responses API)
| Model ID | Name | Reasoning | Extra-high | Context | Max Output | Input Types |
|---|---|---|---|---|---|---|
| `gpt-5` | GPT-5 | **Yes** | No | 128K | 128K | text, image |
| `gpt-5-mini` | GPT-5-mini | **Yes** | No | 264K | 64K | text, image |
| `gpt-5.1` | GPT-5.1 | **Yes** | No | 264K | 64K | text, image |
| `gpt-5.1-codex` | GPT-5.1-Codex | **Yes** | No | 400K | 128K | text, image |
| `gpt-5.1-codex-max` | GPT-5.1-Codex-max | **Yes** | No | 400K | 128K | text, image |
| `gpt-5.1-codex-mini` | GPT-5.1-Codex-mini | **Yes** | No | 400K | 128K | text, image |
| `gpt-5.2` | GPT-5.2 | **Yes** | **Yes** | 264K | 64K | text, image |
| `gpt-5.2-codex` | GPT-5.2-Codex | **Yes** | **Yes** | 400K | 128K | text, image |
| `gpt-5.3-codex` | GPT-5.3-Codex | **Yes** | **Yes** | 400K | 128K | text, image |
| `gpt-5.4` | GPT-5.4 | **Yes** | **Yes** | 400K | 128K | text, image |
| `gpt-5.4-mini` | GPT-5.4 mini | **Yes** | **Yes** | 400K | 128K | text, image |
| `gpt-5.5` | GPT-5.5 | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-5.6` | GPT-5.6 | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-5.6-luna` | GPT-5.6 Luna | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-5.6-sol` | GPT-5.6 Sol | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-5.6-terra` | GPT-5.6 Terra | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-6-astra` | GPT-6 Astra | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-6-luna` | GPT-6 Luna | **Yes** | **Yes** | 922K | 128K | text, image |
| `gpt-6-sol` | GPT-6 Sol | **Yes** | **Yes** | 922K | 128K | text, image |

The GPT-6 model pages describe a 1,050,000-token total context composed of up to 922,000 input tokens and 128,000 output tokens. The registry's **Context** column records the maximum input budget rather than adding input and output together.

##### Gemini Models (OpenAI Completions API)
| Model ID | Name | Reasoning | Extra-high | Context | Max Output | Input Types |
|---|---|---|---|---|---|---|
| `gemini-2.5-pro` | Gemini 2.5 Pro | No | No | 128K | 64K | text, image |
| `gemini-3-flash-preview` | Gemini 3 Flash | **Yes** | No | 128K | 64K | text, image |
| `gemini-3-pro-preview` | Gemini 3 Pro Preview | **Yes** | No | 128K | 64K | text, image |
| `gemini-3.1-pro-preview` | Gemini 3.1 Pro Preview | **Yes** | No | 128K | 64K | text, image |

##### Grok Models (OpenAI Completions API)
| Model ID | Name | Reasoning | Extra-high | Context | Max Output | Input Types |
|---|---|---|---|---|---|---|
| `grok-code-fast-1` | Grok Code Fast 1 | **Yes** | No | 128K | 64K | text |

> **Not available through Copilot.** Earlier revisions of this page listed `gpt-4o-mini`, `o1`,
> `o1-mini`, `o3`, `o3-mini` and `o4-mini` under the Copilot provider. None of them is registered
> for `github-copilot`; selecting one fails model resolution. `o3` and `o4-mini` are registered for
> the **`openai`** provider only - reach them with an explicit `openai/o3` style model reference.

**Configuration Example:**

```bash
botnexus config set providers.copilot.defaultModel claude-opus-4.6
botnexus config set agents.analyst.model gpt-4o
botnexus config set agents.analyst.provider copilot
botnexus config set agents.researcher.model gpt-5.4
botnexus config set agents.researcher.provider copilot
botnexus config set agents.coder.model claude-opus-4.6
botnexus config set agents.coder.provider copilot
```

**Key Points:**
- **Single Provider**: All Copilot models route through the Copilot provider
- **Model-Aware Routing**: Request model determines which API format handler is used
- **Headers Applied Automatically**: Each model definition includes Copilot-specific headers
- **API Format**: Claude models use Anthropic Messages API; GPT models use OpenAI Completions or Responses API
- **Reasoning Support**: Models marked **Yes** support extended thinking/reasoning modes

---

#### Copilot Provider (OAuth Device Code Flow)

Run the supported login command before using a Copilot agent:

```bash
botnexus provider setup --provider github-copilot
```

The command performs the device-code flow immediately, saves or replaces the canonical `github-copilot` entry in `auth.json`, and writes `providers.github-copilot.apiKey` as `auth:github-copilot` through the active configuration backend. Agents do not trigger login on first use. The gateway refreshes an expiring stored OAuth session when the retained credential permits it.

`copilot` is a model-registry alias for `github-copilot`, not another account. Named independently authenticated built-in Copilot instances are planned but not implemented; use separate BotNexus homes/gateways if two subscriptions must remain isolated. See the [Copilot provider guide](providers/github-copilot.md#accounts-provider-instances-and-the-copilot-alias).

**Copilot API Headers:**

The Copilot API requires client-identity headers, which are applied automatically. BotNexus uses the GitHub Copilot app's identity:

```text
User-Agent: copilot/<harness-version> (<platform> unknown) term/unknown client/github/autopilot
Editor-Version: github/autopilot/<app-version>
Copilot-Integration-Id: copilot-developer-app
Copilot-Harness-Id: copilot-sdk
```

These headers identify the client to the Copilot API and enable proper rate limiting and routing. See [Client identity](providers/github-copilot.md#client-identity).

---

#### OpenAI Provider

Use the setup wizard so the API key is entered at a secret prompt rather than exposed in shell history:

```bash
botnexus provider setup --provider openai
```

The wizard writes the built-in `openai` provider instance and its selected default model. See the [OpenAI provider guide](providers/openai.md) for credential resolution and registered model IDs.

#### Anthropic Provider

Use the setup wizard so the API key is entered at a secret prompt rather than exposed in shell history:

```bash
botnexus provider setup --provider anthropic
```

The wizard writes the built-in `anthropic` provider instance and its selected default model. See the [Anthropic provider guide](providers/anthropic.md) for credential resolution and registered model IDs.


---

### Channels

The top-level `channels` object is a dictionary keyed directly by channel id; there is no
`channels.instances` wrapper. `ChannelConfig` centrally models only `type`, `enabled`, and an optional
`settings` dictionary. Adapter-specific objects, arrays, numbers, booleans, credentials, and routing fields
are preserved verbatim through `AdditionalSettings` so an unrelated typed write cannot erase them.

```json
{
  "channels": {
    "telegram": { ... },
    "serviceBus": { ... },
    "signalr": { ... }
  }
}
```

| Common field | Type | Default | Description |
|---|---|---|---|
| `type` | string? | channel key | Optional adapter type override. |
| `enabled` | bool | `true` | Whether the channel entry is enabled. Individual adapters may define a different enablement contract; follow the channel page. |
| `settings` | object? | `null` | Optional adapter-specific settings dictionary. Most shipped adapters bind their fields directly from the channel object instead. |
| Additional fields | any JSON shape | — | Adapter-owned fields preserved verbatim by the platform configuration model. |

#### Telegram Channel

**Folder:** `extensions/channels/telegram/`

The Telegram adapter binds directly from the `channels:telegram` section. The real option names come from `TelegramGatewayOptions`:

```bash
botnexus config set channels.telegram.botToken 123456789:ABCdefGHijKlmnoPQRstuvWXYZ
botnexus config set channels.telegram.agentId my-agent
botnexus config set channels.telegram.allowedUserIds '[12345,67890]'
botnexus config set channels.telegram.allowedChatIds '[]'
```

#### Agent 365 Channel

**Folder:** `extensions/channels/agent365/`

The Agent 365 adapter bridges the Microsoft 365 Agents SDK `Activity` protocol to BotNexus (Register
tier). It binds directly from the `channels:agent365` section. The real option names come from
`Agent365GatewayOptions`. See
[docs/extensions/agent365.md](extensions/agent365.md) for the full surface and the Microsoft.Agents.*
package / Microsoft.Extensions.* pin design note, and
[docs/features/agent365-onboarding.md](features/agent365-onboarding.md) for tenant prerequisites,
licensing, and blueprint provisioning.

```bash
botnexus config set channels.agent365.clientId '${AGENT365_CLIENT_ID}'
botnexus config set channels.agent365.clientSecret '${AGENT365_CLIENT_SECRET}'
botnexus config set channels.agent365.tenantId '${AGENT365_TENANT_ID}'
botnexus config set channels.agent365.channelServiceEndpoint https://smba.trafficmanager.net/amer/
botnexus config set channels.agent365.agentId my-agent
botnexus config set channels.agent365.inboundRoute /agent365/messages
```

| Key | Required | Description |
|-----|----------|-------------|
| `clientId` | yes | Entra application (client) ID of the registered Agent 365 app. |
| `clientSecret` | yes | Entra app client secret (sensitive) for outbound Activity replies. |
| `tenantId` | no | Entra tenant ID. Omit for multi-tenant apps. |
| `channelServiceEndpoint` | no | Base URL outbound activities post to. Defaults to the inbound activity's `serviceUrl`. |
| `agentId` | yes | BotNexus agent ID inbound messages route to. |
| `inboundRoute` | no | HTTP route the message endpoint is hosted on. Defaults to `/agent365/messages`. |


---

### Gateway: GatewayConfig

Gateway HTTP server settings. For heartbeat configuration and its relationship to system cron jobs, see [Heartbeat ownership and configuration](cron-and-scheduling.md#heartbeat-ownership-and-configuration).


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Host` | string | `0.0.0.0` | Bind address (0.0.0.0 = all interfaces, 127.0.0.1 = localhost) |
| `Port` | int | 5005 | Listen port for gateway server |
| `ApiKey` | string | null | Optional API key for authentication (recommended for production) |
| `DefaultAgent` | string | null | Default agent name if message has no agent metadata |
| `DefaultTimezone` | string | null | Server-wide default IANA timezone ID (for example `America/Los_Angeles`) used when an agent has no `soul.timezone` of its own. It is the third rung of the injected-datetime chain — agent `dateTimeInjection.timezone`, then the world-level `dateTimeInjection.timezone`, then this, then UTC — and it is also what seeds a new agent's timezone when one is created through the `create_agent` tool. A blank or unrecognised zone id falls back to UTC rather than failing the turn. |
| `BroadcastWhenAgentUnspecified` | bool | false | If true, route to all agents when agent not specified |
| `WalCheckpointIntervalMinutes` | int | 30 | Minutes between periodic PASSIVE SQLite WAL checkpoints. A TRUNCATE checkpoint also runs on graceful shutdown. Keeps the write-ahead log from growing unbounded on long-lived stores. |
| `SessionsDirectory` | string | null | Directory holding session transcripts and the session store database. Setting this and leaving `SessionStore.Type` unset selects the `File` store. |
| `SessionStore.Type` | string | _(inferred)_ | Session store backend: `InMemory`, `File`, or `Sqlite`. When unset it resolves to `File` if `SessionsDirectory` is set, otherwise `Sqlite` - `InMemory` is never chosen implicitly because it loses all data on restart. Any other value fails startup validation. |
| `SessionStore.FilePath` | string | null | Directory used by the `File` store. **Required** when `Type` is `File`; startup fails without it. A relative path resolves against the writable data directory (`BOTNEXUS_DATA_DIR` when set), so the store still lands on a writable volume when the config directory is mounted read-only. |
| `SessionStore.ConnectionString` | string | null | SQLite connection string used by the `Sqlite` store. When unset, defaults to `sessions.sqlite` in the writable data directory. Treated as a secret: redacted in config reads and in the portal. |
| `TranscriptExport.RedactSecrets` | bool | false | When true, exported session transcripts are passed through the transcript secret redactor so recognised credential shapes are replaced with a placeholder before the transcript leaves the process. Off by default so export output stays byte-identical to historical behaviour unless an operator opts in. Render-time only — never changes what is persisted to the session store. |
| `RateLimit.RequestsPerMinute` | int | 300 | Maximum requests per client per window |
| `RateLimit.WindowSeconds` | int | 60 | Window size in seconds for request counting |
| `RateLimit.MaxEntries` | int | 10000 | Maximum distinct client windows tracked in memory. Bounds the per-client dictionary so a flood of distinct client keys cannot exhaust gateway memory. When full, stale entries are pruned then a non-actively-limiting window is evicted; if none can be freed the request is rejected with 429. Actively rate-limited windows are never evicted (a flood cannot clear an attacker's own throttle). A non-positive value disables the cap. |
| `SignalR.MaximumReceiveMessageSizeBytes` | long | 10485760 (10 MB) | Maximum size of a single inbound SignalR hub frame. Non-positive values fall back to the default. |
| `SignalR.MaximumParallelInvocationsPerClient` | int | 10 | Maximum hub method invocations a single connection may run in parallel. Non-positive values fall back to the default. |
| `SignalR.StreamBufferCapacity` | int | 10 | Maximum items buffered for client upload streams before processing blocks. Non-positive values fall back to the default. |
| `SecretRedaction.Patterns` | string[] | _(none)_ | Additional operator-supplied .NET regular expressions whose matches are replaced with `[REDACTED]`. Applied **in addition to** the built-in credential patterns — never instead of them. Validated at startup. |
| `SecretRedaction.MatchTimeoutMilliseconds` | int | 100 | Per-pattern match timeout for operator patterns, so a catastrophic-backtracking expression cannot hang the logging path. Must be greater than zero. |
| `MaxCallChainDepth` | int | 10 | Maximum allowed depth for cross-agent and sub-agent call chains. A chain that would exceed this depth is refused rather than extended, so a delegation cycle cannot recurse without bound. |
| `CrossAgentTimeoutSeconds` | int | 120 | Maximum duration, in seconds, for a cross-agent prompt call before it times out. |
| `AgentConversationMaxDepth` | int | 3 | Maximum depth for `agent_converse` call chains. A value of zero or less falls back to the built-in default rather than disabling the guard. |
| `AutoReplayInterruptedTurns` | bool | false | When true, the gateway automatically re-dispatches the last user message from interactive sessions interrupted by an unclean restart. The setting is off by default for conversations with a human participant, which receive a resend notification instead. Agent-only conversations are replayed even when this setting is false because no human is present to resend the message. |
| `MaxAutoReplayAttempts` | int | 2 | Maximum automatic replay attempts for a single interrupted session before falling back to the notification-only path. The counter lives in session metadata, so a message that always crashes the agent cannot produce an infinite replay loop. |
| `EnableProviderRequestLogging` | bool | false | When true, every provider HTTP request and response is logged at **Debug** level for observability. Auth headers (`x-api-key`, `Authorization`, `Proxy-Authorization`) are always redacted by name, and request/response bodies are additionally passed through the shared `SecretRedactor` so leaked keys/tokens are scrubbed. Non-streamed responses also log a best-effort token `usage` summary and elapsed ms. Streaming (`text/event-stream`) responses log status + headers + duration only — the body is never buffered, so streaming is never broken. Off by default; enable only for debugging unexpected provider responses (never at Info in production). |


#### Agent summary bound

`gateway.agentSummary` bounds the agent-maintained `summary` field (see the per-agent
`summary` property above). The summary is projected into the agent listing that every peer reads
before delegating, so an unbounded self-written summary would inflate every other agent's system
prompt. The bound therefore lives on the write seam - one place - rather than at each projection.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `maxLength` | int | 500 | Maximum length, in characters, of an agent-written summary. A longer summary is **refused, not truncated** - a silently cut summary reads as a complete statement and the agent gets no signal that its words were altered. |


#### Trusted per-parent sub-agent budgets

`gateway.subAgents` defines global spawn defaults and ceilings. `parentOverrides` may grant a
specific trusted spawning parent a different timeout policy and optional turn/concurrency limits.
Keys are agent IDs and are matched case-insensitively. Policy selection uses the authenticated
`ParentAgentId` carried by the spawn request; a task, display name, archetype, or mirrored target
cannot select another parent's policy.

```bash
botnexus config set gateway.subAgents.defaultTimeoutSeconds 1800
botnexus config set gateway.subAgents.maxTimeoutSeconds 1800
botnexus config set gateway.subAgents.defaultMaxTurns 30
botnexus config set gateway.subAgents.maxTurnsCeiling 30
botnexus config set gateway.subAgents.advisoryMaxTurns 30
botnexus config set gateway.subAgents.advisoryTimeoutSeconds 1500
botnexus config set gateway.subAgents.maxConcurrentPerSession 5
botnexus config set gateway.subAgents.parentOverrides.farnsworth.defaultTimeoutSeconds 3600
botnexus config set gateway.subAgents.parentOverrides.farnsworth.maxTimeoutSeconds 3600
botnexus config set gateway.subAgents.parentOverrides.farnsworth.defaultMaxTurns 60
botnexus config set gateway.subAgents.parentOverrides.farnsworth.maxTurnsCeiling 90
botnexus config set gateway.subAgents.parentOverrides.farnsworth.maxConcurrentPerSession 8
```

Omitted override fields inherit the global value. Unknown parents use the complete global policy.
Configuration reloads apply to subsequent spawns; running sub-agents retain the policy snapshot
selected when they started. Clamp warning logs include `ParentAgentId` and `PolicyTier` (`global`
or `parent-override`) so operators can audit which authorization tier applied.

Prefer narrower staged tasks over increasing `defaultMaxTurns`, `maxTurnsCeiling`, or timeout values.
The runtime reserves the final turn inside `maxTurns` for one tool-free synthesis attempt when earlier
turns consume the exploratory budget. It also stops exploration before the absolute timeout, reserving
10% of the configured duration (bounded to 100 ms through 30 seconds) for that same attempt; finalization
still uses the original deadline and any response arriving after it is discarded. Larger ceilings add cost and delay without guaranteeing a better
result; split investigation, implementation, and validation into separate sub-agent stages instead.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `subAgents.noProgressEnabled` | bool | false | Enable early finalization using completed tool evidence. Handles without activity visibility retain existing budget behavior. |
| `subAgents.noProgressTurnWindow` | int | 6 | Rolling completed exploratory-turn window. Also requires this many successive turns of unchanged successful tool evidence for the general no-progress rule. Runtime clamps values to 2–64. |
| `subAgents.noProgressRepeatedFailureThreshold` | int | 3 | Matching failing tool sequences on separate turns required inside the window. Idle turns consume window space but do not count as failures. Runtime clamps values to 2–64; a threshold larger than the window cannot trigger this rule. |
| `subAgents.defaultTimeoutSeconds` | int | 600 | Timeout used when a spawn omits or supplies a non-positive timeout. |
| `subAgents.maxTimeoutSeconds` | int | 1800 | Global timeout ceiling. |
| `subAgents.advisoryTimeoutSeconds` | int | 1500 | Effective timeout above which a staging advisory is returned and logged; `0` disables it. The advisory does not change the timeout. |
| `subAgents.defaultMaxTurns` | int | 30 | Turn budget used when omitted. |
| `subAgents.maxTurnsCeiling` | int | 30 | Global turn ceiling. |
| `subAgents.advisoryMaxTurns` | int | 30 | Effective turn budget above which a staging advisory is returned and logged; `0` disables it. The advisory does not change the turn budget. |
| `subAgents.maxConcurrentPerSession` | int | 5 | Global running-child limit per parent session. |
| `subAgents.parentOverrides.<parentAgentId>` | object | none | Trusted partial override of the five budget fields above. |
| `subAgents.workspaceRoot` | string | ` ` (empty) | Temporary root directory under which each sub-agent's isolated workspace is created and later reclaimed. Empty preserves the historical default of `<OS temp>/botnexus-subagent-workspaces`. Supports `~` and environment-variable expansion and is normalized to an absolute path. The gateway (`FileAgentWorkspaceManager`) and the CLI (`botnexus subagent workspace list|prune` plus `doctor`) resolve this through the same shared resolver, so they can never target different directories. |
| `subAgents.completedRecordRetentionMinutes` | int | 15 | How long a finished (completed/failed/killed/timed-out) sub-agent record is kept in memory so `list_subagents` and status queries can still surface a recently-finished run. After the window the record is swept and its timeout source disposed, bounding the manager's registry on a long-lived gateway. `0` or less disables **time-based** eviction; the count cap below still applies. Running records are never evicted. |
| `subAgents.maxRetainedCompletedRecords` | int | 200 | Maximum number of **completed** records retained regardless of age - a burst-spawn backstop so the registry stays bounded even inside the retention window. When exceeded, the oldest completed records are evicted first. `0` or less disables the cap. Running records do not count toward it. |

To enable no-progress detection for subsequent spawns, run
`botnexus config set gateway.subAgents.noProgressEnabled true`. Set it to `false` to disable it.
The detector compares fixed-size digests of normalized tool names and result evidence, including
non-text blocks, not invocation IDs, arguments, or model narration. New successful read evidence resets
the window; identical read evidence does not. Successful write, edit, command, and unknown-tool receipts
cannot prove unchanged underlying work, so they conservatively reset the window every time—even when
their confirmation text is identical. Repeated prose, idle turns, and changing failures alone do not establish no progress. Decisions
wait until all tool results in a turn have arrived, so a later successful result can reset a failing batch.
Oversized tool batches are not classified from truncated evidence.

A no-progress stop requests the existing single tool-free finalization turn without extending either
hard budget. It returns `Failed` with a partial `no_progress` result, preserved tool evidence and actions,
and an unverified summary—even if the finalizer claims success or returns no text. Timeout and caller
kill remain authoritative. This supervisor policy is separate from the agent loop's tool-specific guard.

#### Session warmup (`sessionWarmup`)

`gateway.sessionWarmup` controls session pre-warming and multi-session subscription. Warming a
recently-active session ahead of the next inbound message removes the first-turn latency of
rehydrating its transcript, at the cost of holding those sessions resident.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `true` | Whether session pre-warming and multi-session subscription is enabled. |
| `maxSessionsPerAgent` | int | 10 | Maximum number of sessions pre-warmed per agent. This is the bound on resident sessions, so it is the knob to lower on a memory-constrained host. |
| `retentionWindowHours` | int | 24 | Retention window, in hours, within which a recently-active session is eligible for pre-warming. A session last touched outside this window is not warmed. |
| `collapseChannelContinuations` | bool | `true` | Whether continuation sessions from the same channel are collapsed into one during pre-warming, so a long-running channel conversation does not consume several of the per-agent slots. |

#### Delay tool (`delayTool`)

`gateway.delayTool` bounds the built-in `delay` tool. The ceiling is a clamp, not a rejection - a
longer request is served at the ceiling rather than failing the turn.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `maxDelaySeconds` | int | 1800 (30 min) | Maximum delay, in seconds, an agent may request. Longer requests are clamped to this ceiling. |
| `defaultDelaySeconds` | int | 60 | Delay applied when a request omits a duration. |

#### File watcher tool (`fileWatcherTool`)

`gateway.fileWatcherTool` bounds the built-in `watch_file` tool.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `maxTimeoutSeconds` | int | 1800 (30 min) | Maximum time, in seconds, an agent may wait on a file-watch request. Longer requests are clamped to this ceiling. |
| `defaultTimeoutSeconds` | int | 300 (5 min) | Timeout applied when a request omits one. |
| `debounceMilliseconds` | int | 500 | Debounce interval, in milliseconds, coalescing rapid filesystem events into a single wake. Some editors fire several events per save, so without a debounce one save wakes the agent repeatedly. |

#### Conversation auto-archive (`conversations`)

`gateway.conversations` is the **world-level** conversation retention policy, bound from
`gateway:conversations` and applied by a background service. Per-agent overrides live on the agent's
own `conversationRetention` block; this is the default those overrides inherit.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `autoArchiveEnabled` | bool | `false` | Whether auto-archive runs at the world level. Opt-in: archiving a conversation is a visible change to a user's history, so it is never turned on implicitly. |
| `autoArchiveAfterDays` | int | 30 | Days of inactivity after which a conversation is auto-archived. Zero or negative is treated as disabled, so the interval alone cannot cause archiving. |
| `checkInterval` | TimeSpan | `01:00:00` | How often the retention service scans for conversations to archive. |

#### Agent Exchange (`agentExchange`)

Governs agent-to-agent conversations started with the `agent_converse` tool. Bound from `gateway:agentExchange`.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `AgentExchange.AccessPolicy` | string | `open` | Which agents may initiate conversations with others. `open` lets any registered agent converse with any other; `whitelist` requires the initiator to have the target in its `SubAgentIds` list or a matching `SubAgentRoles` grant. Compared case-insensitively. |
| `AgentExchange.MaxTurnsCeiling` | int | 30 | Upper bound applied to the `maxTurns` argument of a single `agent_converse` call, regardless of the value the agent requests. This is what stops one tool call from driving an unbounded number of provider round-trips — the conversation budget tracker caps exchanges per agent pair, not turns within an exchange. Values below 1 are treated as 1, so a misconfiguration can never disable exchanges entirely. |
| `AgentExchange.MaxInboundQueueDepth` | int | 8 | How many inbound exchanges may **wait** for one agent's single execution slot before further callers are refused with explicit backpressure. An in-process agent runs one turn at a time; without a bound, a busy agent accumulates waiters until each expires on its own caller-side deadline, which is precisely the silent message loss this setting makes visible. The in-flight exchange itself does not count toward the bound — only genuinely blocked callers do. Values below 1 are treated as 1. |
| `AgentExchange.DailyTurnCap` | int | 200 | Maximum total turns per agent pair per calendar day (UTC). Counts **turns**, not exchanges, so one long conversation consumes the same budget as several short ones. Surfaced per pair as `dailyTurnCap` by [`GET /api/exchanges/budget`](api/exchanges.md). |
| `AgentExchange.LoopDetectionWindowSeconds` | int | 60 | Window in seconds within which the same pair re-engaging increments its loop counter. |
| `AgentExchange.LoopThreshold` | int | 3 | Number of rapid re-engagements inside the detection window before a cooldown is triggered. |
| `AgentExchange.CooldownOnLoopDetectSeconds` | int | 300 | Cooldown duration in seconds once a loop is detected. Further exchanges between that pair are refused until it expires. |

See [Agent Exchange](features/agent-exchange.md) for the tool surface and the budget system.

#### SignalR Hub Limits

The gateway registers its SignalR hub with **explicit** transport limits rather than relying on the framework's implicit defaults (32 KB frame size, 1 parallel invocation, 10 stream-buffer items). The defaults below are intentionally bounded: the inbound frame cap is generous enough to carry base64-encoded inline media via `SendMessageWithMedia` (base64 inflates payloads by ~33%) while still preventing a single frame from exhausting server memory, and the parallel-invocation bound limits how much concurrent work one connection can force on the server.

```bash
botnexus config set gateway.signalR.maximumReceiveMessageSizeBytes 10485760
botnexus config set gateway.signalR.maximumParallelInvocationsPerClient 10
botnexus config set gateway.signalR.streamBufferCapacity 10
```

The `signalR` section is optional — when absent, the secure defaults are applied automatically. Any non-positive override is ignored in favour of the default so a misconfiguration can never disable the bound.


#### Session Cleanup

The gateway runs a periodic `SessionCleanupService` that prunes stale sessions. Beyond the base TTL and closed-session retention, it prunes **near-empty cron "noop wake" sessions**: scheduled cron wakes frequently produce a session with only a wake message (and an optional `NO_REPLY`), which accumulate rapidly and bloat `sessions.db` with rows that are never read again. A cron session is treated as a noop when its id is in the `cron:` namespace and it has at most two persisted messages; such sessions are persisted-then-pruned once their `UpdatedAt` is older than `cronNoopRetention`. This never changes wake or persist behaviour — it only deletes stale near-empty cron sessions after the fact.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `sessionCleanup.sessionTtl` | TimeSpan | `1.00:00:00` (24h) | Age after which an idle session is eligible for cleanup. |
| `sessionCleanup.closedSessionRetention` | TimeSpan? | null | If set, sealed sessions older than this window are pruned. |
| `sessionCleanup.cronNoopRetention` | TimeSpan? | `7.00:00:00` (7 days) | Retention window for near-empty cron noop sessions (`cron:` id, ≤ 2 messages). Sessions older than this are pruned. Set to `null` or a non-positive value to disable noop pruning. Configurable via `gateway:sessionCleanup:cronNoopRetention`. |
| `sessionCleanup.maxDiskBytes` | long? | null (disabled) | Optional total disk budget, in bytes, for an agent's sessions directory. **`null`, `0`, or any negative value disables the budget entirely and evicts nothing.** |
| `sessionCleanup.highWaterBytes` | long? | 80% of `maxDiskBytes` | Footprint that enforce-mode eviction reclaims down to before it stops. Values outside `(0, maxDiskBytes]` fall back to the 80% default. |
| `sessionCleanup.diskBudgetMode` | `Warn` \| `Enforce` | `Warn` | `Warn` logs disk pressure and deletes nothing; `Enforce` evicts oldest-first down to `highWaterBytes`. |

##### Session disk budget

Retention is otherwise purely temporal, so a high-volume agent whose sessions are all younger
than every retention window can fill the volume with no pressure signal at all. The optional disk
budget adds a size bound, evaluated on the existing `checkInterval` sweep (no second timer) and
applied **per agent**, matching how sessions are laid out on disk.

**`maxDiskBytes = 0` means DISABLED, not "a zero-byte budget".** This is the single most important
contract on this feature. Upstream OpenClaw parsed `0` as a literal zero-byte budget, so enforce
mode deleted *every* session artifact (openclaw#119422). BotNexus treats `null`, `0`, and negative
alike: the size path returns before any total is even computed and nothing is ever evicted.

Eviction order is tiered and oldest-first within each tier: sealed sessions, then expired, then
suspended. **Active sessions are never evicted by the size path, and neither is any session with an
in-flight agent run** - deleting one would pull the store out from under a running turn. Eviction
stops as soon as the footprint is at or below `highWaterBytes`, so a budget does not re-trigger on
every cycle at exactly the budget line.

Defaults (`maxDiskBytes: null`, `diskBudgetMode: Warn`) preserve the pre-budget sweep behaviour
exactly: no session is deleted that would not have been deleted before.

The section is optional - when absent, the 7-day cron noop retention default applies. Because the predicate requires ≤ 2 messages, any cron session that did real work (multiple turns or tool calls, which add history rows) is never pruned by this branch.

#### Session Consistency Monitor

The gateway runs a periodic `SessionConsistencyHostedService` that detects and safely repairs persisted session/conversation lifecycle discrepancies through the supported store APIs, never raw SQL. It runs a first pass a short delay after startup (so agent registration, store hydration, and interrupted-turn recovery settle first) and then repeats at a bounded cadence.

Detected invariants:

- **active-session-missing** - a conversation's `ActiveSessionId` references a session that no longer exists. Repair: clear the dangling pointer so the router mints a fresh session on the next inbound.
- **active-session-cron-poison** - a non-cron (human/agent) conversation points at a `cron:` session while a more-recent non-cron session exists in the same conversation. Repair: re-point to the latest non-cron session. Guarded by the live-turn tracker: if a turn is genuinely executing on the poisoned pointer, the discrepancy is reported but not repaired.
- **stale-active-cron** - a `cron:` session left `Active` past a conservative threshold with no live turn. Repair: seal it via the session store.

Each pass is idempotent and bounded; running it repeatedly on an already-consistent world detects nothing and mutates nothing. Every discrepancy is emitted as a structured log line (invariant name, entity ids, previous state, chosen disposition) so operators can inspect detected and repaired discrepancies without querying SQLite directly.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `sessionConsistency.enabled` | bool | `true` | Master switch. When `false` the monitor does not run and no checks or repairs occur. |
| `sessionConsistency.dryRun` | bool | `false` | Report discrepancies without mutating anything. Use to validate detection before enabling auto-heal. |
| `sessionConsistency.checkInterval` | TimeSpan | `00:30:00` (30m) | How often the periodic consistency check runs. |
| `sessionConsistency.startupDelay` | TimeSpan | `00:01:00` (1m) | Delay after host startup before the first check, allowing registration and recovery to settle. |
| `sessionConsistency.staleActiveCronThreshold` | TimeSpan | `06:00:00` (6h) | Age after which a cron session still marked `Active` with no live turn is sealed. |
| `sessionConsistency.maxConversationsPerRun` | int | `5000` | Upper bound on conversations examined per pass. Non-positive disables the cap. |

The section is optional - when absent, the defaults above apply.

#### Sub-agent workspace sweep

Ephemeral sub-agent workers occasionally leave workspace husks under the **persistent** agents root (`<BotNexus home>/agents/<parent>--subagent--<archetype>--<guid>`). Unlike the temp-root pruning and the manual `doctor` reconciliation of top-level registered agents, these husks have no time-based lifecycle and grow without bound. The gateway runs a periodic `SubAgentWorkspaceSweepHostedService` that automatically reclaims them by age.

The sweep only ever considers directories whose name contains the `--subagent--` marker, so **top-level registered agent workspaces are never touched**. Directories modified within the grace window are always skipped so a live / in-flight worker is never yanked, deletion is confined to the resolved agents root, and reparse points (symlinks / junctions) are never followed or deleted through.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `subAgentWorkspace.enabled` | bool | `true` | Master switch for the automatic age-based sweep. When false, no sub-agent workspace directories are removed automatically. |
| `subAgentWorkspace.retentionHours` | int | `24` | Idle hours after which a `*--subagent--*` workspace (by last-write time) is eligible for removal. Zero or negative disables removal. |
| `subAgentWorkspace.graceMinutes` | int | `60` | Safety window; a directory modified within this many minutes is always skipped, protecting live workers. |
| `subAgentWorkspace.checkInterval` | TimeSpan | `01:00:00` (1h) | How often the sweep scans the agents root. The sweep also runs once shortly after gateway startup. |

Each sweep pass emits a single log line with the number of directories removed, bytes reclaimed, and directories skipped as recent/unexpired. Configurable via `gateway:subAgentWorkspace:*`.


#### Webhook conversation retention

Conversations created by webhook-triggered automation are provenance-tagged and age out on a faster, dedicated schedule than ordinary human conversations. This policy is **independent** of both the world-level conversation auto-archive gate and webhook *run* retention — the three settings govern different data with their own thresholds. It is opt-in: with `enabled` left `false`, existing deployments see no behaviour change until the policy is explicitly turned on. A periodic sweep archives eligible webhook conversations using two rules: the canonical conversation of a deleted or disabled registration ages out after `disabledRegistrationInactivityDays`, while an orphan conversation (whose registration no longer exists and which is not the registration's pinned conversation) ages out faster after `orphanInactivityDays`.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `webhooks.conversationRetention.enabled` | bool | `false` | Master switch. Opt-in; when `false` no webhook conversations are archived by this policy. |
| `webhooks.conversationRetention.disabledRegistrationInactivityDays` | int | `7` | Days of inactivity after which the canonical conversation of a deleted or disabled registration becomes eligible for archival. Zero or negative disables this rule. |
| `webhooks.conversationRetention.orphanInactivityDays` | int | `1` | Days of inactivity after which an orphan/race webhook conversation (registration gone, not the pinned conversation) becomes eligible for archival. Zero or negative disables this rule. |
| `webhooks.conversationRetention.checkInterval` | TimeSpan | `01:00:00` (1h) | How often the retention sweep runs. |

Configurable via `gateway:webhooks:conversationRetention:*`.


#### Tool Result Persistence

Large tool results (for example a recursive directory listing or a session-history dump) are otherwise written into `session_history` at full size and re-sent to the model on every subsequent turn — consuming context budget with no ongoing value. The `toolResultPersistence` section caps the size of an individual tool result **at write time**: a result whose UTF-8 byte size exceeds `maxBytes` is truncated on a rune boundary (never splitting a surrogate pair or a multi-byte UTF-8 sequence) and an explicit `[truncated N bytes]` marker is appended before the entry is persisted, so the oversized blob never lands in history nor reaches the next turn's context window.

```bash
botnexus config set gateway.toolResultPersistence.enabled true
botnexus config set gateway.toolResultPersistence.maxBytes 16384
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `toolResultPersistence.enabled` | bool | `true` | Enables the write-time tool-result size cap. |
| `toolResultPersistence.maxBytes` | int | 16384 (16 KiB) | Maximum UTF-8 byte size of a single persisted tool result. Larger results are truncated with a `[truncated N bytes]` marker. A value of 0 or less disables truncation even when `enabled` is true. |

The section is optional - when absent, the default 16 KiB cap is applied. This is independent of (and complementary to) session compaction: the cap prevents oversized results from ever being persisted, while compaction summarises accumulated context over time.


#### Tool Output Budget

`toolResultPersistence` above bounds what is **written to history**, which is after the fact - by then the model has already received the full payload. The `toolOutputBudget` section is the complementary control on the **inbound** side: a shared, central UTF-8 byte budget applied in the agent loop's tool executor to every tool result *regardless of origin*, before it reaches the model.

It exists because size limits were previously opt-in per tool. `exec`, `read`, `grep`, `glob` and `web_fetch` each cap themselves with their own constant and their own banner text, but any tool that does not opt in - notably every MCP-provided tool - could return an unbounded result straight into the context window. This budget is a **backstop beneath** those per-tool caps, not a replacement for them: the default (256 KiB) is larger than every first-party per-tool cap, so a tool that already bounds its own output never trips it and no existing per-tool behaviour changes.

An oversize result is returned as a **bounded successful projection**, never as an error and never silently dropped:

- the retained prefix is cut on a rune boundary, so a CJK character or an emoji surrogate pair is never sliced into replacement characters;
- a single marker records the omitted byte count, e.g. `[tool output truncated: 43776 bytes omitted of 300000 total]`;
- one consistent line of narrowing guidance follows it, so the model can learn exactly one recovery behaviour across every tool: rerun with a narrower scope, paginate, or select fewer items;
- a **continuation handle** follows that, naming the `tool_output_continue` tool and the byte offset to resume from. The full payload is retained in a bounded, oldest-first-evicting in-memory store, so the omitted bytes remain reachable rather than lost. Truncation alone is not enough: a suggested remedy can name a parameter the invoked surface does not expose, leaving the model to retry the same oversized call unchanged, whereas a handle is always actionable.
- when the oversized payload carries an OData/Graph `@odata.nextLink`, that value is surfaced in the marker too, even though the body containing it was cut away - it is the one field that makes the page recoverable at the source.

Call `tool_output_continue` with the `handle` and `offset` from the marker to page through the remainder; each response reports the next offset and whether the payload is complete. A handle that has been evicted reports itself as unknown rather than returning empty content, so "re-run the tool" and "here is nothing" never share a symbol.

#### The `tool_output_continue` tool

| Parameter | Type | Required | Default | Notes |
|---|---|---|---|---|
| `handle` | string | yes | - | The continuation handle from the truncation marker. An empty value is rejected. |
| `offset` | integer | no | `0` | Byte offset to resume from. Use the offset named in the marker, then the offset returned by the previous continuation call. |
| `max_bytes` | integer | no | `32768` | Maximum bytes to return in this call. |

Every response ends in a bracketed status line, so paging terminates on a stated signal rather than
on a short read:

- `[continuation: next offset N of TOTAL bytes]` followed by the guidance line - more remains, call
  again with `offset=N`;
- `[continuation complete: N of TOTAL bytes returned]` - the payload is exhausted.

Two failure shapes are returned as ordinary text rather than as errors:

- **Unknown handle** - never issued, or evicted from the bounded store. The remedy is to rerun the
  original tool with a narrower scope, not to retry the continuation.
- **Offset out of range** - the offset lies outside the stored payload; resume from an offset
  within the reported total.

The tool is a pure reader over an in-memory store. It never re-executes the original tool, so it
cannot repeat a side effect, and it grants no filesystem or network access beyond what the original
call already surfaced. Its content-source classification is deliberately `unknown` - the bytes are
the same bytes some earlier tool produced, and the store does not carry that tool's classification
forward, so claiming `local` would let an oversized foreign payload shed its taint simply by being
large enough to be truncated.

Image content blocks are passed through untouched - an encoded image cannot be truncated into a smaller valid image, only into a broken one.

```bash
botnexus config set gateway.toolOutputBudget.enabled true
botnexus config set gateway.toolOutputBudget.maxBytes 262144
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `toolOutputBudget.enabled` | bool | `true` | Enables the central tool-output backstop. |
| `toolOutputBudget.maxBytes` | int | 262144 (256 KiB) | Maximum UTF-8 byte size of a single tool result returned to the model. A value of 0 or less disables the backstop even when `enabled` is true, matching the `toolResultPersistence.maxBytes` convention. |

The section is optional - when absent, the default 256 KiB backstop is applied. "Not configured" deliberately does not mean "unprotected".


#### Read Tool Size Guardrails

`read` is the fleet's largest single token consumer, and most of that cost comes from two patterns:
a small number of calls that each return a very large file, and calls that re-read a file the same
session has already read. Neither pattern is a defect in the tool: `read` has always accepted `offset` and
`limit`. The problem is that nothing made the cheap path the obvious one.

The `readTool` section adds two **advisory, read-path-only** guardrails. Unlike `toolOutputBudget`
above, neither ever truncates content and neither changes what `read` can express - no new
arguments, no path or permission changes.

1. **Size indicator** - a result larger than `largeReadThresholdBytes` gets an appended note stating
   its byte size and line count and naming `offset` and `limit` as the narrowing controls, so the
   *next* call is cheap. The content itself is returned in full.
2. **Unchanged re-read elision** - when the same `(path, offset, limit)` slice is read again within
   one session and the file is byte-for-byte identical, a short "unchanged" marker is returned
   instead of repeating the body.

```bash
botnexus config set gateway.readTool.largeReadThresholdBytes 20480
botnexus config set gateway.readTool.elideUnchangedRereads true
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `readTool.largeReadThresholdBytes` | int | 20480 (20 KiB) | UTF-8 byte size above which a `read` result carries a size indicator naming `offset` and `limit`. A value of 0 or less disables the indicator, matching the `toolResultPersistence.maxBytes` convention. |
| `readTool.elideUnchangedRereads` | bool | `true` | Whether an identical re-read of an **unchanged** slice in the same session returns a short marker instead of the full body. |

The section is optional - when absent, both guardrails run with the defaults above.

##### Why the cheap path cannot serve stale content

The obvious way to implement re-read elision - cache the content and skip the disk read when `mtime`
is unchanged - is **not** what this does, because it is unsafe. `mtime` has coarse filesystem
granularity, is trivially preserved by tools that rewrite a file in place, and is not monotonic
across network shares or containers; an agent that edits a file and immediately re-reads it (which
BotNexus explicitly instructs agents to do before an `edit`) would be the exact case that breaks.

Instead the file is **always read from disk on every call**, decoded, and hashed. Elision applies
only when that freshly-computed content token matches the token of what the session was already
shown. A changed file therefore cannot reach the cheap path by construction rather than by
heuristic, and the correctness constraint - a changed file always returns fresh content - holds
without depending on any filesystem timestamp. Disk reads are cheap relative to context tokens, so
this buys the safety for effectively nothing.

The record is per `ReadTool` instance, and the tool is constructed once per agent handle, so the
cache lifetime is exactly one session. There is deliberately no cross-session or on-disk cache: a
file can change between sessions with nothing observing it, and a persisted cache would have no
safe way to know.


#### Session Compaction

No compaction-specific setup is needed for a configured model. Defaults use your configured
policy, trigger above 76800 tokens on a model with at least 128000 tokens of capacity, and retain
at most 12000 estimated verbatim tokens plus the summary. Smaller models lower the safety
threshold automatically. The commands below are optional tuning examples, not activation steps.

The `compaction` section tunes when and how a session's history is summarised to stay within the model's context window. Compaction is triggered when **either** of two signals trips (whichever fires first):

- **Token-count threshold** — the estimated LLM-visible token total, or an available provider prompt-token count, exceeds `floor(contextWindowTokens × tokenThresholdRatio)`, bounded by the scoped token ceiling below when configured.
- **Bloat-aware (largest-entry) threshold** — a *single* visible history entry is at or above `largestEntryBytesThreshold` UTF-8 bytes. A session can accumulate a small number of enormous low-value entries (for example a raw transcript dump or a directory listing) whose total still sits under the token threshold while the visible tail is dominated by dead weight; this signal makes such a session eligible for compaction so the oversized entry gets summarised away instead of being re-sent on every turn.

```bash
botnexus config set gateway.compaction.preservedTurns 3
botnexus config set gateway.compaction.preservedTailTokens 12000
botnexus config set gateway.compaction.policySource Configured
botnexus config set gateway.compaction.compactionTokenCeiling 50000
botnexus config set gateway.compaction.tokenThresholdRatio 0.6
botnexus config set gateway.compaction.contextWindowTokens 128000
botnexus config set gateway.compaction.largestEntryBytesThreshold 65536
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `policySource` | enum | `Configured` | Your configured policy wins by default. Choose `Conversation` to inherit scoped settings, or `Model` to use model capacity and the ratio. |
| `compactionTokenCeiling` | int? | null | Explicit trigger in tokens. In `Configured` mode this takes precedence over scoped ceilings; actual model safety still applies. |
| `preservedTurns` | int | 3 | Preferred recent user turns within the retained-token budget. Zero folds completed work but still protects the active request; it does not select a manual operation. |
| `preservedTailTokens` | int | 12000 | Positive estimated token budget for retained verbatim entries. Includes content, tool arguments and reasoning; excludes the new summary, system prompt and tool schemas. |
| `maxSummaryChars` | int | 16000 | Maximum characters for the compaction summary. |
| `tokenThresholdRatio` | double | 0.6 | Fraction of the context window (0.0–1.0) at which the token-count trigger fires. |
| `contextWindowTokens` | int | 128000 | Configured policy window. With `Configured` and no selected ceiling, the ratio applies to this window even for a larger model. Also the fallback when model capacity is unknown. |
| `largestEntryBytesThreshold` | int | 65536 (64 KiB) | A single visible entry at or above this UTF-8 byte size triggers compaction on its own, independently of the token-count threshold. Measured in bytes (not characters) so multibyte payloads are accounted for accurately. A value of 0 or less disables the bloat-aware trigger, leaving only the token-count threshold. |
| `circuitBreakerCooldownSeconds` | int | 600 | How long the per-session compaction circuit breaker stays open after repeated failures before retrying. |
| `cronLlmIdleTimeoutMs` | int | 60000 (60s) | Stream-setup idle cap (milliseconds) applied to the compaction summarization model call when the resolved candidate is a **cloud** provider. Wires the first-token watchdog so a cloud model that stalls mid-stream (or never emits a first token) is aborted early, well inside the per-attempt `timeoutSeconds` window, so the model fallback chain can still try the next candidate. Intentionally **not** applied to local/self-hosted providers (localhost / 127.0.0.1 - e.g. ollama, vllm, lmstudio, sglang), which are legitimately slow to warm up. A value of 0 or less disables the cap entirely. |

Existing configurations that omit `preservedTailTokens` use the 12000-token default. Small
tails retain the existing turn preference; tool-heavy turns can now be partially summarised.
Completed tool-call/result groups are kept or folded together. Automatic compaction retains
the latest user request verbatim, even when older tool results within that turn are folded.
Unfinished tool groups and the context following their start are mandatory, including when
`preservedTurns` is zero. If mandatory entries alone exceed the budget, compaction reports
`MandatoryContextExceedsBudget`, leaves history unchanged and uses the existing failure
circuit breaker. Reduce the active input or deliberately raise the budget through the CLI;
raising it leaves less space for new work. This is a working-tail estimate, not a hard cap on
the entire provider request: the summary and system/tool overhead consume additional tokens.

The cut targets approximately half the effective trigger, rather than always retaining the
full 12000-token allowance. When provider usage exceeds the local estimate, the local target
is reduced using the existing bounded calibration (at most 4x); it is still an estimate, not
a substitute for provider measurements. It reserves space for the summary prefix and handoff, trims optional
tail entries first, and reduces the summary character allowance to fit the remaining estimate.
The summarization request also has an output-token limit bounded by that allowance and the
summary model's output limit. Mandatory context is never dropped to meet this adaptive target.
If mandatory context and the prefix already consume the target, a warning explains that the
target is irreducible; the normal handoff allowance remains, and the no-rewrite guard prevents
repeatedly paying to rewrite only an unchanged summary. Raise the trigger or reduce active input.
An oversized prior summary can be shortened once after you lower the live policy. Automatic
token-pressure compaction reports `NoContextReduction` instead of claiming success when the
generated handoff would leave the estimated context unchanged or larger. That outcome preserves
history and the provider measurement, and counts toward the existing failure circuit breaker.
If the summary prefix and required retained context already preclude a reduction, no
summarization request is made. When provider usage greatly exceeds the history estimate,
also inspect system-prompt and tool-schema overhead: history compaction cannot remove those.
These are estimated history savings, not a measured reduction in provider billing.

Proactive compaction during a running turn summarizes inside the session's live context by
default. The summary request reuses the session's system prompt, tool definitions, native
message history (including full tool results) and resolved model, then adds the summary
instruction as the final user message. Because the request shares the session's prefix and
`prompt_cache_key`, the provider can serve most of the input from its prompt cache instead
of re-reading a flattened transcript. The gateway falls back to the flattened transcript,
where long entries and tool output are truncated, when:

- `gateway.compaction.summarizationModel`, `summarizationProvider` or `gateway.auxiliary.compression`
  selects an explicit summary route. Remove these settings from your configuration to use the cached path.
- The estimated live context plus the summary allowance does not fit the session's resolved
  context window, or the live-context request fails, times out, calls a tool or returns no text.
- The live context cannot stand in for the entries being folded: a resumed agent is missing a
  stored tool result, or the retained entries are not the latest request plus one contiguous tail.
  The instruction names the retained request and tail so the summary does not repeat them.
- No live context is available: manual compact-now, startup or idle compaction, and dynamic
  (Fusion) runs.

Each summary logs its path (`live-context` or `flattened`), model and provider-reported
`input`, `cacheRead`, `cacheWrite` and `output` tokens, so you can compare costs.

Compaction keeps original transcript entries in storage and marks folded entries as historical.
Retained typed tool-start/result pairs are restored as complete exchanges after compaction,
both within a running handle and when it is recreated. Within a running handle, overlapping
duplicate, orphaned or malformed typed tool evidence blocks a provider refresh rather than
fabricating a result. On cold recovery,
an interrupted tool call becomes an explicit unknown-outcome notice with its real arguments:
there is no fabricated tool result and side effects must be checked before retrying.
An unpaired recorded result becomes host-attributed evidence containing its stored arguments,
result and error flag. It is not replayed as a provider tool result, and recovery does not invent
a matching call or repeat the tool. Original payloads remain in the stored transcript, so the same
conversation can continue without a reset. This also covers results whose starts were folded
into historical context. Earlier overlapping starts and their ambiguous result evidence are
preserved as historical audit rows plus host-attributed notices: invocation pairing and outcomes
remain unknown, and recorded payloads are labelled untrusted. Recovery never selects a winning
start, invents a pairing, or repeats tools. Malformed typed identities still block provider replay;
do not reset history or blindly repeat side effects to bypass those errors.
Unfinished evidence still blocks an in-flight provider refresh. Legacy tool rows
without typed pairing metadata retain the existing cold-resume filtering behavior.
Before preparing a new user turn, the host stops a stale handle and rechecks for genuine
completions. Remaining interrupted starts, earlier unpaired results, and earlier ambiguous evidence become historical audit
rows with host-attributed evidence notices in working context. This replacement is fenced and
saved before compaction or execution, so later compaction does not restore the same orphan again.
Interrupted starts no longer pin every future compaction tail.
Calls pending in the current turn remain protected. Call identities reused in later completed
exchanges are paired chronologically within their execution, never with an earlier result.
Ambiguous evidence in the current turn remains protected and blocks provider replay rather
than guessing which invocation produced the recorded result.
After successful live-context replacement, an unchanged file read returns its content again;
repeat reads within unchanged context still use compact notices after checking the on-disk token.

The section is optional - when absent, the defaults above apply. The bloat-aware trigger complements [Tool Result Persistence](#tool-result-persistence): write-time truncation prevents most oversized entries from ever being persisted, while the bloat-aware trigger ensures any already-accumulated (or un-capped) large entry still becomes eligible for summarisation.

##### Scoped context windows

`gateway.compaction.policySource` makes inheritance intentional:

**Compatibility:** existing configurations without `policySource` now select `Configured`.
If you previously relied on conversation working-window or ceiling overrides taking precedence,
explicitly select `Conversation` to keep that behavior. No stored values are deleted or rewritten.

- **`Configured` (default):** an explicit gateway ceiling wins. Otherwise an agent ceiling,
  then a local-world ceiling supplies the configured trigger. With no selected ceiling, use
  `floor(gateway.compaction.contextWindowTokens × tokenThresholdRatio)`.
  Conversation ceilings and working-window overrides cannot replace this policy.
- **`Conversation`:** opt into conversation > agent > model working-window inheritance below,
  and conversation > agent > world > gateway ceiling inheritance.
- **`Model`:** ignore configured and scoped ceilings and working windows; use the active model's
  capacity multiplied by `tokenThresholdRatio`. The configured window remains the fallback if
  capacity is unknown.

The actual registered model's capacity multiplied by the ratio is always an independent safety
limit when known. A configured ceiling cannot enlarge that capacity. For example, with ratio
0.6, a 50000-token configured trigger stays at 50000 on a 1M-token model, but is limited to
19200 on a 32k-token model. Model selection itself is unchanged.
This policy choice does not change the execution working window or suppress exhaustion notices
for a conversation running under a smaller working-window override.

To deliberately opt into inheritance or return to the default:

```bash
botnexus config set gateway.compaction.policySource Conversation
botnexus config set gateway.compaction.policySource Model
botnexus config set gateway.compaction.policySource Configured
```

In `Conversation` mode, the working-window chain is:

1. The conversation's `contextWindowOverride`, when one is set.
2. Otherwise the agent's own `contextWindow` (`agents.<id>.contextWindow`).
3. Otherwise the registered model's own context window.
4. Otherwise `gateway.compaction.contextWindowTokens`.

The ratio applies to the resolved window, bounded by known model capacity. A selected ceiling
can lower that threshold; `largestEntryBytesThreshold` is byte-based and unaffected.

Without this, an agent pinned to a 32k model under a 200k global setting would reach provider
overflow while the compactor still believed compaction was not yet due, forcing the lossy reactive
overflow-compaction path instead of compacting on schedule.

A value of 0 or less at any layer is treated as unset and falls through to the next layer.



##### Scoped compaction token ceilings

Set a token ceiling when you want earlier history summarisation without reducing the model's
context capacity. The backend supports `world.compactionTokenCeiling` and
`agents.<id>.compactionTokenCeiling`. In a terminal with the installed CLI:

```bash
botnexus config set world.compactionTokenCeiling 50000
botnexus config set agents.my-agent.compactionTokenCeiling 30000
botnexus config get agents.my-agent.compactionTokenCeiling
```

Replace `my-agent` with your agent ID. These values must be positive 32-bit integers, not strings
or fractions. Set a scope's value to `null` to resume inheritance:

```bash
botnexus config set agents.my-agent.compactionTokenCeiling null
```

With `policySource=Conversation`, the first configured ceiling wins:
**conversation > agent > world > gateway**. A larger conversation
ceiling replaces a smaller inherited ceiling; ceilings are not minimized across scopes. The
effective token threshold is still `min(floor(resolved context window × tokenThresholdRatio),
selected ceiling)`. With the default `Configured` mode, the explicit gateway ceiling wins,
otherwise agent then world supplies the ceiling; conversation settings are inactive.
`Model` mode ignores all ceilings. If no selected scope supplies one, behavior remains
ratio-only according to the selected policy source. Pressure must
**exceed** the threshold; equality does not trigger compaction. The world default applies only
to conversations in that gateway's world.

Compaction options reload through the canonical configuration pipeline without restarting the
gateway. CLI/API changes apply on the next pre-turn or mid-loop check, not midway through a
compaction already running. The backend re-reads policy, including conflict retries.
An unavailable policy/session read blocks the next provider turn rather than silently dropping
the ceiling. The ceiling is a trigger, not a hard cap on prompt size or a guarantee that
summarisation succeeds. It does not change generation settings, preserved-turn behavior, the
byte-size trigger, or the existing compaction circuit breaker.

Use `/context` or the authenticated session context API to inspect the selected policy source,
ceiling and source, model/working-window safety threshold, effective trigger, retained-tail limit
and estimated post-cut target. The schema-driven gateway settings expose the policy selector
and numeric controls. Dedicated conversation-ceiling editors are not added by this change.
Conversation ceilings remain available through the backend override contract.
Integrators should use the [conversation override reference](api/conversations.md).
That PUT is not a field-only patch: ceiling callers must also resend existing model, thinking,
and context-window override values to preserve them. Omitted values clear those three overrides.
Configuration writes reject case-insensitive duplicate ceiling keys and duplicate `world` or
`agents` sections when a ceiling is present; remove the ambiguity instead of relying on key order.

#### Conversation Auto-Title

The gateway can auto-generate a short title for a conversation after its first user+assistant exchange, replacing the default `New conversation` label. Titling uses a cheap/fast auxiliary model and is best-effort: failures never affect the turn, and a conversation a user or agent has already titled is never overwritten.

```bash
botnexus config set gateway.auxiliary.titling.enabled true
botnexus config set gateway.auxiliary.titling.model gpt-5.6-luna
botnexus config set gateway.auxiliary.titling.timeoutSeconds 30
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | true | Master switch for auto-titling. When false, the gateway never schedules a title-generation call and conversations keep the default title until renamed. |
| `model` | string? | `gpt-5.6-luna` | Auxiliary model ID for title generation (e.g. `gpt-5.6-luna`, `gpt-4o-mini`, `claude-haiku-3-5`). Defaults to a fast non-reasoning model. When null/empty the first registered model is used, which is unsafe with a reasoning model (its completion carries a thinking block and no text, producing an empty title). A persisted `null` from an older install self-heals to the default on the next restart. |
| `timeoutSeconds` | int | 30 | Per-call timeout for the best-effort titling request. A non-positive value falls back to 30. |

The section is optional — when absent, titling is enabled with the defaults above. For backward compatibility `titling` may also be a bare string, which is treated as the model ID.


#### Claim Auditor (anti-fabrication)

The claim auditor is a post-turn verification control that inverts the trust model for side-effecting claims. After a run settles, it scans the agent's final user-facing message for **artifact-shaped claims** — "filed issue #N", "opened PR #N", a GitHub issue/PR URL, "wrote `path`", "sent", "deployed", "ran the audit … all checks passed" — and cross-checks each against the set of tools that were actually invoked during the run. A claim with no plausible backing tool call (for example narrating "I filed issue #1234" when no `shell`/`exec`/`github` tool ran that turn) is reported as an **unbacked claim**.

This exists because every other anti-fabrication guardrail lives in the system prompt — the exact layer that is bypassed when a model drifts. The auditor *verifies* instead of trusting narration, so it catches fabrication even when the prompt instructions were ignored. Detection is deliberately conservative to keep false positives near zero: because GitHub work in BotNexus runs through the generic `shell`/`exec` tools, a genuine `gh issue create` is never flagged; a pure narration with no side-effecting tool always is.

When an unbacked claim is detected, the auditor emits a structured `claimAudit` stream event (observable to clients and logs, not just a prose log line). In `warn` mode the turn is unaffected; in `block` mode the event additionally marks the turn as one that should be blocked.

```bash
botnexus config set gateway.claimAudit.enabled true
botnexus config set gateway.claimAudit.mode warn
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `claimAudit.enabled` | bool | `true` | Enables the post-turn claim auditor. |
| `claimAudit.mode` | string | `"warn"` | Reaction on detecting an unbacked claim: `"warn"` (emit the `claimAudit` signal only) or `"block"` (also mark the turn for blocking). Unrecognised values fall back to `"warn"`. |

The section is optional — when absent, the auditor runs in `warn` mode. Setting `claimAudit.enabled` to `false` turns it off entirely (no scan).


#### Memory Embeddings (`memoryEmbeddings`)

Selects the embedding backend that supplies vectors for hybrid memory retrieval. The
backend is an **explicit operator choice**; `none` is the default, so no vectors are produced and no
memory content leaves the machine until you say otherwise.

```bash
botnexus config set gateway.memoryEmbeddings.backend provider
botnexus config set gateway.memoryEmbeddings.provider ollama
botnexus config set gateway.memoryEmbeddings.model nomic-embed-text
botnexus config set gateway.memoryEmbeddings.dimensions 768
botnexus config set gateway.memoryEmbeddings.baseUrl http://localhost:11434/v1
botnexus config set gateway.memoryEmbeddings.apiKey null
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `memoryEmbeddings.backend` | string | `"none"` | Which embedding backend to use: `"none"`, `"local"`, or `"provider"`. This single key overrides the default. |
| `memoryEmbeddings.enabled` | bool | `false` | **Legacy compatibility only.** Consulted solely when `backend` is absent, where `true` means `"provider"`. Prefer `backend`. |
| `memoryEmbeddings.provider` | string | `null` | Provider key whose embeddings endpoint supplies vectors (for example `"ollama"` or `"openai"`). Used by `backend: "provider"`. Credentials come from that provider's existing configuration - there is no second credential block. |
| `memoryEmbeddings.model` | string | `null` | Embedding model identifier as the endpoint expects it. |
| `memoryEmbeddings.dimensions` | int | `0` | Vector width the model emits. A response of a different width is discarded and the entry falls back to lexical-only. |
| `memoryEmbeddings.baseUrl` | string | `null` | Base URL of the OpenAI-compatible embeddings endpoint; `/embeddings` is appended. |
| `memoryEmbeddings.apiKey` | string | `null` | Optional bearer token. Omit for a local endpoint that requires none. Sensitive: stored and shown masked. |

##### Backend values

| `backend` | Behaviour |
|-----------|-----------|
| `"none"` (default) | No generator is constructed. Retrieval is lexical-only (BM25 + temporal decay). A fully supported mode, not a failure state. |
| `"local"` | On-box inference over a local model artefact. **Selectable but not yet satisfiable:** this build deliberately does not vendor the ONNX Runtime native binary, so selecting `local` logs a warning and degrades to lexical-only. |
| `"provider"` | Reuses an already-configured platform provider's embeddings endpoint, named by `provider`. |

`"onnx"` is accepted as an alias for `"local"`, and `"hosted"` for `"provider"`. Values are matched
case-insensitively and surrounding whitespace is ignored. An **unrecognised** value is named in a
warning and resolves to `none` rather than silently falling back, so a typo degrades retrieval
instead of quietly selecting a backend you did not ask for.

Because `backend` is part of each vector's identity fingerprint, **changing the backend or the model
is a model change**: vectors written under the old identity are never compared against the new one,
and those rows remain reachable through lexical search until they are re-embedded.

An **absent**, **`none`**, or **incompletely filled** section all resolve to the lexical-only
behaviour the platform has shipped since hybrid retrieval landed: no generator is registered and
memory search is BM25-only. A half-configured section degrades rather than throwing, so a gateway
mid-way through embeddings setup still starts. An endpoint that is unreachable or erroring, and a
backend that cannot be satisfied by this build, also degrade to lexical-only without failing a
memory write or search.

See [Hybrid memory retrieval](./features/hybrid-memory-retrieval.md) for the identity and
fingerprint semantics.


#### Workspace Portal Limits (`workspace`)

Controls how much of a report file the gateway will read when serving it to the portal through
[`GET /api/agents/{agentId}/reports/{name}`](./api-reference.md#agent-reports).

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Workspace.MaxReportFileSizeBytes` | int | `524288` (512 KB) | Maximum number of bytes read from a report file for portal preview. Larger files are truncated server-side and flagged with `isTruncated` in the response. Set to `0` for no server-side limit. |


This limit applies to the reports API only. The workspace file API
([`GET /api/agents/{agentId}/workspace/{path}`](./api-reference.md#agent-workspace-files)) uses a
fixed 512 KB read cap that is not configurable.

#### Gateway Self-Update (`autoUpdate`)

Controls the background poller that watches a GitHub branch for new commits and the endpoints that
act on it ([`GET /api/gateway/update/status`](./api-reference.md#gateway-self-update) and its
`check`/`start` siblings). The whole section is **off by default**: with `enabled` false the poller
never runs and `POST /api/gateway/update/start` refuses the request.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `AutoUpdate.Enabled` | bool | `false` | Enables background GitHub polling and the self-update endpoint. |
| `AutoUpdate.CheckIntervalMinutes` | int | `60` | How often to poll GitHub for a new commit. Minimum `5`; a smaller value is a configuration error. |
| `AutoUpdate.RepositoryOwner` | string | `sytone` | GitHub repository owner to poll. |
| `AutoUpdate.RepositoryName` | string | `botnexus` | GitHub repository name to poll. |
| `AutoUpdate.Branch` | string | `main` | Branch tracked for new commits. |
| `AutoUpdate.CliPath` | string | `null` | Absolute path to the BotNexus CLI entry point that performs the update. **Required when `Enabled` is true.** A path ending in `.dll` is launched via `dotnet`; anything else is run directly. |
| `AutoUpdate.SourcePath` | string | `null` | Absolute path to the BotNexus source tree, passed to the CLI update command as `--source`. **Required when `Enabled` is true.** |
| `AutoUpdate.Channel` | string | `null` | Update channel forwarded to the CLI (typically `stable`, `beta` or `dev`). Null or empty uses the CLI's own default channel. |
| `AutoUpdate.ShutdownDelaySeconds` | int | `2` | Seconds to wait after the endpoint returns `202` before the gateway stops itself, so the response is delivered before the process exits. Minimum `1`. |

`CliPath` and `SourcePath` are jointly required: with `Enabled` true and either one missing,
`POST /api/gateway/update/start` returns `412 Precondition Failed` rather than starting a process it
cannot complete.

```bash
botnexus config set gateway.autoUpdate.enabled true
botnexus config set gateway.autoUpdate.checkIntervalMinutes 60
botnexus config set gateway.autoUpdate.branch main
botnexus config set gateway.autoUpdate.cliPath /opt/botnexus/BotNexus.Cli.dll
botnexus config set gateway.autoUpdate.sourcePath /opt/botnexus/src
```

#### Cross-World Federation (`crossWorld`)

Gateway-to-gateway federation, which is what makes an agent in one world reachable from another. The
outbound half is the `peers` map; the inbound half is the `inbound` policy enforced by
[`POST /api/federation/cross-world/relay`](./api-reference.md#cross-world-federation-relay).

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `CrossWorld.Peers.<key>.WorldId` | string | _(dictionary key)_ | Canonical world ID for this peer. Defaults to the map key when omitted. |
| `CrossWorld.Peers.<key>.Endpoint` | string | `null` | Peer gateway base URL used for outbound relay calls. |
| `CrossWorld.Peers.<key>.ApiKey` | string | `null` | Shared API key presented on outbound relay calls. Secret — redacted by the config API and the portal. |
| `CrossWorld.Peers.<key>.Enabled` | bool | `true` | Whether this peer is used for outbound calls. |
| `CrossWorld.Inbound.Enabled` | bool | `true` | Whether the inbound relay endpoint accepts cross-world traffic at all. |
| `CrossWorld.Inbound.AllowedWorlds` | string[] | _(none)_ | Source world IDs permitted to relay in. **Empty means no source world is allowed** — this is an allow-list, not a deny-list, so leaving it unset accepts nothing. |
| `CrossWorld.Inbound.ApiKeys` | map | _(none)_ | Shared API keys keyed by source world ID. Secret — redacted by the config API and the portal. |
| `CrossWorld.Agents.<key>.WorldId` | string | `null` | World hosting an explicitly-discoverable remote agent. |
| `CrossWorld.Agents.<key>.AgentId` | string | `null` | Remote agent ID within that world. |
| `CrossWorld.Agents.<key>.Description` | string | `null` | Operator-facing description shown for the discovery entry. |

The separate top-level `gateway.crossWorldPermissions` list is a different control: each entry names
a `targetWorldId` plus optional `allowedAgents` and `allowInbound`/`allowOutbound` flags (both
`true` by default), and grants communication with that world. `crossWorld` supplies the transport
and credentials; `crossWorldPermissions` decides who may use it.

```bash
botnexus config set gateway.crossWorld.peers.research-world.endpoint https://research.example.com
botnexus config set gateway.crossWorld.peers.research-world.apiKey peer-shared-key
botnexus config set gateway.crossWorld.inbound.enabled true
botnexus config set gateway.crossWorld.inbound.allowedWorlds '["research-world"]'
botnexus config set gateway.crossWorld.inbound.apiKeys.research-world peer-shared-key
```

#### Shell Execution Settings

Gateway-level shell settings control the default shell behavior for all agents. Individual agents can override these with per-agent `shellCommand` (see [Agent Configuration](#agentconfig-per-agent-customization)).

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `ShellPreference` | string | `"auto"` | Shell selection mode: `"auto"` (prefer bash, fall back to pwsh), `"pwsh"` (always PowerShell Core), or `"bash"` (always bash). Ignored when `ShellCommand` is set. |
| `ShellCommand` | string[] | `null` | Custom shell command array. Element 0 is the executable, elements 1..N are base arguments passed before the agent command. Overrides `ShellPreference` when set. Must have at least 2 elements to be valid. |

**Configuration example:**

```bash
botnexus config set gateway.shellPreference pwsh
botnexus config set gateway.shellCommand '["pwsh","-NoLogo","-NoProfile","-NonInteractive","-Command"]'
```

**Resolution order:** Per-agent `shellCommand` > Gateway `ShellCommand` > Gateway `ShellPreference` > Auto detection.

See [Shell Execution Feature Guide](./features/shell-execution.md) for the full technical details including the ArgumentList execution model and troubleshooting.

**API Key Authentication:**
If `ApiKey` is set, clients must include it in request headers:
```text
Authorization: Bearer YOUR-GATEWAY-KEY
```

---

### Tools: ToolsConfig

Tool and extension tool settings.

```json
{
  "tools": {
    "restrictToWorkspace": false,
    "exec": {
      "enable": true,
      "timeout": 60
    },
    "web": {
      "search": {
        "provider": "brave",
        "apiKey": "...",
        "maxResults": 5
      }
    },
    "extensions": {},
    "mcpServers": {
      "filesystem": { ... },
      "github-mcp": { ... }
    }
  }
}
```

#### ToolsConfig Properties

| Property | Type | Description |
|----------|------|-------------|
| `RestrictToWorkspace` | bool | If true, file tools limited to workspace directory |
| `Exec` | ExecConfig | Shell execution tool settings |
| `Web` | WebConfig | Web search and HTTP tools |
| `Extensions` | dict | Per-extension configuration (arbitrary key/value pairs) |
| `McpServers` | dict | MCP server configurations (see below) |

#### Internal Tools (Auto-Registered)

Every agent automatically gets access to these internal tools:

| Tool | Purpose | Default Status | Can Disable |
|------|---------|-----------------|------------|
| `filesystem` | Read/write files on disk | Enabled | Yes |
| `web_fetch` | Fetch content from URLs | Enabled | Yes |
| `send_message` | Send messages via channels | Enabled | Yes |
| `cron` | Schedule periodic tasks | Enabled | Yes |
| `get_datetime` | Get current UTC and timezone-aware local date/time | Enabled | Yes |
| `shell` | Execute shell commands | Enabled if `Exec.Enable=true` | Yes |

**Disabling Tools per Agent:**

There is no `disallowedTools` key. A tool is withheld either by omitting it from the agent's
`toolIds` grant, or - when it must be blocked outright regardless of what grants it - by listing it in
`toolPolicy.denied`:

```bash
botnexus config set agents.secure-agent.toolIds '["read","web_search"]'
botnexus config set agents.secure-agent.toolPolicy.denied '["shell","exec"]'
```

**Tool Logging and Visibility:**

- Tool calls are logged per provider call with the actual model used
- WebUI shows/hides tool calls via the **🔧 Tools** toggle (collapsible summaries)
- Tool arguments are previewed (truncated to 80 chars) with click-to-expand modal

#### ExecConfig

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Enable` | bool | true | Enable shell execution tool |
| `Timeout` | int | 60 | Command timeout in seconds |

#### WebConfig

| Property | Type | Description |
|----------|------|-------------|
| `Search.Provider` | string | Web search provider (supported: "brave") |
| `Search.ApiKey` | string | API key for search provider |
| `Search.MaxResults` | int | Max search results per query (default: 5) |

#### MCP Servers

MCP (Model Context Protocol) servers provide tools to agents. Supports local processes (stdio) and remote HTTP endpoints.


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Name` | string | — | Server identifier (matches dict key) |
| `Type` | string | auto | Transport type: `Stdio` (local process), `Sse` (HTTP SSE), `StreamableHttp` (HTTP streaming). Auto-detected from Command/Url. |
| `Command` | string | `""` | Executable or script for local process (Stdio transport) |
| `Args` | list | `[]` | Arguments to pass to Command |
| `Env` | dict | `{}` | Environment variables for the process |
| `Url` | string | `""` | HTTP endpoint for remote MCP server (SSE or streaming) |
| `Headers` | dict | `{}` | HTTP headers (e.g., Authorization) |
| `ToolTimeout` | int | 30 | Timeout for tool calls in seconds |
| `EnabledTools` | list | `["*"]` | Tool names to enable; "*" = all tools |

**Transport Selection:**
- If `Command` is set → Stdio (local process)
- If `Url` is set → SSE or HTTP streaming
- Explicit `Type` field overrides auto-detection

---

### Api: ApiConfig

Optional OpenAI-compatible REST API (for external clients).


| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Host` | string | `127.0.0.1` | Bind address (localhost by default for security) |
| `Port` | int | 8900 | Listen port |
| `Timeout` | double | 120.0 | Request timeout in seconds |
| `Enabled` | bool | false | Enable the API server |

**Note:** The API provides OpenAI-compatible `/v1/chat/completions` endpoint. Keep `Host` as `127.0.0.1` unless behind a proxy or firewall.

---

### CodingAgent: CodingAgentConfig

Configuration for the CodingAgent component (used when running BotNexus as a coding assistant). These settings are loaded from project-local `.botnexus-agent/config.json` or the global user config.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `DefaultShellTimeoutSeconds` | int? | 600 | Default timeout in seconds for shell command execution. Per-call `timeout` argument overrides this. Set to `null` for no timeout. |
| `AllowedCommands` | list | `[]` | Allowlist of shell commands (empty = all allowed) |
| `BlockedPaths` | list | `[]` | Paths the agent cannot read/write |

**Shell timeout example:**

```json
{
  "defaultShellTimeoutSeconds": 300,
  "allowedCommands": [],
  "blockedPaths": []
}
```

**Note:** `DefaultShellTimeoutSeconds` belongs to the CodingAgent **sample** (`examples/BotNexus.CodingAgent/CodingAgentConfig.cs`) and controls only the shell tool that sample constructs. Set it to `null` to allow unlimited execution time (the process runs until the agent cancels it).

It has no counterpart on the gateway. The gateway's built-in `exec` tool takes **no configuration key at all**: its timeout is the per-call `timeoutMs` argument, defaulting to `120000` ms (2 minutes), hardcoded at `src/extensions/BotNexus.Extensions.ExecTool/ExecTool.cs`. To change it, pass `timeoutMs` on the call - there is no `config.json` setting that raises the default.

### Telemetry: TelemetryConfig

The optional `telemetry` section controls the in-process OpenTelemetry metrics/tracing plane.


| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `enabled` | bool | `true` | When `true`, wires the OpenTelemetry `MeterProvider`/`TracerProvider` for the canonical `"BotNexus"` meter scope. When `false`, the `IMetrics` facade is still registered (so call sites resolve) but no OpenTelemetry providers are attached. |

When `enabled` is `true` the in-process metrics plane also exposes a **read endpoint** for local inspection and portal consumption (see below). Remote exporter (OTLP) configuration is available via the off-by-default `exporter` section (see below); by default there is no network egress.

#### Metrics read endpoint

`GET /api/telemetry/metrics` returns a JSON snapshot of the current values of every instrument on the canonical `"BotNexus"` meter scope (the PBI3 hot-path metrics: `botnexus.turns.total`, `botnexus.turn.duration`, `botnexus.tool.calls`, `botnexus.provider.requests`, `botnexus.provider.tokens`, `botnexus.cron.runs`, `botnexus.channel.messages`, `botnexus.sessions.active`, `botnexus.host.starts`, etc.). This lets operators and the portal read metrics locally without standing up an external OpenTelemetry collector.

The snapshot is produced by an in-process `MeterListener` (`MetricsSnapshotCollector`) that accumulates measurements per instrument and per bounded tag-set:

- **Counters / up-down counters** report a running `value` (sum of deltas).
- **Histograms** additionally report `count`, `sum`, `min`, and `max`.
- **Observable gauges** (e.g. `botnexus.sessions.active`) are sampled on demand at request time and report their latest `value`.

Example response:

```json
{
  "generatedAt": "2026-07-11T02:00:00Z",
  "scope": "BotNexus",
  "instruments": [
    {
      "name": "botnexus.turns.total",
      "kind": "counter",
      "unit": "{turn}",
      "description": "Total agent turns processed, tagged by agent, channel, and outcome.",
      "measurements": [
        { "tags": { "agent": "farnsworth", "channel": "signalr", "outcome": "success" }, "value": 12 }
      ]
    }
  ]
}
```

When `telemetry.enabled` is `false` the endpoint still resolves and returns a well-formed empty snapshot.

#### Remote export: exporter (OTLP)

The optional `telemetry.exporter` section ships metrics/traces to an external OpenTelemetry collector. It is **off by default** - a fresh install produces **zero network egress** and no OTLP connection is ever attempted until an operator explicitly sets `type` to `otlp` and provides an `endpoint`. No default endpoint is shipped.


| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `exporter.type` | string | `none` | `none` (no egress, default), `otlp` (export to collector), or `console` (debug: write to process console). |
| `exporter.endpoint` | string | _(unset)_ | OTLP collector endpoint. Required when `type` is `otlp`. Use `http://host:4317` for grpc, `http://host:4318` for http/protobuf. No default is shipped. |
| `exporter.protocol` | string | `grpc` | OTLP wire format: `grpc` or `http/protobuf`. |
| `exporter.headers` | object | `{}` | OTLP request headers (e.g. a collector auth token). **Treated as secrets** - values are redacted wherever config is logged or dumped. |
| `exporter.resource.serviceName` | string | `botnexus` | `service.name` resource attribute. |
| `exporter.resource.serviceInstanceId` | string | _(auto)_ | `service.instance.id` resource attribute. When unset, a stable per-process id is generated so an aggregator can distinguish concurrent instances. Set it explicitly to keep ids stable across restarts. |
| `exporter.resource.deploymentEnvironment` | string | _(unset)_ | `deployment.environment` resource attribute (e.g. `production`, `staging`). Omitted from the resource when unset. |

**Secrets:** `exporter.headers` values are collector credentials. They are never emitted in logs or config dumps - the redacting describer replaces every header value with `[REDACTED]` while preserving header keys.

**Serilog  OTel logs routing** (via `Serilog.Sinks.OpenTelemetry`) is intentionally **deferred** to keep this change scoped to metrics/trace export. Only the OTLP metrics/trace exporter is wired here.

##### Remote-collection quickstart

Point BotNexus at any OTLP-compatible collector (OpenTelemetry Collector, Grafana Alloy, a vendor gateway, etc.):

1. Run a collector with an OTLP receiver. Minimal `otel-collector-config.yaml`:

   ```yaml
   receivers:
     otlp:
       protocols:
         grpc:
           endpoint: 0.0.0.0:4317
   exporters:
     debug:
       verbosity: detailed
   service:
     pipelines:
       metrics:
         receivers: [otlp]
         exporters: [debug]
       traces:
         receivers: [otlp]
         exporters: [debug]
   ```

   ```shell
   docker run --rm -p 4317:4317 -v ${PWD}/otel-collector-config.yaml:/etc/otelcol/config.yaml otel/opentelemetry-collector:latest
   ```

2. Configure BotNexus to export to it (in `~/.botnexus/config.json`):

      ```bash
   ```

3. Restart the gateway. The canonical `botnexus.*` instruments now flow to the collector, tagged with the `service.name`/`service.instance.id`/`deployment.environment` resource attributes so a downstream aggregator can attribute data per instance.

To disable export again, set `exporter.type` back to `none` (or remove the section) - egress stops immediately.

#### Agent 365 observability export: agent365

The optional `telemetry.agent365` section routes BotNexus OpenTelemetry **spans** (turn / tool-call / provider-invocation, plus their child spans such as sub-agent spawns) directly to the [Microsoft Agent 365 observability](https://learn.microsoft.com/en-us/microsoft-agent-365/developer/observability) ingestion endpoint over raw **OTLP/HTTP**. It is **off by default** - a fresh install never routes any telemetry to Agent 365 until an operator explicitly sets `enabled` to `true` and provides an `endpoint`.

This is a **direct OTLP** integration: BotNexus takes **no dependency** on any `Microsoft.Agents.A365.Observability` SDK. The exporter is attached as an **additional** target alongside (not instead of) the generic `exporter` above, so you can fan telemetry out to both a private collector and Agent 365 at once. The A365 exporter is always sent over `http/protobuf` because the Agent 365 traces route is HTTP-only.


| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `agent365.enabled` | bool | `false` | When `true` (and an `endpoint` is set), spans are shipped to Agent 365 over OTLP/HTTP. Off by default: zero egress to Agent 365 until enabled. |
| `agent365.endpoint` | string | _(unset)_ | The Agent 365 observability OTLP/HTTP **traces** endpoint - the fully-qualified `.../otlp/agents/{agentId}/traces?api-version=1` URL. Required when `enabled` is `true`. No default is shipped. Use the S2S route (`/observabilityService/...`) for app-only tokens or the delegated route (`/observability/...`) for user-delegated tokens. |
| `agent365.authHeaderValue` | string | _(unset)_ | Convenience for the `Authorization` request header, e.g. `Bearer <token>`. **Treated as a secret** - redacted wherever config is logged. Acquire the token via MSAL/`Microsoft.Identity.Web` out of band (scope `9b975845-388f-4429-889e-eab1ef63949c/.default` for S2S). |
| `agent365.headers` | object | `{}` | Additional OTLP request headers beyond `Authorization`. **Treated as secrets** - values are redacted wherever config is logged. An explicit `Authorization` key here wins over `authHeaderValue`. |
| `agent365.resource.serviceName` | string | `botnexus` | `service.name` resource attribute reported to Agent 365. |
| `agent365.resource.serviceInstanceId` | string | _(auto)_ | `service.instance.id` resource attribute. Auto-generated per process when unset. |
| `agent365.resource.deploymentEnvironment` | string | _(unset)_ | `deployment.environment` resource attribute. Omitted when unset. |

**Prerequisites (tenant-side):** Agent 365 ingestion requires a licensed tenant, an assigned Microsoft 365 E7 / Microsoft Agent 365 license, tenant consent, and the `Agent365.Observability.OtelWrite` app role/scope granted to your agent app. Without these, ingestion returns `200 OK` but silently drops the data. See the [direct OTel integration guide](https://learn.microsoft.com/en-us/microsoft-agent-365/developer/direct-open-telemetry-integration) for the full auth recipes and verification steps.

**Delegation visibility:** sub-agent spawns surface as **child spans** of the parent turn (standard OTel parent linkage via the ambient `Activity.Current`), so a full agent-to-agent delegation run appears as a single trace tree in Agent 365.

To disable Agent 365 export again, set `agent365.enabled` back to `false` (or remove the section) - egress to Agent 365 stops immediately.


---

## Backups and restore

Every mutation of `config.json` - through the CLI, the portal, or the gateway itself - first copies
the current document into `~/.botnexus/backups/` as
`config-{yyyyMMdd}-{HHmmss}-{reason}.json`. The trailing slug records what triggered the write
(`before-provider-update`, `before-agent-create-larry`, ...), so a backup can be identified without
opening it. The newest 50 are retained; older ones are pruned automatically. Backups carry the same
owner-only file permissions as `config.json`, because a backup is a byte-for-byte copy of it,
secrets included.

### Listing backups

```powershell
botnexus config backups list
```

Each row carries the backup id, its timestamp, the trigger reason, its size, and a **verdict**
describing whether it can still be loaded against the *current* schema:

| Verdict | Meaning |
|---|---|
| `valid` | Parses and passes current-schema validation. Safe to restore. |
| `needs-migration` | Written by an older build: it still uses legacy top-level keys that the loader lifts into `gateway`. Restorable - the restore migrates it before validating - but the bytes on disk are not what will be written. |
| `unloadable` | Does not parse, or fails schema validation. **Cannot be restored.** |

### Restoring a backup

```powershell
# Dry run - validates the backup and reports what would happen. Writes nothing.
botnexus config restore config-20260101-101500-before-provider-update

# Perform the restore.
botnexus config restore config-20260101-101500-before-provider-update --commit
```

**Restore is a dry run unless you pass `--commit`.** This is the one config command whose stated
purpose is to discard the current document, so committing is opt-in: a mistyped id gives you a
preview rather than an overwritten config.

The restore is validated, not a file copy, and that difference matters in three ways:

- **A snapshot that fails validation is refused.** Nothing is written and `config.json` is left
  byte-for-byte unchanged, so a bad backup cannot leave the gateway unable to start.
- **Redacted secrets do not overwrite live ones.** A snapshot taken from a redacted view can contain
  `***` placeholders; the restore resolves each one back to the value currently on disk. Copying the
  file by hand does *not* do this and will destroy the real secret.
- **The pre-restore document is backed up first**, tagged `before-restore-{id}`, so a restore is
  itself undoable.

> Copying a file out of `~/.botnexus/backups/` over `~/.botnexus/config.json` by hand skips all
> three protections. Use `botnexus config restore`.

Only `config.json` is covered. Sessions, the cron store, and memory are separate stores with their
own lifecycles and are not restored by this command.

---

## JSON Schema Validation

BotNexus provides a JSON schema for `config.json` at [`docs/botnexus-config.schema.json`](botnexus-config.schema.json). The schema covers all top-level sections (`gateway`, `agents`, `providers`, `channels`, `extensions`, `apiKeys`, `cors`, etc.) and their nested properties.

### Using the Schema

**In your editor:** Add a `$schema` reference to the top of your `config.json` for autocomplete and inline validation:

```json
{
  "$schema": "./docs/botnexus-config.schema.json",
  "gateway": { ... }
}
```

**Generating the schema:** Use the CLI to regenerate the schema from the current `PlatformConfig` model:

```powershell
botnexus config schema
# Output: docs\botnexus-config.schema.json
```

**Validating at the gateway:** Use the `GET /api/config/validate` endpoint (or `botnexus validate --remote`) to validate against the running gateway.

### Error severity: survivability, not scope

Startup validation classifies each error by whether the gateway can run with the configuration that was actually bound:

| Error class | Severity | Why |
|---|---|---|
| Unknown / unmodelled property (`NoAdditionalPropertiesAllowed`) | **Warning, startup continues** | `IConfiguration` binding ignores unmapped keys, so the bound `PlatformConfig` is identical whether the key is present or absent. Refusing to start would change nothing about the configuration in effect. |
| A bound value that is wrong — unparseable enum, out-of-range number, missing required field, failed cross-field rule | **Fatal** | These change or invalidate the object the gateway will actually use. |
| Anything scoped to `agents.defaults` | **Fatal** | Those values seed every agent. |
| Anything scoped to a single named agent (`agents.<id>.*`) | **Quarantined** | The bad descriptor is skipped with a warning; the remaining agents load. |

An unmodelled key is never silently ignored: the gateway emits exactly one warning naming the offending property path, so an operator learns the key is doing nothing. This also gives forward compatibility — a `config.json` written by a newer BotNexus degrades to "these keys mean nothing to me" rather than preventing an older gateway from starting.

---

## Hot Reload

BotNexus applies most configuration updates **live** through the canonical configuration
pipeline; use the CLI/API rather than editing a generated JSON projection. The
`ConfigReloadOrchestrator` uses `IOptionsMonitor`, debounces rapid edits (500 ms), and applies
updates to the appropriate subsystems. This does not imply that SQLite cutover is complete on
every installed version; legacy import and compatibility behavior depend on that version.

### What reloads automatically

| Setting | Effect |
|---------|--------|
| `agents.<id>.*` | The named agent is re-registered from its new effective descriptor. |
| `agents.defaults.*` | The parsed defaults record is refreshed. Named-agent descriptors remain unchanged because they do not inherit these values. |
| `providers.*` | Provider filtering and capability resolution read the rebound configuration. |
| `cron.*` | Seeded job definitions are reloaded. |
| `gateway.apiKey` / `gateway.apiKeys.*` | Authentication reads the rebound gateway configuration. |
| `gateway.compaction.*` | Policy source, thresholds, retained-tail and summary allowances apply at the next policy check; an in-progress cut keeps its snapshot. |
| `agents.<id>.fileAccess` | The agent is re-registered and its path validator is rebuilt from the new allow/deny lists. |

Agent re-registration compares the whole effective descriptor — identity, model, prompts, tools,
metadata, isolation options, extension config, memory, soul, heartbeat, datetime injection,
conversation retention and `fileAccess` — via a single stable fingerprint, so any effective per-agent
change takes effect on the next reload.

### What requires a restart

| Setting | Reason |
|---------|--------|
| `gateway.listenUrl` | Kestrel bind address is set at startup |
| `gateway.extensionLoader.*` | Extension discovery and loading occur during startup |

### Activity Stream Notification

On reload, the Gateway publishes a `gateway.config.reloaded` activity event listing which subsystems were updated. Portal and SignalR clients receive this event in real time.

### CLI configuration commands

Use the CLI for configuration management regardless of the active storage backend:

```bash
botnexus init                                      # Initialize a BotNexus home
botnexus config get gateway.listenUrl             # Read a value by dotted path
botnexus config set gateway.listenUrl http://localhost:8080
botnexus provider setup                           # Configure and authenticate a provider
botnexus agent add assistant --provider github-copilot --model gpt-4.1
botnexus config store status                      # Inspect the selected backend
botnexus validate                                 # Validate the platform configuration
```

See the [CLI Reference](cli-reference.md#config-get) for arguments and additional resource-specific commands.

---

## Extension Configuration

Extensions are dynamically loaded from the `extensions/` directory. Each extension type (providers, channels, tools) has its own folder structure.

### Folder Structure

```text
extensions/
├── providers/                # Provider assemblies packaged by a deployment
├── channels/                 # Telegram, Service Bus, SignalR, Agent 365, Matrix, TUI, or test channel assemblies
└── tools/                    # Tool and integration extension assemblies
```

### Extension Registration

Each extension assembly can implement `IExtensionRegistrar` to register types in the DI container. (LLM providers are not extension-loaded — they ship as `src/agent/BotNexus.Agent.Providers.*/` projects and are wired in `Program.cs`. The snippet below illustrates the historical extension shape only.)

```csharp
public class CopilotExtensionRegistrar : IExtensionRegistrar
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        // Historical example only — providers are not extension-loaded.
        services.AddSingleton<IApiProvider>(sp =>
        {
            var tokenStore = new FileOAuthTokenStore();
            // ... create and return CopilotProvider
        });
        services.AddSingleton<IOAuthTokenStore>(new FileOAuthTokenStore());
    }
}
```

### Extension Config Keys

Do not apply one naming rule to unrelated extension systems. LLM provider keys are model-registry provider-instance identities and are consumed by the built-in provider registration in `Program.cs`; they do not load folders under `extensions/providers`. Channel, tool, and extension-owned configuration follows the contract of that extension and may use its registration ID. Consult the owning extension guide before creating a key.

### Extension-Specific Configuration

Extension-specific configuration lives at the scope owned by that extension. World extensions use
`world.extensions`, gateway extensions use `gateway.extensions`, and agent extensions use
`agents.<id>.extensions`. The extension binds its own value from the contributed configuration or
DI registration. The older tool-scoped extension bag and root configuration class are not current contracts.

---

## Environment Variable Overrides

Configuration values can be supplied via environment variables using the standard .NET Configuration
pattern, with double underscores (`__`) separating nested levels:

```text
<top-level-key>__<nested>__<property>=value
```

**There is no `BotNexus__` prefix.** This follows directly from the
[canonical shape](#canonical-shape): `PlatformConfig` binds at the configuration root, so the
environment path starts at a top-level `config.json` key (`providers`, `agents`, `channels`,
`gateway`, ...). Names are case-insensitive, matching the rest of the binder.

### Examples

```bash
# Override Copilot API base
export providers__copilot__apiBase=https://api.githubcopilot.com

# Override the gateway listen URL
export gateway__listenUrl=http://0.0.0.0:9000

# Override Telegram bot token
export channels__telegram__botToken=123456789:ABCdef...

# Override the planner agent's model
export agents__planner__model=gpt-4-turbo
```

### Precedence

Configuration sources are loaded in order - later sources override earlier ones:

1. **Code defaults** (built-in fallbacks, lowest priority)
2. **appsettings.json** (host defaults, including the `BotNexus:ConfigPath` pointer)
3. **appsettings.{Environment}.json** (environment-specific overrides)
4. **Environment variables**
5. **`~/.botnexus/config.json`** (user configuration, highest priority)

> Note the ordering: `config.json` is added to the pipeline **after** the host's default sources, so
> where a key is present in **both**, `config.json` wins over the environment variable. To let an
> environment variable take effect, leave the corresponding key out of `config.json` (or set it to
> empty), as in [Example 4](#example-4-using-environment-variables-for-secrets). The dedicated
> `BOTNEXUS_HOME` / `BOTNEXUS_DATA_DIR` / `BOTNEXUS_API_KEY` variables are read directly from the
> environment and are not subject to this ordering.

---

## Security Best Practices

### 1. Protect Secrets

**Never commit API keys or tokens to source control.**

Options:
- **User secrets** (.NET Core dev only):
  ```bash
  dotnet user-secrets set "providers:openai:apiKey" "sk-..."
  ```
- **Environment variables** (production):
  ```bash
  export providers__openai__apiKey=sk-...
  ```
- **Secret management** (Azure Key Vault, HashiCorp Vault, etc.)

#### Deployment-specific redaction patterns

The gateway scrubs secret-shaped values from transcripts, logs, and cron external delivery using a
built-in set of credential regexes (OpenAI, Anthropic, GitHub, GitLab, AWS, Google, Slack, Stripe,
Telegram, `Authorization` headers, generic `api_key=`). Every deployment also has secret shapes the
platform cannot know about — internal service tokens, deployment identifiers, bespoke API key
formats. Declare those in `~/.botnexus/config.json`:

```bash
botnexus config set gateway.secretRedaction.patterns '["deployment-secret-[a-z-]+","cust-[0-9]{6}"]'
botnexus config set gateway.secretRedaction.matchTimeoutMilliseconds 100
```

Behaviour and guarantees:

- **Additive only.** Operator patterns are applied *after* the built-in set. Configuring them can
  never disable, replace, or weaken a built-in pattern.
- **Validated at startup, loudly.** A malformed regex, an empty entry, or a pattern that matches the
  empty string (`.*`, `a?` — which would redact all text) is a configuration **error** that names the
  offending pattern and its index. The gateway fails to start rather than running with redaction
  silently degraded.
- **Bounded.** Each operator pattern runs under `matchTimeoutMilliseconds` (default 100ms), so a
  catastrophic-backtracking expression cannot hang the logging path. If a pattern does time out at
  redaction time it is skipped for that string — the built-in patterns have already been applied —
  rather than throwing and taking down the write.
- **Duplicates are harmless.** Exact repeats are de-duplicated; a pattern duplicating a built-in
  simply matches text that was already redacted.

Write patterns that require at least one character and anchor where you can. Prefer
`deployment-secret-[a-z-]+` over `deployment-secret.*`.

### 2. API Key Authentication

For production Gateway deployments, always set `Gateway.ApiKey`:


Clients must provide this key:
```text
Authorization: Bearer random-secret-key
```

### 3. OAuth Token Storage

OAuth tokens are stored encrypted (on supported platforms) at:
```text
~/.botnexus/tokens/{provider-name}.json
```

Ensure the `~/.botnexus/` directory has restrictive permissions:
```bash
chmod 700 ~/.botnexus
```

### 4. File Tool Restrictions

Enable workspace restriction to limit file access:


### 5. Channel Allow Lists

Use `AllowFrom` to whitelist specific users/chats:


### 6. Sensitive Config in Development

Keep local dev secrets out of source control. Prefer the default `~/.botnexus/config.json` (which is
never committed), or supply them via environment variables — see
[Environment Variable Overrides](#environment-variable-overrides):

```bash
botnexus config set providers.openai.apiKey sk-local-dev-key-here
```

### 7. Streaming Tool-Argument Byte Budget

The provider stream layer is the trust boundary against the model/proxy. Streamed tool-call
argument fragments (`arguments` on OpenAI-compatible APIs, `partial_json` on Anthropic and Copilot
Messages) are accumulated per tool call under a **cumulative UTF-8 byte budget**, so a malicious or
malfunctioning stream cannot grow the process heap without limit.

- Default budget: **1 MiB per tool call**.
- Measured in UTF-8 bytes appended, not UTF-16 characters, so multi-byte payloads cannot exceed the
  intended memory ceiling.
- On overflow, accumulation for that tool call is terminated, a single warning is logged (with
  provider, model, and observed size), and the turn fails with a distinguishable error. A truncated
  argument blob is never emitted as if it were complete.

Override the budget with an environment variable (an absent, unparseable, or non-positive value
falls back to the default - the guard cannot be switched off):

```bash
export BOTNEXUS_STREAM_TOOL_ARGUMENT_MAX_BYTES=2097152   # 2 MiB per tool call
```

This is distinct from `ToolInvocationRecord.MaxArgumentBytes` (16 KiB), which is a display/record
time sanitiser applied after the fact; both use UTF-8 bytes as their unit.

---

## Prompt Templates

Prompt templates are reusable, parameterized prompts stored in configuration or as files. They support `{{parameter}}` placeholders for dynamic substitution and are used by:

- **CLI** — `botnexus prompt render` and `botnexus prompt run` commands
- **Cron jobs** — `agent-prompt` jobs that render templates before execution

### Storage Locations

Templates can be defined in three ways:

1. **Configuration-based** — In `config.json` under `promptTemplates` key
2. **File-based** — In `~/.botnexus/prompts/` directory:
   - **`.prompt.md`** (recommended for multi-line, human-authored prompts) — YAML front matter + Markdown body for readable content
   - **`.prompt.json`** (supported for compatibility and machine-generated templates) — Single-file JSON format

BotNexus resolves templates for the selected agent in this precedence order: workspace, agent, shared, then configuration. A higher-precedence template with the same name shadows the lower-precedence definition. Within one file directory, `foo.prompt.md` takes precedence over `foo.prompt.json`. The CLI and desktop picker use this same effective catalogue; the picker shows the winning source without exposing file paths or template bodies.

**Sample Templates:** The CLI ships bundled sample prompt files. Run `botnexus prompt create samples` to copy them into `~/.botnexus/prompts/`, then modify them for your workflow.

### Configuration Structure

```bash
botnexus config set promptTemplates.template-name.prompt 'Template body with {{parameter}} placeholders'
botnexus config set promptTemplates.template-name.description 'Optional human-friendly description'
botnexus config set promptTemplates.template-name.defaults.parameter 'default value'
botnexus config set promptTemplates.template-name.parameters.parameter.description 'Optional parameter description'
botnexus config set promptTemplates.template-name.parameters.parameter.default 'default value'
botnexus config set promptTemplates.template-name.parameters.parameter.required false
```

### Properties

| Property | Type | Description |
|----------|------|-------------|
| `prompt` | string | Template body. Use `{{name}}` for placeholders (required). |
| `description` | string | Human-friendly description for the CLI `--verbose` output (optional). |
| `defaults` | dict | Simple parameter defaults as key-value pairs (optional). |
| `parameters` | dict | Advanced per-parameter metadata with description, default, and required flag (optional). |

### File-Based Templates: `.prompt.md` Format

For multi-line prompts with headings, bullet lists, numbered lists, and paragraphs, use the **`.prompt.md`** format. This format stores metadata in YAML front matter and prompt content as readable Markdown:

**Format:**

```markdown
---
name: template-name
description: Human-friendly description
parameters:
  parameter_name:
    description: What this parameter is for
    required: true
    default: optional-default-value
---
# Prompt Title

Your multi-line prompt content here.

Use {{parameter}} placeholders for dynamic substitution.

## Sections

- **Bullet lists** are preserved
- **Numbered lists** work too:
  1. First item
  2. Second item

Whitespace, formatting, and structure are maintained as-is in the rendered prompt.
```

**Properties:**

| Property | Type | Description |
|----------|------|-------------|
| `name` | string | Template identifier (optional; defaults to filename stem). |
| `description` | string | Human-friendly description for `--verbose` output (optional). |
| `parameters` | dict | Per-parameter metadata (description, required, default). Same schema as JSON format (optional). |
| _(body)_ | markdown | Everything after the closing `---` is the prompt body. Whitespace and formatting preserved. Use `{{parameter}}` placeholders. |

**Advantages:**

- **Readable** — No escaped newlines or JSON noise
- **Editable** — Author and review multi-line content naturally
- **Structured** — YAML front matter clearly separates metadata from content
- **Maintainable** — Works with version control diffs and code review

### File-Based Templates: `.prompt.json` Format (Compatibility)

The `.prompt.json` format remains fully supported for:

- **Simple, single-line prompts** — No need for multiline markup
- **Machine-generated templates** — Programmatic creation and manipulation
- **Backward compatibility** — Existing templates continue to work without migration

**Format:**

```json
{
  "name": "template-name",
  "description": "Human-friendly description",
  "prompt": "Single-line prompt with {{parameter}} placeholders",
  "parameters": {
    "parameter_name": {
      "description": "What this parameter is for",
      "required": true,
      "default": "optional-default"
    }
  }
}
```

### Parameters

Parameters are declared using `{{name}}` placeholders in the template body. The renderer:

1. **Collects required parameters** from placeholders in the template
2. **Merges values** in priority order:
   - Caller-provided values (CLI `--param` or cron `templateParameters`)
   - Defaults from `parameters[name].default` or `defaults[name]`
3. **Validates** that all required parameters are supplied
4. **Substitutes** placeholders with final values

**Parameter Declaration (Advanced):**

```json
"parameters": {
  "project": {
    "description": "Project name or identifier",
    "default": "BotNexus",
    "required": false
  },
  "owner": {
    "description": "Team or person responsible",
    "default": null,
    "required": true
  }
}
```

- `required: true` — Parameter must be supplied by caller if no default is set
- `required: false` — Parameter is optional; renders as empty string if missing
- `default` — Fallback value when caller does not supply it

### Insert from the desktop composer

In the desktop inline or expanded composer, choose **Templates**, search the effective catalogue, enter parameter values, and select **Preview**. The preview is the exact text the gateway renderer will produce. **Insert** replaces the current textarea selection, or inserts at a collapsed caret, while preserving the rest of the draft, its line endings, attachments, and current delivery intent. Insertion is a normal textarea edit, so browser undo restores the previous draft.

**Insert never dispatches a message.** You can edit the inserted text and must still use the composer's normal **Send**, **Steer**, **Follow Up**, or **Redirect** action. This differs from `botnexus prompt run`, which renders the template and immediately starts an agent run.

### Examples

#### Example 1: Simple Configuration Template

```bash
botnexus config set promptTemplates.daily-standup.prompt 'Provide a brief status update for {{project}}. Owner: {{owner}}. Focus areas: {{focus}}'
botnexus config set promptTemplates.daily-standup.description 'Daily team status template'
botnexus config set promptTemplates.daily-standup.defaults.project BotNexus
botnexus config set promptTemplates.daily-standup.defaults.owner 'Development Team'
botnexus config set promptTemplates.daily-standup.defaults.focus 'Feature delivery and quality'
```

**CLI usage:**

```powershell
# List templates
botnexus prompt list

# Render with defaults
botnexus prompt render daily-standup

# Render with override
botnexus prompt render daily-standup --param owner="Leela" --param focus="Bug fixes"
```

#### Example 2: Template with Required Parameters

```bash
botnexus config set promptTemplates.code-review-summary.prompt 'Summarize the code review for PR #{{prNumber}} in {{repo}}. Reviewer: {{reviewer}}. Focus on: {{focusArea}}'
botnexus config set promptTemplates.code-review-summary.description 'Code review summary for pull requests'
botnexus config set promptTemplates.code-review-summary.parameters.prNumber.description 'Pull request number'
botnexus config set promptTemplates.code-review-summary.parameters.prNumber.required true
botnexus config set promptTemplates.code-review-summary.parameters.repo.description 'Repository name'
botnexus config set promptTemplates.code-review-summary.parameters.repo.default botnexus
botnexus config set promptTemplates.code-review-summary.parameters.repo.required false
botnexus config set promptTemplates.code-review-summary.parameters.reviewer.description 'Code reviewer name'
botnexus config set promptTemplates.code-review-summary.parameters.reviewer.required true
botnexus config set promptTemplates.code-review-summary.parameters.focusArea.description 'Aspect to focus on (architecture, performance, tests, etc.)'
botnexus config set promptTemplates.code-review-summary.parameters.focusArea.default 'architecture and testability'
botnexus config set promptTemplates.code-review-summary.parameters.focusArea.required false
```

**CLI usage:**

```powershell
# Missing required parameters — will fail
botnexus prompt render code-review-summary --param prNumber=242
# Error: Missing required template parameters: reviewer.

# Successful render
botnexus prompt render code-review-summary `
  --param prNumber=242 `
  --param reviewer="Hermes" `
  --param focusArea="performance optimization"
```

#### Example 3: File-based Template (JSON Format)

Create `~/.botnexus/prompts/bug-report.prompt.json`:

```json
{
  "name": "bug-report",
  "prompt": "Analyze the bug report: {{bugDescription}}. Severity: {{severity}}. Affected module: {{module}}.",
  "description": "Bug analysis and triage template"
}
```

List available templates:

```powershell
botnexus prompt list
# Output includes:
# - daily-standup (from config.json)
# - code-review-summary (from config.json)
# - bug-report (from ~/.botnexus/prompts/bug-report.prompt.json)
```

#### Example 4: Multi-line Template with Markdown Format (.prompt.md)

Create `~/.botnexus/prompts/sprint-retrospective.prompt.md`:

```markdown
---
name: sprint-retrospective
description: Sprint retrospective template with structured sections
parameters:
  sprint:
    description: Sprint identifier (e.g., "Sprint 42")
    required: true
  team:
    description: Team name
    default: Development Team
    required: false
  duration:
    description: Sprint duration in days
    default: "2 weeks"
    required: false
---
# Sprint {{sprint}} Retrospective

## Team: {{team}}

Generate a comprehensive retrospective for the completed sprint ({{duration}}).

## Sections to Address

- **What went well?**
  - Highlight successes and team achievements
  - Identify practices to continue

- **What could be improved?**
  - Pain points and bottlenecks
  - Opportunities for process optimization

- **Action Items for Next Sprint**
  1. Specific, measurable improvements
  2. Owner and due date for each item

## Metrics to Include

- Velocity comparison
- Burn-down chart analysis
- Team morale and engagement feedback

Focus on constructive feedback and continuous improvement.
```

Render and use:

```powershell
# List templates (both .prompt.md and .prompt.json are discovered)
botnexus prompt list

# Render with parameters
botnexus prompt render sprint-retrospective `
  --param sprint="Sprint 42" `
  --param team="Backend Squad"

# Execute through gateway (agent processes the rendered prompt)
botnexus prompt run sprint-retrospective `
  --param sprint="Sprint 42" `
  --param team="Backend Squad" `
  --agent analyst
```

**Why use `.prompt.md` for this template?**

- Multi-line content with natural structure (headings, bullets, numbered lists)
- Readable in version control and code review
- Easy to maintain and extend with new sections
- Preserves formatting without JSON escaping

#### Example 4: Template with Cron Job

Schedule a template-based agent prompt:

```bash
botnexus config set cron.enabled true
botnexus config set cron.jobs.morning-briefing.enabled true
botnexus config set cron.jobs.morning-briefing.schedule '0 9 * * MON-FRI'
botnexus config set cron.jobs.morning-briefing.actionType agent-prompt
botnexus config set cron.jobs.morning-briefing.agentId analyst
botnexus config set cron.jobs.morning-briefing.templateName daily-standup
botnexus config set cron.jobs.morning-briefing.templateParameters.project Infrastructure
botnexus config set cron.jobs.morning-briefing.templateParameters.owner 'Platform Team'
botnexus config set promptTemplates.daily-standup.prompt 'Daily standup for {{project}} ({{owner}}). What are the top 3 items?'
```

When the cron job runs (9 AM Mon–Fri), the renderer substitutes parameters and sends the expanded prompt to the agent.

### Limitations

- Template names are case-insensitive when stored but matched case-sensitively in CLI commands
- Placeholder syntax `{{name}}` is rigid — no nested placeholders, filters, or conditions
- Maximum template size is limited by JSON parser and agent context window
- File-based templates (`.prompt.json`) are read-only — manage configuration-backed templates through the platform configuration interface

---

## Examples

### Example 1: Basic Setup with Copilot

```bash
botnexus config set version 1
botnexus config set agents.assistant.provider copilot
botnexus config set agents.assistant.model gpt-4o
botnexus config set providers.copilot.defaultModel gpt-4o
botnexus config set channels.telegram.enabled false
botnexus config set gateway.listenUrl http://127.0.0.1:5005
botnexus config set gateway.defaultAgentId assistant
```

### Example 2: Multi-Agent Team with OpenAI Fallback

```bash
botnexus config set version 1
botnexus config set agents.planner.provider openai
botnexus config set agents.planner.model gpt-4-turbo
# Put planner instructions in the planner workspace's AGENTS.md or SOUL.md.
botnexus config set agents.writer.provider openai
botnexus config set agents.writer.model gpt-4o
# Put writer instructions in the writer workspace's AGENTS.md or SOUL.md.
botnexus config set providers.openai.apiKey sk-...
botnexus config set providers.openai.defaultModel gpt-4-turbo
botnexus config set gateway.defaultAgentId planner
```

### Example 3: Full Stack with Multiple Channels and MCP Servers

```bash
botnexus config set version 1
botnexus config set agents.researcher.provider copilot
botnexus config set agents.researcher.model gpt-4o
botnexus config set providers.copilot.defaultModel gpt-4o
botnexus config set channels.telegram.botToken 123456789:ABCdef...
botnexus config set channels.telegram.agentId researcher
botnexus config set channels.telegram.allowedUserIds '[12345]'
botnexus config set gateway.listenUrl http://0.0.0.0:5005
botnexus config set gateway.defaultAgentId researcher
botnexus config set apiKey gateway-secret-key
```

### Example 4: Using Environment Variables for Secrets

Leave the secret empty in `config.json` and supply it from the environment. The gateway binds
`config.json` at the configuration root, so the `__` (double-underscore) environment path starts at
the **top-level key** — there is no `BotNexus__` prefix:

```json
{
  "providers": {
    "openai": {
      "auth": "apikey",
      "apiKey": ""
    }
  }
}
```

Environment setup:
```bash
#!/bin/bash
export providers__openai__apiKey="sk-$(openssl rand -hex 32)"
export BOTNEXUS_API_KEY="$(openssl rand -hex 32)"
./BotNexus.Gateway
```

---

## Troubleshooting

### Agent Not Responding

1. Check `DefaultAgent` is set and matches a named agent (if using named agents)
2. Verify provider config: `Auth`, `ApiKey` (for apikey auth), or OAuth token (for oauth)
3. Check the channel is configured under the section documented by its channel page (for example, Telegram binds `channels:telegram` with a valid `botToken` and `agentId` and has no `enabled` flag)
4. View logs for provider initialization errors

### Token Expiration Errors

1. For OAuth providers (Copilot): Token is cached at `~/.botnexus/tokens/{provider}.json`. Delete it to re-authenticate.
2. For API key providers: Verify key is active and has sufficient quota

### MCP Server Connection Failures

1. For Stdio MCP: Verify `Command` exists and is executable
2. For HTTP MCP: Verify `Url` is reachable and server is running
3. Check `ToolTimeout` is sufficient for MCP operations
4. View logs for detailed error messages

### Extension Not Loading

1. Run `botnexus plugin list` and inspect the extension's reported state.
2. Verify the manifest entry assembly and compatibility metadata match the installed artifact.
3. Verify the extension is enabled at its documented configuration scope.
4. Inspect gateway startup diagnostics for discovery, signature, compatibility, or registration failures.

---

## See Also

- [BotNexus README](https://github.com/sytone/botnexus/blob/main/README.md) — Project overview
- [Architecture Guide](./architecture/overview.md) — System design and component overview
- [Cron and Scheduling Guide](./cron-and-scheduling.md) — Scheduled jobs and automation
- [API Reference](./api-reference.md) — Gateway REST API and SignalR hub docs
- [Extension Development](./extension-development.md) — Building custom channels, providers, and tools
