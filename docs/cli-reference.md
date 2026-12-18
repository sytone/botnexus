# BotNexus CLI Reference

The `botnexus` command-line tool is the stable interface for configuration and agent management. Its configuration commands work with both JSON-backed and SQLite-backed BotNexus homes, so scripts and runbooks do not need to know which backend is active.

## Setting up the `botnexus` alias

There is no globally installed `botnexus` binary yet. To use the CLI, create a shell alias that runs `dotnet run` against the CLI project and forwards your arguments.

### PowerShell (Windows / cross-platform)

Add this to your PowerShell profile (`$PROFILE`):

```powershell
function botnexus { dotnet run --project D:\repos\botnexus\src\gateway\BotNexus.Cli -- @args }
```

> Replace `D:\repos\botnexus` with the path where you cloned the repository.

Reload the profile:

```powershell
. $PROFILE
```

### Bash / Zsh (macOS / Linux)

Add this to `~/.bashrc`, `~/.zshrc`, or equivalent:

```bash
alias botnexus='dotnet run --project ~/repos/botnexus/src/gateway/BotNexus.Cli --'
```

Reload:

```bash
source ~/.bashrc   # or source ~/.zshrc
```

### Verify

```powershell
botnexus --help
```

You should see the root command help listing all available subcommands.

> **Tip:** The `--` separator is required so that arguments like `--verbose` are passed to the CLI app and not interpreted by `dotnet run`.

---

## Table of Contents

1. [Global Options](#global-options)
2. [install](#install) — Clone the repository
3. [build](#build) — Build the solution
4. [serve](#serve) — Start a service (gateway or probe)
5. [validate](#validate) — Validate configuration
6. [init](#init) — Initialize home directory
7. [agent list](#agent-list) — List configured agents
8. [agent add](#agent-add) — Add an agent
9. [agent show](#agent-show) — Show a single agent's resolved config
10. [agent remove](#agent-remove) — Remove an agent
11. [agent wizard](#agent-wizard) — Create an agent interactively
12. [agent export](#agent-export) — Export an agent as a redacted template
13. [agent import](#agent-import) — Import an agent from a redacted template
14. [agent exec](#agent-exec) — Run an agent once, headlessly
15. [conversation](#conversation) — Manage conversations via the gateway REST API
16. [session](#session) — List, archive, and delete sessions via the session store
17. [config get](#config-get) — Read a config value
18. [config set](#config-set) — Set a config value
19. [config schema](#config-schema) — Generate JSON schema
20. [config backups list](#config-backups-list) — List retained config.json backups
21. [config restore](#config-restore) — Validate and restore a config.json backup
22. [config store](#config-store) - Manage the SQLite configuration store
23. [secret](#secret) - Manage the sqlite: secret store
24. [gateway](#gateway) — Manage the gateway lifecycle
25. [provider](#provider) — Show or set up providers
26. [provider setup](#provider-setup) — Interactive provider setup wizard
27. [provider list](#provider-list) — List configured providers
28. [provider add](#provider-add) — Add or update a provider non-interactively (scripts and CI)
    - [provider test](#provider-test) — Validate a provider through the running gateway
29. [provider remove](#provider-remove) — Remove a provider non-interactively
30. [provider copilot](#provider-copilot) — GitHub Copilot diagnostics and auth helpers
31. [provider ollama](#provider-ollama) — Ollama local model diagnostics
32. [prompt](#prompt) — Manage prompt templates
33. [prompt list](#prompt-list) — List available prompt templates
34. [prompt render](#prompt-render) — Render a prompt template
35. [prompt run](#prompt-run) — Render and execute a prompt template
36. [satellite](#satellite) — Manage satellite nodes
37. [doctor](#doctor) — Run the complete CLI diagnostic suite
38. [doctor config](#doctor-config) — Guided config migration
39. [doctor agents](#doctor-agents) — Reconcile persistent agent workspaces
40. [locations](#locations) — Manage configured locations
41. [update](#update) — Pull, build, and restart the gateway
42. [memory](#memory) — Backfill agent memory stores
43. [cron](#cron-command) — Manage cron jobs from the CLI
44. [subagent workspace](#subagent-workspace) — Inspect and prune sub-agent workspaces
45. [debug sessions](#debug-sessions) — Inspect session SQLite database
46. [debug logs](#debug-logs) — Inspect log files
47. [debug memory](#debug-memory) — Inspect agent memory directories
48. [debug db](#debug-db) — Inspect raw databases
49. [debug gateway](#debug-gateway) — Live gateway diagnostics
50. [debug cron](#debug-cron) — Cron scheduler diagnostics
51. [Examples](#examples)

---

## Global Options

All commands support these options:

### `--target <DIR>`

Override the BotNexus home directory (where config, workspaces, and extensions live). Defaults to `~/.botnexus` or the `BOTNEXUS_HOME` environment variable.

This enables managing multiple BotNexus instances from a single CLI installation.

```powershell
# Use a custom home directory
botnexus --target D:\my-botnexus agent list

# Validate config for a different instance
botnexus --target /opt/botnexus-prod validate
```

### `--verbose`

Show additional command output, including file paths and full JSON responses.

```powershell
botnexus init --verbose
botnexus agent list --verbose
```

### `--output-format <text|json>`

Select the output format. The default, `text`, keeps the existing human-readable output.
`json` writes one JSON value to stdout, without the banner or verbose text. Diagnostics
go to stderr. JSON output is currently supported by `config get`, `config set`,
`config schema`, `config backups list`, `config restore`, and every `config store`
subcommand. Other commands reject JSON mode before they run.

`config get` returns the value itself, including quoted strings. `config set` returns
the key and the written backends, but does not echo the value. Backup and store commands
return their own structured results. `config store parity` still uses its documented
exit codes for drift or an unavailable comparison and returns its diagnostic JSON.
JSON output can contain sensitive configuration values when explicitly requested.

```powershell
$url = botnexus --output-format json config get gateway.listenUrl | ConvertFrom-Json
$receipt = botnexus config set gateway.listenUrl http://localhost:5005 --output-format json | ConvertFrom-Json
```

The existing command-specific `--output` file paths and `--format`/`--json` options
are separate from this global option.

---

## install

Clone the BotNexus repository and optionally build it. There is no separate install process — BotNexus runs directly from a cloned repository.

### Usage

```powershell
botnexus install [OPTIONS]
```

### Options

| Option | Default | Description |
|---|---|---|
| `--source <DIR>` | `~/botnexus` | Target directory for the clone. |
| `--repo <URL>` | GitHub repo URL | Git repository URL to clone. |
| `--build` | off | Build the solution in Release configuration after cloning. |
| `--latest` | off | Select the configured development tip (`origin/main`) instead of a stable release. |
| `--version <SEMVER>` | - | Select the exact `v<SEMVER>` release tag; do not include the leading `v`. |
| `--verbose` | — | Show detailed output from git and build. |

### Examples

**Clone to the default location:**

```powershell
botnexus install
```

**Clone and build in one step:**

```powershell
botnexus install --build
```

**Clone to a custom directory:**

```powershell
botnexus install --source D:\projects\botnexus
```

`--latest` and `--version` cannot be combined. The target is resolved before the clone starts, so an invalid or missing release does not create or mutate the checkout. If a repository already exists at the target path, `install` refuses with exit code `2`; use `botnexus update` with the same selector so the requested release is actually checked out.

---

## build

Build the BotNexus source projects in Release configuration. Test projects are skipped to keep the build fast. Always produces a Release build so that output assemblies don't conflict with Debug builds used during local development and testing.

### Usage

```powershell
botnexus build [OPTIONS]
```

### Options

| Option | Default | Description |
|---|---|---|
| `--path <DIR>` | Install location | Path to the repository root. |
| `--dev` | off | Use the current working directory as the repo root instead of the install location. |
| `--verbose` | — | Show full build output. |

### Repo resolution

The build command resolves the repo root in this order:

1. `--path` — explicit path always wins
2. `--dev` — uses the current working directory (for working in a separate dev clone)
3. Default — `%USERPROFILE%\botnexus` (the install location)

### Examples

**Build from the default install location:**

```powershell
botnexus build
```

**Build from a dev clone (current directory):**

```powershell
cd D:\repos\botnexus
botnexus build --dev
```

**Build a specific repo path:**

```powershell
botnexus build --path D:\repos\botnexus
```

---

## serve

Start a BotNexus service. Defaults to the gateway if no subcommand is specified. The serve command builds the source projects (Release, skipping tests), deploys extensions to `~/.botnexus/extensions/`, checks port availability, and starts the process.

If the process exits or crashes, serve waits 5 seconds and restarts automatically. Press `q` during the countdown to quit instead.

### Usage

```powershell
botnexus serve [OPTIONS]
botnexus serve probe [OPTIONS]
botnexus serve gateway <COMMAND> [OPTIONS]
```

### serve

Start the BotNexus Gateway in the foreground with automatic restart after an unexpected exit.

| Option | Default | Description |
|---|---|---|
| `--port <PORT>` | `5005` | Port to listen on. |
| `--source <DIR>` | `~/botnexus` | Path to the repository root. |
| `--verbose` | — | Show detailed output. |

### serve gateway

Manage the same gateway lifecycle exposed by the top-level [`gateway`](#gateway) group. This is a command group, not a foreground-start alias.

| Child command | Purpose |
|---|---|
| `start` | Start the gateway as a detached process. |
| `stop` | Stop the gateway process. |
| `status` | Show whether the gateway is running. |
| `restart` | Stop and start the gateway. |
| `install` | Install gateway service files for the current operating system. |
| `uninstall` | Remove installed gateway service files. |

Use the child-specific options documented under [`gateway`](#gateway), for example `botnexus serve gateway start --port 8080`.

### serve probe

Start the BotNexus Probe diagnostic tool. Probe binds its UI, APIs, static files, gateway proxy, and optional OTLP receiver to loopback by default because these diagnostic surfaces are not authenticated.

| Option | Default | Description |
|---|---|---|
| `--port <PORT>` | `5050` | Port for the Probe web UI. |
| `--source <DIR>` | `~/botnexus` | Path to the repository root. |
| `--gateway-url <URL>` | `http://localhost:5005` | URL of a running BotNexus Gateway. |
| `--verbose` | — | Show detailed output. |

### Examples

**Start the gateway from the install location:**

```powershell
botnexus serve
```

**Start the gateway from a different source clone:**

```powershell
botnexus serve --source D:\repos\botnexus
```

**Start the gateway on a custom port:**

```powershell
botnexus serve --port 8080
```

**Start the probe connected to a running gateway:**

```powershell
botnexus serve probe --gateway-url http://localhost:5005
```

### Production vs. development

| Scenario | Command |
|---|---|
| Run from the default install clone | `botnexus serve` |
| Run from another source clone | `botnexus serve --source <DIR>` |
| Build and serve in one flow | `botnexus build --path <DIR> && botnexus serve --source <DIR>` |

Both modes produce Release builds so the gateway DLLs don't collide with Debug builds from your IDE or test runner.

---

## validate

Validate the BotNexus configuration file.

### Usage

```powershell
botnexus validate [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--remote` | Validate using the running gateway `/api/config/validate` endpoint instead of local files. |
| `--gateway-url <URL>` | Override the gateway base URL for remote validation (default: `http://localhost:5005`). |
| `--token <CREDENTIAL>` | Gateway API credential. Required when `--gateway-url` is not the local gateway (issue #2747). |
| `--verbose` | Show detailed validation output. |

### Examples

**Local validation (offline):**

```powershell
botnexus validate
```

Expected output (success):

```text
Configuration is valid.
```

**Remote validation (requires running gateway):**

```powershell
botnexus validate --remote
```

**Custom gateway URL:**

```powershell
botnexus validate --remote --gateway-url http://api.example.com:8080 --token $env:REMOTE_GATEWAY_KEY
```

> The credential configured for the local gateway is never sent to a URL supplied on the command
> line. A non-loopback `--gateway-url` without `--token` is refused rather than contacted
> unauthenticated (issue #2747).

---

## init

Initialize `~/.botnexus/` with a default configuration and required directories.

Creates:
- `~/.botnexus/config.json` — default platform configuration
- `~/.botnexus/agents/` — agent workspace directories
- `~/.botnexus/sessions/` — session storage
- `~/.botnexus/tokens/` — OAuth token storage
- `~/.botnexus/logs/` — log directory

### Usage

```powershell
botnexus init [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--force` | Overwrite existing `config.json`. Use with caution. |
| `--listen-all-interfaces` | Bind the gateway to every network interface (`http://0.0.0.0:5005`) instead of loopback. |
| `--verbose` | Show the full default configuration in JSON format. |

> **Loopback by default (issue #2798).** A fresh `init` writes `gateway.listenUrl` as `http://localhost:5005`,
> so the portal UI, the SignalR hub, the agent REST API and the gateway admin endpoints are reachable only
> from the machine the gateway runs on. Binding every interface is an explicit operator decision: pass
> `--listen-all-interfaces` to have `init` emit `http://0.0.0.0:5005` instead. An existing wildcard bind is
> never rewritten - [`doctor config`](#doctor-config) reports it as a read-only advisory.

### Examples

**First-time initialization:**

```powershell
botnexus init
```

Expected output:

```text
Initialized BotNexus home at: C:\Users\<YourName>\.botnexus
Created config: C:\Users\<YourName>\.botnexus\config.json
Next steps:
  - botnexus validate
  - botnexus agent list
```

**See the default config:**

```powershell
botnexus init --verbose
```

Displays the JSON configuration that was created (or would be created if `--force` is used).

**Reinitialize (overwrite existing):**

```powershell
botnexus init --force
```

---

## agent list

The `agent` command group also accepts the alias `agents`.

List all configured agents from `config.json`.

### Usage

```powershell
botnexus agent list [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--verbose` | Show the full config file path. |

### Examples

**List agents:**

```powershell
botnexus agent list
```

Expected output:

```text
Agents:
  assistant  provider=copilot  model=gpt-4.1  enabled=true
  coder      provider=openai           model=gpt-4    enabled=true
  reviewer   provider=anthropic        model=claude-3-sonnet  enabled=false
```

**Verbose output (shows config file path):**

```powershell
botnexus agent list --verbose
```

```text
Agents:
  assistant  provider=copilot  model=gpt-4.1  enabled=true
Loaded from: C:\Users\<YourName>\.botnexus\config.json
```

---

## agent add

Add a new agent to the configuration.

### Usage

```powershell
botnexus agent add <ID> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<ID>` | Unique agent identifier (e.g., `assistant`, `coder`, `reviewer`). |

### Options

| Option | Default | Description |
|---|---|---|
| `--provider` | `github-copilot` | Agent provider name (must match a configured provider; e.g. `github-copilot`, `openai`, `anthropic`, or any provider added via `botnexus provider add`). |
| `--model` | `gpt-4.1` | Model name for this agent (e.g., `gpt-4o`, `claude-3-sonnet`). |
| `--enabled` | `true` | Whether the agent is enabled (`true` or `false`). |
| `--display-name <NAME>` | Agent ID | Human-readable name shown in clients. |
| `--description <TEXT>` | — | Description of the agent's purpose. |
| `--emoji <EMOJI>` | — | Emoji shown with the agent name. |
| `--disabled` | off | Disable the agent. This takes precedence over `--enabled`. |
| `--verbose` | — | Show the updated configuration. |

### Examples

**Add an agent with defaults:**

```powershell
botnexus agent add coder
```

Output:

```text
Added agent 'coder'.
```

**Add an agent with custom provider and model:**

```powershell
botnexus agent add researcher --provider openai --model gpt-4o
```

**Add a disabled agent:**

```powershell
botnexus agent add experimental --provider anthropic --model claude-3-sonnet --enabled false
```

**Verbose output (see updated config):**

```powershell
botnexus agent add assistant --verbose
```

---

## agent show

Show the resolved configuration for a single agent.

### Usage

```powershell
botnexus agent show <ID> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<ID>` | Agent ID to inspect. |

### Options

| Option | Description |
|---|---|
| `--json` | Emit raw JSON instead of a formatted table. Useful for scripts and CI. |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Print the source config path under the table. |

### Examples

**Inspect an agent in table form:**

```powershell
botnexus agent show assistant
```

**Pipe agent config to jq:**

```powershell
botnexus agent show assistant --json | jq .model
```

### Exit codes

| Code | Meaning |
|---|---|
| `0` | Agent found and printed. |
| `1` | Config missing/invalid or agent ID not found. |

---

## agent remove

Remove an agent from the configuration.

### Usage

```powershell
botnexus agent remove <ID> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<ID>` | Agent identifier to remove. |

### Options

| Option | Description |
|---|---|
| `--verbose` | Show the updated configuration. |

### Examples

**Remove an agent:**

```powershell
botnexus agent remove experimental
```

Output:

```text
Removed agent 'experimental'.
```

**Warning if removing the default agent:**

```powershell
botnexus agent remove assistant
```

Output (warning):

```text
Warning: removing default agent 'assistant'. Update gateway.defaultAgentId if needed.
Removed agent 'assistant'.
```

---

## agent wizard

Interactively create a new agent using a step-by-step wizard. The wizard prompts for the agent id, provider, model, and other settings, then writes the agent to `config.json`. Use this when you want a guided experience instead of the non-interactive [`agent add`](#agent-add).

### Usage

```powershell
botnexus agent wizard [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Show the updated configuration after the wizard completes. |

### Examples

```powershell
botnexus agent wizard
```

---

## agent export

Export a configured agent as a versioned, redacted `agentTemplate/v1` JSON template that is safe to share. The template contains only descriptor fields (`displayName`, `description`, `emoji`, `modelId`, `apiProvider`, `systemPrompt`, `toolIds`, `thinking`, `contextWindow`) and **never** includes secret values such as API keys, tokens, or PEMs. The v1 template retains `systemPrompt` as a legacy wire name; the owned descriptor member is `SystemContext`.

Instead of secrets, the template carries a `requiredSecrets` manifest enumerating the provider credential keys the importing environment must supply (for example the provider's `apiKey`).

### Usage

```powershell
botnexus agent export <ID> [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--output <PATH>` | Output file path. Defaults to `<id>.agent.json` in the current directory. |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Show the schema and required-secret count after export. |

### Examples

```powershell
botnexus agent export assistant
```

```powershell
botnexus agent export assistant --output ./templates/assistant.agent.json
```

### Output shape

```json
{
  "schema": "agentTemplate/v1",
  "agent": {
    "displayName": "Assistant",
    "description": "A helpful assistant.",
    "modelId": "gpt-4.1",
    "apiProvider": "copilot",
    "toolIds": ["read", "write"],
    "contextWindow": 128000
  },
  "requiredSecrets": [
    {
      "provider": "copilot",
      "key": "apiKey",
      "description": "API key / credential for provider 'copilot'."
    }
  ]
}
```

---

## agent import

Import an agent from a redacted `agentTemplate/v1` template, reconstructing the agent definition into the target `config.json` and restoring its system prompt into the agent workspace. This is the symmetric inverse of `agent export`.

Because a template is portable across environments, import never silently reuses the exporter's id or overwrites an existing agent. You supply the target id (via `--id`, `--set id=`, or the template file name) and any per-environment overrides via repeatable `--set key=value` flags.

### Usage

```powershell
botnexus agent import <FILE> [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--id <ID>` | Target agent id. Defaults to the `--set id=` override, then the template file name (`<id>.agent.json` -> `<id>`). |
| `--set <KEY=VALUE>` | Override a descriptor field before the agent is materialized. Repeatable. Supported keys: `id`, `displayName`, `description`, `emoji`, `model`, `provider`, `systemContext`, `thinking`, `contextWindow`. `systemPrompt` remains a legacy alias. |
| `--overwrite` | Replace an existing agent with the resolved id. Without this flag an id collision is refused (no silent overwrite). |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Show the schema and applied-override count after import. |

### Examples

Import a template as-is (id derived from the file name):

```powershell
botnexus agent import ./templates/assistant.agent.json
```

Import as a differently-named copy with per-environment overrides:

```powershell
botnexus agent import ./templates/assistant.agent.json --set id=copybot --set displayName="Copy Bot" --set model=gpt-5
```

Replace an existing agent from an updated template:

```powershell
botnexus agent import ./templates/assistant.agent.json --id assistant --overwrite
```

### Required secrets

Because the template is redacted, imported agents cannot run until you re-provide the credentials named in the template's `requiredSecrets` manifest (for example `providers.<provider>.apiKey`). Import prints the required-secret list on completion.

---

## agent exec

Run an agent once, headlessly, and print its answer. This is the only `agent` subcommand that makes an agent *run* rather than editing its configuration — see the [Automation guide](/user-guide/automation) for scripting recipes.

### Syntax

```powershell
botnexus agent exec <agentId> <prompt> [OPTIONS]
```

### Options

| Option | Default | Description |
|--------|---------|-------------|
| `--json` | off | Emit a structured JSON result (text, tool calls, token usage, session id) on stdout. |
| `--timeout <seconds>` | `300` | Wall-clock budget before the run is abandoned. |
| `--model <id>` | agent default | Per-run model override (`model-id` or `provider/model-id`). |
| `--thinking <level>` | agent default | `minimal`, `low`, `medium`, `high`, `xhigh`, or `max`. |
| `--conversation <id>` | fresh session | Run inside an existing session instead of a new one. |
| `--url <url>` | local gateway | Gateway base URL. |
| `--token <value>` | — | Gateway credential. Required when `--url` is not the local gateway. |

The agent's answer is written to **stdout**; diagnostics and errors go to **stderr**, so the command is pipeable.

### Exit codes

| Code | Meaning |
|------|---------|
| `0` | Run completed, all tool calls succeeded. |
| `1` | Usage error, unreachable gateway, refused credential, or unclassified gateway error. |
| `2` | The named agent is not registered. |
| `3` | The run exceeded `--timeout`. |
| `4` | Run completed, but at least one tool call reported an error. |

### Examples

```powershell
botnexus agent exec farnsworth "summarise the last 10 commits on main"
botnexus agent exec farnsworth "list the blockers" --json --timeout 900
```

### Approval posture

The run is submitted to the gateway over the same REST endpoint every other non-streaming caller uses, so it inherits the gateway's tool policy and approval behaviour unchanged. There is deliberately no `--yes`, `--auto-approve`, or `--force` flag: the CLI has no authority to waive a policy decision made inside the gateway. A run blocked on an approval nobody grants will hit `--timeout` and exit `3` rather than proceeding unapproved.

---

## conversation

Manage conversations through a running gateway's REST API. Unlike the offline `debug` subcommands, these operations require a reachable gateway and make HTTP requests to its `/api/conversations` endpoints.

### Usage

```powershell
botnexus conversation <COMMAND> [OPTIONS]
```

### Shared options

These options apply to every `conversation` subcommand:

| Option | Default | Description |
|--------|---------|-------------|
| `--url <URL>` | `http://localhost:5005` | Gateway base URL. |
| `--token <CREDENTIAL>` | (ambient) | Gateway API credential. Required when `--url` is not the local gateway. |
| `--format <FORMAT>` | `table` | Output format: `table` or `json`. |

> **Credentials are never sent to a remote host implicitly (issue #2747).** The CLI's ambient credential is
> attached only when the target is loopback. Point `--url` at any non-loopback host and the command is refused
> unless you supply `--token` explicitly, so a local gateway secret cannot leak to an overridden URL.

### Subcommands

| Command | Description |
|---------|-------------|
| `list` | List conversations (optionally filtered by agent). |
| `inspect <ID>` | Show metadata, participants, and bindings for a conversation. |
| `archive <ID>` | Archive a conversation. |

### conversation list

List conversations known to the gateway. Pass `--agent` to restrict the list to a single agent.

```powershell
botnexus conversation list
botnexus conversation list --agent assistant
botnexus conversation list --format json
```

| Option | Default | Description |
|--------|---------|-------------|
| `--agent <ID>` | (all) | Filter conversations by agent ID. |

Table output shows the (truncated) conversation ID, owning agent, title, and last-updated timestamp.

### conversation inspect

Show full details for one conversation, including status, timestamps, participants, and binding count.

```powershell
botnexus conversation inspect c_7d3196db3c8940959c8c1a19456cc1e4
botnexus conversation inspect c_7d3196db3c8940959c8c1a19456cc1e4 --format json
```

| Argument | Description |
|----------|-------------|
| `<ID>` | Conversation ID to inspect. |

If the conversation does not exist, the command prints a warning and exits with code `1`.

### conversation archive

Archive a conversation. Archived conversations are removed from the active list but their history is preserved.

```powershell
botnexus conversation archive c_7d3196db3c8940959c8c1a19456cc1e4
```

| Argument | Description |
|----------|-------------|
| `<ID>` | Conversation ID to archive. |

Returns exit code `1` if the conversation is not found or the gateway is unreachable.

---

## session

Manage the lifecycle of **sessions** — the durable transcript records the platform accumulates.

Every `session` subcommand operates through the gateway's **session store abstraction**, the same seam
the gateway itself writes through, resolved from `gateway.sessionStore` in `config.json`. It does not
open `sessions.db` directly and it does not require a running gateway. This matters: the store enforces
invariants a hand-written SQL statement cannot — archiving drains any agent run bound to the session
before sealing it, and deleting removes the transcript rows alongside the session row.

> `botnexus debug sessions` is a different command and stays a **read-only** offline dump that opens the
> SQLite file directly for diagnostics. Use `session` for anything that changes state.

### Usage

```powershell
botnexus session <COMMAND> [OPTIONS]
```

| Subcommand | Description |
|---|---|
| `list` | List sessions via the session store. |
| `archive <ID>` | Archive (seal) a session, preserving its transcript. |
| `delete <ID>` | Permanently delete a session and its transcript. |

### Archive vs. delete

These are not two strengths of the same operation — they have different outcomes and different
reversibility:

| | `session archive <ID>` | `session delete <ID>` |
|---|---|---|
| Transcript | **Preserved.** | **Removed.** |
| Session row | Sealed — kept, no longer accepts new turns. | Gone. |
| Still visible to `session list` | Yes, with status `Sealed`. | No. |
| Reversible | Effectively — the data is still there. | **No.** |
| Repeating the command | Idempotent: succeeds and changes nothing. | Reports not found, exit code `1`. |

Archive when a conversation is finished but its history still matters. Delete only when the transcript
itself must not survive.

### session list

```powershell
botnexus session list
botnexus session list --agent farnsworth
botnexus session list --limit 50 --format json
```

| Option | Default | Description |
|---|---|---|
| `--agent <ID>` | (all) | Filter by agent ID. |
| `--limit <N>` | `20` | Maximum sessions to show, newest-updated first. |
| `--format <FMT>` | `table` | `table` or `json`. |

### session archive

Seals the session in place. The transcript is retained and the session stops accepting new turns.

```powershell
botnexus session archive s_09e5891862a14a4c91dd61a2046df733
```

| Argument | Description |
|---|---|
| `<ID>` | Exact session ID to archive. |

**Idempotent.** Archiving a session that is already archived succeeds (exit code `0`) and leaves the
session exactly as it was, including its `UpdatedAt` timestamp — safe to run from a retrying script.

### session delete

Permanently removes the session and its transcript. There is no undo.

```powershell
botnexus session delete s_09e5891862a14a4c91dd61a2046df733
```

| Argument | Description |
|---|---|
| `<ID>` | **Exact** session ID to delete. |

Delete requires one explicit id and **refuses ambiguous selectors**. An empty or whitespace-only id, an
id containing a wildcard or pattern character (`*`, `?`, `%`), a comma-separated list, or any id
containing whitespace is rejected with exit code `2` and **nothing is deleted**. Bulk and pattern-based
deletion is deliberately unsupported: an over-matching glob against session transcripts is not
recoverable.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | Succeeded (including an already-archived session). |
| `1` | Session not found, or the config/session store could not be opened. |
| `2` | Refused — empty or ambiguous selector. Nothing was changed. |


---

## config get

Read a configuration value by its dotted key path. The command resolves the active backend automatically: it works for a legacy JSON-only home, a SQLite-backed home with no JSON file, and a transitional home containing both.

### Usage

```powershell
botnexus config get <KEY> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<KEY>` | Dotted path to config value (e.g., `gateway.listenUrl`, `agents.assistant.model`). |

### Options

| Option | Description |
|---|---|
| `--verbose` | Show additional context. |

### Examples

**Get the gateway listen URL:**

```powershell
botnexus config get gateway.listenUrl
```

Output:

```text
http://localhost:5005
```

**Get an agent's model:**

```powershell
botnexus config get agents.assistant.model
```

Output:

```text
gpt-4.1
```

**Get a nested value:**

```powershell
botnexus config get gateway.defaultAgentId
```

Output:

```text
assistant
```

---

## config set

Set a configuration value by its dotted key path. The value is type-checked against the platform model, then written through the shared configuration writer. A JSON-only home updates `config.json`; when `config.db` is enabled, targeted mutations fan out to both JSON and SQLite and the success receipt names both backends. SQLite values win on read. The command syntax is identical in either mode.

### Usage

```powershell
botnexus config set <KEY> <VALUE> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<KEY>` | Dotted path to config value (e.g., `gateway.listenUrl`). |
| `<VALUE>` | New value (as a string). For booleans, use `true` or `false`. |

### Options

| Option | Description |
|---|---|
| `--verbose` | Show the updated value after setting. |

### Examples

**Change the default agent:**

```powershell
botnexus config set gateway.defaultAgentId coder
```

Output:

```text
Set gateway.defaultAgentId = coder
```

**Change the gateway listen URL:**

```powershell
botnexus config set gateway.listenUrl http://localhost:8080
```

Output:

```text
Set gateway.listenUrl = http://localhost:8080
```

**Enable an agent:**

```powershell
botnexus config set agents.coder.enabled true
```

Output:

```text
Set agents.coder.enabled = true
```

**Disable an agent:**

```powershell
botnexus config set agents.reviewer.enabled false
```

Output:

```text
Set agents.reviewer.enabled = false
```

---

## config backups list

List the retained `config.json` backups with a validity verdict. Every mutation of `config.json` -
through the CLI, the portal, or the gateway - first copies the current document into
`~/.botnexus/backups/`; the newest 50 are retained. Before this command those artefacts were
write-only: visible on disk with no supported way to evaluate them.

### Usage

```powershell
botnexus config backups list [OPTIONS]
```

### Options

| Option | Default | Description |
|---|---|---|
| `--target` | - | Home directory to read the backups of, instead of the default `~/.botnexus`. |
| `--verbose` | - | Verbose output. |

Each row carries the backup id, its timestamp, the trigger reason, its size, and a verdict
describing whether the snapshot still loads against the **current** schema:

| Verdict | Meaning |
|---|---|
| `valid` | Parses and passes current-schema validation. Safe to restore. |
| `needs-migration` | Parses, but only validates after the legacy-key migration pipeline runs. Still restorable - `config restore` migrates before it validates - so the bytes on disk are not what gets written. |
| `unloadable` | Does not parse as JSON, or fails validation even after migration. **Cannot be restored**; the restore path refuses it rather than writing a file the gateway cannot load. |

### Examples

```powershell
botnexus config backups list
```

An empty backups directory is a normal state, not a failure: the command prints
`No config backups found.` and exits `0`.

---

## config restore

Validate and restore a `config.json` backup produced by the automatic backup path.

### Usage

```powershell
botnexus config restore <id> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `id` | Backup id as printed by `botnexus config backups list`. |

### Options

| Option | Default | Description |
|---|---|---|
| `--commit` | _(off)_ | Actually perform the restore. Without this the restore is previewed and nothing is written. |
| `--target` | - | Home directory whose `config.json` is restored. |
| `--verbose` | - | Print the resolved config path after a successful restore. |

**Restore is a dry run unless you pass `--commit`.** The commit flag is opt-in rather than a
`--dry-run` opt-out because this is the one config command whose stated purpose is to discard the
current document: a mistyped id yields a preview, not an overwritten config.

The restore is validated, not a file copy, and that difference is the point:

- **A snapshot that fails validation is refused.** Nothing is written and `config.json` is left
  byte-for-byte unchanged, so a bad backup cannot leave the gateway unable to start.
- **Redacted secrets do not overwrite live ones.** A snapshot taken from a redacted view can contain
  `***` placeholders; the restore resolves each back to the value currently on disk.
- **The pre-restore document is backed up first**, so a restore is itself undoable.
- The write goes through the normal config writer, so it is atomic and holds the cross-process
  config lock. When another process holds that lock the command refuses rather than writing
  without it.

### Exit codes

| Code | Condition |
|---|---|
| `0` | The restore succeeded, or the dry run completed and reported what would happen. |
| `1` | The restore was refused - unknown id, an `unloadable` snapshot, or the config lock was held by another process. In every case the existing config is unmodified. |

### Examples

**Preview (default):**

```powershell
botnexus config restore config-20260101-101500-before-provider-update
```

**Perform the restore:**

```powershell
botnexus config restore config-20260101-101500-before-provider-update --commit
```

Only `config.json` is covered. Sessions, the cron store, and memory are separate stores with their
own lifecycles and are not restored by this command. Copying a file out of `~/.botnexus/backups/`
by hand skips every protection above - use this command instead.

---

## config schema

Generate a JSON schema file for the platform configuration model.

### Usage

```powershell
botnexus config schema [OPTIONS]
```

### Options

| Option | Default | Description |
|---|---|---|
| `--output` | `docs\botnexus-config.schema.json` | Output file path for the generated schema. |
| `--verbose` | — | Show the generated schema content. |

### Examples

**Generate schema (default path):**

```powershell
botnexus config schema
```

Output:

```text
Generated schema: docs\botnexus-config.schema.json
```

**Custom output path:**

```powershell
botnexus config schema --output my-schema.json
```

---

## config store

Manage the SQLite configuration store (`config.sqlite`). The runtime adds compatibility JSON first
and SQLite second: SQL wins matching keys, but JSON can still supply keys missing from SQL. This is
not a SQLite-only runtime cutover. Use the supported CLI rather than hand-editing a generated
compatibility projection.

### Usage

```bash
botnexus config store <COMMAND> [OPTIONS]
```

### Subcommands

| Subcommand | Description |
|---|---|
| `enable` | Create `config.sqlite` from the current raw `config.json`. Restart the gateway for the newly created store to take effect. |
| `status` | Report whether the store exists and how many entries it holds. This is not a parity check. |
| `parity` | Independently compare complete SQL and compatibility documents without changing configuration; report status and aggregate counts only. |
| `reconcile` | Preview a validated, complete SQL-first union; no configuration is changed. |
| `reconcile --apply` | Explicitly persist a newly previewed and rechecked complete union through the canonical writer. |
| `disable` | Delete the SQLite store without prompting. After restart the gateway uses JSON only; SQL-only or differing values can be lost. |

### Options

| Option | Default | Description |
|---|---|---|
| `--target` | resolved config directory | BotNexus home holding the compatibility document and adjacent SQLite store. |
| `--apply` | `false` | For `reconcile` only: persist the validated union. Without it, preview only. |

### Behavior and safety

- `enable` reads the raw JSON object, preserving the distinction between an absent key and an
  explicit `null`. It exits `1` when the file is missing or is not a JSON object.
- `status` exits `0` for an absent store and for an existing readable store. An entry count does
  not prove the SQL and compatibility documents agree.
- Ordinary targeted edits, including `config set` and purpose-built provider and agent writes,
  apply the requested changes to registered backends. They preserve unrelated drift rather than
  reconciling complete documents. A partial fan-out is an error, not a successful migration.
- Parity inspection and reconciliation preview use SQLite read-only access, including committed
  write-ahead-log (WAL) data. They do not change configuration values, schema, or revision; initialize
  or migrate stores; or narrow permissions. SQLite may create or update WAL/shared-memory (SHM)
  coordination bookkeeping: unchanged sidecar bytes are not guaranteed. Backends are inspected
  independently, not as one atomic cross-store snapshot. `parity` does not reconcile configuration.
- `reconcile` keeps SQL values for shared leaf conflicts and imports compatibility-only fields,
  including unknown fields and explicit nulls, when safe. Unsafe container shapes, ambiguous keys,
  unsupported schema, lossy representations, and failed validation or section guards cause refusal.
  Apply requires a current canonical SQL store; reconciliation is not a schema upgrade.
- Apply rechecks the independently read documents under the normal configuration lock and refuses
  stale or unsafe state. Persistence is **not a cross-store transaction**. I/O failure or interruption
  can leave partial changes. Reinspect parity before deciding how to recover or retry.
- Before applying or intentionally removing a backend, secure independent, recoverable backups of
  both backends. A JSON-only backup cannot recover SQL-only values. Use a SQLite-aware backup that
  includes committed write-ahead-log data, not a copy of only the active main database file.
- `disable` needs no `--commit` flag and prompts for nothing. It does not reconcile or export SQL
  values first. Do not treat it as a lossless rollback. Resolve drift, recheck parity while writes
  are stable, and retain backups before any intentional removal. An absent store is a no-op with
  exit `0`.

### Inspection limits

Parity inspection and reconciliation preview enforce these resource bounds. Inputs exceeding a
bound cannot supply a readable backend for parity and cause reconciliation to be refused; they
are not silently truncated. These are inspection limits, not general configuration-write limits.

| Input | Maximum |
|---|---|
| Compatibility JSON | 4 MiB (4,194,304 bytes) |
| SQL entries | 10,000 rows |
| Aggregate SQL key-path and value data | 4 MiB of UTF-8 bytes; explicit null adds no value bytes |
| Parsed JSON and rehydrated document depth | 32 |

Additional key/path, node-count, schema, identity, and shape checks can also refuse input. A
within-limit document is not automatically safe or valid.

### Parity output and exit codes

Output uses fixed status and availability labels. Difference counts appear only when both documents
can be compared. Keys, values, paths, hashes, and exception payloads are omitted, including in
verbose mode. Counts are structural: a missing property or subtree counts once, and arrays are
compared as whole values, not element-by-element counts.

**Illustrative output, not an executed result:**

```text
Parity: drift
SQL: readable
Compatibility: readable
SQL-only: 1
Compatibility-only: 2
Changed: 1
Read-only inspection; no configuration was changed. Keys and values are omitted.
```

| Code | Status | Meaning |
|---|---|---|
| `0` | `clean` | Both complete documents were readable and equivalent. |
| `2` | `drift` | Both were readable and differed. |
| `1` | `unreadable` | At least one backend could not safely supply a complete document. |
| `3` | `disabled` | SQL absent; compatibility document readable. No comparison. |
| `3` | `absent` | Both backends absent. No comparison. |
| `3` | `sql-only` | SQL readable; compatibility document absent. No comparison. |

`sql-only` is not `clean`. A comparison does not prove migration completion, runtime cutover, or
backup recoverability. A settings snapshot is also not a parity report: with a populated SQL store,
it returns the canonical writer's SQL-derived document, not the full blended runtime configuration.

### Reconciliation exit codes

| Code | Meaning |
|---|---|
| `0` | Preview passed, or explicit apply completed. Preview success does not mean anything was persisted. |
| `1` | Refused by safety/state checks, or apply failed. Failure during persistence can be partial. |

An interruption can also leave partial persistence. Do not depend on a particular cancellation exit
code; inspect the stores before retrying.

### Examples

**Enable and inspect the store:**

```bash
botnexus config store enable
botnexus config store status
```

**Inspect drift and preview reconciliation without changing configuration:**

```bash
botnexus config store parity
botnexus config store reconcile
```

**Apply only after reviewing the preview and securing independent backups:**

```bash
botnexus config store reconcile --apply
botnexus config store parity
```

See [Configuration store](configuration.md#configuration-store-sqlite) for current read behavior,
backup cautions, and the distinction between reconciliation and backend retirement.

---

## secret

Manage the built-in `sqlite:` secret store — the only credential backend BotNexus itself owns, and therefore the only one it can populate. Secrets stored here are referenced from a location's `credentialRef` as `sqlite:<name>`.

Aliased as `secrets`.

### Usage

```powershell
botnexus secret <subcommand> [name] [--target <path>]
```

### Subcommands

| Subcommand | Description |
|------------|-------------|
| `set <name>` | Store a secret, reading the value from stdin. Overwrites an existing entry of the same name. |
| `list` | List stored secret names and their last-updated timestamps. Never prints values. |
| `remove <name>` | Remove a stored secret. Aliased as `rm`. |

### Options

| Option | Description |
|--------|-------------|
| `--target <path>` | BotNexus home directory to operate on. Defaults to the resolved home. The store lives beside it. |
| `--verbose` | Verbose output. |

### The value is never an argument

`set` takes only a **name** on the command line. The value is read from stdin — piped, or prompted for without echo when attached to a terminal. This is deliberate: anything passed as an argument lands in shell history, in `ps` output for the life of the process, and in any CI log that echoes its commands.

```powershell
# piped (scripts, CI)
'my-api-key' | botnexus secret set contoso-api

# prompted, no echo (interactive)
botnexus secret set contoso-api
```

### There is deliberately no `get`

BotNexus resolves a secret at the moment it needs one. A command whose entire purpose is to print a credential to a terminal is a facility for exfiltrating it, so none is provided. Use the platform's own tooling if you genuinely need to read a value back.

`list` shows names and timestamps only:

```powershell
botnexus secret list
```

```text
Secrets (~/.botnexus/secrets.sqlite)
  contoso-api  2026-08-28T09:14:02.1234567Z
```

### File permissions

The store file is narrowed to owner-only access when it is first created — before any value is written into it — and the restriction is **re-applied after every write**, because SQLite recreates journal siblings as it goes and a guard-rail that only held for the file's first version would be worthless. `list` additionally warns when the store is readable by other users.

### Exit codes

| Code | Condition |
|------|-----------|
| `0` | Success. `list` also returns `0` when no store exists yet or the store is empty. |
| `1` | Empty name, no value supplied, `remove` of a name that is not present, no store for `remove`, or a SQLite read/write failure. |

### Related

- [Servers, credentials and agents](user-guide/secrets-and-locations.md) — the `credentialRef` model and the other resolver schemes (`env:`, `file:`, `keyring:`)
- [`locations`](#locations) — registering the servers that reference these secrets

---

## gateway

Manage the BotNexus Gateway lifecycle: start, stop, status, restart. For foreground/development mode, use `serve` or `serve gateway` instead.

### Usage

```powershell
botnexus gateway <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `start` | Start the gateway process (detached by default) |
| `stop` | Stop the gateway process |
| `status` | Check gateway process status |
| `restart` | Restart the gateway process |
| `install` | Install the gateway as an OS service |
| `uninstall` | Remove the OS service registration |

### gateway start

Start the gateway process in detached (background) mode. Builds the solution first unless `--skip-build` is passed.

| Option | Default | Description |
|--------|---------|-------------|
| `--port <PORT>` | `5005` | Port to listen on |
| `--source <DIR>` | `~/botnexus` | Path to the BotNexus repository root |
| `--attached` | off | Run in foreground instead of detached mode |
| `--skip-build` | off | Skip the implicit solution rebuild before starting |

```powershell
# Start detached on default port
botnexus gateway start

# Start on custom port, skip build
botnexus gateway start --port 8080 --skip-build

# Start in foreground (like serve)
botnexus gateway start --attached
```

Detached startup waits up to 60 seconds for the effective `--port` health endpoint to become ready. With `--verbose`, readiness diagnostics include the endpoint, timeout, elapsed duration, and whether the process became healthy, exited, or remained alive but unhealthy.

For `--attached`, Ctrl+C requests authenticated planned shutdown through the gateway API and waits boundedly for the child to exit. Native signalling is used only as bounded escalation when the API is unavailable, rejects the request, or the graceful deadline expires.

### gateway stop

Stop the running gateway process.

```powershell
botnexus gateway stop
```

The CLI first requests authenticated planned shutdown through the effective configured gateway URL. It then waits boundedly for confirmed process exit and uses identity-verified native signalling only as escalation. The PID file is retained if termination cannot be confirmed.

### gateway status

Check whether the gateway process is running.

```powershell
botnexus gateway status
```

### gateway restart

Stop and restart the gateway process.

| Option | Default | Description |
|--------|---------|-------------|
| `--port <PORT>` | `5005` | Port to listen on |
| `--source <DIR>` | `~/botnexus` | Path to the BotNexus repository root |

```powershell
botnexus gateway restart
botnexus gateway restart --port 8080
```

### gateway install

Install the gateway as an OS-managed service for automatic startup. Supports:

- **Windows** — Windows Service (via `sc.exe`)
- **Linux** — systemd unit file
- **macOS** — launchd plist

| Option | Default | Description |
|--------|---------|-------------|
| `--port <PORT>` | `5005` | Port for the service to listen on |
| `--source <DIR>` | `~/botnexus` | Path to the BotNexus repository root |

```powershell
# Install as Windows Service
botnexus gateway install

# Install with custom port
botnexus gateway install --port 8080
```

After installation, manage the service with standard OS tools (`sc`, `systemctl`, `launchctl`).

#### Service environment variables — what BotNexus owns

The service environment is a **shared surface**. Operators legitimately add entries to it (on
Windows, the `Environment` `REG_MULTI_SZ` value under
`HKLM\SYSTEM\CurrentControlSet\Services\BotNexus`; on Linux, `Environment=` lines in
`/etc/systemd/system/botnexus.service`) — typically to supply a secret without putting it in
`config.json`.

BotNexus **owns** only these keys, and rewrites them on every install or repair:

| Key | Platform | Value written |
|-----|----------|---------------|
| `BOTNEXUS_HOME` | Windows, Linux, macOS | The resolved BotNexus home directory |
| `ASPNETCORE_URLS` | Windows, Linux, macOS | `http://localhost:<port>` |
| `DOTNET_ENVIRONMENT` | Linux (systemd unit) | `Production` |

**Every other environment entry is preserved.** Installation reads the existing value first,
replaces only the owned keys in place (never duplicating them), and writes back the union — so an
operator-set entry such as a provider API key survives reinstallation. If the environment write
fails (for example, `reg.exe` returns non-zero because the command was not run elevated), the
install reports failure rather than silently continuing with a partially configured service.

### gateway uninstall

Remove the OS service registration.

```powershell
botnexus gateway uninstall
```

Uninstall follows the same API-first planned-shutdown policy. It observes service exit before removing the service definition; a bounded native service stop is the final fallback, and failure to confirm termination leaves the definition intact.

---

## provider

Show provider status or start the setup wizard. When run without a subcommand, shows configured providers if any exist, otherwise launches the setup wizard.

### Usage

```powershell
botnexus provider [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--verbose` | Show full provider configuration JSON. |

### Examples

**Check provider status:**

```powershell
botnexus provider
```

If no providers are configured, this automatically starts the setup wizard.

---

## provider setup

Interactive wizard that walks you through adding and authenticating a new LLM provider.

The wizard:

1. Asks which provider to configure (GitHub Copilot, OpenAI, or Anthropic)
2. Authenticates — OAuth device code flow for Copilot, API key prompt for others
3. Presents available models and lets you pick a default
4. Saves the provider through the active configuration backend (and OAuth tokens to `auth.json`)

### Usage

```powershell
botnexus provider setup [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--target <DIR>` | BotNexus home directory (config, workspace, extensions). Defaults to `~/.botnexus`. |
| `--provider <NAME>` | Pre-select the provider (`github-copilot`, `openai`, or `anthropic`) and skip the interactive provider-selection prompt. Useful for scripting and integration tests where the rest of the flow (API-key prompt, OAuth device-code flow) is still exercised but the first prompt is suppressed. |
| `--verbose` | Show the saved provider configuration in JSON. |

### Examples

**Set up GitHub Copilot (OAuth):**

```powershell
botnexus provider setup
```

Example session:

```text
? Which provider do you want to configure?
> GitHub Copilot (OAuth — free with GitHub account)
  OpenAI (API key required)
  Anthropic (API key required)

Configuring github-copilot...

──────────── GitHub Authorization Required ────────────
  1. Open: https://github.com/login/device
  2. Enter code: ABCD-1234
────────────────────────────────────────────────────────

✓ OAuth credentials saved to auth.json

? Select a default model:
> gpt-4.1 — GPT-4.1
  claude-sonnet-4.5 — Claude Sonnet 4.5
  gpt-5.4 — GPT-5.4
  ...

Default model: gpt-4.1

✓ Provider github-copilot configured successfully.
  Config saved to: C:\Users\<YourName>\.botnexus\config.json
```

**Set up OpenAI (API key):**

```powershell
botnexus provider setup
```

Select "OpenAI" and enter your API key when prompted. The provider setting is written through the active configuration backend.

---

## provider list

List all configured providers in a table.

### Usage

```powershell
botnexus provider list [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--verbose` | Show additional detail. |

### Examples

**List providers:**

```powershell
botnexus provider list
```

Example output:

```text
┌─────────────────┬─────────┬───────┬───────────────┬─────────┐
│ Provider        │ Enabled │ Auth  │ Default Model │ Base URL│
├─────────────────┼─────────┼───────┼───────────────┼─────────┤
│ github-copilot  │ Yes     │ OAuth │ gpt-4.1       │ default │
│ openai          │ Yes     │ sk-…  │ gpt-4o        │ default │
└─────────────────┴─────────┴───────┴───────────────┴─────────┘
```

---

## provider add

Add or update a provider entry non-interactively. A JSON-only home updates `config.json`; when the SQLite configuration store is enabled, the command updates both backends and reports that SQLite wins on read. Designed for scripts, CI, and integration tests that need to configure providers without the interactive wizard.

When a provider with the given `--name` already exists, only the flags you pass are updated; unspecified fields preserve their previous values. To clear a previously-set value, pass an empty string explicitly.

A running gateway watches the effective configuration and atomically refreshes its config-defined model catalogue after the configuration reload signal. New and updated config-defined provider models then become available for agent assignment without restarting the process. GitHub Copilot catalogue and discovery setup is startup-only, including named instances with `type: github-copilot`; restart the gateway after configuring one. Disabling or removing a provider removes only that configuration-owned catalogue overlay; built-in and discovered models remain intact.

The command is an offline configuration writer, so its receipt distinguishes persistence from runtime activation: persistence succeeded, activation was not validated by the command, and restart guidance depends on the provider type. Config-defined providers need no restart when the running gateway receives the reload. GitHub Copilot setup requires an operator restart before checking the live catalogue; the command does not restart the gateway for you. Verify activation and credential resolution with `botnexus provider test --name <NAME>` before assigning an agent. The test calls the running gateway's provider-health route, which reads the same live model registry and credential resolver used by agent setup. If an out-of-process configuration change has not reached the running gateway yet, the saved provider can still be absent from that live catalogue; persistence alone is not a readiness result. If a reload is rejected, the gateway retains the complete last-known-good catalogue and `provider test` reports `activation_failed` with the rejected provider's validation error until a later valid revision activates.

### Usage

```powershell
botnexus provider add --name <NAME> [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--name <NAME>` | **Required.** Provider name (e.g. `openai`, `integration-mock`). |
| `--api <API>` | API contract this provider handles. One of `openai-completions` (default), `openai-responses`, `anthropic-messages`, `integration-mock`. |
| `--api-key <KEY>` | API key value, or `auth:<name>` to reference an OAuth entry in `auth.json`. |
| `--base-url <URL>` | Base URL for OpenAI-compatible endpoints, or catalog file path for `integration-mock`. |
| `--default-model <ID>` | Default model id for this provider. |
| `--model <ID>` | Allowed model id. Repeatable. Omit to allow all models registered for this provider. |
| `--disabled` | Add the provider in disabled state. Disabled providers are hidden from the API. |
| `--target <PATH>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Print the serialized provider entry after save. |

### Examples

**Add an OpenAI provider:**

```powershell
botnexus provider add --name openai --api-key sk-... --default-model gpt-4o
```

**Add the integration-mock provider for tests (uses built-in `HELLO_WORLD` catalog):**

```powershell
botnexus provider add --name integration-mock --api integration-mock --default-model integration-mock-echo
```

**Add an OpenAI-compatible local endpoint with a restricted model list:**

```powershell
botnexus provider add --name local-vllm `
    --api openai-completions `
    --base-url http://localhost:8000/v1 `
    --api-key not-needed `
    --model llama-3-8b --model llama-3-70b `
    --default-model llama-3-8b
```

---

## provider test

Validate a provider instance against the running gateway rather than the offline configuration file. The command succeeds only when the instance is present in the live model registry, has at least one registered model, and its configured credential resolves. A rejected configuration reload returns the reconciler's `activation_failed` detail instead of collapsing the result into an unknown-provider message. It does not send a billable model request.

### Usage

```powershell
botnexus provider test --name <NAME> [--url <GATEWAY_URL>] [--token <CREDENTIAL>]
```

Local gateway credentials follow the shared CLI credential policy. A non-local `--url` requires an explicit `--token`.

---

## provider remove

Remove a provider entry non-interactively from every enabled configuration backend. Returns exit code 0 even if the named provider does not exist (idempotent).

### Usage

```powershell
botnexus provider remove --name <NAME> [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--name <NAME>` | **Required.** Provider name to remove. |
| `--target <PATH>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Print remaining provider count after removal. |

### Examples

```powershell
botnexus provider remove --name integration-mock
```

---

## provider copilot

Diagnostic and auth helper subcommands for the GitHub Copilot provider. These give operators a fast surface to check authentication, list entitled models, inspect quota, and confirm end-to-end connectivity without round-tripping through the gateway. Useful for debugging the [GitHub Copilot Provider](providers/github-copilot.md) integration.

### Usage

```powershell
botnexus provider copilot <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `login` | Authenticate to GitHub Copilot via the device code flow (alias for `provider setup --provider github-copilot`) |
| `whoami` | Show the authenticated Copilot user, plan, endpoint, and token expiry |
| `models` | List the Copilot models the authenticated user is entitled to invoke |
| `quota` | Show current Copilot quota snapshots (chat, completions, premium interactions) |
| `test` | Round-trip a single request through the Copilot provider to confirm connectivity |

All subcommands accept the global `--target <PATH>` option to point at a non-default BotNexus home directory.

### provider copilot login

Authenticate via GitHub's device code flow. This is an alias for `botnexus provider setup --provider github-copilot`, so the device-code flow stays authoritative in one place.

```powershell
botnexus provider copilot login
```

### provider copilot whoami

Show the authenticated user, plan, SKU, API endpoint, and session token expiry. Run this first if `models` reports no cached endpoint.

```powershell
botnexus provider copilot whoami
```

### provider copilot models

List the models your account is entitled to, including vendor, family, and capability flags (streaming, tools, vision, premium).

```powershell
botnexus provider copilot models
```

### provider copilot quota

Show current quota snapshots with remaining percentage, entitlement, and reset date.

```powershell
botnexus provider copilot quota
```

### provider copilot test

Send a single prompt through the Copilot provider end-to-end and report latency (total and time-to-first-token).

```powershell
botnexus provider copilot test
botnexus provider copilot test --model gpt-5-mini --prompt "Respond with the single word: ok."
```

| Option | Default | Description |
|--------|---------|-------------|
| `--model <ID>` | first invokable discovered model | Copilot model id to round-trip |
| `--prompt <TEXT>` | `Respond with the single word: ok.` | Prompt to send |

See [GitHub Copilot Provider](providers/github-copilot.md) for full setup and configuration details.

---

## provider ollama

Diagnostic subcommands for local Ollama instances. Verifies connectivity, lists pulled models, and tests inference without requiring a running gateway.

### Usage

```powershell
botnexus provider ollama <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `status` | Check Ollama server connectivity and version |
| `models` | List models available on the local instance |
| `test` | Send a test prompt to verify model inference |

### provider ollama status

```powershell
botnexus provider ollama status
botnexus provider ollama status --url http://192.168.1.100:11434
```

| Option | Default | Description |
|--------|---------|-------------|
| `--url <URL>` | `http://localhost:11434` | Ollama server URL |

### provider ollama models

```powershell
botnexus provider ollama models
```

| Option | Default | Description |
|--------|---------|-------------|
| `--url <URL>` | `http://localhost:11434` | Ollama server URL |

### provider ollama test

Send a simple chat completion request to verify end-to-end inference.

```powershell
botnexus provider ollama test
botnexus provider ollama test --model llama3 --prompt "Reply with ok."
```

| Option | Default | Description |
|--------|---------|-------------|
| `--url <URL>` | `http://localhost:11434` | Ollama server URL |
| `--model <ID>` | First available model | Model to test |
| `--prompt <TEXT>` | `Respond with the single word: ok.` | Prompt to send |

See [Ollama Provider](providers/ollama.md) for full setup and configuration details.

---

## prompt

Manage prompt templates — define reusable, parameterized prompts in configuration and execute them through the CLI or cron scheduler.

**Getting Started:** Run `botnexus prompt create samples` to copy bundled sample templates into `~/.botnexus/prompts/`, then customize them for your workflows.

**Format Guide:**

- **`.prompt.md`** (recommended for multi-line prompts) — YAML front matter + Markdown body for readable, maintainable templates
- **`.prompt.json`** (supported for compatibility and machine-generated) — Single-file JSON format for simple prompts

### Usage

```powershell
botnexus prompt [COMMAND] [OPTIONS]
```

### Subcommands

- `list` — List available prompt templates
- `render` — Render a template to stdout (substitute parameters)
- `run` — Render and execute a template against the gateway
- `create samples` — Copy bundled sample templates into `~/.botnexus/prompts/`

### Audit agent instructions

Use `audit-agent-autonomy` to find duplicated rules, needless waits, and conflicting instructions. The audit starts read-only. It separates problems in instruction files from limits imposed by tools, permissions, or scheduling. It proposes exact edits and waits for approval before changing one file at a time.

1. Run `botnexus prompt create samples` to copy the bundled templates into your BotNexus home. The command replaces existing files with the same sample names. Back up any customized samples first, or use `--target` with a separate home folder to preview the files.
2. Run `botnexus prompt render audit-agent-autonomy` to preview the prompt without sending it to an agent. Rendering needs an initialized home and an agent. For a separate home, run `botnexus init --target <DIR>` there first and use the same `--target` with both prompt commands. Pass `--agent <ID>` if the home has no default agent.
3. Paste the rendered prompt into a conversation with the agent you want to audit. In the Portal, you can instead select `audit-agent-autonomy` in the chat prompt picker when the template is installed in that gateway's home. Review the proposed diff before approving any edit.

### prompt create samples

```powershell
botnexus prompt create samples [--config <PATH>] [--target <DIR>]
```

| Option | Description |
|---|---|
| `--config <PATH>` | Explicit path to `config.json`. Overrides `--target`; samples are copied to the corresponding BotNexus home. |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus/`. |

---

## prompt list

List all available prompt templates for an agent.

Displays templates from two sources:
1. **Configuration-based templates** — Defined in `config.json` under `promptTemplates`
2. **File-based templates** — Stored in `~/.botnexus/prompts/` directory as `.prompt.md` or `.prompt.json` files

### Usage

```powershell
botnexus prompt list [OPTIONS]
```

### Options

| Option | Description |
|---|---|
| `--agent <ID>` | Target agent ID. Falls back to `gateway.defaultAgentId` if not specified. |
| `--config <PATH>` | Explicit path to `config.json`. Defaults to `~/.botnexus/config.json`. |
| `--target <DIR>` | BotNexus home directory (config, workspace, extensions). Defaults to `~/.botnexus/`. |
| `--verbose` | Show full paths and template metadata. |

### Examples

**List templates for the default agent:**

```powershell
botnexus prompt list
```

Output:

```text
daily-standup
weekly-status
code-review-summary
customer-feedback-analysis
```

**List templates for a specific agent:**

```powershell
botnexus prompt list --agent analyst
```

**Verbose output with descriptions:**

```powershell
botnexus prompt list --verbose
```

---

## prompt render

Render a template to stdout, substituting parameters with caller-provided values or defaults.

Use this to preview what a template will produce before executing it through the gateway.

### Usage

```powershell
botnexus prompt render <TEMPLATE> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<TEMPLATE>` | Template name to render. |

### Options

| Option | Description |
|---|---|
| `--param <KEY=VALUE>` | Template parameter as `key=value`. Repeat for multiple values. |
| `--agent <ID>` | Target agent ID. Falls back to `gateway.defaultAgentId` if not specified. |
| `--config <PATH>` | Explicit path to `config.json`. Defaults to `~/.botnexus/config.json`. |
| `--target <DIR>` | BotNexus home directory (config, workspace, extensions). Defaults to `~/.botnexus/`. |
| `--verbose` | Show rendering metadata (agent, parameters used). |

### Examples

**Render a template with default parameters:**

```powershell
botnexus prompt render daily-standup
```

Output:

```text
Provide a brief status update for the engineering team.
Project: BotNexus
Owner: Development Team
Format: Markdown
```

**Render with custom parameter values:**

```powershell
botnexus prompt render weekly-status --param project=Infrastructure --param owner="Leela"
```

Output:

```text
Provide a weekly status update for the Infrastructure team.
Project: Infrastructure
Owner: Leela
```

**Multiple parameters:**

```powershell
botnexus prompt render code-review-summary `
  --param repo=botnexus `
  --param prNumber=242 `
  --param reviewer=Hermes
```

**Capture rendered template to a file:**

```powershell
botnexus prompt render daily-standup > prompt.txt
```

---

## prompt run

Render a template and send the result to the gateway for agent execution.

Combines template rendering with agent invocation in a single command. Useful for triggering agent workflows from scripts or cron jobs.

### Usage

```powershell
botnexus prompt run <TEMPLATE> [OPTIONS]
```

### Arguments

| Argument | Description |
|---|---|
| `<TEMPLATE>` | Template name to render and execute. |

### Options

| Option | Description |
|---|---|
| `--param <KEY=VALUE>` | Template parameter as `key=value`. Repeat for multiple values. |
| `--agent <ID>` | Target agent ID. Falls back to `gateway.defaultAgentId` if not specified. Supplying the flag with a blank value is an error (issue #3739). |
| `--session <ID>` | Optional session ID for conversation continuity. If omitted, a new session is created. Supplying the flag with a blank value is an error (issue #3739). |
| `--config <PATH>` | Explicit path to `config.json`. Defaults to `~/.botnexus/config.json`. |
| `--target <DIR>` | BotNexus home directory (config, workspace, extensions). Defaults to `~/.botnexus/`. |
| `--gateway-url <URL>` | Override gateway URL. Defaults to `gateway.listenUrl` from config (or `http://localhost:5005`). |
| `--token <CREDENTIAL>` | Gateway API credential. Required when `--gateway-url` is not the local gateway (issue #2747). |
| `--verbose` | Show rendering and execution details. |

### Examples

**Execute a template with default parameters:**

```powershell
botnexus prompt run daily-standup
```

Output:

```text
[Agent response...]
Engineering team is on track with all Q1 deliverables.
Three items in progress, two completed this week.
```

**Execute with custom parameters:**

```powershell
botnexus prompt run weekly-status --param project=Gateway --param owner=Bender
```

**Execute within an existing session (conversation continuity):**

```powershell
botnexus prompt run daily-standup --session my-session-123
```

**Blank selectors are rejected, not ignored:**

Omitting `--agent` or `--session` is fine and keeps the fallback behaviour above. Passing either flag
with an empty or whitespace-only value - what an unset shell variable expands to - fails with a
non-zero exit before the turn is dispatched, rather than silently running against the default agent
or a freshly minted session the caller has no id for.

```powershell
# $SESSION_ID is unset: refused instead of starting an invisible new session
botnexus prompt run daily-standup --session "$SESSION_ID"
# Error: --session was supplied but is blank. Pass a value, or omit the flag entirely.
```

**Execute against a non-default gateway:**

```powershell
botnexus prompt run daily-standup --gateway-url http://production.example.com:5005 --token $env:REMOTE_GATEWAY_KEY
```

> As with every gateway-facing command, the ambient local credential is attached only for a
> loopback target. An overridden, non-loopback `--gateway-url` requires an explicit `--token`
> (issue #2747).

**Verbose execution:**

```powershell
botnexus prompt run code-review-summary --param repo=botnexus --verbose
```

Output includes:

```text
[dim]Rendering template 'code-review-summary' with agent 'assistant'...[/]
[dim]Rendered template and invoked http://localhost:5005/api/chat[/]
[Agent response...]
```

---

## satellite

The `satellite` command group also accepts the alias `satellites`. The `satellite remove` command also accepts the alias `delete`.

Manage satellite nodes — remote presence points that extend BotNexus to additional machines (desktop notifications, canvas windows, remote command execution).

### Usage

```powershell
botnexus satellite <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `list` | List all registered satellites |
| `register` | Register a new satellite and generate its API key |
| `remove` | Remove a satellite registration |

### satellite list

List all registered satellites with their status and capabilities.

```powershell
botnexus satellite list
```

### satellite register

Register a new satellite and generate a unique API key (prefixed `sat_`).

```powershell
botnexus satellite register <NAME> --owner <USER_ID> [OPTIONS]
```

| Argument/Option | Required | Description |
|-----------------|----------|-------------|
| `<NAME>` | Yes | Satellite ID (e.g., `sat_desktop_home`) |
| `--owner <ID>` | Yes | Owner user ID |
| `--display-name <NAME>` | No | Human-readable display name |
| `--platform <OS>` | No | Platform: `windows`, `macos`, `linux` (default: `windows`) |
| `--capabilities <LIST>` | No | Comma-separated capabilities: `notify`, `canvas`, `exec` (default: `notify,canvas`) |

```powershell
# Register a Windows desktop satellite
botnexus satellite register sat_desktop_home --owner jon --display-name "Home Desktop"

# Register with exec capability
botnexus satellite register sat_workstation --owner jon --capabilities notify,canvas,exec
```

The generated API key is displayed once after registration. Store it securely — it cannot be retrieved later.

### satellite remove

Remove a satellite registration. The satellite's API key is immediately invalidated.

```powershell
botnexus satellite remove <NAME>
```

---

## doctor

Run the complete CLI diagnostic suite against your BotNexus configuration, providers, and environment. The bare command executes **every** registered check in a deterministic order, prints a section per check, and ends with a healthy/warning/error summary plus a script-friendly aggregate exit code (`0` = all healthy, `1` = any warning, `2` = any error). Independent checks always run to completion even after one reports a finding. Focused subcommands remain for targeted runs.

### Usage

```powershell
botnexus doctor [OPTIONS]
```

### Options

| Option | Description |
|--------|-------------|
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Show detailed check output. |
| `--cleanup-orphans` | After the diagnostic suite, reconcile persistent agent workspaces and delete orphaned directories. Prompts when interactive; in a non-interactive terminal nothing is deleted without this flag. |

### Subcommands

| Command | Description |
|---------|-------------|
| `locations` | Check that every resolved BotNexus location (config, logs, sessions, agents) is accessible. |
| `config` | Guided config migration — detect and optionally apply missing settings. See [doctor config](#doctor-config). |
| `agents` | Reconcile persistent agent workspaces with the configured agents. See [doctor agents](#doctor-agents). |

### Examples

```powershell
# Run all diagnostics
botnexus doctor

# Check a specific instance
botnexus doctor --target /opt/botnexus-prod

# Verify location accessibility
botnexus doctor locations

# Run diagnostics, then reconcile and delete orphaned agent workspaces
botnexus doctor --cleanup-orphans
```

### Checks in the aggregate suite

The suite is the ordered registry below - cheap configuration checks first, then filesystem and
reconciliation checks - so scripted output and the final summary are stable across runs. Adding a
check to the registry automatically includes it in the bare `doctor` run, so a diagnostic can never
be silently omitted by a hardcoded parent handler.

| Check | Id | Reports |
|---|---|---|
| Configuration health | `config` | Validity of `config.json` and the settings the migration checks cover. |
| World identity | `world-identity` | The resolved world ID alongside the resolved home path, so several gateways on one machine can be told apart. A home that has not started yet has no ID; that is reported as a warning, not an error, because one is generated on next start. This check never writes. |
| Secret file permissions | `secret-file-permissions` | Whether secret files are readable by more than their owner. |
| Location accessibility | `locations` | That every resolved location (config, logs, sessions, agents) is accessible. Also available on its own as [`doctor locations`](#locations). |
| Persistent agent folders | `agent-folders` | That persistent agent workspaces match the configured agents. Also available on its own as [`doctor agents`](#doctor-agents). |
| Sub-agent workspaces | `subagent-workspaces` | Health of the sub-agent workspace root. |

The id column is not decoration: it is the id the check reports, and a test fence diffs these ids
against the generated registry, so a check added to the code without a row here fails the build.

---

## doctor config

Guided config migration. Reads the effective persisted configuration from `config.json`, the SQLite configuration store, or both; reports missing or outdated settings; and optionally applies fixes through the canonical writer to every configured backend. Operates offline — no running gateway required.

Current checks are:

| Check | Id | Reports |
|---|---|---|
| Legacy gateway extensions | `legacy-gateway-extensions` | Loader settings still use `gateway.extensions.path`/`enabled`, or shared agent defaults still use `gateway.extensions.defaults`. The fix moves them to `gateway.extensionLoader` and `agents.defaults.extensions` without overwriting canonical values. |
| Extensions block | `extensions-block` | The `gateway.extensionLoader` block is absent or has extensions disabled. |
| Skills agent default | `skills-world-default` | Core skills have no explicit shared agent settings under `agents.defaults.skills`. |
| Cron configuration | `cron-enabled` | The cron scheduler block is absent from config. |
| Memory agent default | `memory-agent-default` | The `agents.defaults.memory` block is absent, so memory indexing is not enabled by default. |
| Compaction model | `compaction-model` | `gateway.compaction.summarizationModel` names an expensive reasoning model, which may fail or waste tokens on a summarization call. |
| Compaction model missing | `compaction-model-missing` | `gateway.compaction.summarizationModel` is not configured, so the compactor falls back to the default model waterfall. |
| Dev-mode origin enforcement | `devmode-origin-enforcement` | The gateway runs keyless (dev mode) with the browser-Origin guard disabled, leaving the `gateway-dev` admin identity reachable from any web origin. |
| Feature flag seeding | `feature-flags-explicit` | One or more declared feature flags are absent from config, so their state is an unstated decision that cannot be read back from the file. Seeding writes the documented default, so applying it changes no behaviour. |

### Advisories

Separately from the checks above, `doctor config` reports **advisories**: findings an operator should see but
which the tool must never rewrite. Advisories have no fix to apply and are unaffected by `--yes`.

| Advisory | Reports |
|---|---|
| `gateway-wildcard-bind` | `gateway.listenUrl` binds a wildcard address (`0.0.0.0`, `*`, `+`, `::`), publishing the portal UI, the SignalR hub, the agent REST API and the gateway admin endpoints to every reachable network. A wildcard bind can be a deliberate choice for remote or mesh access, so it is reported and left unchanged. |
| `feature-flags-unknown-key` | The `featureManagement` block contains a key that matches no declared feature flag - typically a misspelling or a flag that has since been retired. An unrecognised key evaluates as absent, so the setting reads as configured while doing nothing. Not removed automatically: the right correction is to fix the spelling or delete the key, and only its author knows which. |

### Usage

```powershell
botnexus doctor config [OPTIONS]
```

### Options

| Option | Description |
|--------|-------------|
| `--yes` | Apply all applicable fixes without prompting. |
| `--dry-run` | Report what would change but do not write anything. |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Show detailed output for each check. |

> Without `--yes` or `--dry-run`, the command prompts before applying each fix. The config file is only modified when a fix is applied.

### Examples

```powershell
# Detect gaps and prompt before each fix
botnexus doctor config

# Preview changes without writing
botnexus doctor config --dry-run

# Apply every applicable fix non-interactively
botnexus doctor config --yes
```

---

## doctor agents

Reconcile the persistent agent workspaces under the resolved agents root against the enabled agents declared in `config.json`. The command prints the reconciliation plan — which workspace directories correspond to configured agents and which are orphaned — and only deletes orphans when deletion has been explicitly approved.

The same read-only reconciliation check runs as part of the aggregate [`doctor`](#doctor) suite, so drift is always reported even when nothing is removed.

### Usage

```powershell
botnexus doctor agents [OPTIONS]
```

### Options

| Option | Description |
|--------|-------------|
| `--cleanup-orphans` | Delete orphaned persistent agent workspaces. Prompts for confirmation when interactive; without this flag a non-interactive run is strictly non-destructive. |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |

> Without `--cleanup-orphans`, the command reports the plan and exits without deleting anything.

Each directory is listed with its total size on disk and the date of its newest file, so an orphan
can be judged before it is deleted, and the orphan lines are followed by a total. Deletion always
re-derives registration from `config.json` at deletion time and refuses any directory whose id is
registered, so a stale or hand-built plan can never remove a live agent's workspace or memory store.

### Examples

```powershell
# Report workspace drift without deleting anything
botnexus doctor agents

# Reconcile and remove orphaned workspaces
botnexus doctor agents --cleanup-orphans
```

---

## locations

Manage the `locations` entries in `config.json` — named references to filesystem paths, APIs, MCP servers, databases, and remote nodes that agents and extensions can resolve by name. The command has the alias `location`.

### Usage

```powershell
botnexus locations <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `list` | List all registered locations. |
| `add` | Add a location to `config.json`. |
| `update` | Update an existing location. |
| `delete` | Delete a location from `config.json` (alias `remove`). |

### Options

| Option | Applies to | Description |
|--------|-----------|-------------|
| `name` (argument) | `add`, `update`, `delete` | The location name. |
| `--type <TYPE>` | `add` | Location type: `filesystem`, `api`, `mcp-server`, `database`, `remote-node`. Required. |
| `--path <PATH>` | `add`, `update` | Filesystem path or primary location path. Required on `add`. |
| `--endpoint <URL>` | `add`, `update` | Endpoint URL for `api`/`mcp-server`/`remote-node` locations. |
| `--connection-string <STR>` | `add` | Connection string for `database` locations (redacted in `list` output). |
| `--description <TEXT>` | `add`, `update` | Human-readable description. |
| `--target <DIR>` | all | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | all | Show the resolved config file path. |

### Examples

```powershell
# List configured locations
botnexus locations list

# Add a filesystem location
botnexus locations add docs --type filesystem --path "C:\repos\docs" --description "Docs repo"

# Add an MCP-server location
botnexus locations add weather --type mcp-server --path "weather" --endpoint "http://localhost:9000"

# Update a location's path
botnexus locations update docs --path "D:\repos\docs"

# Delete a location
botnexus locations delete docs
```

> To see the resolved paths for BotNexus home directories (config, logs, sessions), use [`debug gateway config`](#debug-gateway) or inspect `~/.botnexus` directly.

---

## update

Resolve a source release, check out its immutable commit, build, deploy extensions, and restart the BotNexus gateway. The default target is the highest stable `v<semver>` tag. Run without a subcommand to apply the update; use `check` to compare source and on-disk deployment identity with the same resolved target without applying it. This does not update the packaged `BotNexus.Cli` dotnet tool.

**Source status:** The deployment-identity and build-diagnostic behavior below describes the candidate implementation for [#5055](https://github.com/sytone/botnexus/issues/5055), not a verified named release.

### Usage

```powershell
botnexus update [COMMAND] [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `check` | Resolve the selected release, compare source, and check the successful-update receipt against the gateway DLL on disk. Does not apply the update or verify the running revision. |

### Options

| Option | Applies to | Description |
|--------|-----------|-------------|
| `--source <DIR>` | `update`, `check` | Path to the BotNexus repository root. Defaults to `~/botnexus`. |
| `--port <PORT>` | `update` | Gateway port to restart against. Defaults to `5005`. |
| `--stash` | `update` | If the repo has uncommitted changes, stash them to a named, recoverable stash and continue. |
| `--force` | `update` | If the repo has uncommitted changes, discard tracked-file changes and continue. Destructive. |
| `--latest` | `update`, `check` | Select the configured development tip (`origin/main`) instead of a stable release. |
| `--version <SEMVER>` | `update`, `check` | Select the exact `v<SEMVER>` release tag; do not include the leading `v`. |
| `--verbose` | `update`, `check` | Show detailed update output. |

`--stash` and `--force` cannot be combined. `--latest` and `--version` also cannot be combined (exit code `2`). Target resolution and failure happen before dirty-tree handling, checkout mutation, or gateway stop.

### Selected source, deployed files, and running revision

These are three separate states:

| State | What the command establishes |
|---|---|
| Source is current | The checkout's `HEAD` matches the selected immutable commit SHA. This alone does not establish a successful build or deployment. |
| Verified deployment on disk | A successful-update receipt matches the source SHA and the SHA-256 hash of `BotNexus.Gateway.Api.dll` on disk, with no tracked modifications or Git-reported untracked files. |
| Running revision | **Not verified.** A running or healthy gateway is not proof that it loaded the selected revision. |

When `--latest` needs to change the checkout, it selects the fetched `origin/main` SHA and checks out that immutable commit with detached `HEAD`. Detached means the checkout points directly to a commit, not a local branch. Local `main` is not advanced. Exact-release selection also checks out an immutable commit. These selectors do not bypass dirty-tree handling or other checkout safety checks.

The `Selected source` output includes the source name and full SHA. It confirms selection and checkout, not deployment success. If the source already matches, the command reports that separately and still checks deployment.

The receipt is stored beside the gateway DLL as `BotNexus.Gateway.Api.dll.update-identity.json`. It is invalidated before a build and recorded only after the gateway build and restart succeed and failure-isolated extension reconciliation completes, provided the source SHA is unchanged and Git reports no tracked modifications or untracked files both before the build and after restart. A missing, stale, unreadable, corrupt, or mismatched receipt forces reconciliation rather than an “already current” shortcut. After a failed build, retry the normal update even if the checkout already has the selected SHA: it is not deployed-current.

A rebuild can be skipped only when source has not changed, Git reports no tracked modifications or untracked files, the successful receipt still matches the DLL, and no enabled extension repositories require reconciliation. The command separately checks gateway liveness: it leaves a running gateway alone or starts one if none is running. Extension reconciliation can report nonfatal failures, so the receipt does not prove that extension deployment succeeded. The receipt is local reconciliation evidence, not full dependency-closure verification, an attestation, proof of the revision loaded in memory, or a concurrency lock.

### Uncommitted changes in the deployment repo

The repo that `update` pulls into (`~/botnexus` by default) is a *deployed artifact*, not a
development worktree, so local edits there are usually accidental. Before pulling, `update` runs
`git status --porcelain` and acts on the result:

- **Clean** - proceeds normally. Untracked files are reported but never block the update.
- **Dirty, interactive** - lists every dirty path and prompts: stash / discard / abort.
- **Dirty, non-interactive** - exits `3` with the dirty file list and copy-pasteable remediation.
  Nothing is modified.

`--stash` saves the work as `botnexus-update-<timestamp>` and prints the `git stash apply`
command to restore it. The stash is **not** re-applied automatically after the pull, because a
silent re-apply is how you get a surprise conflict in the middle of a gateway restart.

Pull failures are classified (dirty tree / diverged / auth / network / other) and each gets its
own remediation line instead of a raw git error.

### Exit Codes (for `update`)

| Code | Meaning |
|------|--------|
| `0` | Update applied |
| `2` | Conflicting options (`--stash` with `--force`) |
| `3` | Deployment repo has uncommitted changes; nothing was modified |
| `130` | Cancelled |

### Exit Codes (for `update check`)

| Code | Meaning |
|------|--------|
| `0` | Selected source is current and the on-disk deployment receipt matches; running revision remains unverified |
| `1` | Source update available, or deployment is stale/unverified and needs reconciliation |
| `2` | Check failed or selectors conflict |
| `130` | Cancelled |

### Examples

```powershell
# Check for updates without applying
botnexus update check

# Apply the highest stable release, build, and restart the gateway
botnexus update

# Check or apply the configured development tip
botnexus update check --latest
botnexus update --latest

# Apply an exact release tag
botnexus update --version 1.2.3

# Update when the deployment repo has local edits you want to keep
botnexus update --stash

# Update and throw away local edits in the deployment repo
botnexus update --force
```

### Build failures and targeted MSBuild recovery

The compact build output includes errors without diagnostic codes, such as NuGet `error : Value cannot be null. (Parameter 'path1')`. A nonzero build exit with no recognized error includes bounded recent stdout/stderr context; it must not be read as a successful build with zero errors. Use the same update command with `--verbose` for additional build output. Retained lines and diagnostics are bounded, so verbose output is not an unlimited raw log. Remove secrets and private paths before sharing diagnostics.

For that specific NuGet `path1` failure observed with reused MSBuild workers, shutting down the MSBuild server allowed a subsequent build to recover. This is confirmed recovery evidence, not a proven root cause or proof of an SDK regression.

**Wait until related builds are idle.** The following command shuts down the MSBuild server and can affect other builds using it; it does not stop the BotNexus gateway:

```bash
dotnet build-server shutdown --msbuild
```

Then retry your normal `botnexus update` command with the same selector and source options. Do not reset the checkout, kill all .NET processes, or delete package caches as part of this recovery. If it still fails, stop and retain the diagnostic output for investigation.

---

## memory

Memory store operations from the CLI.

### Usage

```powershell
botnexus memory <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `backfill` | Index conversation turns from existing sessions into the per-agent memory stores. |

### Options

| Option | Description |
|--------|-------------|
| `--agent <ID>` | Backfill only this agent. If omitted, backfill all agents. |
| `--target <DIR>` | BotNexus home directory. Defaults to `~/.botnexus`. |
| `--verbose` | Show detailed (debug-level) indexing output. |

The session store type is resolved from `gateway.sessionStore` in `config.json`; only `Sqlite` and `File` session stores support backfill.

### Examples

```powershell
# Backfill memory for all agents from existing sessions
botnexus memory backfill

# Backfill a single agent
botnexus memory backfill --agent assistant
```

> To browse memory files on disk for an agent, use [`debug memory`](#debug-memory).

---

## cron (command) {#cron-command}

Manage cron jobs from the CLI.

### Usage

```powershell
botnexus cron <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `list` | List all configured cron jobs. |
| `get` | Show details for a single cron job. |
| `run` | Manually trigger a job immediately. |
| `enable` | Enable a disabled job. |
| `disable` | Disable a job. |
| `delete` | Delete a cron job. |

Each subcommand takes a `--url <URL>` option pointing at the running gateway (defaults to `http://localhost:5005`) and a `--token <CREDENTIAL>` option; `get`, `run`, `enable`, `disable`, and `delete` take the **job ID** as their positional argument.

> **Jobs are addressed by ID, never by name.** The argument is passed straight through to
> `GET|PUT|DELETE /api/cron/{jobId}`; there is no name lookup, so a job's `name` is a display label
> only and passing one returns *not found*. IDs created through the `cron` tool or the API are
> generated 32-character hex GUIDs; jobs declared in `config.json` use their `cron.jobs` **map key**
> as the ID, which is why a config-declared job can have a readable ID such as `morning-briefing`.
> Run `botnexus cron list` and copy the value from its **ID** column.

As with every gateway-facing command, the ambient credential is attached only for a loopback `--url`. An overridden, non-loopback `--url` requires an explicit `--token` (issue #2747).

### Examples

```powershell
# List all cron jobs - the ID column holds the value every other subcommand takes
botnexus cron list

# Show details for a single job (job ID, not name)
botnexus cron get 8f2c1d4ea77b4f039c5e6b81a0d2f7c3

# Trigger a job manually
botnexus cron run 8f2c1d4ea77b4f039c5e6b81a0d2f7c3

# Disable then delete a job
botnexus cron disable 8f2c1d4ea77b4f039c5e6b81a0d2f7c3
botnexus cron delete 8f2c1d4ea77b4f039c5e6b81a0d2f7c3
```

> For offline scheduler diagnostics (status, history, missed runs) that do not need a running gateway, use [`debug cron`](#debug-cron).

---

## subagent workspace

Inspect and reclaim temporary workspace directories left by completed or interrupted sub-agent runs. The command reconciles directories under the OS temporary folder with persisted `sub_agent_sessions` records; it never deletes a workspace belonging to a running sub-agent. Persisted session records and transcripts are retained.

The top-level command also accepts the alias `subagents`, and `workspace` accepts the alias `workspaces`.

### Usage

```powershell
botnexus subagent workspace <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `list` | List sub-agent workspace directories, their persisted status, and whether each is prunable. |
| `prune` | Delete workspaces for terminal sub-agents (`completed`, `failed`, `killed`, or `timed-out`) and orphaned directories with no persisted record. Running workspaces are retained. |

### Options

| Option | Applies to | Description |
|--------|------------|-------------|
| `--dry-run` | `prune` | Show which directories would be deleted without deleting them. |
| `--target <DIR>` | all | BotNexus home directory used to locate the session store. Defaults to `~/.botnexus`. When omitted, the configured data directory (`BOTNEXUS_DATA_DIR`) is searched first, since that is where the gateway writes `sessions.sqlite`. Both `sessions.sqlite` and legacy `sessions.db` are accepted. |

### Examples

```powershell
# Inspect accumulated sub-agent workspaces
botnexus subagent workspace list

# Preview safe reclamation
botnexus subagent workspace prune --dry-run

# Delete terminal and orphaned workspaces
botnexus subagent workspace prune
```

---

## debug sessions

Directly inspect the sessions SQLite database without requiring a running gateway. Useful for offline diagnostics.

### Usage

```powershell
botnexus debug sessions <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `list` | List all sessions with summary info |
| `get <session-id>` | Show details for a specific session |
| `compaction <session-id>` | Show compaction history for a session |
| `read-payload-audit` | Measure repeated full `read` response bodies in a bounded window |
| `retention-preview` | Preview historical tool payload retention candidates |
| `stats` | Database-wide statistics |

### Options

| Option | Applies to | Default | Description |
|--------|------------|---------|-------------|
| `--target <DIR>` | all | `~/.botnexus` | BotNexus home directory |
| `--format` | all | `table` | Output format: `table` or `json` |
| `--agent <ID>` | `list` | (all) | Filter by agent ID |
| `--status <STATUS>` | `list` | (all) | Filter by `active`, `sealed`, `expired`, or `all` |
| `--limit <N>` | `list` | 20 | Maximum sessions to return |

### Examples

```powershell
# List sessions
botnexus debug sessions list

# Get session details
botnexus debug sessions get "session-abc123"

# Show compaction history
botnexus debug sessions compaction "session-abc123"

# Measure repeated full read payloads for a complete half-open window
botnexus debug sessions --format json read-payload-audit --from 2026-08-01T00:00:00Z --to 2026-09-01T00:00:00Z

# Database statistics
botnexus debug sessions stats

# JSON output for scripting
botnexus debug sessions --format json list
```

### Read payload metric

`read-payload-audit` defines the repeated-payload rate as follows:

- **Numerator:** a successful `read` tool-result whose complete response body is byte-equivalent to the immediately preceding complete body for the same normalized `(session, path, offset, limit)` slice. A result containing the persisted truncation marker is not treated as a complete body.
- **Denominator:** every successful `read` tool-result in the half-open `[--from, --to)` window.
- **Excluded from the numerator:** short unchanged markers, errors, changed-file responses, and responses for different slices. These are reported separately so a cheap marker or a legitimate paged read cannot masquerade as repeated payload delivery.
- **Threshold:** at most **5 repeated full payloads per 1,000 successful read results**. The first complete calendar-month baseline (August 2026) measured 2.88 per 1,000 (54 of 18,748), so 5 retains measured headroom without copying the legacy path-only target of 100 per 1,000 calls.

The command is read-only and emits both the repeated-response count and repeated UTF-8 bytes. JSON output is intended for storing a dated baseline alongside the exact window boundaries. The August 2026 baseline also recorded 168,765 repeated UTF-8 bytes, 106 unchanged markers, 146 changed same-slice responses, 15,970 additional distinct slices, 2 unclassifiable successful rows, and 659 excluded error results.

---

## debug logs

Directly inspect log files without requiring a running gateway. Reads the hourly Serilog structured log files.

### Usage

```powershell
botnexus debug logs <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `tail` | Show the most recent log entries |
| `errors` | Filter to ERROR and FATAL entries |
| `search` | Search log content by text |
| `session <SESSION-ID>` | Filter logs for a specific session |

### Global options

| Option | Default | Description |
|--------|---------|-------------|
| `--target <DIR>` | `~/.botnexus` | BotNexus home directory |
| `--format` | `table` | Output format: `table` or `json` |

### Per-subcommand options

`--limit` is the entry cap and its default differs per subcommand. There is no `--lines` option.

| Subcommand | Option | Default | Description |
|------------|--------|---------|-------------|
| `tail` | `--limit <N>` | `50` | Maximum lines to return |
| `tail` | `--level <LEVEL>` | _(none)_ | Filter by level: `debug`, `info`, `warn`, `error` |
| `errors` | `--limit <N>` | `20` | Maximum error lines to return |
| `search` | `--term <TEXT>` | _required_ | Keyword to search for |
| `search` | `--since <ISO>` | _(none)_ | Only search log files after this datetime |
| `search` | `--limit <N>` | `50` | Maximum matching lines to return |
| `session` | `<session-id>` | _required_ | Positional argument: the session ID to search for |
| `session` | `--limit <N>` | `100` | Maximum matching lines to return |

### Examples

```powershell
# Tail recent logs
botnexus debug logs tail

# Tail the last 200 warnings
botnexus debug logs tail --limit 200 --level warn

# Show recent errors
botnexus debug logs errors

# Search for a pattern
botnexus debug logs search --term "timeout"

# Search only recent log files
botnexus debug logs search --term "timeout" --since 2026-09-01T00:00:00

# Filter by session (positional argument, not an option)
botnexus debug logs session "session-abc123"
```

---

## debug memory

Inspect agent memory directories — daily notes, the consolidated `MEMORY.md`, and on-disk usage — without requiring a running gateway. Reads each agent's `workspace/memory/` folder and `workspace/MEMORY.md` file directly.

### Usage

```powershell
botnexus debug memory [OPTIONS]
```

### Options

| Option | Default | Description |
|--------|---------|-------------|
| `--target <DIR>` | `~/.botnexus` | BotNexus home directory |
| `--agent <ID>` | (all) | Show a detailed view for a single agent, including a per-file daily-note breakdown |
| `--format` | `table` | Output format: `table` or `json` |

The summary view lists every agent that has a memory directory or `MEMORY.md`, with the `MEMORY.md` size, daily-note count, most recent note, and total size. Passing `--agent` switches to a detailed per-agent view.

### Examples

```powershell
# Summary of memory usage across all agents
botnexus debug memory

# Detailed view for a single agent
botnexus debug memory --agent assistant

# JSON output for scripting
botnexus debug memory --format json
```

---

## debug db

Directly inspect raw SQLite databases in the BotNexus home directory. Useful for understanding schema and diagnosing storage issues.

Discovery covers **every registered platform store**. BotNexus-owned stores use the canonical `.sqlite` extension and may live in the home root, its `data/` subfolder, or an agent workspace. A lone legacy `.db` file is migrated synchronously and archived before the writer receives the canonical path; no prompt is involved. If both active names already exist for one logical store, the CLI fails closed rather than silently reading an arbitrary database. Use `debug db tables` as the first-line investigation tool instead of hand-rolled `sqlite3` scripts.

### Usage

```powershell
botnexus debug db <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `tables` | List tables in a database |
| `schema` | Show column definitions for a table |
| `size` | Show database file sizes |

### Options

| Option | Applies to | Default | Description |
|--------|------------|---------|-------------|
| `--target <DIR>` | all | `~/.botnexus` | BotNexus home directory |
| `--db <NAME>` | `tables`, `schema` | (all) | Filter to a specific database by name — `sessions`, `cron`, `webhooks`, `skill-usage` (extension optional) |
| `--include-agents` | `tables`, `schema`, `size` | off | Also include per-agent memory databases (`agents/<id>/data/memory.sqlite`) |
| `--format` | all | `table` | Output format: `table` or `json` |

> `--format` is a `debug db` group option, so it goes **before** the subcommand: `botnexus debug db --format json tables`.

### Examples

```powershell
# List all registered databases and their sizes (cron, webhooks, sessions, skill-usage)
botnexus debug db size

# List every table with row counts across all registered databases
botnexus debug db tables

# Show tables in a single database (bare name works for .db and .sqlite alike)
botnexus debug db tables --db cron

# Include per-agent memory stores in the sweep
botnexus debug db tables --include-agents

# Dump schema as JSON for scripting
botnexus debug db --format json schema --db sessions
```

---

## debug gateway

Connect to a running BotNexus gateway and query live diagnostics via its REST API.

### Usage

```powershell
botnexus debug gateway <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `status` | Show gateway health, thread-pool diagnostics, and last-activity info |
| `sessions` | Show session statistics (totals and per-agent breakdown) |
| `providers` | List registered providers and their model counts |
| `config` | Dump resolved gateway configuration (secrets redacted) |

### Options

These options apply to every `debug gateway` subcommand:

| Option | Default | Description |
|--------|---------|-------------|
| `--url <URL>` | `http://localhost:5005` | Gateway base URL |
| `--token <CREDENTIAL>` | (ambient) | Gateway API credential. Required when `--url` is not the local gateway (issue #2747). |
| `--format` | `table` | Output format: `table` or `json` |

**Per-subcommand options:**

| Subcommand | Option | Default | Description |
|------------|--------|---------|-------------|
| `sessions` | `--agent <ID>` | (all) | Filter session stats by agent ID |
| `sessions` | `--limit <N>` | `20` | Maximum sessions to return |
| `config` | `--section <NAME>` | (all) | Filter output to a single config section |

### Examples

```powershell
# Check if the gateway is reachable and healthy
botnexus debug gateway status

# Show session statistics in JSON
botnexus debug gateway sessions --format json

# Session stats for one agent
botnexus debug gateway sessions --agent assistant

# Dump only the gateway config section
botnexus debug gateway config --section gateway

# Query a remote gateway
botnexus debug gateway providers --url http://192.168.1.100:5005
```

---

## debug cron

Inspect the cron scheduler state including job status, execution history, and missed runs.

### Usage

```powershell
botnexus debug cron <COMMAND> [OPTIONS]
```

### Subcommands

| Command | Description |
|---------|-------------|
| `status` | Show scheduler state and per-job next/last run |
| `history` | Show execution history for a job |
| `missed` | List runs detected as missed on startup |

### Options

| Option | Applies to | Default | Description |
|--------|------------|---------|-------------|
| `--target <DIR>` | all | `~/.botnexus` | BotNexus home directory |
| `--job <ID>` | `history` | (all) | Filter to a specific job |
| `--limit <N>` | `history` | 20 | Maximum history entries |
| `--format` | all | `table` | Output format: `table` or `json` |

### Examples

```powershell
# Show all job status
botnexus debug cron status

# View history for a specific job (filters on cron_runs.job_id - job ID, not name)
botnexus debug cron history --job 8f2c1d4ea77b4f039c5e6b81a0d2f7c3 --limit 10

# List missed runs
botnexus debug cron missed
```

---

## Examples

### Quick Setup Flow

**1. Clone and build:**

```powershell
botnexus install --build
```

**2. Initialize home directory:**

```powershell
botnexus init
```

**3. Set up a provider:**

```powershell
botnexus provider setup
```

**4. List default agents:**

```powershell
botnexus agent list
```

**5. Validate configuration:**

```powershell
botnexus validate
```

**6. Start the gateway:**

```powershell
botnexus serve
```

### Configuration Workflow

**Change the listening port:**

```powershell
# Update config
botnexus config set gateway.listenUrl http://localhost:8080

# Validate
botnexus validate

# Restart gateway (required for port changes)
.\scripts\start-gateway.ps1 -Port 8080
```

**Manage multiple agents:**

```powershell
# List current agents
botnexus agent list

# Add a new agent
botnexus agent add researcher --provider openai --model gpt-4o

# Switch the default agent
botnexus config set gateway.defaultAgentId researcher

# Verify
botnexus agent list
botnexus validate
```

---

## Tips & Tricks

### Dotted Key Paths

Configuration keys use dotted notation: `section.subsection.key`

```powershell
# Gateway settings
botnexus config get gateway.listenUrl
botnexus config get gateway.defaultAgentId

# Agent settings
botnexus config get agents.assistant.model
botnexus config get agents.assistant.enabled
```

### Hot Reload

Most config changes are applied immediately when the Gateway is running:

- Agent properties (enabled, model, provider)
- Provider settings
- Default agent ID

⚠️ **Requires restart:**
- `gateway.listenUrl` (port binding)

### Config File Location

`config.json` lives in the BotNexus home directory, and the path is the **same on every platform**:

| Resolution step | Path |
|---|---|
| 1. Explicit `--target <PATH>` | `<PATH>/config.json` |
| 2. `BOTNEXUS_HOME` environment variable | `$env:BOTNEXUS_HOME/config.json` |
| 3. Default | `~/.botnexus/config.json` (`%USERPROFILE%\.botnexus\config.json` on Windows) |

The first match wins. There is no Windows-specific `%LOCALAPPDATA%` config location —
`%LOCALAPPDATA%\BotNexus` is where the release installer puts **binaries**, not configuration.

`config.json` is a **flat top-level document with `camelCase` keys and no `BotNexus` wrapper** — the
same shape the dotted keys above address (`gateway.listenUrl` → `{"gateway": {"listenUrl": ...}}`).
See [Canonical document shape and location](configuration.md#canonical-shape) for the binding rules.

Override with environment variable:

```powershell
$env:BOTNEXUS_HOME = "C:\custom\botnexus"
botnexus agent list
```

### Exit Codes

Most commands return:

- `0` — Success
- `1` — Error (check console output for details)

`botnexus update check` uses status-style exit codes for automation:

- `0` — Up to date
- `1` — Updates available
- `2` — Check failed (for example, git fetch error)

---

## See Also

- [Configuration Guide](configuration.md) — Complete configuration reference
- [Getting Started](getting-started.md) — Onboarding guide
- [Developer Guide](getting-started-dev.md) — Dev workflow and scripts
