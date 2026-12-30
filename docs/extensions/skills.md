# Core skills

Skills are a core platform capability for loading, managing, and injecting skill knowledge into agent prompts. The `skills` tool lets agents discover and activate domain-specific knowledge packages.

## What It Does

- **Discovers skills** from the global skills directory (`~/.botnexus/skills/`) and per-agent workspace skills
- **Injects skill context** into agent system prompts via the prompt pipeline hook system
- **Provides the `skills` tool** with `list`, `load`, and `view_file` actions for on-demand skill activation
- **Exposes explicit alias tools** (`skills_list`, `skill_view`) that map to the multi-action `skills` tool for better model ergonomics
- **Tracks skill usage telemetry** (view/use/patch counts) in SQLite, readable via the skills API (see [Extension Telemetry](telemetry.md) for the sanctioned seam extensions use)
- **Manages skill lifecycle** — loading, caching, and unloading skill content

## Enabling

Skills are enabled by default, independently of extension loading. No extension installation or manifest is required. Existing explicit opt-outs are preserved during upgrades.

The Portal's Skills navigation is also part of core and no longer depends on the loaded-extension
list. Disabling skills for an agent removes its skill tools and prompt context, not the operator's
Skills administration page.

Core skills use the platform's configured home: shared skills and prompts live under
`BOTNEXUS_HOME`, agent skills follow the platform agent directory, and usage telemetry follows
`BOTNEXUS_DATA_DIR` when configured. Without overrides, existing home-relative paths are unchanged.

Every agent, including agents created through `create_agent`, can read, create, and edit skills
in both of these locations by default:

- **Shared skills:** the `skills` directory under the configured platform home, visible to all
  agents. Use `scope: shared` when creating a shared skill.
- **Agent-local skills:** the `skills` directory under that agent's platform directory, visible
  to that agent. Use `scope: agent` when creating a private skill.

`allowSkillCreation`, `allowSkillDeletion`, and `allowSharedSkillManagement` default to `true`.
An omitted permission inherits the agent-default value; an explicit named-agent value overrides
it. These permission gates are enforced only when `protectionsEnabled` is `true`. By default,
agents can manage shared and personal skills even if an older world configured write restrictions.
Operating-system permissions still apply.

Existing and newly created agents also receive access to these two roots through their normal
file tools. You do not need to add the skills directories to `allowedReadPaths` or
`allowedWritePaths`, even when you already use custom file allowlists. The runtime adds only the
shared skills root and that agent's own skills root, not the whole platform home or another
agent's private directories. Explicit file `deniedPaths` still take precedence. With protections
enabled, disabling skill creation prevents implicit write access. Linked skill roots also receive
their physical read/write grants when links are permitted. These defaults take effect when the deployed
gateway creates the agent's next session; existing agent configurations need no manual edits.

To disable skills for inheriting agents:

```shell
botnexus config set agents.defaults.skills.enabled false
```

For one agent, use `agents.my-agent.skills.enabled`. An explicit agent value overrides the
default; an omitted `enabled` inherits it even when the agent has other skills settings.

### Upgrading from the Skills extension

On the first gateway startup after deploying this version, BotNexus automatically moves
`agents.defaults.extensions.botnexus-skills` to `agents.defaults.skills` and
`agents.<id>.extensions.botnexus-skills` to `agents.<id>.skills`. Older
`gateway.extensions.defaults` settings are normalized first.

- All authored properties move, including unknown settings, allow/deny lists, limits, trust
  posture, write restrictions, and scoped security acknowledgements.
- Skill protections now default to **off**, including in upgraded worlds. Old policy values
  remain stored but are inactive until you explicitly set `protectionsEnabled: true`.
  No configuration rewrite is needed to receive the new default.
- Existing native properties win on conflicts, including explicit nulls. Missing native
  properties are filled from the old block.
- Explicitly disabled Skills manifests and disabled extension-loader settings preserve an
  opt-out. Native explicit values still win.
- Consumed extension settings are removed. Stale `botnexus-skills` manifests are ignored,
  preventing duplicate tools, hooks, and endpoints.
- The upgrade uses the canonical configuration writer and its normal lock, transaction, and
  backup policies. SQLite remains authoritative when populated; an absent JSON projection
  stays absent. Repeated startup does not repeat the migration.

Malformed or ambiguous legacy settings stop the upgrade without changing configuration.
Correct the reported settings and restart. Inspect migrated settings with
`botnexus config get agents.defaults.skills`, then start a new agent session and ask it to
list its skills.

Before deploying, retain an operator backup of the authoritative configuration for rollback.
An older platform does not understand native `skills` settings: restoring the older binaries
alone is insufficient. Restore the matching pre-upgrade configuration through the supported
configuration restore workflow as well; do not hand-edit a generated JSON projection.

Skills are discovered from, in increasing order of precedence:

1. **Installed plugins**: `~/.botnexus/plugins/<plugin-name>/skills/<skill-name>/SKILL.md`
2. **Global directory**: `~/.botnexus/skills/<skill-name>/SKILL.md`
3. **Agent directory**: `~/.botnexus/agents/<agent-id>/skills/<skill-name>/SKILL.md`
4. **Agent workspace**: `~/.botnexus/agents/<agent-id>/workspace/skills/<skill-name>/SKILL.md`

When the same skill name appears at more than one level, the higher-numbered one wins.

### Knowing which root a skill came from

Because there is more than one root, a skill directory cannot be guessed from the skill name.
The `skills` tool `load` output therefore states both the resolved directory and the tier it
came from:

```
## Skill: botnexus-maintenance
**Path:** ~/.botnexus/agents/farnsworth/workspace/skills/botnexus-maintenance
**Resolved from:** Workspace skill root
```

Always build script and support-file paths from that reported directory. Hard-coding the shared
`~/.botnexus/skills/<skill-name>/` root works only for skills that happen to live there, and
fails for an agent-local skill with a "not recognized as the name of a script file" error that
names the wrong problem.

### Plugin skills

A plugin bundles skills alongside its other components and ships them as one unit. Its skills
join discovery at the **global/shared tier**, immediately *below* the global directory, so:

- a plugin skill is available to every agent, like a global skill;
- a global, agent, or workspace skill of the same name **overrides** it.

That ordering is deliberate. A plugin can add capability but can never silently displace a
skill the operator wrote themselves — installing a plugin should never change the meaning of
an existing name.

Only plugins recorded in `installed-plugins.json` contribute skills. A directory dropped into
the plugin root by hand was never installed, has no removal manifest and no known provenance,
so it is ignored rather than surfaced into agent context.

Plugin skills use the same opt-in protections as every other skill. With protections enabled,
under `TrustMode: Enforce` a plugin skill whose `trust.json` catalog does
not match its content on disk is skipped and the refusal logged; under `Warn` it is loaded and
the violation logged. See [plugin architecture](../architecture/plugins.md).

## Tools Provided

### `skills`

The primary tool agents use to interact with the skill system.

#### `list` — Discover available skills

Returns all skills available to the current agent, with descriptions.

```json
{
  "action": "list"
}
```

#### `load` — Activate a skill

Loads a skill's content into the current conversation context.

The linked-file listing includes authored support files under `references/`, `templates/`,
`scripts/`, and `assets/`. It omits dot-prefixed entries (including `.python_packages` and
`.venv`), `node_modules`, `__pycache__`, and `__pypackages__`. Keep instructions and references
outside those generated directories so agents can discover them in the listing.

Catalog listing and prompt construction do not build linked-file listings. With protections
disabled, they read skill definitions without walking support trees; `view_file` reads the named
file without inventorying the installation. Discovery remains fresh on each call, so edits and
new or removed skills do not require a restart. With protections enabled, full installation
boundary checks, security scanning, and configured trust checks still run, including boundary
validation of entries omitted from navigation. Large installations can therefore still cost
more I/O in protected mode.

```json
{
  "action": "load",
  "skillName": "my-skill"
}
```

#### `view_file` — Load a single linked support file

Loads one linked support file (under `references/`, `templates/`, `scripts/`, or `assets/`) from a skill **without** injecting the whole skill into context. Use this for progressive disclosure when only a specific reference is needed.

```json
{
  "action": "view_file",
  "skillName": "my-skill",
  "filePath": "references/api-notes.md"
}
```

### Explicit alias tools

For better model ergonomics, two thin alias tools inject a fixed `action` and delegate to the same `skills` implementation (sharing its per-session loaded-skill state). Callers never pass an `action` argument to an alias.

| Tool | Equivalent to | Purpose |
|------|---------------|---------|
| `skills_list` | `skills` action `list` | List available skills and their descriptions. |
| `skill_view` | `skills` action `view_file` | View a single linked support file from a skill without loading the whole skill. |

### `skill_manage`

Administrative tool for creating and maintaining skills at runtime.

| Action | Description |
|--------|-------------|
| `create` | Create a new skill with SKILL.md content |
| `edit` | Full rewrite of a skill's SKILL.md |
| `patch` | Targeted find-replace within a skill file |
| `delete` | Remove a skill |
| `write_file` | Write a supporting file (references/, templates/, scripts/, assets/) |
| `remove_file` | Delete a supporting file |

An optional `scope` argument selects where a newly created skill is written: `workspace`
(default), `agent` (this agent only), or `shared` (the global all-agent directory). For
edit/patch/delete/write_file/remove_file the existing skill is matched across all scopes.

#### Managing shared (all-agent) skills

By default `skill_manage` can write shared skills in the global `~/.botnexus/skills/`
directory, which is visible to every agent. With `protectionsEnabled: true`, set `AllowSharedSkillManagement` to `false` at
agent-default scope to make shared skills read-only for inheriting agents, or at named-agent
scope to opt out one agent. Deleting a shared skill (or removing a supporting file from one)
additionally requires `AllowSkillDeletion`.
Symlink, path-traversal, size, and security scans are disabled by default for all three scopes.
Enabling protections applies these checks consistently to shared, agent, and workspace skills.

## Prompt Integration

Skills integrate with the prompt pipeline through the `SkillContextHookHandler`:

1. **Auto-loaded skills** — Skills marked in agent config are injected into every prompt
2. **On-demand skills** — Skills loaded via the `skills` tool are added to the current session context
3. **Skill context section** — Appears as a `<!-- SKILLS_CONTEXT -->` block in the system prompt

## Configuration

### Opt into skill protections

`protectionsEnabled` defaults to `false` for new and existing worlds after updating. With this
setting off, automatic security scanning and rollback, trust enforcement, allow/deny lists,
skill budgets, management permission gates, and skill filesystem boundary checks are inactive.
Symlinked skill directories and parents are allowed without another setting.

**Security tradeoff:** skill tools can follow links outside a skill directory and accept
unscanned scripts. Only install skills from sources you trust. This setting does not disable
gateway authentication, operating-system permissions, or the ordinary file tools' separate
access policy. Skills still require valid names and frontmatter; `enabled: false` still turns
off the agent's skill tools and prompt integration.

**CLI:** Open a terminal under the account that runs BotNexus. To enable protections for agents
that inherit the world default, and for the shared Skills file browser:

```shell
botnexus config set agents.defaults.skills.protectionsEnabled true
botnexus config get agents.defaults.skills
```

To turn them off again:

```shell
botnexus config set agents.defaults.skills.protectionsEnabled false
```

For one agent, use `agents.my-agent.skills.protectionsEnabled` instead. An explicit named-agent
value overrides the default; partial agent settings inherit it. The shared Skills file browser
uses only the world default. Start a new agent session after changing agent policy.

Existing restrictions and acknowledgements are retained, not deleted or reset. They become
active again when protections are enabled. Review them before opting in; linked roots also
need `allowSymlinkedSkills: true` in protected mode, as described below.

### Allow skills linked from another repository

Linked skills work by default while protections are off. When `protectionsEnabled` is `true`,
`allowSymlinkedSkills` defaults to `false`: a skill directory or parent directory that is a
symbolic link (or Windows junction) is rejected. In protected mode, enable it when you keep
skills in a separate repository and link its folders into one of the skill locations above.

Only enable this for repositories you trust. Updates in the linked repository become available
without copying files, and permitted `skill_manage` edits change that repository's working files,
ready for review and a pull request. Existing skill-creation, deletion, and shared-management
permissions still apply.

**CLI:** Open a terminal under the account that runs BotNexus. Enable linked skills for agents
that inherit the default:

```shell
botnexus config set agents.defaults.skills.allowSymlinkedSkills true
```

Disable them again:

```shell
botnexus config set agents.defaults.skills.allowSymlinkedSkills false
```

For one existing agent, replace `my-agent` with its ID:

```shell
botnexus config set agents.my-agent.skills.allowSymlinkedSkills true
botnexus config get agents.my-agent.skills.allowSymlinkedSkills
```

Use the same agent-specific `config set` command with `false` to disable linked skills for
that agent. An explicit agent value overrides the default; omitting the setting inherits it,
even when the agent has other skills settings. Start a new agent session after changing the
setting so its tools receive the updated configuration.

**Expected result:** Ask the agent to list and load the linked skill, then view one of its listed
support files. Load output reports the resolved repository directory as **Path**, and support
files use that same physical boundary. The link's skill-folder name must still match the
`name` in `SKILL.md`.

With protections enabled, this setting authorizes the linked **root**, not arbitrary file access. Child links must still
resolve inside that physical skill directory. Escaping child links, link cycles, security-scan
findings, and configured trust checks are not bypassed. Deleting a skill installed as a directory
link removes that link, not its repository target. The Portal file browser retains its separate
shared-directory boundary when the world default enables protections; this agent setting does not expand it.

### Agent-Level Skill Configuration

Agents can auto-load specific skills via their configuration:

```json
{
  "agents": {
    "my-agent": {
      "skills": { "autoLoad": ["github", "teams", "calendar"] }
    }
  }
}
```

Auto-loaded skills are always available without the agent needing to call `skills load`.

### skill_manage gates

These flags live under `agents.defaults.skills` or `agents.<id>.skills`.
The permission gates apply only with `protectionsEnabled: true`:

| Setting | Default | Effect |
|---------|---------|--------|
| `ProtectionsEnabled` | `false` | Opt into skill scanning, trust, permissions, limits, and filesystem boundary checks. |
| `AllowSkillCreation` | `true` | Enables `skill_manage` (create/edit/patch/write_file). |
| `AllowSkillDeletion` | `true` | Allows `delete` and `remove_file`. |
| `AllowSharedSkillManagement` | `true` | Allows writing to the global all-agent skills dir via `scope: shared`. Set `false` to make shared skills read-only. |

Key names bind **case-insensitively**, so `allowSharedSkillManagement` and `AllowSharedSkillManagement`
are equivalent — write whichever matches the rest of your config file's style.

## Security scanning and scoped acknowledgements

With `protectionsEnabled: true`, every skill directory is scanned at discovery time by
`SkillSecurityScanner`. A skill with **any unacknowledged
critical finding is skipped**. Automatic scanning is off by default because many
legitimate skills exist precisely to shell out (`child_process`) or to read `process.env` in order
to authenticate an HTTP call, and both of those are critical rules (`dangerous-exec`,
`env-harvesting`).

### The skip warning names the findings

The discovery warning identifies each outstanding finding by **relative path, line and ruleId**, so
the log line alone is actionable:

```text
[WRN] Skill at '<skills-root>/teamnexus' skipped: security scan found
      unacknowledged critical finding(s): scripts/node/connect-board.mjs:12 (dangerous-exec);
      scripts/node/msconnect.mjs:41 (env-harvesting).
      Record a scoped acknowledgement (skill + ruleId + file) to load it anyway.
```

### Acknowledging a reviewed finding

An operator who has read the flagged code and accepts it records an acknowledgement in the agent's
`skills.securityAcknowledgements` settings at default or named-agent scope. Each entry clears **exactly one** finding:

```json
{
  "skills": {
    "securityAcknowledgements": [
      {
        "skill": "teamnexus",
        "ruleId": "dangerous-exec",
        "file": "scripts/node/connect-board.mjs",
        "reason": "Skill exists to drive the board CLI; reviewed 2026-08-18.",
        "sha256": "9f2b..."
      }
    ]
  }
}
```

| Field | Required | Meaning |
|-------|----------|---------|
| `skill` | yes | Skill directory name. Case-insensitive. |
| `ruleId` | yes | The scanner rule that was reviewed, e.g. `dangerous-exec`. |
| `file` | yes | Path of the reviewed file **relative to the skill directory**. Either slash style. |
| `sha256` | no | Hex SHA-256 of the reviewed file content. When present, the acknowledgement stops applying the moment the file changes. |
| `reason` | no | Operator justification. Carried for audit; never matched on. |

**An acknowledgement is not a "disable scanning" switch:** use `protectionsEnabled: false`
to disable automatic checks. When protections are on:

- It is scoped to one `skill + ruleId + file` triple. An acknowledgement for `dangerous-exec` in
  one file says nothing about `dangerous-exec` in another file, or about any other rule.
- It does **not widen**. If the acknowledged file is later edited so that a *new* critical rule
  fires, that new finding is unacknowledged and the skill is skipped again — with the new finding
  named in the warning.
- Adding `sha256` pins the approval to the exact content that was reviewed, so any edit at all to
  that file revokes the acknowledgement until a human looks again.

Warn- and info-severity findings never blocked discovery and are unaffected.

## Skill Directory Structure

Each skill follows the [Agent Skills specification](https://agentskills.io/specification):

```text
skills/
└── my-skill/
    ├── SKILL.md           # Required — skill definition with YAML frontmatter
    ├── references/        # Domain knowledge files
    ├── templates/         # Reusable templates
    ├── scripts/           # Executable scripts (tool wrappers)
    └── assets/            # Static assets
```

## Usage Telemetry

Core skills record per-skill usage counters (view, use, and patch counts, plus `last_used_at`, `created_by`, and a `pinned` flag) in a SQLite store as skills are loaded, viewed, and edited at runtime. This telemetry is exposed read-only via the skills API:

| Endpoint | Returns |
|----------|---------|
| `GET /api/skills/telemetry` | Usage records for all skills. |
| `GET /api/skills/telemetry/{skillName}` | Usage record for a single skill. |

The telemetry surface is passive — it never changes skill discovery, loading, or content; it only surfaces how skills are being used so operators can spot stale or high-churn skills.

## See Also

- [Skills Guide](/skills) — comprehensive guide to writing and using skills
- [Extension Development](../extension-development.md) — building custom extensions
- [Prompt Pipeline](../development/context-pipeline.md) — how skills integrate with the prompt system

## Review critical security findings

Administrators can open **Skills > Security review** to rescan shared skills and review unresolved critical scanner findings. The page exposes bounded metadata only: skill, rule, relative path, line, scanner identity, and file/revision hashes; it never returns source text or absolute paths.

Acknowledging a finding requires a nonblank reason and explicit confirmation. Review and acknowledgement are separate operations: viewing a finding never enables the skill. The gateway re-reads and rescans the exact current file inside the canonical configuration mutation before persisting the acknowledgement. If the file or finding changed, the request returns a conflict; refresh and review the new evidence rather than retrying the stale acknowledgement. Incomplete evidence cannot be acknowledged.

The acknowledgement is stored under `agents.defaults.skills.securityAcknowledgements`. The canonical configuration writer persists it to the active configuration backend, including the SQLite configuration store when enabled; do not insert SQL rows or edit the array through the generic schema form. The Security review page is the supported operator workflow, so searching gateway logs is no longer required to discover or approve these findings.
