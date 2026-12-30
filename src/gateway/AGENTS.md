# Gateway Projects Rules

## Dependency boundary

Projects in `src/gateway/` may depend on:
- `src/agent/` — agent core and provider abstractions
- `src/domain/` — domain primitives and models

**Prohibited dependencies:**
- `src/extensions/` — extensions depend on the gateway, not the other way around. The gateway discovers and loads extensions dynamically via the extension loader.
- `examples/` — example and proof-of-concept projects are standalone

## Project structure

| Project | Purpose | Allowed deps |
|---------|---------|-------------|
| `BotNexus.Gateway` | Core gateway runtime — agent supervision, isolation, session management, extension loading, dispatch | Agent, Domain, Gateway.Prompts |
| `BotNexus.Gateway.Api` | ASP.NET host — controllers, middleware, Program.cs | Gateway, Domain (no direct SignalR references) |
| `BotNexus.Gateway.Abstractions` | Interfaces for extensions — `IEndpointContributor`, `IApiContributor`, agent/session/channel contracts | Domain only |
| `BotNexus.Gateway.Contracts` | Lightweight shared types — session summaries, config models | Domain only |
| `BotNexus.Gateway.Channels` | Base channel adapter classes (`ChannelAdapterBase`) | Domain, Gateway.Abstractions |
| `BotNexus.Gateway.Sessions` | Session store implementations (File, SQLite, InMemory) | Domain, Gateway.Contracts |
| `BotNexus.Cron` | Cron job scheduling and tool contributions | Agent, Gateway.Contracts, Domain |
| `BotNexus.Memory` | Agent memory store and search tools | Agent, Gateway.Contracts, Domain |
| `BotNexus.Tools` | Core agent tools (workspace, sub-agent, session management) | Agent, Gateway.Contracts, Domain |
| `BotNexus.Gateway.Context` | System prompt building and context file management | Domain only |

## Tool architecture

Three independent tools provide command/process execution:

| Tool | Name | Project | Purpose |
|------|------|---------|---------|
| `ShellTool` | `bash` / `shell` | `BotNexus.Tools` (core) | Execute a shell command and return stdout/stderr. Shell selection controlled by `gateway.shellPreference` config. |
| `ExecTool` | `exec` | `BotNexus.Extensions.ExecTool` (extension) | Execute a command with advanced process control: timeouts, background mode, stdin, env vars. Returns JSON with output, exit code, and PID. |
| `ProcessTool` | `process` | `BotNexus.Extensions.ProcessTool` (extension) | General-purpose process management: list, inspect, send input, read output, or kill any process by PID. |

**These are independent tools.** ExecTool and ProcessTool are separate extensions — ProcessTool is not coupled to ExecTool. An agent can use the PID returned by ExecTool (or any other PID) with ProcessTool for lifecycle management.

**ShellTool vs ExecTool:**
- `ShellTool` wraps commands in a shell (`bash -lc` or `pwsh -Command`) — best for quick one-liners.
- `ExecTool` executes commands directly (array format, no shell interpretation) — best for precise process control, background tasks, and stdin piping.

## One configuration snapshot per operation

Platform configuration hot-reloads, so two reads of `IOptionsMonitor<PlatformConfig>.CurrentValue` in one operation can return two different configurations. Use `IPlatformConfigSnapshotSource` (`BotNexus.Gateway.Configuration`) instead of building a staleness check for each component:

- Take one `PlatformConfigSnapshot` from `Current` at the start of the operation. Pass the snapshot, or values read from it, down the call chain. Never re-read `CurrentValue` during the operation.
- Recheck currency only at a commit point, where a stale result would be kept, published or paired with another authority's answer. Call `IsCurrent(snapshot, scope)`, and scope the check to what the operation depends on, for example `PlatformConfigScope.ProviderInstance(key)`. An edit to an unrelated section then does not invalidate the operation.
- Never check currency and then act across a lock release or an `await`. Recheck after the work whose result is kept.

Resolve `IPlatformConfigSnapshotSource` from DI (`AddProviderHost` registers one singleton). Never construct a second `PlatformConfigSnapshotSource`: a snapshot is bound to the source that took it, and another instance rejects it.

`IsCurrent` is a reference and generation compare. It is monotonic: once a snapshot is stale, it stays stale, even if a later reload restores the values.

## Key architectural rules

- **Gateway.Api has zero extension knowledge.** No references to SignalR, MCP, or any extension project. Extensions are loaded dynamically from `~/.botnexus/extensions/` by the extension loader.
- **Extension routes and authentication belong to the extension.** Never add extension names, route literals, or special cases to gateway middleware. An endpoint that cannot use the gateway API key may opt in to `AllowAnonymous()` on its own route, but must authenticate the request itself before processing its body; keep the opt-in scoped to the intended HTTP method. Gateway authentication reads metadata from the selected endpoint after routing. Test the real routing and unauthorized paths, and keep `GatewayExtensionRouteFenceArchitectureTests` and `ChannelKnowledgeFenceArchitectureTests` green.
- **Gateway.Abstractions is the extension contract surface.** Extensions reference Abstractions for interfaces like `IChannelAdapter`, `IEndpointContributor`, `IAgentTool`.
- **Gateway.Contracts is for lightweight shared types.** Types here can be referenced by both gateway internals and extensions without pulling in the full gateway.
