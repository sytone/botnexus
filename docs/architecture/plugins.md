# Plugin architecture

A **plugin** is a directory that bundles BotNexus components - skills, agents, commands, hooks
and MCP server definitions - so they can be distributed and installed as one unit instead of
being copied file by file.

This document describes the **on-disk contract**, the **install / update / remove
lifecycle**, **plugin-granularity trust catalogs**, how a plugin's skills join skill discovery,
how plugin MCP servers register, and how plugin-shipped agents reach the agent registry behind a
privilege fence.

## Directory layout

```
my-plugin/
  .botnexus-plugin/
    plugin.json        # the native manifest - its only required file
  skills/              # discovered by convention
  agents/
  commands/
  hooks/
  .mcp.json
```

The native manifest lives at `.botnexus-plugin/plugin.json`. The lifecycle also accepts a
bounded, experimental Claude import from `.claude-plugin/plugin.json`, as described below.
A root legacy `plugin.json` also supports the bounded skills-only import described below.
Without any supported manifest, only conventional skills content with an explicit operator-supplied
`PluginInstallRequest.Name` is accepted. The source URL and directory name never supply identity.

## The manifest

The native manifest uses a strict subset of Claude-style metadata and component fields. This
is not full Claude Code compatibility. Only `name` is required:

```json
{ "name": "hello-world" }
```

That single-field manifest is valid and complete. Components are **discovered by convention**
at the plugin root, so a well-laid-out plugin never needs to enumerate its own paths. The
native schema accepts explicit path fields (`skills`, `agents`, `commands`, `hooks`,
`mcpServers`), but schema acceptance does not mean every runtime consumer implements an
override. `PluginSkillRootResolver` uses only `skills/`; `PluginAgentConfigurationSource`
independently loads conventional `agents/*.json`. The MCP reader supports its explicit path
and otherwise probes `.botnexus-plugin/mcp.json`, then `.mcp.json`.

This distinction is load-bearing in the parsed model: an omitted component field deserialises
to `null`, meaning *discover by convention*. It is never normalised to an empty collection,
which would instead mean *this plugin deliberately has none*.

## Legacy root import: conventional skills and additive metadata

For maintainers importing a legacy portable skills package, the lifecycle accepts root
`plugin.json` without requiring BotNexus metadata. This is a bounded subset, not full Agent
Plugins 1.0 support. A `$schema` or `schemaVersion` declaration is rejected rather than
silently interpreted as legacy. The native parser remains strict and native-only.

The baseline requires a native-compatible `name` and accepts native metadata fields plus a
string `displayName` (retained in the original file, not projected into native metadata).
`skills` may be omitted, or name only `skills`, `./skills`, `skills/`, or `./skills/`, as a
string or single-element array. Skills continue through `PluginSkillRootResolver` and the
existing discovery and trust policies; this adds no second skill loader.

Optional enhancement metadata is selected in this order:

1. `.botnexus-plugin/plugin.json`
2. `botnexus-plugin.json`

The enhancement may omit identity and other baseline metadata. Missing fields inherit from
the baseline; non-conflicting object fields merge recursively. Contradictory duplicate values
fail with a diagnostic naming both files. The selected nested manifest entry takes precedence
over the root form; a malformed selected enhancement never falls back. A metadata directory
containing only preserved components (for example `mcp.json`) does not select a missing manifest;
in that case the root enhancement is used when present. Both source files stay
in the exact-file ownership and trust catalog. Removing enhancement metadata on a subsequent
update leaves the basic legacy package valid.

This import adds no executable capabilities. Known hooks, commands, agents, MCP and LSP
components are preserved as inactive owned files. Their declarations are classified, not
interpreted or externally resolved. Native enhancements cannot activate these components or
redirect/narrow the portable skills directory. A second foreign metadata envelope remains an
error (except the explicitly selected root marketplace catalog). Unknown fields, duplicate
JSON fields, links, path aliases and case-insensitive collisions still fail closed.

Receipts record `manifestFormat: "Legacy"`; updates revalidate the source and removal uses the
existing exact-file receipt, preserving unowned files. Versioned Agent Plugins manifests,
portable MCP/agent projection, monorepo subpath selection, richer provenance receipts and
private-source authentication acceptance remain outside this slice of #4726.

## Experimental Claude import: conventional skills only

This bounded implementation is for plugin authors and maintainers who need conventional
skills to enter the existing install, update, trust-catalog and exact-file removal lifecycle.
`PluginImportAdapter` validates fetched content in staging, before any file is promoted. It
does not execute plugin scripts, rewrite source manifests, or create a synthetic native
manifest. Original plugin files remain part of the installed file receipt.

| Input or capability | Bounded support |
| --- | --- |
| Native `.botnexus-plugin/plugin.json` only | Existing strict schema and ordinary lifecycle behavior remain supported. Linked metadata files or directories, including dangling links, are now rejected by staging preflight. |
| Claude `.claude-plugin/plugin.json` only | Required native-compatible `name`; optional `description`, `version`, `author`, `homepage`, `repository`, `license`, `keywords`, validated against native metadata rules. Unknown fields and duplicate fields, including nested duplicates, fail. |
| Conventional `skills/` | Supported through the existing skill-root resolver and skill discovery. |
| Claude `skills` declaration | Omitted, `"./skills"`, `"skills"`, or a one-element array containing either path. Empty, custom, additional or escaping paths fail rather than being ignored. |
| Claude hooks, commands, agents, MCP or LSP declarations | Preserved but inactive, including empty values. Fixed warnings report each skipped category; unsupported internals are not interpreted. |
| Discovered behavior in a Claude or manifestless import | Conventional agents, commands, hooks, MCP and LSP paths are classified without opening their payloads. Files remain owned, but cannot activate. |
| Both manifests | Native whole-manifest authority, with no metadata inheritance. Execution stays skills-only even when native metadata wins; known component declarations are skipped, while custom skill paths still fail. Claude content must pass the bounded checks and declare the same identity. A malformed present native manifest fails; there is no Claude fallback. |
| Missing both manifests | Requires an explicit `PluginInstallRequest.Name` validated by the native identity schema and at least one regular `skills/<skill>/SKILL.md` file with canonical spelling. Missing or empty skills, a loose root `SKILL.md`, and nested-only skill files do not qualify. No manifest is written to disk. |
| Missing or invalid manifestless identity | Rejected. No identity is inferred from the source, checkout directory, or skill name. |
| Present malformed or linked metadata | Rejected, never reinterpreted as manifestless content. Native manifest validation remains authoritative when present. |
| Claude and manifestless path safety | Staging preflight rejects symbolic links and reparse points (including dangling links), nonportable names, case-insensitive destination collisions, and noncanonical conventional root names. Manifestless skill entry files must be spelled `SKILL.md`. |
| Claude/Copilot marketplace relative selection | Explicit `PluginInstallRequest.MarketplacePluginName` selects one entry from the fetched repository's `.claude-plugin/marketplace.json` or `.github/plugin/marketplace.json`; see the limited matrix below. No automatic reinterpretation of ordinary requests. |
| Consent, UI or extra component execution | No expansion in this stage; known unsupported components yield explicit partial-support warnings, never execution. |

The installed receipt stores `manifestFormat` as `"Native"` or `"Claude"` for the selected
manifest, including `"Claude"` for accepted manifestless imports. Manifestless receipts keep the
operator-supplied name and have no manifest version. Updates pass the recorded name back to
staging validation; a later manifest cannot silently rename the installed plugin. Removal uses
the existing exact-file receipt and preserves unowned files. Older receipts without the format
field default to `Native`. Successful updates refresh
the format along with the manifest version and file set. A rejected candidate revision leaves
the installed content and receipt untouched. Format selection does not grant trust: the
existing skill validation and content-trust policies still apply.

The strict native schema and `PluginManifestParser.ParsePluginDirectory` remain native-only.
The separate adapter is a lifecycle import boundary, not a general Claude manifest parser or
a promise that arbitrary Claude plugins work in BotNexus.

## Persisted partial-support policy

For developers integrating plugin consumers, `InstalledPlugin.SkillsOnly` is the activation
boundary. Foreign, manifestless, dual-manifest and explicitly selected marketplace imports
persist this policy. `SkippedComponents` records the fixed categories `agents`, `commands`,
`hooks`, `mcp` and `lsp`. The agent source checks policy before opening descriptors. The MCP
registrar requires a configured `PluginStateStore` and resolves the exact identity and canonical
direct-child directory before trust evaluation, declaration parsing or server start. Missing,
unreadable, null or ambiguous policy is refused; a missing record never means native. Linked
policy/content paths are refused. Standalone native registration is a separate `RegisterNativeAsync`
path with a validated `NativePluginMcpAdmission` bound to an explicitly configured
`NativePluginMcpAuthority`. That authority requires a standalone root disjoint from the configured
installed root. All installed-root descendants are denied regardless of missing, null, blank or
unreadable installed state. The registrar requires the same authority instance and installed
boundary, revalidates the admission, and rejects linked paths plus foreign/installed ancestry.
An absent record or native-shaped nested payload never grants standalone authority. Without
explicit authority configuration this alternative is unavailable. These are point-in-time
checks, not a concurrent filesystem-tamper transaction. No foreign hook, command or LSP execution path is added.

Install/update API receipts and get/list projections expose `skillsOnly`, `skippedComponents`
and `warnings`. The CLI prints this structured JSON unchanged. Warnings use at most six fixed
messages and contain no publisher-controlled payload, path, command or URL. Skills-only policy
is reported even when there are no skipped categories. Successful replacement refreshes policy
and categories; pinned and same-revision operations report the existing installed state.

Older Claude/Legacy records remain skills-only even without the new policy field. Older native
records keep native behavior, unless they recorded explicit marketplace selection. A stored
false value cannot override a foreign format. Original manifests are never rewritten. Updates
still validate before replacing content; removal uses exact file ownership and preserves local
unowned files. This is not arbitrary schema support, dependency installation or foreign execution.

## Marketplaces

A marketplace catalog lists plugins available from a publisher. It requires `name`, `owner`
and `plugins[]`; each entry requires a `name` and a `source`.

```json
{
  "name": "core-marketplace",
  "owner": { "name": "BotNexus Team" },
  "plugins": [
    { "name": "hello-world", "source": "https://example.com/hello.git" }
  ]
}
```

### Experimental explicit Claude and Copilot marketplace selection

This is one bounded slice of #4640, not full Claude marketplace compatibility. The separate
`ClaudeMarketplaceSelection` staging helper does not change the native catalog parser or schema.
It follows [Claude's repository-root relative source rule](https://code.claude.com/docs/en/plugins/marketplace-reference).
The existing endpoint binds `PluginInstallRequest` directly, so its optional
`MarketplacePluginName` property is available to API callers as `marketplacePluginName`.
The CLI forwards the same selection without rewriting the repository URL:

```shell
botnexus plugin install https://example.test/catalog.git --marketplace-plugin chosen --reference main
```

The selector probes canonical `.claude-plugin/marketplace.json` and
`.github/plugin/marketplace.json` paths after tree preflight. Exactly one must be present;
both present, malformed catalogs and case aliases fail closed, without dialect fallback.
The latter path supports the inspected Copilot relative-source catalog shape, including
entry-level descriptive `version`. Generated native catalog requests leave the selector null.
Marketplace registration persistence, catalog browsing and init/UI selection remain a later stage.

| Capability | Limited support |
| --- | --- |
| Fetch and revision | Fetch the whole source once using the existing transport and requested reference. Record its resolved revision, source, reference, `marketplacePluginName`, `marketplaceCatalogPath` and `marketplaceSourcePath`; update replays repository/reference/identity and revalidates the current catalog, refreshing path evidence only on successful replacement. No additional entry source is fetched. |
| Selected source | String `"./"` or `"./contained/subdir"`, resolved from the fetched root, not `.claude-plugin/`. Nested selection detaches only that subtree before import. Root selection owns the whole root, including its catalog, so all root content must pass the skills-only checks. |
| Identity | Explicit selector, selected entry name and any plugin manifests must agree exactly and pass native identity rules. Optional request `Name` must agree too. A manifestless selected directory uses the selector as explicit identity and still requires canonical skill files. Catalog-only root metadata is permitted for this case only when `.claude-plugin` contains exactly the canonical `marketplace.json` file. Empty metadata directories and nested catalog-only metadata are rejected. |
| Catalog shape | JSON object with nonempty `name`, required `owner` object with nonempty string `name`, and `plugins` array. Optional owner `email` and `url` must be strings. Optional descriptive `metadata` (`description`, `version`) and string `$schema` are not executed or fetched. Other catalog metadata fields, including path overrides, fail. Each entry needs a valid name and source. |
| Selected entry fields | `name`, `source`, and descriptive `description`, `author`, `homepage`, `repository`, `license`, `keywords`. Metadata uses native type validation. Copilot catalogs additionally accept descriptive `version`, validated but never merged into the package manifest. Claude entry version overrides still fail. Component fields, `strict` and unknown selected-entry fields fail, even if null or empty. No inheritance or partial component import. |
| Unsupported selected sources | Typed objects (including GitHub, git, URL, package and other remote forms), absolute paths, URIs, traversal, backslashes, percent encoding, empty/dot segments, trailing slash except `./`, and nonportable segments fail. |
| Safety and bounds | Catalog reads stop at 1 MiB plus one byte and reject over-limit UTF-8 bytes. Duplicate fields anywhere and duplicate plugin names fail. The entire fetched source must pass link/reparse-point, portable-name and collision preflight before metadata is opened; this intentionally rejects unsafe unselected siblings too. |
| Unselected entries | Never fetched, promoted or activated. Their names/source presence and global duplicate fields are checked; unsupported source types or component declarations in unselected entries do not activate anything. |
| Imported components | Existing conventional-skills discovery, trust checks and exact-file receipts remain in use. Selected native-only manifests have skills-only activation policy too. Known components stay inactive; custom skill paths still fail. Native metadata authority and legacy additive enhancement rules remain unchanged. |
| Update/removal | A rejected staged candidate preserves the previous receipt and content. A successful update refreshes revision, files and trust catalog; removal deletes only recorded files. Existing pinning and same-revision behavior are unchanged. |

The link-free preflight is deliberately stricter than checking only the selected subtree.
This stage does not provide arbitrary HTTP catalog loading, full upstream schema validation,
plugin dependency resolution, marketplace version constraints, component overrides, consent or
foreign hook execution. A selected root-source plugin with known component declarations can import its skills. Its hooks
and other unsupported components remain on disk and are explicitly reported as inactive.

## Schema is the single source of truth

Two JSON Schema files define the native manifest and marketplace contracts:

- `src/extensions/BotNexus.Extensions.Plugins/Schemas/plugin-manifest.schema.json`
- `src/extensions/BotNexus.Extensions.Plugins/Schemas/marketplace.schema.json`

`PluginManifestParser` **loads** these schemas (embedded from the same checked-in files) and
validates against them. It contains no hand-written list of field names or required fields.
This mirrors how the `botnexus-maintenance` skill's `reference/issue-schema.json` is the single
source of truth for the issue linter, and it exists because every consumer that re-derives a
shape eventually drifts from it - which is precisely what happened to the label taxonomy and
the issue schema before they were centralised.

Tests assert that the parser's reported required-field set equals the `required` array read
directly out of the schema text, so the two cannot silently diverge. Adding a required field
to the schema is therefore sufficient - and necessary - to make the parser enforce it.

## Rejection, not coercion

A manifest that does not match the schema is **rejected**, and the resulting error names the
offending field. There is no best-effort coercion:

- a missing `name` is an error, not a defaulted empty string;
- `"name": 7` is an error, not the string `"7"`;
- an unknown field such as `"skilz"` is an error, not silently ignored.

Silently ignoring a misspelled field is the worst outcome available: the author believes their
plugin declares something it does not, and nothing ever tells them otherwise. Guessing at an
unknown shape means installing something the author did not write.

`ParseManifest` returns a `PluginParseResult<T>` carrying either the typed value or every
validation error found, rather than throwing on the first problem, so a scan across many
plugin directories can report all bad manifests in one pass.

## Lifecycle

`PluginLifecycleManager` owns install, update and remove over a **plugin root** - a single
directory holding one subdirectory per installed plugin, plus an `installed-plugins.json`
state document recording what is installed.

### Awaited runtime integration

Core `BotNexus.Extensions.Plugins` owns an `IPluginLifecycleParticipant` contract, not an MCP
project reference. Its context carries the installed identity and source/version receipt, the
parsed manifest, and the materialised directory. `BotNexus.Extensions.Plugins.Api` is the
production composition root: it references Plugins and Mcp and supplies
`PluginMcpLifecycleParticipant` over the existing `PluginMcpServerRegistrar` and
`McpServerManagerHost`. It does not create a second transport implementation or server registry.
The existing optional `IPluginInstallObserver` still provisions cron after successful install;
it is not the activation contract.

Install awaits activation after promotion and catalog generation. Update awaits old-server
teardown before replacing files and then awaits new activation. Removal awaits teardown before
it deletes any recorded file or receipt. `RemoveAsync` is the asynchronous entry point; legacy
`Remove` callers synchronously wait for the same contract rather than launching background work.
Mutations remain serialized by the lifecycle manager.

The adapter passes `manifest.McpServers` unchanged, including `null` for convention discovery.
The registrar receives the installed
plugin store, so activation passes the same installed-identity admission as any other plugin MCP
registration. A skills-only plugin keeps its MCP content inactive: activation is a successful
no-op, not a failure. No declaration is a successful no-op. Server names remain plugin-scoped, and teardown selects
only that scope. Trust is evaluated before startup through the existing `PluginTrustGate` and
content catalog verifier. Composition defaults to the existing Disabled posture; an injected
gate or evaluator can select Warn or Enforce. Enforce refusal is an activation failure, never a
successful install with silently absent servers. This stage does not add a trust configuration
surface, session tool refresh, or restart-time rehydration of installed servers.

Activation refusal, startup failure and cancellation trigger compensation. Install stops any
partial servers and removes its recorded files/receipt. Update snapshots the old recorded files
before retirement, removes candidate files, restores the old receipt/content, and reactivates the
last known good declaration. User-owned files outside the recorded set are preserved. Cleanup
uses a fresh 30-second cancellation budget rather than the cancelled request token. A failed
compensation is explicitly reported as failure: potentially active content retains its recovery
receipt, and a failed update retains a recovery snapshot whose location is recorded only in local logs.
There is no crash-atomic transaction across processes, files and the state document.

The registrar records attempted ownership before each startup await and drops ownership only
after successful teardown. The manager host requires startup to actually complete (ordinary
best-effort configured-server startup is unchanged). Selective manager teardown propagates
failures and keeps failed connections available for retry. Neither partial activation nor failed
teardown is reported as a successful lifecycle operation.

### Transport

The transport is `git clone`, a settled decision in #2623: it supplies private-repository
authentication and version pinning without inventing either. It sits behind
`IPluginSourceFetcher`, so the lifecycle can be exercised - including fault injection part way
through materialisation - with no network and no git binary. `GitPluginSourceFetcher` is the
production implementation and itself delegates process execution to `IGitCommandRunner`.

The fetcher reports the **resolved revision** (the commit SHA), never the requested reference.
Recording `main` would make the question "has the source moved since install?" unanswerable,
and that is precisely the question update exists to answer. The installed record therefore
carries both: `reference` is what update re-resolves, `resolvedVersion` is what is on disk.

### Git source admission, authentication and diagnostics

The Git fetch boundary admits a conservative source grammar before invoking Git. Supported
forms are `https://host[:port]/path`, `ssh://[user@]host[:port]/path`, and
`user@host:path` (including an absolute remote path). Hosts use ASCII letters, digits, dots
and hyphens; SSH usernames use letters, digits, underscores, dots and hyphens. Repository
paths use letters, digits, underscores, dots, hyphens, slashes and tildes, with a nonempty
first segment. IPv6 literals and percent-encoded sources are not supported by this grammar.

HTTPS user information, SSH passwords, query parameters, fragments, whitespace, control
characters and backslashes are rejected, not stripped or normalized. Other transports,
Git remote-helper syntax (such as `ext::`), file URLs and local paths are rejected too.
An SSH username such as `git@` is supported; it is not an inline password. **Local
user-checkout handoff is not supported.** A checkout accessible to a user's shell is not
an alternative installation source.

Git owns authentication in the **actual gateway or container environment**. This path does
not use HTTP marketplace credential providers, browser sessions or cookies. Access from a
user's shell does not establish access for the gateway. After a fetch failure, check Git
availability, connectivity and repository access in that actual environment, then retry.
A Git failure alone does not establish a permission or credential problem.

Source rejections and fetch failures use fixed diagnostics. Fetch exceptions and the lifecycle
fetch boundary do not expose the raw source, Git stdout/stderr, runner exception messages or
inner exception chains. Caller-requested cancellation remains cancellation, without runner
details. This is a bounded fetch-boundary contract (Refs #4151), not a claim that marketplace
metadata or all plugin state and response projections are private. Admission does not grant
trust: manifest validation and content trust checks still apply.

### Install is all-or-nothing

Content is fetched and its manifest validated in a staging directory **outside the plugin
root**, and promoted into place only once it is known good. A clone that dies mid-transfer
therefore cannot leave a partial plugin directory behind - there is nothing to clean up at the
destination because nothing was ever written there.

This is structural rather than a cleanup handler, because a partially materialised plugin is
worse than a failed one: it looks installed to every later consumer, so a half-written skill
set would be discovered and used as if it were complete.

Installing over an already-installed plugin is refused rather than silently overwriting it: the
existing record is the only thing that knows which files the previous install wrote.

### Update preference: pinning is opt-in

Every installed plugin carries `updatesEnabled`, defaulting to `true`. Update re-resolves the
source and replaces content only when it is enabled; a pinned plugin is left completely
untouched and the source is not even fetched, since cloning a pinned plugin costs a network
round trip to reach a foregone conclusion. `SetUpdatePreference` lets a plugin be pinned after
the fact without reinstalling it.

When the source resolves to the revision already on disk, nothing is replaced. That keeps a
scheduled update across many plugins from rewriting every directory on every run.

### Removal is exact-set, never pattern-matched

Install records **every file it wrote**, as forward-slash relative paths, and removal deletes
exactly that set. Directories are pruned only when they are empty afterwards.

Deleting the plugin directory wholesale would be simpler and wrong. A user who drops a local
override, a note or a log file next to plugin content would silently lose it - including a file
nested inside a directory the install created. Pattern-matching the directory at removal time
fails the same way, and worse, it fails on content that merely *looks* like plugin content.
The recorded set is the only description of ownership that is actually true.

The same recorded set drives update: the previous content is retired file by file, so anything
the user placed alongside a plugin survives an update just as it survives a removal. Git's own
`.git` metadata is never promoted - it is an artefact of the transport, not plugin content, and
copying it would make every plugin directory a nested repository.

## The update trigger is a cron job, not a startup check

Claude Code and Copilot check their plugins when the framework starts, because their host is a
short-lived CLI process that starts many times a day. **BotNexus is an always-up gateway.** On a
box that stays up for weeks, "check on start" means "never check" - and it would pass every test,
because the test harness restarts the process on every run. Copying that trigger would ship a
plugin system that silently stops updating and looks healthy while doing it.

The extension therefore contributes an agentless **`plugin-update` cron action** and provisions one
platform-wide job for it. The relevant properties:

| Property | Value | Why |
|---|---|---|
| Action type | `plugin-update` | Dispatched by `CronScheduler` through the same `ICronAction` enumerable as every built-in action. There is no second dispatch path. |
| `agentId` | `null` | Plugins are installed into the gateway, not an agent. `CronJob.AgentId` is already nullable and the scheduler's session-rebonding pass skips agentless jobs, so no "system job" concept was needed. |
| Cost | none | No session is bonded and no model is resolved. Cost and tool-count fields stay `null` - the platform's "not measured" reading - never zero. |
| Job id | `plugin-update` | A fixed constant, not derived from an agent: the id *is* the guarantee that exactly one such job exists. |
| Default schedule | `0 3 * * *` | Off-hours, staggered before the 04:00 skill-review pass. |

### Provisioned on install, and then left alone

The job is created by the act of installing a plugin - the moment it first becomes meaningful -
and only when the install fully succeeded. A failed install materialised nothing, so a job
provisioned for it would run forever over content that does not exist.

Once the job exists it is **never modified**. The provisioner reads the store and returns early;
it does not upsert a canonical definition. A schedule the user edits, or a job the user disables,
survives every subsequent install. This mirrors `SkillReviewCronProvisioner` and is the opposite
of the heartbeat provisioner, which deliberately force-resyncs. To turn the loop off, **disable**
the job rather than delete it: a deleted job is recreated by the next install.

Provisioning failure is logged, not propagated. The plugin is already on disk with its record
written, and reporting that as a failed install would be a lie the caller could act on
destructively.

### One plugin's failure is not the run's failure

Each plugin is updated inside its own error boundary and the run continues past a fault. Aborting
on the first failure would let a single unreachable source silently freeze every other plugin on
the gateway at its installed revision - visible for the broken plugin, invisible for all the
healthy ones. The run is recorded as an error only when *every* enabled plugin failed, because at
that point there is no partial success left to protect.

The update preference is read before any work, so a pinned plugin's source is never fetched. A
filter applied after the fetch would cost a clone per run to reach a foregone conclusion, and would
make "pinned" observationally identical to "already current".

## MCP servers

A plugin may declare MCP servers. They are registered with the **existing** `McpServerManager`
in `BotNexus.Extensions.Mcp`, never with a plugin-only registry: plugin servers are ordinary MCP
servers, and a second registry would mean a second lifecycle, a second warmup path and a second
place for a leaked server process to hide.

`PluginMcpServerRegistrar` owns the policy; `IMcpServerHost` is the narrow seam it talks through
so the policy is testable without spawning real servers. `McpServerManagerHost` is the only
production implementation and does nothing but delegate.

### Collision is impossible by construction

Every declared name is scoped **at registration time** into `plugin:<plugin>:<server>`. Two
plugins that both declare `github` register as `plugin:alpha:github` and `plugin:beta:github`
and both resolve. This is deliberately not detect-and-warn: a collision that has to be detected
is a collision that already happened, and which plugin won would depend on discovery order.

The separator is a character a plugin identifier cannot contain - plugin names are lowercase
kebab-case - so a scoped id parses unambiguously back into its two parts. An unscoped id, such
as a user-configured server, is never claimed by any plugin.

### Declaration file

The manifest key `mcpServers` names the declaration file. As with every other component, `null`
means *discover by convention* rather than *has none*: `.botnexus-plugin/mcp.json` then
`.mcp.json` are probed in order. Both the wrapper form (`{ "mcpServers": { ... } }`) and a bare
root map are accepted, the latter because that is what the equivalent files in the wider MCP
ecosystem look like.

An explicit manifest path is still confined to the plugin directory. A manifest is authored by
whoever wrote the plugin, so treating its path as trusted would let a plugin point the loader at
any file on the host and have the contents parsed as server configuration.

### Removal unregisters exactly that plugin's servers

Selection is by the plugin scope encoded in the server id, so removing a plugin can never take
down a server another plugin - or the user's own configuration - registered, even when the two
declared the same name.

### Trust is decided before anything starts

Under `Enforce`, an untrusted plugin's servers are **never handed to the manager** - not started
and then stopped. An MCP server start is a process spawn or an outbound credentialled
connection, so "start it and reconsider" would already have done the damage. Under `Warn` the
failure is logged and registration proceeds; under `Disabled` no verification happens.

`PluginTrustMode` mirrors `SkillTrustMode` member for member, pinned by an architecture fence.
Plugins reuse the skills trust model rather than introducing a second vocabulary,
because two vocabularies is how the enforced set and the reported set drift apart.

## Skill discovery

A plugin's `skills/` directory participates in the existing skill merge at the **global/shared
tier**. `SkillSource` has a `Plugin` member and `SkillDiscovery` scans plugin skill
roots immediately *before* the global directory, which is how the merge dictionary expresses
"lower priority".

The resulting precedence is `Plugin` < `Global` < `Agent` < `Workspace`. Plugin and global sit
at the same conceptual tier - both are visible to every agent - but a name collision resolves
in favour of the global directory. A plugin may add capability; it may never silently displace
a skill the operator wrote themselves, because installing a plugin should not change the
meaning of a name that already worked.

### The installed record decides what contributes

`PluginSkillRootResolver` derives skill roots from `installed-plugins.json`, never by
enumerating subdirectories of the plugin root. This is the same reasoning that makes install
refuse an existing-but-unrecorded directory: such a directory has no known provenance and no
removal manifest. Discovering skills out of it would be a trivial way to smuggle content into
every agent's prompt by dropping a folder next to real plugins.

The resolver returns plain directory paths and nothing else. Parsing, validation, the security
scan and trust verification all already live in `SkillDiscovery`, and a second discovery
implementation for plugins is precisely how the enforced set and the surfaced set drift apart.

### Trust

Plugin skills are verified by the existing per-skill `SkillTrustVerifier` on the shared scan
path, so `Disabled` / `Warn` / `Enforce` behave identically to any other skill: under `Enforce`
a skill whose `trust.json` catalog does not match its content is skipped and the refusal is
logged; under `Warn` it is loaded and the violation logged.

Note that this is trust at **skill** granularity, applied to skills that happen to come from a
plugin. Trust at **plugin** granularity - a catalog generated over the whole plugin at install
time - is described in [Plugin trust catalogs](#plugin-trust-catalogs) below.

## Plugin-shipped agents

A plugin may ship agent descriptors under its own `agents/` directory, one JSON document per
agent. `PluginAgentConfigurationSource` surfaces them as a **second
`IAgentConfigurationSource`**, which `AgentConfigurationHostedService` already knows how to
reconcile - it loads every registered source at startup and merges the results. Plugin agents
therefore need no reconciliation logic of their own, and none was added: a second reconciliation
path is how two sets of agents drift into disagreeing about which descriptor won.

As with skills, **the installed record is the authority**. Descriptors are read only from
plugins recorded in `installed-plugins.json`; a directory dropped next to real plugins has no
provenance and contributes nothing.

The source does not watch. `Watch` returns `null`, which the hosted service already treats as
"this source does not notify". Plugin content changes only through install, update or remove -
all explicit operations - so a filesystem watcher would be a second, racier notification path
for events the lifecycle manager already knows about.

### What a plugin agent may declare

A plugin arrives from a marketplace, so its agent descriptor is untrusted input. BotNexus adopts
the Claude Code constraint directly: **a plugin-shipped agent may not declare hooks, MCP servers,
isolation escalation, or file access beyond the installing user's own ceiling.**

| Serialized JSON category | Fields | Handling |
|---|---|---|
| Identity and presentation | `id`, `displayName`, `emoji`, `description` | Bound and projected |
| Model selection | `model`, `provider`, `allowedModels`, `thinking`, `contextWindow` | Bound and projected |
| Prompt content | `systemContext` | Bound and projected as inline instructions. |
| Tool ids and limits | `toolIds`, `maxConcurrentSessions` | Bound and projected |
| File access | `fileAccess` | Bound, then **narrowed** to the installing user's ceiling |
| Host provenance | `metadata` | Unsupported as plugin input; ignored. The host writes only `metadata.plugin`. |
| Benign descriptor options outside the serialized subset | `order`, `cacheRetention`, `memory`, `soul`, `heartbeat`, `dateTimeInjection`, `conversationRetention`, and other unknown non-privileged fields | Unsupported and ignored for forward compatibility |
| Privileged descriptor fields | `isolationStrategy`, `isolationOptions`, `kind`, `shellCommand`, `extensionConfig` (hooks, MCP servers), `subAgents`, `subAgentRoles`, session access, and conversation access | The **entire JSON document is rejected at load**, and the diagnostic names the exact JSON field |

`toolIds` is declarable because a tool id names a tool the *host* has registered; an id the host
does not know resolves to nothing. Declaring one cannot conjure a capability the user has not
already installed.

A rejected descriptor is **skipped entirely**, with an error naming the offending field, and the
agent does not load. It is never loaded at reduced privilege: "load it anyway but ignore the
dangerous bit" is indistinguishable at the call site from "the author's intent was honoured".

### File access is narrowed, not refused

`fileAccess` is the one member with a coherent reduced form, so it is clamped rather than
rejected. Grants are intersected **by containment** - a declared path survives when it is at or
beneath a path the ceiling already allows, so a plugin may legitimately ask for a subdirectory of
a granted tree. Denials go the other way and are **unioned**: the ceiling's denied paths always
apply, because a plugin must not be able to un-deny a path by omitting it. Narrowing is logged,
so an author whose declaration did not fully take effect can find out.

Grant entries and their ceiling entries must be **fully qualified absolute paths**. Relative
entries (including drive-relative or current-drive-rooted paths on Windows) are dropped: without
an explicit origin, resolving a grant against the process directory for admission and then the
agent workspace for use could authorize a different directory. Use absolute paths even
when the two directories happen to coincide today.

Non-glob denied paths must also be fully qualified, in both the plugin declaration and the
installing ceiling. An ambiguous relative denial rejects the descriptor with a
`FileAccess.DeniedPaths` diagnostic rather than dropping the denial or moving its meaning to a
new workspace. Glob denials remain unchanged because the runtime matches them as patterns,
not workspace-relative directories. Absolute denials retain precedence over read/write grants.

A plugin that declares no `fileAccess` is **not** handed the ceiling as a grant; it keeps the
host's default, workspace-only behaviour. And when the installing user has no path grants of
their own, a plugin-declared policy narrows to nothing - a plugin can never be granted more than
the user who installed it.

### The fence is structural, not a list of forbidden names

The obvious implementation is a deny-list of dangerous member names. That list is correct only on
the day it is written: the next property added to `AgentDescriptor` is not on it, so it becomes
plugin-declarable the instant it exists - silently, with no error and no log.

So `PluginAgentDescriptorFence` inverts the default. It reflects over the descriptor's settable
members and classifies them as *declarable* or *narrowed*; the **fenced set is the computed
complement**, never a literal list. A member added tomorrow is fenced tomorrow, and the failure
mode of forgetting is "the new member is rejected", not "the new member is granted".

`PluginAgentPrivilegeFenceArchitectureTests` pins that structure, in the shape of a fingerprint
fence: widening the declarable set fails the architecture test until the same
decision is mirrored in it. Growing the plugin privilege surface therefore cannot happen as a
quiet one-line edit - it requires editing a test whose whole purpose is to be read.

The on-disk `PluginAgentDefinition` shape is a second, cheaper layer: it binds only the
supported serialized subset above. Before binding, the source compares top-level JSON names against
the structural descriptor classification. A privileged field such as `isolationStrategy` rejects
that complete document and is named in the error. Unknown benign fields remain ignored, and
serialized `metadata` never replaces host-owned plugin provenance.

Runtime sandboxing of the resulting agent is out of scope: the fence governs what the descriptor
may **declare**.

## Plugin trust catalogs

A plugin ships executable content, so it is a supply-chain surface. Install therefore records a
SHA-256 **trust catalog** at `<plugin>/trust.json`, generated over the content install actually
materialised.

```json
{
  "version": 1,
  "generatedAt": "2026-09-04T12:00:00+00:00",
  "entries": [
    { "path": ".botnexus-plugin/plugin.json", "sha256": "...", "updatedAt": "..." },
    { "path": "skills/demo/scripts/run.ps1", "sha256": "...", "updatedAt": "..." }
  ]
}
```

This is the **same catalog format and the same hasher** the skills trust model uses. There is one
implementation in the platform, `ContentTrustCatalog`; `SkillTrustVerifier` is a documented
forwarding shim over it. A second hashing mechanism is how the enforced set and the reported set
drift apart, which is the defect a single trust model exists to prevent.

### Modes

`PluginTrustGate` applies one of three postures, matching `SkillTrustMode` member for member:

| Mode | Verifies | Modified content |
|---|---|---|
| `Disabled` | no | permitted, not logged |
| `Warn` | yes | **permitted**, logged as a warning |
| `Enforce` | yes | **refused**, logged as an error |

`Warn` deliberately still logs. A Warn that permitted silently would be indistinguishable from
`Disabled`, and the whole point of the mode is to make a tamper visible on a fleet that cannot yet
afford to fail closed.

### What the catalog covers

Every file install materialised - including the plugin's own `.botnexus-plugin/plugin.json`. The
manifest is the most security-relevant file in the tree, so skipping dot-directories (as the skills
policy does, since a skill's dot-directories are editor metadata) would leave a plugin's declared
identity freely editable after install.

Because the catalog is exhaustive, plugin verification also reports **unlisted** files: content
present on disk and absent from the catalog is a violation, not something to ignore. A file dropped
into an installed plugin was not installed by the platform, and calling such a plugin trusted would
make the catalog a claim about an unnamed subset.

The two postures differ deliberately:

| | Skills | Plugins |
|---|---|---|
| Files catalogued | scannable script files only | every materialised file |
| Dot-directories | skipped | walked |
| Unlisted file on disk | tolerated | violation |

A skill legitimately sits beside documentation and assets that were never script content, so
hashing them would turn a README edit into a trust violation. A plugin's content set is defined by
what install wrote, so it has no such ambiguity.

### Update regenerates the catalog

Update replaces content, so it rewrites `trust.json` for the new content. A stale catalog would
describe files that no longer exist and would make every successfully updated plugin fail
verification - an availability bug wearing a security hat.

If the catalog cannot be written, the install does **not** fail: the content is already on disk, and
reporting a failed install the caller could act on destructively is worse than an unverifiable
plugin. Failing open here hands out no trust, because a missing catalog is itself a refusal under
`Enforce`.

## Marketplace registry

See [Marketplace registration](../development/marketplace-registration.md) for the configuration-only
registry, CLI commands, API contract, and limits. Registration does not clone or install content;
disabling or removing a registration does not uninstall installed plugins.
