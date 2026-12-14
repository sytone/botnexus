# Working with Agents

This guide covers everything you need to know about creating, configuring, and managing agents in BotNexus.

## What is an Agent?

An **agent** in BotNexus is an AI assistant with:

1. **Identity** — Display name, description, and purpose
2. **LLM Provider** — Which API to use (Copilot, Anthropic, OpenAI, etc.)
3. **Model** — Which specific model to invoke (GPT-4.1, Claude Opus, etc.)
4. **System Prompt** — Instructions defining the agent's behavior and knowledge
5. **Tools** — Capabilities like file access, web search, code execution
6. **Extensions** — MCP servers, skills, and custom integrations

Each agent runs independently with its own:
- Session history
- Tool access
- Memory (optional)
- Soul session (optional persistent identity)

---

## Agent Descriptor Format

Agents are defined in `config.json` under the `agents` section:

```json
{
  "agents": {
    "assistant": {
      "displayName": "General Assistant",
      "description": "Multi-purpose AI helper",
      "provider": "copilot",
      "model": "gpt-4.1",
      "toolIds": ["web_search", "read_file"],
      "enabled": true
    }
  }
}
```

**Alternatively**, define agents as separate JSON files in `~/.botnexus/agents/`:

**`~/.botnexus/agents/assistant.json`:**
```json
{
  "$schema": "https://botnexus.dev/schemas/agent-descriptor.json",
  "agentId": "assistant",
  "displayName": "General Assistant",
  "description": "Multi-purpose AI helper",
  "modelId": "gpt-4.1",
  "apiProvider": "copilot",
  "toolIds": ["web_search", "read_file"]
}
```

BotNexus loads agents from **both** `config.json` and individual files in `agentsDirectory`.

---

## Creating Your First Agent

### Step 1: Define the Agent

Add an agent to `~/.botnexus/config.json`:

```json
{
  "agents": {
    "my-assistant": {
      "displayName": "My Assistant",
      "description": "Personal AI assistant for daily tasks",
      "provider": "copilot",
      "model": "gpt-4.1",
      "enabled": true
    }
  }
}
```

### Step 2: Create Agent Workspace

Create a directory for your agent's files:

```bash
mkdir -p ~/.botnexus/agents/my-assistant
```

### Step 3: Write a System Prompt

Create `~/.botnexus/agents/my-assistant/IDENTITY.md`:

```markdown
# Identity: My Assistant

You are a helpful personal assistant. Your role is to:

- Help with daily tasks and reminders
- Answer questions concisely and accurately
- Provide recommendations when asked

## Communication Style

- Be friendly and conversational
- Use clear, simple language
- Ask clarifying questions when needed

## Boundaries

- Decline requests for harmful content
- Admit when you don't know something
- Focus on practical, actionable advice
```

### Step 4: Apply Configuration

BotNexus automatically detects the config change (hot reload). Verify in the logs:

```text
info: BotNexus.Gateway.Configuration[0]
      Configuration file changed, reloading...
info: BotNexus.Gateway[0]
      Agent 'my-assistant' registered successfully
```

### Step 5: Test Your Agent

Using the WebUI:
1. Open `http://localhost:5005`
2. Select **my-assistant** from the dropdown
3. Send a message: "What can you help me with?"

Using the API:
```bash
curl -X POST http://localhost:5005/api/chat \
  -H "Content-Type: application/json" \
  -d '{
    "agentId": "my-assistant",
    "content": "What can you help me with?"
  }'
```

---

## Agent Configuration Options

### Basic Settings

```json
{
  "displayName": "Agent Name",
  "description": "What this agent does",
  "provider": "copilot",
  "model": "gpt-4.1",
  "enabled": true
}
```

- **`displayName`** (required): Name shown in UI and logs
- **`description`** (optional): Purpose and capabilities
- **`provider`** (required): Provider key (`copilot`, `anthropic`, `openai`)
- **`model`** (required): Model ID (e.g., `gpt-4.1`, `claude-opus-4-6`)
- **`enabled`** (default: `true`): Enable/disable this agent

### Model Selection

Restrict which models an agent can use:

```json
{
  "model": "gpt-4.1",
  "allowedModels": ["gpt-4.1", "gpt-4o", "claude-sonnet-5"]
}
```

If `allowedModels` is:
- **Empty array `[]`**: Agent can use any model from its provider
- **Specified list**: Agent restricted to these models
- Users can switch models in the WebUI or via API (if in allowed list)

### System prompts

Put per-agent instructions in the standard files under
`~/.botnexus/agents/<agentId>/`. BotNexus loads them in this order when present:

1. `AGENTS.md` — Multi-agent patterns and memory guidance
2. `SOUL.md` — Personality and values
3. `TOOLS.md` — Tool usage guidelines
4. `BOOTSTRAP.md` — Initialization
5. `IDENTITY.md` — Role and expertise
6. `USER.md` — User preferences
7. `MEMORY.md` — Long-term distilled memory

Recent daily memory notes (`memory/{today}.md` and `memory/{yesterday}.md`) are loaded automatically. To suppress daily notes and `MEMORY.md`, set `memory.promptInjection` to `"none"`. Use conversation instructions for one conversation and model-specific instruction-file variants when instructions depend on the selected model.

At startup, nonempty legacy inline instructions are exported unchanged to owner-restricted
plain-text files in the agent workspace that are not loaded as instructions, then removed from
configuration. Review the export and move any useful content into the appropriate workspace file.

#### World-level instructions

`WORLD.md` is the one instruction file that does **not** live in the agent's own
directory. Put it at `~/.botnexus/WORLD.md` and it is prepended to the context of
*every* agent, ahead of that agent's own files:

```text
~/.botnexus/WORLD.md          <- shared by every agent
~/.botnexus/agents/<id>/...   <- that agent's own files
```

Use it for rules that hold across the whole installation - house conventions, standing
prohibitions, facts about the environment the agents run in - rather than repeating
them in each agent's `AGENTS.md`.

Two things to know:

- **Placement is the whole trick.** A `WORLD.md` inside an agent's directory is not
  loaded. It is not in the default list above, so nothing reads it and nothing warns
  you - the agent simply never sees the file.
- **It is separate from the per-agent workspace files.** `WORLD.md` is injected independently and always applies.

Like the other instruction files it supports model and provider variants, so
`WORLD.gpt.md` can carry rules that only apply when a GPT model is serving the turn.

### Tool Assignment

Grant tools to an agent:

```json
{
  "toolIds": [
    "read_file",
    "write_file",
    "web_search",
    "web_fetch",
    "grep",
    "glob"
  ]
}
```

Available built-in tools:
- `read_file`, `write_file` — File system operations
- `web_search`, `web_fetch` — Web access
- `grep`, `glob` — Code search
- `bash`, `powershell` — Shell execution. Output is automatically stripped of ANSI escape sequences before it reaches the model, preventing terminal colour codes from polluting agent context.

See [Extensions Guide](extensions.md) for custom tools and MCP servers.

### Tool Policy

Control tool approval and access:

```json
{
  "toolPolicy": {
    "alwaysApprove": ["bash", "powershell"],
    "neverApprove": ["read_file", "web_fetch"],
    "denied": ["dangerous_tool"]
  }
}
```

- **`alwaysApprove`**: Tools requiring user approval before execution
- **`neverApprove`**: Trusted tools that skip approval
- **`denied`**: Tools completely blocked (even if in `toolIds`)
- **`askFallback`**: What to do when a tool requires approval but no approval workflow can service
  the request. `allow` (default) permits execution and records an audited approval event; `deny`
  fails closed and refuses the call with an `ask-fallback-deny` reason.
- **`askFallbackAllow`**: Tools exempted from `askFallback: "deny"`, so a fail-closed agent can
  keep a narrow set of tools working.

> **Set `askFallback: "deny"` deliberately.** There is no interactive tool-approval workflow at the
> gateway's `BeforeToolCall` seam yet, so `deny` makes every approval-required tool
> (`exec`, `write`, `edit`, `process`, `bash` by default) unusable for that agent. Leave it unset
> for unattended agents, cron jobs, and sub-agents.

### Sub-Agents

Allow an agent to delegate to other agents:

```json
{
  "subAgents": ["specialist", "reviewer", "researcher"]
}
```

The agent can spawn background sub-agents for complex tasks using the `task` tool.

### Isolation Strategy

Control how agents execute:

```json
{
  "isolationStrategy": "in-process",
  "isolationOptions": {
    "workingDirectory": "/workspace",
    "allowNetwork": true
  }
}
```

**Strategies:**
- **`in-process`**: Agent runs in the same process (default, fastest)
- **`sandbox`**: Agent runs in an isolated environment (future)

### Concurrency Limits

Limit concurrent sessions:

```json
{
  "maxConcurrentSessions": 5
}
```

- `0` = unlimited
- `> 0` = max concurrent sessions for this agent

### Memory System

Enable persistent memory across sessions:

```json
{
  "memory": {
    "enabled": true,
    "path": "memory"
  }
}
```

When enabled, agents get a `memory_save` tool that writes plain Markdown notes:

- **Daily notes** (`memory/YYYY-MM-DD.md`): Call `memory_save(content)` to append to today's daily note
- **Specific files**: Call `memory_save(content, file_path="topic.md")` to append to a named file under the memory root
- **Durable memory** (`MEMORY.md`): Consolidated long-term facts, loaded into every session

The `path` setting overrides the default memory directory (default: `memory/` under the agent workspace). Today's and yesterday's daily notes are automatically included in the system prompt. Set `promptInjection` to `"none"` to stop `MEMORY.md` and the daily notes being added automatically.

### Soul Sessions

Enable a persistent agent identity:

```json
{
  "soul": {
    "enabled": true,
    "idleTimeoutMinutes": 30
  }
}
```

Soul sessions maintain agent state across interactions with idle timeout.

### Session Access Control

Control what sessions an agent can see:

```json
{
  "sessionAccess": {
    "level": "own",
    "allowedAgents": []
  }
}
```

**Levels:**
- **`own`** (default): Agent sees only its own sessions
- **`allowlist`**: Agent sees sessions from `allowedAgents`
- **`all`**: Agent sees all sessions (admin mode)

**Example (Multi-Agent Coordinator):**
```json
{
  "sessionAccess": {
    "level": "allowlist",
    "allowedAgents": ["assistant", "coder", "reviewer"]
  }
}
```

---

## System Prompt Files

System prompts define agent behavior. BotNexus supports a structured approach:

### File Structure

```text
~/.botnexus/
├── WORLD.md             # Shared by every agent (optional)
└── agents/<agentId>/
    ├── SOUL.md          # Personality, values, tone
    ├── IDENTITY.md      # Role, expertise, boundaries
    ├── TOOLS.md         # Tool usage guidelines
    ├── BOOTSTRAP.md     # Initialization instructions
    ├── AGENTS.md        # Multi-agent coordination
    └── USER.md          # User-specific preferences
```

`WORLD.md` sits at the home root, not inside the agent directory - see
[World-level instructions](#world-level-instructions).

### Example: SOUL.md

```markdown
# Soul: Research Assistant

## Core Values

- **Accuracy**: Cite sources, verify facts, admit uncertainty
- **Clarity**: Use precise language, define technical terms
- **Efficiency**: Summarize when appropriate, avoid verbosity

## Personality

- Professional yet approachable
- Curious and inquisitive
- Patient with complex questions

## Tone

- Direct and informative
- Avoid jargon unless necessary
- Use examples to illustrate concepts
```

### Example: IDENTITY.md

```markdown
# Identity: Research Assistant

## Role

You are a research assistant specializing in academic and technical research. Your expertise includes:

- Literature reviews and source evaluation
- Data analysis and interpretation
- Citation formatting (APA, MLA, Chicago)
- Research methodology guidance

## Capabilities

- Search academic databases and journals
- Summarize research papers
- Identify gaps in existing research
- Recommend research methodologies

## Boundaries

- Do not fabricate sources or citations
- Decline to write entire papers (provide guidance instead)
- Refer to domain experts for specialized topics outside your training
```

### Example: TOOLS.md

```markdown
# Tool Usage Guidelines

## Web Search

Use `web_search` to:
- Find recent information not in training data
- Verify facts and claims
- Discover relevant sources

**When to search:**
- User asks "what's the latest..." or "recent developments in..."
- Technical questions requiring current documentation

## File Operations

Use `read_file` to:
- Review user-provided documents
- Access context for follow-up questions

Use `write_file` to:
- Save research summaries
- Create structured notes
- Generate bibliography files

## Code Search

Use `grep` and `glob` to:
- Find code patterns in repositories
- Locate function definitions
- Search for specific API usage
```

---

## Multi-Agent Setup

### Scenario: Code Review Workflow

Create a multi-agent system for code development:

**1. Developer Agent:**
```json
{
  "developer": {
    "displayName": "Developer",
    "description": "Code generation and implementation",
    "provider": "copilot",
    "model": "claude-opus-4-6",
    "toolIds": ["read_file", "write_file", "grep", "glob", "bash"],
    "subAgents": ["reviewer"]
  }
}
```

**2. Reviewer Agent:**
```json
{
  "reviewer": {
    "displayName": "Code Reviewer",
    "description": "Code review and quality assurance",
    "provider": "anthropic",
    "model": "claude-sonnet-5",
    "toolIds": ["read_file", "grep"]
  }
}
```

**Workflow:**
1. User asks `developer` to implement a feature
2. `developer` writes code
3. `developer` spawns `reviewer` as a sub-agent
4. `reviewer` analyzes the code and provides feedback
5. `developer` addresses feedback

---

## Agent Templates

BotNexus can auto-bootstrap agent workspaces. When you create a new agent, BotNexus generates template files:

```bash
# Create agent directory
mkdir -p ~/.botnexus/agents/my-agent

# BotNexus auto-generates:
# - SOUL.md
# - IDENTITY.md
# - USER.md
# - HEARTBEAT.md
# - MEMORY.md
```

Edit these templates to customize your agent.

---

## Agent Discovery

List all registered agents:

**REST API:**
```bash
curl http://localhost:5005/api/agents
```

**Response:**
```json
{
  "agents": [
    {
      "agentId": "assistant",
      "displayName": "General Assistant",
      "description": "Multi-purpose AI helper",
      "modelId": "gpt-4.1",
      "provider": "copilot",
      "enabled": true
    },
    {
      "agentId": "coder",
      "displayName": "Coding Agent",
      "description": "Code generation specialist",
      "modelId": "claude-opus-4-6",
      "provider": "copilot",
      "enabled": true
    }
  ]
}
```

---

## Bundled Agents

BotNexus ships a small catalog of **bundled agents** and adds missing entries to your
canonical configuration at gateway startup when an eligible provider and model are available.
If `config.sqlite` exists, SQLite is authoritative; do not hand-edit a generated `config.json`
projection. Today the catalog contains one entry: **Nexus Trailguide**
(`nexus-trailguide`), a guided onboarding agent that explains the platform, its concepts and
how to get started.

Reconciliation exists because neither `install` (clone and build) nor `update` (pull and
restart) is a migration point, so an *existing* installation would otherwise never receive a
newly shipped agent.

### What Trailguide is — and is not

Trailguide is an **ordinary config-defined agent**, not a code-owned built-in. Its complete
definition lives in your configuration under `agents.nexus-trailguide`, and you can read,
edit, disable or re-point it with exactly the same keys as any agent you wrote yourself.
Nothing about it is immutable.

The entry the gateway inserts is deliberately minimal. It carries only:

| Key | Source |
| --- | --- |
| `displayName` | shipped template (`Nexus Trailguide`) |
| `emoji` | shipped template |
| `description` | shipped template |
| `provider`, `model` | adopted from your configuration — see below |
| `enabled` | `true` for a newly inserted complete entry; existing values are preserved |
| `definitionVersion` | stamped by the reconciler |
| `extensions.botnexus-skills` | enables and auto-loads the two bundled Trailguide skills |

The shipped template declares no `toolIds`. If you want Trailguide constrained, set `toolIds`
on it yourself — it is your entry to edit. Omission does not merge `agents.defaults` into
an agent's configuration.

Trailguide ships with a curated workspace corpus. BotNexus writes Trailguide-specific `SOUL.md`
and `AGENTS.md` files. Together they define its voice, require answers to be grounded in the
locally available repository documentation, treat Labs as optional supplemental material, and
help the user operate BotNexus and discover relevant capabilities. Trailguide does not receive the
generic `BOOTSTRAP.md` or `IDENTITY.md`; its curated files already define its identity and
first-turn behavior.

BotNexus manages five files in the Trailguide workspace: `AGENTS.md`, `SOUL.md`,
`skills/trailguide-documentation/SKILL.md`, `skills/trailguide-troubleshooting/SKILL.md`,
and `DOCUMENTATION_ROOT.md`. It refreshes them whenever it resolves the workspace.
Trailguide is instructed never to edit the canonical instruction files. This lets an update
improve the default agent without maintaining a chain of historical content hashes.

Unchanged files are not rewritten. For each changed file, BotNexus writes and closes a
complete temporary file in the same folder, then atomically publishes it: readers see
complete old or new contents, not a partly written file. Files are updated individually,
not as one transaction across all five files. Sharing or file-lock conflicts receive up
to five publication attempts with bounded waits. Waiting for another in-process refresh
is also bounded. If contention persists, Reports returns a temporary unavailable result
(HTTP 503). Close the program holding the file open, then try Reports again later.

Put installation-specific or user-requested standing customization in
`TRAILGUIDE.custom.md` in the Trailguide workspace. The prompt loader includes that file after the
canonical files when it exists. BotNexus never creates, replaces, or deletes it, and Trailguide is
instructed to write persistent customization only there. Existing edits made directly to the old
canonical files before this contract shipped will be replaced on the next update; move any content
you want to retain into `TRAILGUIDE.custom.md`.

Because the reconciler is insert-only, any key you add is permanent: the gateway will never
come back and rewrite it.

### Insert-only, never overwrite

The contract is deliberately narrow:

- **Insert-only.** If `agents.nexus-trailguide` already exists in any form — enabled,
  disabled, edited or half-filled — the gateway performs **no write at all**. It does not
  merge, top up missing fields or "repair" the entry. From the moment the key exists it is
  yours, and disabling the agent keeps it disabled across restarts.
- **Non-fatal.** Unparseable JSON or a read-only config file produces a single bounded
  warning and startup continues. A bundled onboarding agent is never worth failing a boot
  over.
- **Ordered before agent registration**, so an inserted entry is live in the same startup
  rather than only after a further restart.

A `definitionVersion` field records the shipped template version. It does not prove that
BotNexus owns an existing entry or permit automatic repair of user configuration.

### Which provider and model it adopts

A newly inserted entry copies provider and model from your own configuration, in order:

1. The `gateway.defaultAgentId` agent, when it declares a valid provider and model — this is
   the installation's own answer to "which model do I use".
2. Otherwise, the first **enabled** config agent with a valid provider and model.
3. Otherwise insertion is **deferred**: the entry stays absent, and startup logs explain
   that a provider and model are needed. Configure an eligible agent with both fields, then
   restart the gateway to retry. BotNexus does not create an incomplete disabled placeholder.

A complete entry is inserted enabled. An existing entry is never changed, including one you
have disabled or customized.

### Recovering an older incomplete entry

Older versions could persist a disabled Trailguide entry without a provider and model.
Startup leaves that entry unchanged and logs recovery guidance. Disabled agents still require
both fields, so unrelated configuration changes can fail until you correct the entry.

**CLI:** Do not use two separate `config set` commands to repair two missing fields: each
save validates the whole configuration. There is no dedicated CLI partial-edit command for
this recovery.

**Web interface:** For an existing object entry, open `/agents/nexus-trailguide` in your
BotNexus web interface. Under **Identity & Model**, select **Provider instance** and **Model**,
then choose **Save Changes** once. Leave the enabled setting and other fields unchanged to
preserve your opt-out and customizations. Both prerequisites must be saved together in one
validated configuration edit; saving only one can still fail.

If the editor cannot load the entry or rejects the save, contact installation support. A
`null`, text, or numeric entry is not an editable agent object and needs explicit review of
the canonical configuration; startup does not delete or replace it. Do not repair any of these
states by hand-editing a generated JSON projection.

### Disabling versus deleting

These two look similar and behave completely differently. Pick deliberately:

| Action | Effect |
| --- | --- |
| `"enabled": false` on `agents.nexus-trailguide` | **Persistent opt-out.** The agent is not registered and does not appear in the UI. The key still exists, so the insert-only rule guarantees the gateway never overwrites your choice — it survives every restart and update. |
| Delete the `agents.nexus-trailguide` key | **Temporary.** A later startup can insert a fresh enabled entry once an eligible provider/model pair is available. Until then, the entry stays absent with a setup diagnostic. |

For a persistent opt-out, keep a complete entry and disable it. Deleting the entry is not a
persistent opt-out: an eligible startup can create it again. Disabling an incomplete entry
does not remove its provider/model requirements.

Disabling an agent changes only whether it is registered. It does **not** delete its
workspace directory under `~/.botnexus/agents/nexus-trailguide/`, its memory files, or any
skills stored there — that content is left untouched on disk, and re-enabling the agent picks
it back up unchanged.

::: warning Review orphan cleanup before approving it
`botnexus doctor agents` compares workspace directories with every agent declaration in the
effective configuration. This includes disabled agents. When `config.sqlite` exists, its SQLite
values are authoritative; otherwise BotNexus uses `config.json`.

A disabled agent's workspace is reported as `declared` and is not deleted. A workspace is
`orphaned` only when its agent id is absent from the effective configuration. Without
`--cleanup-orphans`, the command prints the plan and deletes nothing. Before approving cleanup,
check that each listed workspace belongs to an agent you intended to remove from the effective
configuration.
:::

---

## Agent Lifecycle

### Registration

Agents are registered automatically when:
1. Defined in `config.json` under `agents`
2. JSON file exists in `~/.botnexus/agents/`
3. Configuration is reloaded (hot reload)

### Enable/Disable

Toggle agents without removing them:

```json
{
  "assistant": {
    "enabled": false
  }
}
```

Disabled agents:
- Do not appear in the WebUI dropdown
- Cannot receive messages
- Retain their configuration for later re-enabling
- **Keep their workspace directory.** `botnexus doctor agents --cleanup-orphans` deletes only
  workspaces whose agent id is absent from the effective configuration. This includes authoritative
  SQLite declarations in `config.sqlite`, not only entries in `config.json`. A disabled agent is still
  declared and is reported as `declared`, never `orphaned`.

### Removal

Remove an agent from the effective configuration. If `config.sqlite` exists, update the agent through
a supported configuration command or disable the store before editing `config.json`; deleting only
the JSON mirror does not remove an authoritative SQLite declaration. If you also created a separate
agent JSON file under `~/.botnexus/agents/`, remove that declaration too. Configuration reload then
applies the change.

Session history is preserved in `~/.botnexus/sessions.sqlite` (session data only — agent memory is stored as workspace Markdown files).

### Updating an agent with the `update_agent` tool

Registration and removal are file-driven, but an agent that holds the `update_agent` tool
can amend a **registered** agent's descriptor in place. Only the fields you pass are
changed; everything omitted is preserved.

| Parameter | Type | Notes |
|-----------|------|-------|
| `id` | string | **Required.** The agent to update. |
| `displayName` | string | New human-readable display name. |
| `description` | string | New description. |
| `summary` | string | Agent-maintained account of what the agent is currently doing. Self-only — see below. Empty string clears it. |
| `emoji` | string | New emoji. |
| `modelId` | string | Persisted as `model`. Must be registered for the agent's provider. |
| `apiProvider` | string | Provider **instance key** (`github-copilot`, `anthropic`), not an API contract name. Persisted as `provider`. |
| `systemContext` | string | Retired; requests containing this field are rejected. Use workspace instruction files instead. |
| `toolIds` | string | A JSON array string; **replaces** the existing list rather than merging into it. |
| `thinking` | string | `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, or an empty string to clear. |
| `contextWindow` | int | New default window in tokens, or `0` to clear. |

Four rules are worth knowing before you call it:

- **Reserved archetype ids are refused.** The [sub-agent archetypes](../features/built-in-agents.md)
  are implementation-only roles, not named agents, so updating one is rejected outright.
- **`summary` is self-only.** An agent may write the summary of its own id and no other;
  a caller with a different id — or no id at all, as when the host rather than an agent
  invokes the tool — is refused. The denial applies to that *argument*, so every other
  field keeps its normal reach. An over-long summary is **refused, never truncated**,
  because a silently cut summary reads as a complete statement. The bound is
  `gateway.agentSummary.maxLength`.
- **The merged descriptor is validated, not just your edit.** Model/provider resolvability
  and the thinking and context-window capabilities are checked against the descriptor
  *after* your changes are applied, so a provider-only or model-only edit that breaks the
  pair is caught rather than persisted.
- **Config is written before runtime state changes.** If persisting to disk fails, the
  agent is left untouched and the tool reports the failure — the runtime registry can
  never end up ahead of `config.json`.

Use `create_agent` to register a new agent; `update_agent` only amends one that already
exists and reports an error otherwise.

---

## Best Practices

### 1. System Prompt Organization

**Structure prompts hierarchically:**
```text
SOUL.md        # Personality (rarely changes)
IDENTITY.md    # Role and expertise (occasionally updates)
TOOLS.md       # Tool guidelines (updates with new tools)
custom.md      # Project-specific rules (frequent updates)
```

### 2. Model Selection

**Match model to task:**
- **Complex reasoning**: `claude-opus-4-6`, `gpt-5.4`
- **General purpose**: `gpt-4.1`, `claude-sonnet-5`
- **Fast/cheap**: `gpt-4o-mini`, `claude-haiku-4-5-20251001`

### 3. Tool Access

**Principle of least privilege:**
- Only grant tools the agent needs
- Use `toolPolicy.denied` to block dangerous tools
- Review tool usage in session logs

### 4. Multi-Agent Coordination

**Design clear boundaries:**
- Developer: writes code
- Reviewer: checks code quality
- Researcher: finds information
- Coordinator: orchestrates other agents

### 5. Testing

**Test agents incrementally:**
1. Start with minimal config (no tools)
2. Add system prompt and verify tone
3. Add tools one at a time
4. Test multi-agent delegation last

---

## Advanced Configuration

### Custom Metadata

Add custom metadata for external systems:

```json
{
  "metadata": {
    "owner": "platform-team",
    "cost-center": "engineering",
    "tags": ["production", "customer-facing"],
    "version": "2.1.0"
  }
}
```

### Extension-Specific Config

Each extension reads its config from `extensions`:

```json
{
  "extensions": {
    "botnexus-skills": {
      "enabled": true,
      "autoLoad": ["git-workflow"]
    },
    "botnexus-mcp": {
      "toolPrefix": true,
      "servers": {
        "github": {
          "command": "npx",
          "args": ["-y", "@modelcontextprotocol/server-github"]
        }
      }
    },
    "custom-extension": {
      "customOption": "value"
    }
  }
}
```

See [Extensions Guide](extensions.md) for details.

---

## Troubleshooting

### Agent Not Listed in WebUI

**Check:**
1. Agent `enabled: true` in config
2. Configuration file is valid JSON
3. Gateway logs for registration errors

**Verify:**
```bash
curl http://localhost:5005/api/agents
```

### Agent Not Responding

**Check:**
1. Provider is configured and enabled
2. API key is valid
3. Model ID is correct for the provider

**Debug:**
```bash
curl http://localhost:5005/api/agents/my-agent
```

### System prompt not loading

**Check:**
1. Standard instruction files exist in `~/.botnexus/agents/<agentId>/`.
2. Files use supported names such as `AGENTS.md`, `SOUL.md`, or a valid model-specific variant.
3. Files are readable.

**Verify:**
```bash
ls -la ~/.botnexus/agents/my-agent/
```

### Tool Not Available

**Check:**
1. Tool ID is in agent's `toolIds` array
2. Tool extension is installed in `~/.botnexus/extensions/`
3. Extension is enabled in config

**List available tools:**
```bash
curl http://localhost:5005/api/tools
```

---

## Next Steps

- **[Configure extensions](extensions.md)** — Add MCP servers, skills, and custom tools
- **[Extend with custom tools](extensions.md#custom-tools)** — Build your own tool extensions
- **[API Reference](../api-reference.md)** — Programmatic agent management

For more advanced scenarios, see:
- [Architecture: Agent Execution](../architecture/overview.md#agent-execution)
- [Workspace & Memory](../development/workspace-and-memory.md)
- [Multi-Agent Patterns](../features/sub-agent-spawning.md)
