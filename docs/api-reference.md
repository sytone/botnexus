# BotNexus API Reference

Reference for BotNexus REST API endpoints, including agents, sessions, providers,
skills, and system status. This page is not an exhaustive route inventory; see the
[REST API index](./api/README.md) for the owning per-area references and their scope.

## Table of Contents

1. [Overview](#overview)
2. [Sparse Fieldsets](#sparse-fieldsets-fields)
3. [Authentication](#authentication)
4. [Agent Management](#agent-management)
5. [Model Discovery](#model-discovery)
6. [Skills Management](#skills-management)
7. [Channels Management](#channels-management)
8. [Extensions Management](#extensions-management)
9. [Plugins Management](#plugins-management)
10. [Telemetry Metrics](#telemetry-metrics)
11. [Chat](#chat)
12. [Commands](#commands)
13. [Session Management](#session-management)
14. [System & Status](#system--status)
15. [Error Handling](#error-handling)
16. [Secrets](#secrets)
17. [Webhooks](#webhooks)
18. [Real-Time Streaming (SignalR Hub)](#real-time-streaming-signalr-hub)

---

## Overview

**Base URL:** `http://localhost:5005/api`

All endpoints follow REST conventions and return JSON responses. The default port is **5005** (configurable via `config.json`).

**Authentication:** Requests handled by `GatewayAuthMiddleware` require a gateway API key when keys are configured, except for the explicit middleware bypasses listed in [Authentication](#authentication). Bypassing this middleware does not bypass an endpoint's own authentication. When the API-key handler has no configured identities, it uses development-mode admin access, subject to the optional browser-Origin guard described below.

---

## Sparse Fieldsets (`?fields=`)

Supported MVC controller `GET` responses accept an optional `?fields=` query parameter that
projects returned JSON objects down to the requested **top-level** fields. The gateway registers
`SparseFieldsetResultFilter` through `AddControllers`; it is not middleware or a filter for minimal
API endpoints. Projection requires a non-null `ObjectResult` with a successful status (2xx, or no
explicit status), a non-`ProblemDetails` value, and at least one usable requested field name.

**Default is everything.** When `?fields=` is omitted (or empty/whitespace), the response is the
full object, byte-for-byte identical to the behaviour before this feature existed. Sparse fieldsets
are strictly additive and never change the default response shape.

### Rules

For responses that enter the MVC result filter:

- **Comma-separated:** `?fields=agentId,displayName`.
- **Case-insensitive:** field names are matched case-insensitively against the JSON property names
  (`?fields=agentid,DISPLAYNAME` works).
- **Lenient / unknown fields ignored:** unknown field names are silently dropped and never produce a
  `400`. If none of the requested names match, each projected JSON object becomes `{}`.
- **Empty parameter = full object:** `?fields=` or `?fields=%20%20` returns the full object.
- **Objects and arrays:** single JSON objects and object elements of JSON arrays are projected.
  Non-object array elements remain unchanged; nested objects inside a selected property are not filtered.
- **Other results pass through:** null values, other MVC result kinds, scalar JSON payloads, and
  values whose serialization raises `NotSupportedException` are left unchanged.
- **Top-level only:** nested field selection (e.g. `?fields=metadata.builtin`) is **not** supported
  in v1. Only top-level properties are projected.
- **Errors pass through:** non-2xx responses and `ProblemDetails` error bodies are never projected.

### Examples

```http
GET /api/agents?fields=agentId,displayName
X-Api-Key: your-api-key
```

```json
[
  { "agentId": "farnsworth", "displayName": "Farnsworth" },
  { "agentId": "nibbler", "displayName": "Nibbler" }
]
```

```http
GET /api/agents/farnsworth?fields=agentId,displayName
X-Api-Key: your-api-key
```

```json
{ "agentId": "farnsworth", "displayName": "Farnsworth" }
```

The same parameter works on the MVC `GET /api/conversations` and `GET /api/conversations/{id}`
responses. It does not follow that every `GET` endpoint supports projection: `/api/version`,
`/api/uptime`, and `/api/world` are mapped separately as minimal `Results.Ok` handlers and do not
enter this MVC filter. See the [filter implementation](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Api/Filters/SparseFieldsetResultFilter.cs)
and [endpoint registration](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Api/Program.cs).

---

## Authentication

### X-Api-Key Header

Include your API key in the `X-Api-Key` request header:

```http
GET /api/agents
X-Api-Key: your-api-key-here
```

Alternatively, send the same gateway API key as a Bearer credential:

```http
GET /api/agents
Authorization: Bearer your-api-key-here
```

The built-in `ApiKeyGatewayAuthHandler` reads headers only; an `apiKey` query parameter is not supported. A nonblank `X-Api-Key` header takes precedence over `Authorization: Bearer` if both are present.

### Gateway API-key middleware bypasses

`GatewayAuthMiddleware.ShouldSkipAuth` bypasses this middleware for the following requests. These are not a blanket declaration that the endpoints are unsecured: endpoint-specific authentication and other middleware still apply.

| Request | Scope of the bypass |
|---|---|
| Exact `/health` path | Bypasses the gateway API-key middleware. |
| `/swagger` path prefix | Bypasses the gateway API-key middleware. |
| `/api/federation/cross-world` path prefix | Uses federation authentication at the endpoint; the relay checks `X-Cross-World-Key` against the source world and target agent. |
| `POST` under `/api/webhooks`, except the `/api/webhooks/registrations` and `/api/webhooks/runs` prefixes | Inbound delivery uses its registered webhook secret and HMAC signature verification. Registration/run management is not covered by this bypass. |
| `GET` or `HEAD` for an existing non-directory file in the web root, outside `/api` | The static-file check is independent of development mode. It does not exempt arbitrary WebUI paths, missing files, directories, or API routes. |

Prefixes above use path-segment matching, not arbitrary string-prefix matching. A bypass does not create an endpoint or imply that every HTTP method is supported there.

### No-key development mode

When the handler's configured API-key identity map is empty, it normally grants the `gateway-dev` admin identity. If the optional `GatewayDevOriginEnforcement` feature flag is enabled, a nonblank browser `Origin` must match `gateway.cors.allowedOrigins`; a rejected Origin produces an authentication failure (`401` from this middleware), not an admin identity. Missing or blank Origin headers are allowed by this guard. With no usable configured origins, the allow-list falls back to `http://localhost:5005`.

The Origin guard is off by default. This no-key behavior applies to requests that reach the API-key handler; endpoints bypassing it retain their own authentication requirements. Do not treat no-key development mode as a production authentication policy.

### Request & Response Headers

#### Correlation ID (`X-Correlation-Id`)

Every request/response carries a correlation identifier for end-to-end tracing:

- **Request:** Optionally include `X-Correlation-Id` to propagate your own trace ID.
- **Response:** The header is always returned. If not provided on the request, the server generates a new UUID.

```http
GET /api/agents
X-Api-Key: your-api-key
X-Correlation-Id: my-trace-id-123
```

Use this header to correlate client requests with server-side logs.

#### Rate Limiting

HTTP REST requests are rate-limited per client (authenticated caller ID or IP address). Default: **60 requests per 60-second window** (configurable via `gateway.rateLimit` in `config.json`).

When the limit is exceeded, the server returns:

| Status | Header | Description |
|--------|--------|-------------|
| `429 Too Many Requests` | `Retry-After` | Seconds until the current window resets |

The `/health` endpoint is exempt from rate limiting.

**Configuration:**
```json
{
  "gateway": {
    "rateLimit": {
      "requestsPerMinute": 300,
      "windowSeconds": 60
    }
  }
}
```

### CORS

Cross-Origin Resource Sharing is environment-aware:

| Environment | Behavior |
|---|---|
| **Development** | All origins, methods, and headers allowed (`AllowAny*`) |
| **Production** | Origins restricted to `gateway.cors.allowedOrigins` config (defaults to `http://localhost:5005`); methods restricted to `GET`, `POST`, `PUT`, `DELETE`, `OPTIONS` |

Configure production origins in `config.json`:
```json
{
  "gateway": {
    "cors": {
      "allowedOrigins": ["https://your-domain.com"]
    }
  }
}
```

---

## Agent Management

### List All Agents

**Endpoint:** `GET /api/agents`

**Description:** Retrieve a list of registered agents. By default only first-class,
user-facing agents are returned. Runtime-spawned sub-agents and built-in platform
archetype agents (researcher, coder, planner, reviewer, writer, analyst) are excluded
so the portal agent picker is not cluttered with infrastructure descriptors.

**Query parameters:**
- `includeSubAgents` (bool, optional, default `false`) — include runtime-spawned
  sub-agent descriptors (e.g. `"Farnsworth (coder)"`). Useful for diagnostics.
- `includeBuiltin` (bool, optional, default `false`) — include built-in platform
  archetype agents that serve as `spawn_subagent` / `agent_converse` targets.

**Request:**
```http
GET /api/agents
X-Api-Key: your-api-key
```

To include everything (parity with the previous unfiltered behaviour):
```http
GET /api/agents?includeSubAgents=true&includeBuiltin=true
```

**Response:** 200 OK

A **lean list projection** (`AgentListItem`), not the full `AgentDescriptor` (#2755). Fields
such as `systemContext`, `fileAccess`, `toolPolicy`, and `extensionConfig` are deliberately **not**
returned here - this call is unauthenticated by default and the portal reads at most seven
fields. Use `GET /api/agents/{agentId}` for the full descriptor.

```json
[
  {
    "agentId": "assistant",
    "displayName": "Assistant",
    "emoji": "🤖",
    "description": "General purpose assistant",
    "isBuiltIn": false,
    "apiProvider": "copilot",
    "modelId": "gpt-4.1"
  },
  {
    "agentId": "analyzer",
    "displayName": "Analyzer",
    "emoji": null,
    "description": null,
    "isBuiltIn": false,
    "apiProvider": "anthropic",
    "modelId": "claude-sonnet-4-5"
  }
]
```

---

### Get Agent Details

**Endpoint:** `GET /api/agents/{agentId}`

**Description:** Retrieve a specific agent by ID.

**Parameters:**
- `agentId` (string, path) — Agent ID

**Request:**
```http
GET /api/agents/my-agent
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "agentId": "my-agent",
  "displayName": "My Agent",
  "modelId": "gpt-4.1",
  "apiProvider": "copilot",
  "systemContext": "You are helpful",
  "isolationStrategy": "in-process",
  "toolIds": [],
  "subAgentIds": [],
  "maxConcurrentSessions": 0
}
```

**Error Responses:**
- `404 Not Found` — Agent does not exist

---

### Create Agent

**Endpoint:** `POST /api/agents`

**Description:** Create a new agent with the specified configuration.

**Request Body:**
```json
{
  "agentId": "my-agent",
  "displayName": "My Agent",
  "modelId": "gpt-4.1",
  "apiProvider": "copilot",
  "systemContext": "You are a helpful assistant",
  "isolationStrategy": "in-process"
}
```

**Field Descriptions:**
- `agentId` (string, required) — Unique agent identifier
- `displayName` (string, required) — Human-readable display name
- `modelId` (string, required) — Model identifier (e.g., "gpt-4.1", "claude-sonnet-4-5")
- `apiProvider` (string, required) — Provider name (e.g., "copilot", "openai", "anthropic")
- `systemContext` (string, optional) — System instruction for the agent
- `isolationStrategy` (string, optional) — Execution strategy (default: "in-process")
- `toolIds` (array of strings, optional) — Tool identifiers the agent can access
- `subAgentIds` (array of strings, optional) — Agent IDs this agent can call as sub-agents
- `maxConcurrentSessions` (integer, optional) — Max concurrent sessions (0 = unlimited)

**Request:**
```http
POST /api/agents
X-Api-Key: your-api-key
Content-Type: application/json

{
  "agentId": "analyzer",
  "displayName": "Analyzer",
  "modelId": "gpt-4.1",
  "apiProvider": "copilot",
  "systemContext": "Analyze data professionally",
  "isolationStrategy": "in-process"
}
```

**Response:** 201 Created
```json
{
  "agentId": "analyzer",
  "displayName": "Analyzer",
  "modelId": "gpt-4.1",
  "apiProvider": "copilot",
  "systemContext": "Analyze data professionally",
  "isolationStrategy": "in-process",
  "toolIds": [],
  "subAgentIds": [],
  "maxConcurrentSessions": 0
}
```

**Side Effects:**
- Config is backed up to `config.json.bak`
- Agent workspace is bootstrapped with template files (SOUL.md, IDENTITY.md, etc.)
- Agent name is normalized to lowercase with dashes (e.g., "My Agent" → my-agent")

**Error Responses:**
- `400 Bad Request` — Invalid configuration or duplicate agent name
- `500 Internal Server Error` — Workspace creation failed

---

### Update Agent

**Endpoint:** `PUT /api/agents/{agentId}`

**Description:** Update an existing agent descriptor in-place. If the request body omits `agentId`, the route value is used. If both are provided, they must match — a mismatch returns 400 Bad Request.

**Parameters:**
- `agentId` (string, path) — The registered agent ID to update

**Request Body:** Same schema as [Create Agent](#create-agent).

**Request:**
```http
PUT /api/agents/my-agent
X-Api-Key: your-api-key
Content-Type: application/json

{
  "agentId": "my-agent",
  "displayName": "My Updated Agent",
  "modelId": "claude-sonnet-4-5",
  "apiProvider": "anthropic",
  "systemContext": "You are a refined assistant"
}
```

**Response:** 200 OK
```json
{
  "agentId": "my-agent",
  "displayName": "My Updated Agent",
  "modelId": "claude-sonnet-4-5",
  "apiProvider": "anthropic",
  "systemContext": "You are a refined assistant",
  "isolationStrategy": "in-process",
  "toolIds": [],
  "subAgentIds": [],
  "maxConcurrentSessions": 0
}
```

**Error Responses:**
- `400 Bad Request` — Body `agentId` does not match the route `agentId`
- `404 Not Found` — Agent with the given ID is not registered

---

### Edit authored agent configuration

**Endpoints:** `GET /api/agents/{agentId}/configuration` and
`PATCH /api/agents/{agentId}/configuration`

Use this operator-edit contract instead of round-tripping the runtime descriptor.
GET reads the canonical configuration writer and returns only supported editor
fields. It excludes opaque metadata, extension settings, and unknown nested keys;
those values remain stored and are not replaced by an edit. `enabled` accepts an
explicit boolean: false blocks new work without cancelling existing work; true
restores admission, with provider authentication checked when work starts. Omission
preserves the authored state; removing `enabled` restores the enabled code default.
Explicit null is invalid for this non-nullable state.

PATCH accepts a typed batch of changed fields. For example:

```json
{
  "toolTimeoutSeconds": 120,
  "sessionAccess": { "level": "allowlist", "allowedAgents": ["peer"] },
  "conversationAccess": { "level": "own" },
  "toolPolicy": { "alwaysApprove": ["read"], "neverApprove": [], "denied": ["shell"] }
}
```

| Input | Stored result |
| --- | --- |
| Omitted field | Existing value and presence are unchanged. |
| Empty list | Explicit empty list; clears that list only. |
| Explicit `null` | Retains an explicit-null key. Effective behavior uses the current runtime fallback. |
| `{"inherit":["toolPolicy.denied"]}` | Removes the named supported key. This does not enable merging `agents.defaults`; that runtime merge remains retired. |

Access levels are `own`, `allowlist`, and `all`. Timeout must be positive or null.
Nested edits preserve unedited sibling keys. A path cannot be both edited and
removed in one batch. Unknown request fields, invalid values, and invalid candidate
model capabilities return HTTP 400 without persisting the batch. Missing agents
and the reserved `defaults` entry return HTTP 404. Successful persistence returns
`{"saved":true}`; this is not a provider-authentication or in-flight-work receipt.
The full editor submits one changed-field batch and leaves failed edits dirty.

### Delete Agent

**Endpoint:** `DELETE /api/agents/{agentId}`

**Description:** Unregister an agent.

**Parameters:**
- `agentId` (string, path) — Agent ID

**Request:**
```http
DELETE /api/agents/my-agent
X-Api-Key: your-api-key
```

**Response:** 204 No Content

**Note:** This operation is idempotent — no error is returned if the agent does not exist.

---

### List Active Instances

**Endpoint:** `GET /api/agents/instances`

**Description:** List all active agent instances (running agents with live sessions).

**Request:**
```http
GET /api/agents/instances
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "agentId": "assistant",
    "sessionId": "abc123",
    "status": "running",
    "startedAt": "2026-01-15T10:30:00Z"
  }
]
```

---

### Get Instance Status

**Endpoint:** `GET /api/agents/{agentId}/sessions/{sessionId}/status`

**Description:** Check the status of a specific running agent instance.

**Parameters:**
- `agentId` (string, path) — Agent ID
- `sessionId` (string, path) — Session ID

**Request:**
```http
GET /api/agents/assistant/sessions/abc123/status
X-Api-Key: your-api-key
```

**Response:** 200 OK — Returns the agent instance details.

**Error Responses:**
- `404 Not Found` — No active instance for the given agent/session

---

### Stop Instance

**Endpoint:** `POST /api/agents/{agentId}/sessions/{sessionId}/stop`

**Description:** Stop a running agent instance.

**Parameters:**
- `agentId` (string, path) — Agent ID
- `sessionId` (string, path) — Session ID

**Request:**
```http
POST /api/agents/assistant/sessions/abc123/stop
X-Api-Key: your-api-key
```

**Response:** 204 No Content

**Error Responses:**
- `404 Not Found` — No active instance for the given agent/session

---

## Model Discovery

Model discovery is served by `ModelsController`. Both endpoints are **read-only** and return the
same `ModelInfo` projection, ordered by display name (case-insensitive). They report what the
model registry knows — they do not verify that the provider is reachable or that a credential is
present.

### List Models

**Endpoint:** `GET /api/models`

**Description:** List available models across every registered provider.

**Query parameters:**
- `provider` (string, optional) — Restrict the result to a single provider (e.g. `anthropic`). When omitted, every registered provider is included.
- `agentId` (string, optional) — Apply an agent's allow-list. When supplied, the result is filtered to that agent's permitted model IDs and defaults to that agent's own provider unless `provider` is also given.

**Request:**
```http
GET /api/models?provider=anthropic
X-Api-Key: your-api-key
```

**Response:** `200 OK`
```json
[
  {
    "name": "Claude Sonnet 4.5",
    "modelId": "claude-sonnet-4-5",
    "id": "claude-sonnet-4-5",
    "provider": "anthropic",
    "supportedThinkingLevels": ["low", "medium", "high"],
    "supportedContextSizes": [200000]
  }
]
```

**Response fields:**

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | Display name of the model. |
| `modelId` | string | Model identifier. |
| `id` | string | Alias for `modelId` — the same value, kept for client compatibility. |
| `provider` | string | Provider the model is registered under (e.g. `github-copilot`, `anthropic`, `openai`). |
| `supportedThinkingLevels` | string[] | Wire-form thinking levels the model supports. Empty when the model supports none. |
| `supportedContextSizes` | int[] | Context-window sizes, in tokens, the model supports. Empty when the model exposes no selectable sizes. |

**Error Responses:**
- `404 Not Found` — `agentId` was supplied but no such agent is registered.

### List Models for an Agent

**Endpoint:** `GET /api/agents/{agentId}/models`

**Description:** Path-form equivalent of `GET /api/models?agentId={agentId}` — returns the models
that agent is allowed to use. Prefer this route when the agent is the subject of the request; the
query-parameter form exists for clients that page over the whole catalogue.

**Parameters:**
- `agentId` (string, path) — Agent ID
- `provider` (string, query, optional) — Restrict to one provider instead of the agent's own provider.

**Request:**
```http
GET /api/agents/assistant/models
X-Api-Key: your-api-key
```

**Response:** `200 OK` — same `ModelInfo` array shape as [List Models](#list-models).

**Error Responses:**
- `404 Not Found` — Agent not found.

---

## Skills Management

Skills are modular knowledge packages that enhance agent reasoning. Learn more in the [Skills Guide](./skills.md).

The `/api/skills` routes are registered by `SkillsEndpointContributor` through the
`IEndpointContributor` seam rather than as a gateway controller, because a gateway project may not
reference an extension project. They are ordinary authenticated `/api/*` routes and obey the same
API-key rules as every controller route.

This surface is a **file browser over the skills directory**, not a skill-metadata catalogue: it
returns directory trees and file contents rooted at `~/.botnexus/skills/`, so the shape is the same
whether a path names a skill's `SKILL.md`, a `references/` document, or an ordinary folder.

Every path is resolved against the skills root and then containment-checked. A path that escapes the
root, is absolute, or fails skill-path validation returns `403 Forbidden` rather than `404` - a `404`
would confirm whether the out-of-root target exists, which is exactly what a traversal attempt is
probing for.

### Browse the Skills Root

**Endpoint:** `GET /api/skills`

**Description:** Return the skills directory tree from the root.

**Query parameters:**

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `depth` | int | `2` | Traversal depth. Must be between `0` and `5`; anything outside that range is a `400`. |

**Request:**
```http
GET /api/skills?depth=2
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "type": "directory",
  "path": "",
  "depthLimit": 2,
  "entries": [
    {
      "name": "git-workflow",
      "path": "git-workflow",
      "type": "directory",
      "children": [
        { "name": "SKILL.md", "path": "git-workflow/SKILL.md", "type": "file", "size": 4213 }
      ]
    }
  ]
}
```

Directories are ordered before files, then by name case-insensitively, so the rendered tree order is
stable across reloads. `size` and `children` are omitted rather than sent as `null`.

**Response:** 400 Bad Request - `depth` is outside `0..5`.

A missing skills directory is **not** an error: the endpoint returns `200` with an empty `entries`
array, so a first-run install renders the browser instead of an error state.

### Read a Skills Path

**Endpoint:** `GET /api/skills/{**path}`

**Description:** Return one entry by skills-relative path. A directory yields a single-level listing
(`depthLimit` `0`); a file yields its content.

**Request:**
```http
GET /api/skills/git-workflow/SKILL.md
X-Api-Key: your-api-key
```

**Response:** 200 OK - text file
```json
{
  "path": "git-workflow/SKILL.md",
  "type": "text",
  "size": 4213,
  "encoding": "utf-8",
  "content": "# Git Workflow\n...",
  "isTruncated": false
}
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `path` | string | Skills-relative path, always with `/` separators |
| `type` | string | `text`, `binary`, or `directory` |
| `size` | int | Full file size in bytes - the size **on disk**, not the number of bytes returned |
| `encoding` | string \| null | `utf-8` for text; omitted for binary |
| `content` | string \| null | Decoded text; omitted for binary |
| `isTruncated` | boolean | Whether the content was cut at the read cap |

**Binary content is described, never returned.** A file detected as binary comes back with `type`
`binary` and no `content`, so a browser client cannot accidentally render bytes as text.

**Reads are capped at 512 KB.** A larger file returns the first 512 KB with `isTruncated` `true`
while `size` still reports the true length - so a client can tell a truncated read from a complete
one, which comparing the returned length against a cap could not.

| Status | Condition |
|--------|-----------|
| `400 Bad Request` | The path is empty, absolute, or contains invalid characters |
| `403 Forbidden` | The path escapes the skills root or fails skill-path validation |
| `404 Not Found` | No file or directory exists at that path |

### Write a Skills File

**Endpoint:** `PUT /api/skills/{**path}`

**Description:** Write UTF-8 text content to a file under the skills root.

**Request:**
```http
PUT /api/skills/git-workflow/SKILL.md
X-Api-Key: your-api-key
Content-Type: application/json

{
  "content": "# Git Workflow\n..."
}
```

**Response:** 204 No Content

| Status | Condition |
|--------|-----------|
| `400 Bad Request` | Empty/absolute/invalid path, a missing body, the path names a **directory**, or the **parent directory does not exist** |
| `403 Forbidden` | The path escapes the skills root or fails skill-path validation |

**The write never creates intermediate directories.** A path whose parent is absent is a `400`
rather than a silent `mkdir -p`, because a typo in a path segment would otherwise materialise a new
skill folder that nothing knows about.

### Delete a Skills Path

**Endpoint:** `DELETE /api/skills/{**path}`

**Description:** Delete a file, or a directory under the skills root.

**Query parameters:**

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `force` | boolean | `false` | Permit recursive deletion of a non-empty directory. |

**Response:** 204 No Content

| Status | Condition |
|--------|-----------|
| `400 Bad Request` | The path is empty, absolute, or contains invalid characters |
| `403 Forbidden` | The path escapes the skills root or fails skill-path validation |
| `404 Not Found` | No file or directory exists at that path |
| `409 Conflict` | The path names a **non-empty directory** and `force` was not set |

**A non-empty directory is a `409`, not a silent recursive delete.** Deleting a skill folder removes
every reference and script inside it, so the conflict makes the caller state that intent explicitly
via `force=true`; an empty directory needs no such confirmation because there is nothing to lose.

### Skill Usage Telemetry

`GET /api/skills/telemetry` and `GET /api/skills/telemetry/{skillName}` return recorded skill usage.
Both are registered **before** the `{**path}` catch-all so `telemetry` binds as a literal segment
rather than as a skills-relative file path - which also means a real directory named `telemetry`
under the skills root is unreachable through this API. See
[Skills: Usage Telemetry](extensions/skills.md) for the record shape.

---

### List Agent Skills

> **Removed.** There is no per-agent skills endpoint. `AgentsController` declares no `skills`
> action, and the skills surface is registered as a single extension route group
> (`SkillsEndpointContributor`) with no per-agent variant. Use
> [`GET /api/skills`](#list-global-skills), which returns every discovered skill; per-agent
> resolution and `DisabledSkills` filtering happen inside the agent loop, not at the API.

**Skill Resolution Order** (applied by the agent loop, not by an endpoint):
1. Global skills from `~/.botnexus/skills/`
2. Per-agent skills from `~/.botnexus/agents/{name}/skills/` (override global if same name)
3. Filtered by agent's `DisabledSkills` configuration
4. Sorted alphabetically by name

**Notes:**
- Agent skills override global skills with the same name
- Use `DisabledSkills` in agent config to exclude specific skills or patterns
- See [Skills Guide: Disabling Skills](./skills.md#disabling-skills) for pattern syntax

---

## Channels Management

> **Added in Wave 1.** Channels are adapter plugins that connect BotNexus to external surfaces (SignalR, Telegram, TUI, etc.).

### List Channel Adapters

**Endpoint:** `GET /api/channels`

**Description:** List all registered channel adapters and their runtime capabilities.

**Request:**
```http
GET /api/channels
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "name": "signalr",
    "displayName": "SignalR",
    "isRunning": true,
    "supportsStreaming": true,
    "supportsSteering": true,
    "supportsFollowUp": true,
    "supportsThinking": true,
    "supportsToolDisplay": true
  },
  {
    "name": "telegram",
    "displayName": "Telegram",
    "isRunning": false,
    "supportsStreaming": false,
    "supportsSteering": false,
    "supportsFollowUp": false,
    "supportsThinking": false,
    "supportsToolDisplay": false
  }
]
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | Channel type identifier (e.g., `"signalr"`, `"telegram"`, `"tui"`) |
| `displayName` | string | Human-readable channel name |
| `isRunning` | boolean | Whether the adapter is currently active |
| `supportsStreaming` | boolean | Whether the adapter supports streamed content deltas |
| `supportsSteering` | boolean | Whether the adapter supports real-time steering messages |
| `supportsFollowUp` | boolean | Whether the adapter supports follow-up message queuing |
| `supportsThinking` | boolean | Whether the adapter renders thinking/progress output |
| `supportsToolDisplay` | boolean | Whether the adapter renders tool call activity |

### Channel Startup Health

**Endpoint:** `GET /api/channels/health`

**Description:** Reports how many *configured* channel adapters actually reached the *started*
state, naming any that did not. Adapter startup is retried with bounded backoff for transient
failures (5xx, timeout, socket) and abandoned immediately for terminal ones (invalid token,
malformed config). Previously the gateway logged `Gateway started with N channel adapter(s)`
using the configured count even after a failure, so a permanently dead channel was invisible to
operators - the only symptom was silence on that channel. See issue #2447.

**Request:**
```http
GET /api/channels/health
X-Api-Key: your-api-key
```

**Response:** 200 OK when every configured adapter started
```json
{
  "status": "ok",
  "configured": 5,
  "started": 5,
  "failed": []
}
```

**Response:** 503 Service Unavailable when any configured adapter did not start
```json
{
  "status": "degraded",
  "configured": 5,
  "started": 4,
  "failed": [
    {
      "channelType": "telegram",
      "failureKind": "Transient",
      "error": "Telegram API call 'deleteWebhook' failed (502)",
      "attempts": 4
    }
  ]
}
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `status` | string | `"ok"` when every configured adapter started, otherwise `"degraded"` |
| `configured` | integer | Number of channel adapters configured on this gateway |
| `started` | integer | Number of those adapters that actually reached the started state |
| `failed` | array | One entry per configured adapter that did not start |
| `failed[].channelType` | string | The channel type identifier that failed |
| `failed[].failureKind` | string | `Transient`, `Terminal`, or `NotAttempted` (startup pass incomplete) |
| `failed[].error` | string | The final error message from the failed start |
| `failed[].attempts` | integer | How many start attempts were made before giving up |

---

## Extensions Management

> **Added in Wave 1.** Extensions are assembly-based plugins loaded at runtime from `~/.botnexus/extensions/`.

### List Loaded Extensions

**Endpoint:** `GET /api/extensions`

**Description:** List all loaded runtime extensions and their declared types.

**Request:**
```http
GET /api/extensions
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "name": "GitHub Tools",
    "version": "1.0.0",
    "type": "tool",
    "assemblyPath": "BotNexus.Extensions.GitHub.dll"
  },
  {
    "name": "Custom Provider",
    "version": "0.5.0",
    "type": "provider",
    "assemblyPath": "MyCustomProvider.dll"
  }
]
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | Extension display name from the manifest |
| `version` | string | Extension version from the manifest |
| `type` | string | Extension type (e.g., `"tool"`, `"provider"`, `"channel"`, `"unknown"`) |
| `assemblyPath` | string | Entry assembly filename (not full path) |

**Notes:**
- An extension that declares multiple types appears once per type in the response.
- Extensions with no declared types use `"unknown"` as the type.

### Extension Details

**Endpoint:** `GET /api/extensions/details`

**Description:** List loaded extensions with their full manifest details, including the configuration field schema each extension declares in its `botnexus-extension.json`. Unlike the flat `GET /api/extensions` listing, each extension appears exactly once regardless of how many types it declares.

**Request:**
```http
GET /api/extensions/details
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "id": "botnexus-qmd",
    "name": "QMD",
    "version": "1.0.0",
    "enabled": true,
    "extensionTypes": ["tool"],
    "registeredServices": ["IQmdSearchService"],
    "configSchema": [
      { "id": "enabled", "type": "bool", "default": "false", "required": false }
    ],
    "assemblyFileName": "BotNexus.Extensions.Qmd.dll"
  }
]
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `id` | string | Extension ID from the manifest |
| `name` | string | Extension display name |
| `version` | string | Extension version |
| `enabled` | boolean | Whether the extension is enabled; a disabled extension is discovered but not loaded |
| `extensionTypes` | string[] | Extension type identifiers declared in the manifest |
| `registeredServices` | string[] | Service contract names registered by this extension |
| `configSchema` | object[] | Configuration field schema declared by this extension (`id`, `type`, `default`, `required`, ...), used to validate operator config and apply defaults at startup |
| `assemblyFileName` | string | Entry assembly filename (not full path) |

### Extension Load Health

**Endpoint:** `GET /api/extensions/health`

**Description:** Report the outcome of the startup extension-load pass. This is the boot smoke gate's assertion surface: it turns a silent extension-assembly-load regression - which previously left `/health` green and surfaced only as a generic timeout - into an explicit, named failure.

**Request:**
```http
GET /api/extensions/health
X-Api-Key: your-api-key
```

**Response:** 200 OK - every attempted extension loaded
```json
{
  "status": "ok",
  "loadedCount": 7,
  "failedCount": 0,
  "failed": []
}
```

**Response:** 503 Service Unavailable - at least one extension failed to load
```json
{
  "status": "failed",
  "loadedCount": 6,
  "failedCount": 1,
  "failed": [
    {
      "id": "botnexus-qmd",
      "error": "Could not load file or assembly 'BotNexus.Extensions.Qmd'"
    }
  ]
}
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `status` | string | `"ok"` when every attempted extension loaded; otherwise `"failed"` |
| `loadedCount` | int | Number of extensions that loaded successfully at boot |
| `failedCount` | int | Number of extensions that failed to load at boot |
| `failed` | object[] | Per-extension load failures; each entry carries the `id` that failed and the actual `error` (typically naming the missing or diverged assembly/type) |

**Notes:**
- The report reflects the **startup** load pass, so it is stable for the lifetime of the process.
- The non-200 status code makes this endpoint usable directly as a container or deployment readiness probe.

---

## Plugins Management

The `/api/plugins` routes are registered by `PluginsEndpointContributor` through the
`IEndpointContributor` seam rather than as a gateway controller, because a gateway project may not
reference an extension project. They are ordinary authenticated `/api/*` routes and obey the same
API-key rules as every controller route.

This surface is **read plus preference toggle only**. Installing, updating and removing a plugin
remain CLI operations, so there is deliberately no `POST /api/plugins` and no `DELETE`.

### List Plugins

**Endpoint:** `GET /api/plugins`

**Description:** List every installed plugin, ordered by name so the rendered row order is stable across reloads rather than following the state file's write order.

**Request:**
```http
GET /api/plugins
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "name": "botnexus-qmd",
    "source": "https://github.com/example/botnexus-qmd.git",
    "reference": "main",
    "resolvedVersion": "9f1c0a4e0c6b6f1a7f6d2b3c4e5f60718293a4b5",
    "manifestVersion": "1.2.0",
    "updatesEnabled": true,
    "installedAtUtc": "2026-08-14T09:12:44.113Z",
    "fileCount": 18,
    "trustState": "Unverified",
    "trustDetail": "All recorded files are present. Content hashes are not yet catalogued.",
    "updateState": "Unknown",
    "availableVersion": null,
    "updateProbeError": null
  }
]
```

### Get Plugin

**Endpoint:** `GET /api/plugins/{name}`

**Description:** Return one installed plugin by name.

**Request:**
```http
GET /api/plugins/botnexus-qmd
X-Api-Key: your-api-key
```

**Response:** 200 OK - a single `PluginPortalRow` object with the fields listed below.

**Response:** 400 Bad Request - the name segment is empty or whitespace
```json
{ "error": "A plugin name is required." }
```

**Response:** 404 Not Found - no plugin is installed under that name
```json
{ "error": "Plugin 'botnexus-qmd' is not installed." }
```

An unknown name is a `404` rather than an empty `200`: the portal distinguishes "not installed" from
"installed with nothing to show", and collapsing the two would make a typo indistinguishable from an
empty plugin.

### Set Update Preference

**Endpoint:** `PUT /api/plugins/{name}/update-preference`

**Description:** Set whether scheduled updates may replace this plugin's content. The change is written back to the installed record, not held in memory, so it survives a gateway restart.

**Request:**
```http
PUT /api/plugins/botnexus-qmd/update-preference
X-Api-Key: your-api-key
Content-Type: application/json

{
  "updatesEnabled": false
}
```

| Field | Type | Required | Description |
|-------|------|----------|-------------|
| `updatesEnabled` | boolean | Yes | Whether scheduled updates may replace this plugin's content |

**Response:** 200 OK - the updated `PluginPortalRow`. Note that setting `updatesEnabled` to `false` moves `updateState` to `"Pinned"`.

**Response:** 400 Bad Request - the name segment is empty, or the request body is missing.

**Response:** 404 Not Found - no plugin is installed under that name.

The write preserves every other field of the installed record, including the recorded file set. That
file list is the only description of what the plugin owns, so a preference write that dropped it
would orphan every file the install wrote.

### PluginPortalRow Response Fields

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | Plugin identifier, and the route parameter that addresses it |
| `source` | string | Marketplace source the content was fetched from |
| `reference` | string \| null | Branch or tag requested at install time; `null` for the source's default branch |
| `resolvedVersion` | string | Exact revision currently on disk - a commit SHA for a git source |
| `manifestVersion` | string \| null | Version the plugin's own manifest advertises; `null` when unversioned |
| `updatesEnabled` | boolean | Whether a scheduled update may replace this plugin's content |
| `installedAtUtc` | string (ISO 8601) | When the content currently on disk was materialised |
| `fileCount` | int | Number of files the install recorded, so a modified count is interpretable |
| `trustState` | string | Integrity state of the content on disk - see below |
| `trustDetail` | string \| null | Why the trust state is what it is, in operator-readable terms; `null` when there is nothing to explain |
| `updateState` | string | Update availability at the plugin's source - see below |
| `availableVersion` | string \| null | Revision the source currently resolves to, when it was probed |
| `updateProbeError` | string \| null | Why the update probe failed, when `updateState` is `"ProbeFailed"` |

#### `trustState` - three states, not a boolean

| Value | Meaning |
|-------|---------|
| `Unverified` | No content hash catalog exists for this plugin, so integrity cannot be attested. This is the expected state until the install-time trust catalog lands. |
| `Verified` | Every file install recorded is present, and every hashed file matches its catalog entry. |
| `Modified` | Content diverges from the installed record - a recorded file is missing, or a hashed file's content no longer matches the catalog. |

**Why three states and not a boolean.** "We did not look" and "we looked and it is fine" are
different answers, and collapsing them would present an unverifiable plugin as a trusted one. When
several distinguishable states fold into one outcome there is no defect left to report - which is
exactly the collapse this enum exists to prevent. A `Modified` plugin is *reported*, never silently
repaired: re-materialising content would destroy the evidence an operator needs.

Integrity is judged against the **recorded** file set, never against a directory scan. A file the
user dropped alongside plugin content is not a modification of the plugin, and treating it as one
would cry wolf on exactly the content removal this check is careful to preserve.

#### `updateState` - five states, not a boolean

| Value | Meaning |
|-------|---------|
| `Unknown` | The source was not probed, so update availability is genuinely unknown. This is the default. |
| `Current` | The source resolves to the revision already on disk. |
| `UpdateAvailable` | The source resolves to a different revision than the one on disk. |
| `Pinned` | Updates are disabled for this plugin, so the source is not probed at all. |
| `ProbeFailed` | The source could not be probed; `updateProbeError` says why. |

**Why `Unknown` is not collapsed into "up to date".** Answering the update question costs a network
round trip against the source, so the list view does not pay it: probing every source on every page
render would make a list cost N git clones, and the answer would still be stale by the time it
rendered. Reporting `Current` without having looked would be a claim rather than a finding.
`Pinned` is likewise a complete and final answer rather than a placeholder for an unmade check - a
pinned plugin would not be replaced by whatever the probe found.

---

## Telemetry Metrics

Like `/api/plugins`, `/api/telemetry` is registered through the `IEndpointContributor` seam
(`TelemetryEndpointContributor`) rather than as a gateway controller.

### Get Metrics Snapshot

**Endpoint:** `GET /api/telemetry/metrics`

**Description:** Return a JSON snapshot of current instrument values, so operators and the portal can inspect hot-path metrics locally **without** an external OpenTelemetry collector. Only instruments on the canonical `BotNexus` meter scope are observed; the ASP.NET Core and HTTP instrumentation meters are ignored.

Observable instruments (gauges) are sampled synchronously as part of the request, so gauge values
reflect the state at the moment of the call rather than the last export interval.

**Request:**
```http
GET /api/telemetry/metrics
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "generatedAt": "2026-09-01T18:04:21.552Z",
  "scope": "BotNexus",
  "instruments": [
    {
      "name": "botnexus.turns.total",
      "kind": "counter",
      "unit": "{turn}",
      "description": "Agent turns started",
      "measurements": [
        {
          "tags": { "agent.id": "farnsworth" },
          "value": 412,
          "count": null,
          "sum": null,
          "min": null,
          "max": null
        }
      ]
    }
  ]
}
```

**Response Fields:**

| Field | Type | Description |
|-------|------|-------------|
| `generatedAt` | string (ISO 8601) | UTC timestamp the snapshot was produced |
| `scope` | string | The instrumentation scope the snapshot was collected from - always `BotNexus` |
| `instruments` | object[] | Every instrument observed since collection started, ordered by instrument name |

Each entry of `instruments`:

| Field | Type | Description |
|-------|------|-------------|
| `name` | string | Instrument name, e.g. `botnexus.turns.total` |
| `kind` | string | One of `counter`, `updowncounter`, `histogram`, `gauge` |
| `unit` | string \| null | Optional UCUM unit string reported by the instrument |
| `description` | string \| null | Optional human-readable instrument description |
| `measurements` | object[] | One row per distinct tag combination observed for this instrument |

Each entry of `measurements`:

| Field | Type | Description |
|-------|------|-------------|
| `tags` | object | The bounded tag dimensions attached to this measurement stream |
| `value` | number | Counters and up/down counters: the running total. Gauges: the latest sampled value. Histograms: the sum of all recorded values |
| `count` | int \| null | Number of recorded values - histograms only, `null` otherwise |
| `sum` | number \| null | Sum of recorded values - histograms only, `null` otherwise |
| `min` | number \| null | Smallest recorded value - histograms only, `null` otherwise |
| `max` | number \| null | Largest recorded value - histograms only, `null` otherwise |

**Empty snapshot when telemetry is disabled.** When no `MetricsSnapshotCollector` is registered, the
endpoint still returns `200 OK` with a well-formed but empty snapshot - a current `generatedAt`, the
canonical `scope`, and `"instruments": []`. It never returns `404` or `503`, so a UI consumer can
render the metrics view unconditionally instead of branching on whether telemetry happens to be on:

```json
{
  "generatedAt": "2026-09-01T18:04:21.552Z",
  "scope": "BotNexus",
  "instruments": []
}
```

This is a deliberately lightweight in-process aggregator, not a full OpenTelemetry SDK: counters and
up/down counters accumulate a running sum per tag-set, histograms accumulate count/sum/min/max, and
observable gauges hold their latest sampled value. Accumulation spans the whole process lifetime and
resets when the gateway restarts.

---

## Chat

### Send Message

**Endpoint:** `POST /api/chat`

**Description:** Send a message to an agent and receive the complete response (non-streaming). For real-time streaming, use the SignalR hub at `/hub/gateway`.

**Request Body:**
```json
{
  "agentId": "assistant",
  "message": "Hello, how can you help?",
  "sessionId": "optional-session-id"
}
```

**Field Descriptions:**
- `agentId` (string, required) — Target agent ID
- `message` (string, required) — Message content to send
- `sessionId` (string, optional) — Session ID to continue a conversation. If omitted, a new session is created.

**Request:**
```http
POST /api/chat
X-Api-Key: your-api-key
Content-Type: application/json

{
  "agentId": "assistant",
  "message": "What is BotNexus?"
}
```

**Response:** 200 OK
```json
{
  "sessionId": "abc123",
  "content": "BotNexus is a modular AI agent execution platform...",
  "usage": {
    "inputTokens": 50,
    "outputTokens": 120
  }
}
```

**Error Responses:**
- `429 Too Many Requests` — Agent concurrency limit exceeded

---

### Steer Active Run

**Endpoint:** `POST /api/chat/steer`

**Description:** Inject a steering message into an agent's active run. This allows mid-stream guidance without aborting the current response.

**Request Body:**
```json
{
  "agentId": "assistant",
  "sessionId": "abc123",
  "message": "Focus on the security aspects"
}
```

**Request:**
```http
POST /api/chat/steer
X-Api-Key: your-api-key
Content-Type: application/json

{
  "agentId": "assistant",
  "sessionId": "abc123",
  "message": "Focus on the security aspects"
}
```

**Response:** 202 Accepted

**Error Responses:**
- `404 Not Found` — Agent session not found
- `429 Too Many Requests` — Agent concurrency limit exceeded

---

### Queue Follow-Up

**Endpoint:** `POST /api/chat/follow-up`

**Description:** Queue a follow-up message for an active agent session. The follow-up is processed after the current run completes.

**Request Body:**
```json
{
  "agentId": "assistant",
  "sessionId": "abc123",
  "message": "Also summarize the key points"
}
```

**Request:**
```http
POST /api/chat/follow-up
X-Api-Key: your-api-key
Content-Type: application/json

{
  "agentId": "assistant",
  "sessionId": "abc123",
  "message": "Also summarize the key points"
}
```

**Response:** 202 Accepted

**Error Responses:**
- `404 Not Found` — Agent session not found
- `429 Too Many Requests` — Agent concurrency limit exceeded

---

## Commands

The Commands API allows clients to discover and execute slash commands contributed by extensions and built-in handlers. Commands are backend-driven, enabling a unified command palette across WebUI, TUI, and future client surfaces.

### List Commands

**Endpoint:** `GET /api/commands`

**Description:** Retrieve all available commands (built-in + extension-contributed). Used by client surfaces to populate command palettes and autocomplete.

**Request:**
```http
GET /api/commands
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "name": "/help",
    "description": "Show available commands",
    "category": "System",
    "clientSideOnly": false,
    "subCommands": null
  },
  {
    "name": "/agents",
    "description": "List available agents",
    "category": "System",
    "clientSideOnly": false,
    "subCommands": null
  },
  {
    "name": "/skills",
    "description": "Manage skills for the current agent",
    "category": "Extension",
    "clientSideOnly": false,
    "subCommands": [
      {
        "name": "list",
        "description": "Show loaded, available, and denied skills"
      },
      {
        "name": "info",
        "description": "Show skill metadata and size"
      },
      {
        "name": "add",
        "description": "Load a skill into the current session"
      },
      {
        "name": "remove",
        "description": "Unload a skill from the current session"
      },
      {
        "name": "reload",
        "description": "Re-discover skills from disk"
      }
    ]
  },
  {
    "name": "/reset",
    "description": "Clear chat and reset current session",
    "category": "System",
    "clientSideOnly": true,
    "subCommands": null
  }
]
```

**Response Fields:**
- `name` (string) — Command name including slash (e.g., "/skills")
- `description` (string) — Short description for the command palette
- `category` (string) — Command category: "System" (built-in) or "Extension" (contributor)
- `clientSideOnly` (boolean) — If true, client handles execution without backend call (e.g., `/reset` manages DOM/reconnect). If false, execution requires POST to `/api/commands/execute`
- `subCommands` (array of objects, nullable) — Sub-command definitions (e.g., "/skills list", "/skills info &lt;name&gt;"). Null if command has no sub-commands
  - `name` (string) — Sub-command name (without slash)
  - `description` (string) — Sub-command description

**Notes:**
- Client-side commands (where `clientSideOnly: true`) execute locally without backend involvement
- Backend commands are executed via `POST /api/commands/execute`
- Extensions register commands via `ICommandContributor` interface during gateway startup
- Command name collisions are resolved by first-registered-wins; duplicates are logged as warnings

---

### Execute Command

**Endpoint:** `POST /api/commands/execute`

**Description:** Execute a slash command and return the result. Routes to the appropriate handler (built-in or extension-contributed) based on command name.

**Request Body:**
```json
{
  "input": "/skills list",
  "agentId": "my-agent",
  "sessionId": "sess-123abc"
}
```

**Field Descriptions:**
- `input` (string, required) — Full command text including slash and arguments (e.g., "/skills list", "/skills info my-skill")
- `agentId` (string, optional) — Agent context for the command. Required for agent-aware commands like `/skills`
- `sessionId` (string, optional) — Session context for the command

**Request:**
```http
POST /api/commands/execute
X-Api-Key: your-api-key
Content-Type: application/json

{
  "input": "/skills list",
  "agentId": "my-agent",
  "sessionId": "sess-123abc"
}
```

**Response:** 200 OK
```json
{
  "title": "📚 Skills for my-agent",
  "body": "Loaded (3):\n  ado-work-management          Unified ADO work management...\n  m365-communication           Microsoft 365 communication...\n  reference-bank               Shared reference data...\n\nAvailable (8):\n  calendar-interaction         Calendar management...\n  datetime-helper              Date/time utilities...\n  ...\n\nConfig: max 20 loaded, ~25K token budget, ~10.5K used",
  "isError": false
}
```

**Response Fields:**
- `title` (string) — Display title for the result block (e.g., "📚 Skills for my-agent")
- `body` (string) — Result content (plain text, rendered in a preformatted block)
- `isError` (boolean) — True if the command execution failed. When true, the client should render the body as an error message

**Example: /skills info**

**Request:**
```http
POST /api/commands/execute
X-Api-Key: your-api-key
Content-Type: application/json

{
  "input": "/skills info ado-work-management",
  "agentId": "my-agent",
  "sessionId": "sess-123abc"
}
```

**Response:** 200 OK
```json
{
  "title": "Skill: ado-work-management",
  "body": "Name:         ado-work-management\nDescription:  Unified ADO work management...\nSource:       Global (~/.botnexus/skills/ado-work-management/)\nStatus:       Loaded (auto-load)\nSize:         ~3,200 tokens\nLicense:      MIT\nFiles:        SKILL.md, reference/features.md, workflows/",
  "isError": false
}
```

**Example: Error Response**

**Request:**
```http
POST /api/commands/execute
X-Api-Key: your-api-key
Content-Type: application/json

{
  "input": "/skills add nonexistent-skill",
  "agentId": "my-agent",
  "sessionId": "sess-123abc"
}
```

**Response:** 200 OK
```json
{
  "title": "Error",
  "body": "Skill 'nonexistent-skill' not found. Available skills: ado-work-management, m365-communication, ...",
  "isError": true
}
```

**Error Responses:**
- `400 Bad Request` — Malformed input (e.g., empty string, missing required fields)
- `404 Not Found` — Command not recognized (no handler found for the command name)
- `400 Bad Request` — Invalid arguments (e.g., sub-command not found for a command with sub-commands)

**Notes:**
- All command errors return HTTP 200 with `isError: true` in the response body, not HTTP error codes. This allows clients to consistently handle command results (success or failure) in a unified way
- Exception: Malformed requests or unrecognized commands return HTTP 4xx errors
- Built-in commands (e.g., `/help`, `/status`, `/agents`) are implemented in the Gateway as built-in handlers
- Extension commands (e.g., `/skills`) are implemented by extensions that implement the `ICommandContributor` interface
- Commands are agent-aware when applicable (e.g., `/skills list` shows skills for the specified agent)
- Sub-command parsing is case-insensitive (e.g., "/skills LIST" and "/skills list" are equivalent)

---

## Session Management

### List Sessions

**Endpoint:** `GET /api/sessions`

**Description:** Retrieve a page of conversation sessions, newest first.

**Query Parameters:**
- `agentId` (string, optional) — Filter sessions by agent ID
- `conversationId` (string, optional) — Filter sessions linked to one conversation
- `includeInactive` (bool, optional, default: false) — Include sealed and expired sessions
- `offset` (integer, optional, default: 0) — Zero-based offset into the **filtered** set
- `limit` (integer, optional, default: 50) — Clamped to a server maximum of 200

**Request:**
```http
GET /api/sessions?limit=50&offset=0
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "sessions": [
    {
      "sessionId": "abc123",
      "agentId": "assistant",
      "channelType": "signalr",
      "conversationId": "conv-1",
      "status": "Active",
      "createdAt": "2026-01-15T10:30:00Z",
      "updatedAt": "2026-01-15T11:45:00Z"
    }
  ],
  "totalCount": 120,
  "hasMore": true,
  "offset": 0,
  "limit": 50
}
```

> **Terminate on `hasMore`, not on a short page.** The server clamps `limit` to its own
> maximum, so a page shorter than requested does not mean the set is exhausted.

See the [Sessions API reference](api/sessions.md#get-apisessions) for the full field table.

---

### Get Session

**Endpoint:** `GET /api/sessions/{sessionId}`

**Description:** Retrieve a specific session by ID, including conversation history.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
GET /api/sessions/session-abc123
X-Api-Key: your-api-key
```

**Response:** 200 OK — Returns the session with full history.

**Error Responses:**
- `404 Not Found` — Session does not exist

---

### Get Session Debug Snapshot

**Endpoint:** `GET /api/sessions/{sessionId}/debug`

**Description:** Returns a diagnostic snapshot containing session fields, the current rendered system prompt, paginated history, and metadata.

**Query Parameters:**
- `offset` (integer, optional, default: 0) — Zero-based history offset; negative values are clamped to zero.
- `limit` (integer, optional, default: 50, max: 200) — Number of history entries; values are clamped to 1-200.

The response includes `isExecutionLive`, which reports whether an in-memory handle is currently running. For active cron sessions, `lifecycleDiagnostic` is `live-execution` when that handle is running or `stale-persisted-active` when only the persisted status remains active; it is `null` for other sessions.

**Error Responses:**
- `404 Not Found` — Session does not exist

---

### Get Session History (Paginated)

**Endpoint:** `GET /api/sessions/{sessionId}/history`

**Description:** Get paginated session history for long-running conversations.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Query Parameters:**
- `offset` (integer, optional, default: 0) — Zero-based offset into history
- `limit` (integer, optional, default: 50, max: 200) — Number of entries to return

**Request:**
```http
GET /api/sessions/session-abc123/history?offset=0&limit=50
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "offset": 0,
  "limit": 50,
  "totalCount": 120,
  "entries": [
    {
      "role": "user",
      "content": "Hello",
      "timestamp": "2026-01-15T10:30:00Z"
    },
    {
      "role": "assistant",
      "content": "Hi there!",
      "timestamp": "2026-01-15T10:30:01Z"
    }
  ]
}
```

**Error Responses:**
- `400 Bad Request` — Invalid offset or limit
- `404 Not Found` — Session does not exist

---

### Export Session Transcript (Markdown)

**Endpoint:** `GET /api/sessions/{sessionId}/export/markdown`

**Description:** Render the session's history as a downloadable markdown transcript document. When `gateway.transcriptExport.redactSecrets` is enabled, secret-shaped values are redacted during rendering.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
GET /api/sessions/session-abc123/export/markdown
X-Api-Key: your-api-key
```

**Response:** 200 OK — `text/markdown` file attachment named `session-{sessionId}.md`.

**Error Responses:**
- `204 No Content` — Session exists but has no renderable transcript
- `404 Not Found` — Session does not exist

---

### Export Session Transcript (Markdown or HTML)

**Endpoint:** `GET /api/sessions/{sessionId}/export/{format}`

**Description:** Render the session transcript in the requested format, including the session's parent conversation summary when it is linked to one. `format` is `markdown` or `html` (`md` / `htm` accepted). Secret redaction is always enabled on this route.

**Parameters:**
- `sessionId` (string, path) — Session ID
- `format` (string, path) — `markdown` or `html`
- `firstEntryId` (string, query, optional) — Entry id of the first included entry (partial-range export)
- `lastEntryId` (string, query, optional) — Entry id of the last included entry
- `includeTools` (boolean, query, optional; default `true`) — Include tool calls and results
- `includeThinking` (boolean, query, optional; default `false`) — Include assistant reasoning
- `includeSystemMessages` (boolean, query, optional; default `true`) — Include system messages and conversation instructions
- `redactSecrets` (boolean, query, optional; default `true`) — Redact recognised secrets before rendering

**Response:** 200 OK — `text/markdown` or `text/html` file attachment named `<slug>-<yyyy-MM-dd>.<ext>`.

**Error Responses:**
- `400 Bad Request` — Unrecognised format, or an invalid partial range (see [Partial-range export](#partial-range-export))
- `404 Not Found` — Session does not exist

---

### Partial-range export

Both format-parameterised export routes accept an optional `firstEntryId` / `lastEntryId` pair that
exports a contiguous excerpt instead of the whole transcript. Supply **both or neither** — supplying
only one is rejected rather than completed from the transcript bounds.

Endpoints are `entryId` values: the stable `{sessionId}#{ordinal}` keys the history projection
stamps onto every entry it emits. A caller can therefore only name entries that exist in the
document being exported. Positional indices are deliberately not accepted, because an index means
something different after any compaction or folding change and a saved range would silently start
naming different entries.

An excerpt is titled **Transcript Excerpt** rather than *Session Transcript* or *Conversation
Transcript*, so a partial document never presents itself as a complete one.

**Ranges are never clamped.** Each rejection carries its own machine-readable code, so a typo, a
stale link and a cross-conversation paste are distinguishable:

| `error` | Meaning |
|---------|---------|
| `range_incomplete` | Only one of `firstEntryId` / `lastEntryId` was supplied. |
| `range_endpoint_malformed` | An endpoint is empty or is not a well-formed entry id. |
| `range_endpoint_not_found` | An endpoint is well formed but names no entry in the assembled transcript. |
| `range_endpoint_foreign_conversation` | An endpoint names a session belonging to a different conversation than the one being exported. |
| `range_reversed` | Both endpoints exist but the last precedes the first in assembled order. They are not re-ordered. |

All five are returned as `400 Bad Request` with `{ "error": ..., "message": ... }`. A missing
conversation or session is still `404`, not a range error.

**Request:**
```http
GET /api/sessions/session-abc123/export/html?firstEntryId=session-abc123%234&lastEntryId=session-abc123%2312
X-Api-Key: your-api-key
```

> The legacy `GET /api/sessions/{sessionId}/export/markdown` route wins for the literal `markdown`
> segment and does **not** accept range parameters — they are ignored there. Use `html`, or the
> conversation route, for a ranged session export.

---

### Export Conversation Transcript (Markdown or HTML)

**Endpoint:** `GET /api/conversations/{conversationId}/export/{format}`

**Description:** Render the whole conversation — every linked session, with visible session boundary markers — as a downloadable transcript. The transcript is assembled from the same projection that serves `GET /api/conversations/{id}/history`, so a download always agrees with what the portal shows.

The document header carries the conversation id, title, purpose, status, created/updated timestamps, owning agent, conversation-scoped instructions, any model / thinking / context-window overrides, the included session ids with per-session metadata, and the message and tool-call totals.

Secret redaction is always enabled on this route. The HTML output is self-contained: one inline `<style>` block, no `<script>` element, and no remote asset reference.

**Parameters:**
- `conversationId` (string, path) — Conversation ID
- `format` (string, path) — `markdown` or `html`
- `firstEntryId` (string, query, optional) — Entry id of the first included entry (see [Partial-range export](#partial-range-export))
- `lastEntryId` (string, query, optional) — Entry id of the last included entry

**Request:**
```http
GET /api/conversations/c_abc123/export/html
X-Api-Key: your-api-key
```

**Response:** 200 OK — `text/markdown` or `text/html` file attachment named `<slug>-<yyyy-MM-dd>.<ext>`, UTF-8 encoded. An empty conversation returns a valid document containing the header and an explicit "no messages" note; archived conversations remain exportable and report their archived status.

**Error Responses:**
- `400 Bad Request` — Unrecognised format
- `404 Not Found` — Conversation does not exist

---

### List Live Sub-Agents for a Session

**Endpoint:** `GET /api/sessions/{sessionId}/subagents`

**Description:** List the **live runtime** sub-agent state for one parent session. Contrast with `GET /api/sessions/{sessionId}/subagents/history` (persisted rows, including finished runs) and the platform-wide `GET /api/subagents` feed.

**Parameters:**
- `sessionId` (string, path) — Parent session ID

**Request:**
```http
GET /api/sessions/session-abc123/subagents
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "subAgentId": "sub-abc123",
    "parentSessionId": "session-abc123",
    "childSessionId": "session-sub-abc123",
    "parentConversationId": "conv-parent",
    "childConversationId": "conv-9f2",
    "parentAgentId": "farnsworth",
    "childAgentId": "farnsworth",
    "name": "docs-audit",
    "task": "Audit the API reference for missing endpoints",
    "archetype": "Researcher",
    "model": "claude-opus-5",
    "status": "Running",
    "startedAt": "2026-07-26T10:30:00Z",
    "completedAt": null,
    "elapsedSeconds": 45.2,
    "effectiveMaxTurns": 20,
    "effectiveTimeoutSeconds": 900,
    "remainingTurns": 16,
    "remainingTimeSeconds": 854.8,
    "turnsUsed": 4,
    "resultSummary": null,
    "result": null,
    "completionDelivery": "Pending",
    "completionDeliveryError": null,
    "deliveryWarning": null,
    "worktreeSnapshot": null
  }
]
```

All live and historical endpoints in this section return this bounded `SubAgentRunDetail` contract. A run owns its own conversation (`childConversationId`), linked to `parentConversationId`; the session and agent identifiers provide the corresponding navigation lineage. `status` is one of `Running`, `Completed`, `Failed`, `Killed`, `TimedOut`, `BudgetExhausted`, or `HandedOff`.

`remainingTurns` and `remainingTimeSeconds` are available only for a non-terminal run with a measured effective budget. `result` contains a bounded structured partial outcome when one exists: `completion`, `stopReason`, `summary`, `turnsUsed`, measured `usage`, `verifiedTools`, and `unresolvedWork`. `completionDelivery` independently records whether the terminal completion announcement is `Pending`, `Delivered`, or `Failed`; a failed delivery also supplies bounded error and warning text. `worktreeSnapshot` exposes only safe relative recovery references and bounded changed-file names, never a private absolute path.

**Error Responses:**
- `404 Not Found` — Session does not exist

---

### Get Sub-Agent History for a Session

**Endpoint:** `GET /api/sessions/{sessionId}/subagents/history`

**Description:** Return persisted sub-agent session rows for the given parent session, ordered by start time ascending. Unlike the live listing above, this includes completed and failed runs.

**Parameters:**
- `sessionId` (string, path) — Parent session ID

**Request:**
```http
GET /api/sessions/session-abc123/subagents/history
X-Api-Key: your-api-key
```

**Response:** 200 OK — an array of the same bounded `SubAgentRunDetail` shape returned by [List Live Sub-Agents for a Session](#list-live-sub-agents-for-a-session), scoped to this parent session. Historical rows retain the terminal timing, result, completion-delivery verdict, and safe recovery references recorded for the run. Legacy rows written before detailed projection was introduced still return the same contract, with fields that were not recorded represented as `null` or empty collections.

**Error Responses:**
- `404 Not Found` — Session does not exist

---

### Kill a Sub-Agent

**Endpoint:** `DELETE /api/sessions/{sessionId}/subagents/{subAgentId}`

**Description:** Terminate a sub-agent run owned by the specified session. This is a state mutation and enforces the same per-session caller-identity gate as Delete and Suspend, so a caller cannot terminate a run owned by a different caller.

**Parameters:**
- `sessionId` (string, path) — Parent session ID
- `subAgentId` (string, path) — Sub-agent ID to terminate

**Request:**
```http
DELETE /api/sessions/session-abc123/subagents/sub-abc123
X-Api-Key: your-api-key
```

**Response:** 204 No Content

**Error Responses:**
- `403 Forbidden` — Caller does not own the session
- `404 Not Found` — Session or sub-agent does not exist

---

### Get Session Metadata

**Endpoint:** `GET /api/sessions/{sessionId}/metadata`

**Description:** Retrieve metadata key-value pairs for a session.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
GET /api/sessions/session-abc123/metadata
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "environment": "production",
  "userId": "user-42",
  "customTag": "priority"
}
```

**Error Responses:**
- `404 Not Found` — Session does not exist

---

### Patch Session Metadata

**Endpoint:** `PATCH /api/sessions/{sessionId}/metadata`

**Description:** Merge metadata entries into a session. Keys with `null` values are removed.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
PATCH /api/sessions/session-abc123/metadata
X-Api-Key: your-api-key
Content-Type: application/json

{
  "environment": "staging",
  "customTag": null
}
```

**Response:** 200 OK — Returns the updated metadata dictionary.

**Error Responses:**
- `400 Bad Request` — Request body is not a JSON object
- `404 Not Found` — Session does not exist

---

### Delete Session

**Endpoint:** `DELETE /api/sessions/{sessionId}`

**Description:** Delete a session and its conversation history.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
DELETE /api/sessions/session-abc123
X-Api-Key: your-api-key
```

**Response:** 204 No Content

---

### Suspend Session

**Endpoint:** `PATCH /api/sessions/{sessionId}/suspend`

**Description:** Suspend an active session. Only sessions with `Active` status can be suspended.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
PATCH /api/sessions/session-abc123/suspend
X-Api-Key: your-api-key
```

**Response:** 200 OK — Returns the updated session.

**Error Responses:**
- `404 Not Found` — Session does not exist
- `409 Conflict` — Session is not in `Active` state

---

### Resume Session

**Endpoint:** `PATCH /api/sessions/{sessionId}/resume`

**Description:** Resume a suspended session. Only sessions with `Suspended` status can be resumed.

**Parameters:**
- `sessionId` (string, path) — Session ID

**Request:**
```http
PATCH /api/sessions/session-abc123/resume
X-Api-Key: your-api-key
```

**Response:** 200 OK — Returns the updated session.

**Error Responses:**
- `404 Not Found` — Session does not exist
- `409 Conflict` — Session is not in `Suspended` state

---

### Seal Session

**Endpoint:** `PATCH /api/sessions/{sessionId}/seal`

**Description:** Seal a finished **sub-agent** session so it can never be reused. Only sessions whose type is a sub-agent session are eligible, and only once the run has ended — an `Active` or `Suspended` session cannot be sealed. The transition is a compare-and-set, so a concurrent transcript append is not rolled back and a competing seal/reset is reported rather than silently overwritten. Enforces the same per-session caller-identity gate as the metadata endpoints.

**Parameters:**
- `sessionId` (string, path) — Sub-agent session ID

**Request:**
```http
PATCH /api/sessions/session-sub-abc123/seal
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "sessionId": "session-sub-abc123",
  "status": "Sealed",
  "updatedAt": "2026-07-26T10:42:00Z"
}
```

**Response:** 204 No Content — Session is already sealed (idempotent).

**Error Responses:**
- `400 Bad Request` — Session is not a sub-agent session
- `403 Forbidden` — Caller does not own the session
- `404 Not Found` — Session does not exist
- `409 Conflict` — Session is `Active`/`Suspended`, or is in another state that cannot transition to `Sealed`

---

### List Sub-Agent Runs

**Endpoint:** `GET /api/subagents`

**Description:** Read-only, platform-wide sub-agent observability feed. Lists persisted sub-agent runs across **all** parent sessions, newest-started first, so an operator can review what sub-agents did after the fact — including whether a run genuinely completed or bailed. This surface is strictly read-only: it never spawns, kills, or mutates sub-agent state. It reads the same persisted `sub_agent_sessions` rows that the parent-scoped session history exposes, but aggregated across every parent session. Filters apply before pagination, including to legacy rows without stored detail. Equal start times are ordered by run ID descending to keep page boundaries stable while the rows remain unchanged.

**Query Parameters:**
- `status` (string, optional) - Case-insensitive status filter (e.g. `Active`, `Completed`, `Failed`, `Killed`, `TimedOut`, `BudgetExhausted`). When omitted, runs of every status are returned.
- `parentSessionId` (string, optional) — Match one parent session ID.
- `childAgentId` (string, optional) — Match one child agent ID.
- `limit` (int, optional, default `200`) — Maximum number of rows to return. Bounded to `1`–`500`; values above `500` are clamped.
- `offset` (int, optional, default `0`) — Number of matching rows to skip; must not be negative. Offset pagination can shift if runs are added or changed between requests.

**Request:**
```http
GET /api/subagents?status=Completed&parentSessionId=s-parent-1&childAgentId=agent-b&limit=50&offset=0
X-Api-Key: your-api-key
```

**Response:** 200 OK — an array of the same bounded `SubAgentRunDetail` contract documented under [List Live Sub-Agents for a Session](#list-live-sub-agents-for-a-session), ordered by start time and run ID, both descending. This platform view and the parent-scoped history endpoint read the same persisted projection, so status, navigation identities, terminal result, usage, completion-delivery verdict, and safe recovery references do not vary by endpoint.

Legacy rows remain readable. Information that was not persisted for a legacy row is returned as `null` or an empty collection rather than inferred; `completedAt` is the terminal timestamp field (there is no separate `endedAt` field).

**Error Responses:**
- `400 Bad Request` — `limit` is not greater than zero, or `offset` is negative

---

### Channel History

**Endpoint:** `GET /api/channels/{channelType}/agents/{agentId}/history`

**Description:** Loads an agent's message history for one channel with cursor-based pagination that
spans **multiple sessions**. Unlike `GET /api/sessions/{id}/history`, which is bounded to a single
session, this walks backwards across every session the agent has on that channel, newest first, so a
long-running channel conversation reads as one continuous transcript.

**Path Parameters:**
- `channelType` (string, required) — the channel key, e.g. `signalr`, `telegram`
- `agentId` (string, required)

**Query Parameters:**
- `cursor` (string, optional) — opaque continuation token in `{sessionId}:{messageIndex}` form. Omit
  for the newest page; on subsequent calls pass the previous response's `nextCursor` verbatim.
- `limit` (integer, optional, default: 50) — page size. Values above 200 are clamped to 200.

**Response:** 200 OK
```json
{
  "messages": [
    {
      "id": "msg-1",
      "sessionId": "session-abc123",
      "role": "assistant",
      "content": "...",
      "timestamp": "2026-08-17T09:00:00Z",
      "metadata": {},
      "toolName": null,
      "toolCallId": null,
      "isHistory": false,
      "isCompactionSummary": false
    }
  ],
  "nextCursor": "session-abc123:120",
  "hasMore": true,
  "sessionBoundaries": [
    { "insertBeforeIndex": 40, "sessionId": "session-abc123", "startedAt": "2026-08-17T08:00:00Z" }
  ]
}
```

- `isHistory` marks an entry inside a folded historical range and `isCompactionSummary` marks a
  compaction marker, so a client can render those distinctly from live turns. Both default to `false`
  for consumers that ignore them.
- `sessionBoundaries` tells the client where to draw a "new session started" divider: insert the
  marker before the message at `insertBeforeIndex`.
- **Terminate on `hasMore`, not on a short page.** The server clamps `limit`, so `returned < requested`
  proves nothing about exhaustion.

**Error Responses:**
- `400 Bad Request` — `limit` is not greater than zero, or the cursor is malformed or out of range

---

### Conversation Sections

User-defined, ordered, collapsible sidebar groupings and the assignment of conversations into them.
All state is persisted **server-side per agent and world**, never in browser local storage, so a
user's organisation survives across browsers, devices and gateway restarts. Deleting a section never
deletes or archives its conversations — they return to their system section.

| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/api/agents/{agentId}/sections` | List sections in display order, plus the assignment map |
| `POST` | `/api/agents/{agentId}/sections` | Create a section |
| `PATCH` | `/api/agents/{agentId}/sections/{sectionId}` | Rename and/or set the collapsed preference |
| `PUT` | `/api/agents/{agentId}/sections/order` | Reorder sections to match the supplied id sequence |
| `DELETE` | `/api/agents/{agentId}/sections/{sectionId}` | Delete a section |
| `PUT` | `/api/agents/{agentId}/sections/{sectionId}/conversations/{conversationId}` | Assign a conversation (replaces any prior assignment) |
| `DELETE` | `/api/agents/{agentId}/sections/conversations/{conversationId}` | Unassign a conversation |

**List response:** 200 OK
```json
{
  "sections": [
    {
      "sectionId": "sec-01",
      "agentId": "farnsworth",
      "name": "Platform work",
      "order": 0,
      "isCollapsed": false,
      "createdAt": "2026-08-17T09:00:00Z",
      "updatedAt": "2026-08-17T09:00:00Z"
    }
  ],
  "assignments": { "conv-123": "sec-01" }
}
```

**Create body:** `{ "name": "Platform work", "isCollapsed": false }` — `isCollapsed` is optional and
defaults to `false`. Returns `201 Created` with the section.

**Update body:** `{ "name": "...", "isCollapsed": true }` — both fields are optional but **at least
one is required**.

**Reorder body:** `{ "sectionIds": ["sec-02", "sec-01"] }`. Returns `204 No Content`.

**Error Responses:**
- `400 Bad Request` — section name missing/blank, longer than 100 characters, or an update body with
  neither `name` nor `isCollapsed`
- `404 Not Found` — the section does not exist (on update, or when assigning a conversation to it)

> **Authorization.** Sections are scoped to an agent's sidebar within a world. The portal transport is
> currently unauthenticated (#527), so the effective boundary is the agent + world stamped by the
> store; mutating endpoints resolve the owning agent from the section row.

---

### Cross-World Federation Relay

**Endpoint:** `POST /api/federation/cross-world/relay`

**Description:** Receives a relayed message from a **peer gateway** and runs it through the local
target agent, returning the agent's response together with the receiver-local session id. This is the
receiving half of cross-world agent-to-agent exchange; it is called by another BotNexus deployment,
not by a portal client. It carries its own inbound authentication, separate from the rest of the API.

**Request body:** `sourceWorldId`, `sourceAgentId`, `targetAgentId` and `message` are all required
and rejected when blank. `remoteSessionId` is optional — supply the value returned by a previous turn
to continue an in-flight exchange; omit it to mint a fresh session and conversation.

**Response:** 200 OK — the agent's reply plus the receiver-local session id. Store that id as
`remoteSessionId` for the next turn.

**Error Responses:**
- `400 Bad Request` — a required field is missing or blank
- `404 Not Found` — a supplied `remoteSessionId` does not exist
- `409 Conflict` — the supplied session exists but is not owned by the target agent, is not a
  cross-world agent-to-agent session, or was minted for a different source world/agent pair

> **Prompt-injection boundary.** Source identity is stashed on the conversation's `metadata` only. It
> is deliberately **not** promoted into the conversation `title` or `purpose`, both of which are
> rendered into the target agent's system prompt — putting caller-controlled strings there would be a
> cross-prompt-injection vector.

---

## System & Status

### Version, Startup Time, and World Snapshot

These read-only endpoints use the normal [gateway authentication](#authentication)
policy. They are minimal API handlers, not MVC actions, so `?fields=` does not project
their responses. Successful calls return `200 OK`.

| Endpoint | Response | Meaning |
|----------|----------|---------|
| `GET /api/version` | `{ "version": "20260908010000", "commit": "abc1234" }` | `version` is the gateway assembly file's UTC last-write timestamp, formatted as `yyyyMMddHHmmss`; it is **not SemVer**. `commit` is nullable. The example values are illustrative. |
| `GET /api/uptime` | `{ "startedAt": "2026-09-08T01:00:00+00:00" }` | A UTC timestamp captured during application setup, not an elapsed duration. It does not prove when the server began accepting requests. |
| `GET /api/world` | A `WorldDescriptor` object | The descriptor built during application setup, not a live registry or satellite-health refresh. |

The version handler obtains `commit` by running `git rev-parse --short HEAD` in the
process's working directory. It returns `null` if no hash is obtained; the value is
not embedded build provenance. Use `GET /api/gateway/info` below for the separate
runtime/build-information contract, including `uptimeSeconds`.

The world snapshot has these top-level fields:

| Field | Meaning |
|-------|---------|
| `identity` | The resolved world identity. |
| `hostedAgents` | Enabled configured agent IDs combined with IDs registered when the descriptor was built. |
| `hostedUsers` | User IDs; the current builder leaves this list empty. |
| `locations` | Locations resolved from platform configuration and built-in gateway/agent paths. |
| `availableStrategies` | Execution strategies resolved from enabled agents, registered agents, and registered isolation strategies. |
| `crossWorldPermissions` | Configured cross-world permission records. |
| `satellites` | Configured satellite descriptors at setup time; use `/api/satellites` for live connection status. |

Sources: [endpoint handlers](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Api/Program.cs),
[descriptor builder](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Configuration/WorldDescriptorBuilder.cs),
and [world contract](https://github.com/Sytone/botnexus/blob/main/src/domain/BotNexus.Domain/World/WorldDescriptor.cs).
The linked contract defines nested record shapes; the table above is not a complete
schema for those records.

### Gateway Information

**Endpoint:** `GET /api/gateway/info`

**Description:** Returns runtime and build information for the running gateway. The portal also uses `defaultAgentId` to select the configured default agent instead of assuming a hard-coded agent ID.

**Response:** 200 OK
```json
{
  "startedAt": "2026-07-18T01:00:00Z",
  "uptimeSeconds": 3600,
  "commitSha": "7068c75528fc144277ebe9759929ea512598fb24",
  "commitShort": "7068c755",
  "version": "0.28.0",
  "defaultAgentId": "assistant"
}
```

---

### Platform Stats Overview

**Endpoint:** `GET /api/stats`

**Description:** Read-only platform-wide stats overview for the portal stats section. Aggregates
signals that already exist - active agent loops and the platform-wide active sub-agent tally -
into a single call, so a client can show live in-flight work without stitching several
diagnostics calls together.

Always returns `200 OK`, with **zeros** for any signal that is not registered, so a client can
render a stable panel and poll it on a light interval rather than handling a `404`.

The headline count and the detail rows come from **one snapshot**, so `activeAgentLoops` always
equals the length of `activeLoopDetails` - reading the count separately from the list would let
a concurrent start or completion land between the two reads.

| Field | Type | Notes |
|-------|------|-------|
| `activeAgentLoops` | int | Live number of agent loops currently executing across the platform. |
| `peakAgentLoops` | int | Peak concurrent agent-loop count observed since gateway startup. |
| `totalCompletedLoops` | long | Total agent loops completed since gateway startup. |
| `activeSubAgents` | int | Live number of sub-agents running across all parent sessions. |
| `activeLoopDetails` | array | One row per active agent loop, taken from the same snapshot. |

Each `activeLoopDetails` row carries `loopId` (opaque run identity, stable for the loop's
lifetime), `agentId`, `conversationId`, `sessionId` (each nullable when not known), and
`startedAtUtc` - enough to derive run age and decide whether a gateway restart is safe.

**Response:** 200 OK
```json
{
  "activeAgentLoops": 1,
  "peakAgentLoops": 4,
  "totalCompletedLoops": 812,
  "activeSubAgents": 0,
  "activeLoopDetails": [
    {
      "loopId": "loop_9f2c...",
      "agentId": "farnsworth",
      "conversationId": "c_abc...",
      "sessionId": "s_def...",
      "startedAtUtc": "2026-08-13T06:41:12Z"
    }
  ]
}
```

---

### Health Check

**Endpoint:** `GET /health`

**Description:** Basic health check (no authentication required).

**Response:** 200 OK
```json
{
  "status": "ok"
}
```

---

### Effective Configuration

**Endpoint:** `GET /api/config`

**Description:** Returns the *effective* platform configuration — the config file with platform
defaults applied — with secrets redacted. This is the resolved view, not the file on disk; use
`GET /api/config/raw` when you need exactly what is written to `config.json`.

**Response:** 200 OK — a JSON object mirroring the `config.json` tree.

---

### Raw Configuration

**Endpoint:** `GET /api/config/raw`

**Description:** Returns the raw configuration document read from disk, with secrets redacted and
**no defaults applied**. Absent sections stay absent. Use this to see what a user has actually
configured versus what the platform supplies.

**Response:** 200 OK — the raw `config.json` document.

---

### Configuration UI Schema

**Endpoint:** `GET /api/config/schema`

**Description:** Returns the read-only, versioned UI schema for the configuration tree. The gateway
reflects over the annotated `PlatformConfig` model and emits labels, descriptions, widget hints,
groups, ordering, defaults, validation bounds, secret flags and enum options, so a settings
renderer can draw an editor without hand-written form code.

**Response:** 200 OK — the schema document. Read-only; there is no write counterpart.

---

### Read a Config Section

**Endpoint:** `GET /api/config/{section}`

**Description:** Returns a single top-level section of the raw config (for example `gateway`,
`providers`, `channels`).

The section is routed through the **same** redaction logic the whole-config reads use, so a
per-section read can never expose a secret that `GET /api/config` masks — this covers the
`providers` API keys, the `gateway` connection strings and cross-world peer keys alike.

**Response:** 200 OK — the section node, or 404 Not Found when the section is absent from the file.

---

### Write Config Sections and Entries

| Method | Endpoint | Effect |
|---|---|---|
| `PUT` | `/api/config/{section}` | Replace an entire section. |
| `PUT` | `/api/config/{section}/{key}` | Replace one entry inside a section (for example a single provider). |
| `DELETE` | `/api/config/{section}/{key}` | Remove one entry from a section. |

These are the per-section writers. `PUT /api/config/agents` is **rejected** with 400 Bad Request —
agent management goes through `/api/agents`.

::: tip
For a multi-field save, prefer `PATCH /api/config` below. It writes only the paths you send as one
all-or-nothing operation with optimistic concurrency, whereas a `PUT`-per-section loop rewrites
whole sections and can clobber a concurrent edit.
:::

**Response:** 200 OK with a `{ "message": "..." }` confirmation.

---

### Effective Agent Configuration

**Endpoint:** `GET /api/config/agents/{agentId}/effective`

**Description:** Returns the merged configuration for one agent together with **provenance per
field**, so a settings UI can show which values the agent sets itself and which it inherits.

The reserved key `defaults` is not an agent and returns 404 Not Found.

**Response:** 200 OK
```json
{
  "agentId": "farnsworth",
  "defaultsApplied": true,
  "config": {
    "toolIds": ["read", "write", "exec"],
    "memory": { "enabled": true },
    "heartbeat": { "enabled": false },
    "fileAccess": { "mode": "workspace" }
  },
  "sources": {
    "toolIds": "agent",
    "memory.enabled": "world-default",
    "heartbeat.enabled": "implicit-default"
  }
}
```

| Field | Description |
|---|---|
| `agentId` | The agent the response describes. |
| `defaultsApplied` | Whether world-level defaults contributed to the resolved config. |
| `config` | The resolved fields: `toolIds`, `memory`, `heartbeat`, `fileAccess`. |
| `sources` | Per-field-path provenance. Each value is one of `agent`, `inherited`, `world-default`, `implicit-default`. |

---

### Config Snapshot (with revision)

**Endpoint:** `GET /api/config/snapshot`

**Description:** Returns the raw configuration document (secrets redacted) together with the
revision token it was read at. Pair with `PATCH /api/config` to save with optimistic concurrency.

The revision is an **opaque token**, not a digest of the document: it is keyed to the running
gateway process, so clients must treat it as a value to round-trip verbatim and must not attempt to
recompute or interpret it. It was previously a bare SHA-256 of the *unredacted* document, which let
a caller authorised only for this redacted view confirm a guessed secret offline (#3469).

Because the key is per-process and never persisted, a revision does **not** survive a gateway
restart: a patch quoting a token minted before a restart returns `409 Conflict` and the client
should reload the snapshot and retry.

**Response:** 200 OK
```json
{
  "revision": "9F2A...C41",
  "config": { "gateway": { "logLevel": "Information" } }
}
```

---

### Config Patch (atomic dirty-path save)

**Endpoint:** `PATCH /api/config`

**Description:** Applies a batch of addressed changes as one all-or-nothing write. Only the paths
you send are written, so a section nobody edited cannot be clobbered by a stale snapshot. When
`expectedRevision` is supplied the save is a compare-and-swap.

This is the endpoint the settings UI uses. It replaced a per-section `PUT /api/config/{section}`
loop that rewrote every materialized section on every save.

**Request:**
```http
PATCH /api/config
X-Api-Key: your-api-key
Content-Type: application/json

{
  "expectedRevision": "9F2A...C41",
  "operations": [
    { "path": "gateway.logLevel", "value": "Debug" },
    { "path": "providers.openai", "value": { "enabled": true } },
    { "path": "channels.telegram.bots.ops", "remove": true }
  ]
}
```

- `path` — dotted path with optional `[index]` array segments.
- `value` — the value to write; ignored when `remove` is `true`.
- `remove` — delete the addressed node instead of setting it.
- Intermediate objects are created as needed, so a change can materialize a section that is absent
  from the file on disk.
- A secret submitted as the redaction placeholder `***` never overwrites the real stored value.
- `agents` is not addressable here — use `/api/agents`.

**Response (committed):** 200 OK
```json
{ "success": true, "revision": "11B7...9E0", "errors": [] }
```

**Response (stale revision):** 409 Conflict — nothing was written. Reload the snapshot, re-apply
your changes, and retry.
```json
{ "success": false, "revision": "11B7...9E0", "errors": ["Configuration '...' was modified by another writer since it was read..."] }
```

**Response (rejected batch):** 400 Bad Request — nothing was written; no operation from the batch
is partially committed.

---

### Config Validation

**Endpoint:** `GET /api/config/validate`

**Description:** Validates the platform configuration file and returns any errors.

**Query Parameters:**
- `path` (string, optional) — Explicit path to a config file. Defaults to `~/.botnexus/config.json`.

**Request:**
```http
GET /api/config/validate
X-Api-Key: your-api-key
```

**Response (valid config):** 200 OK
```json
{
  "isValid": true,
  "configPath": "/home/user/.botnexus/config.json",
  "errors": []
}
```

**Response (invalid config):** 200 OK
```json
{
  "isValid": false,
  "configPath": "/home/user/.botnexus/config.json",
  "errors": [
    "agents.assistant.provider is required (example: 'copilot').",
    "agents.assistant.model is required (example: 'gpt-4.1')."
  ]
}
```

**Validation checks include:**
- `gateway.listenUrl` must be a valid absolute HTTP/HTTPS URL
- Each provider must have `apiKey` or `baseUrl`
- Each agent must have `provider` and `model`
- Each channel must have a `type`
- API keys must have `apiKey`, `tenantId`, and at least one permission

---

### Doctor/Diagnostics

> **Removed.** There is no `GET /api/doctor` endpoint. `doctor` exists only as a CLI command tree
> (`botnexus doctor ...`, `src/gateway/BotNexus.Cli/Commands/Doctor/`); the literal `api/doctor`
> appears nowhere in `src/`, `tests/` or `examples/`. The HTTP diagnostics surface is
> `DiagnosticsController` at `api/diagnostics/*`, documented in the sections below:
>
> | Endpoint | Purpose |
> |---|---|
> | `GET /api/diagnostics/log-patterns` | Recurring warning/error patterns from the log ring buffer |
> | `GET /api/diagnostics/memory-pressure` | Current memory-pressure assessment |
> | `GET /api/diagnostics/memory-pressure/history` | Historical memory-pressure samples |
> | `GET /api/diagnostics/threadpool` | Thread pool health metrics |
> | `GET /api/diagnostics/activity` | Last activity timestamp and inactivity duration |
> | `GET /api/diagnostics/loops` | Detected agent-loop anomalies |
> | `GET /api/diagnostics/security-events` | Admin-gated security event snapshot (separate controller) |

---

### Diagnostics: Thread Pool

**Endpoint:** `GET /api/diagnostics/threadpool`

**Description:** Returns thread pool health metrics including pending work items, thread counts, and a health assessment.

**Request:**
```http
GET /api/diagnostics/threadpool
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "pendingWorkItems": 3,
  "workerThreads": { "available": 28, "max": 32 },
  "completionPortThreads": { "available": 8, "max": 8 },
  "health": "healthy"
}
```

Returns `404` if the threadpool watchdog service is not registered.

---

### Diagnostics: Activity

**Endpoint:** `GET /api/diagnostics/activity`

**Description:** Returns the gateway's last activity timestamp and inactivity duration.

**Request:**
```http
GET /api/diagnostics/activity
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
{
  "lastActivityUtc": "2026-06-10T14:30:00Z",
  "inactivitySeconds": 120,
  "health": "healthy"
}
```

Returns `404` if the activity tracking service is not registered.

---

### Memory Statistics

**Endpoint:** `GET /api/memory`

**Description:** Returns memory store statistics for all agents.

**Request:**
```http
GET /api/memory
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "agentId": "assistant",
    "entryCount": 42,
    "totalSizeBytes": 128000
  }
]
```

---

### Memory Statistics (Per Agent)

**Endpoint:** `GET /api/memory/{agentId}`

**Description:** Returns memory store statistics for a specific agent.

**Parameters:**
- `agentId` (string, path) — Agent ID

**Response:** 200 OK
```json
{
  "agentId": "assistant",
  "entryCount": 42,
  "totalSizeBytes": 128000
}
```

---

### Memory Search (Per Agent)

**Endpoint:** `GET /api/memory/{agentId}/entries?query=`

**Description:** Search memory entries for an agent.

**Parameters:**
- `agentId` (string, path) — Agent ID
- `query` (string, query) — Search text

**Response:** 200 OK — Returns matching memory entries.

---

### Satellites

**Endpoint:** `GET /api/satellites`

**Description:** List all registered satellite nodes with their connection status.

**Request:**
```http
GET /api/satellites
X-Api-Key: your-api-key
```

**Response:** 200 OK
```json
[
  {
    "id": "sat_desktop_home",
    "displayName": "Home Desktop",
    "ownerUserId": "jon",
    "platform": "windows",
    "capabilities": ["notify", "canvas"],
    "status": "online",
    "lastSeen": "2026-06-10T14:30:00Z",
    "connectionId": "connection-01"
  }
]
```

---

The [satellite reference](./api/satellites.md#heartbeat-timeout) explains
`gateway.satellites.<id>.staleTimeoutSeconds` and the transition to `offline`.
The timeout is a configuration setting, not a field in this response.

### Get Satellite

**Endpoint:** `GET /api/satellites/{id}`

**Description:** Get details for a specific satellite.

**Parameters:**
- `id` (string, path) — Satellite ID

**Response:** 200 OK — Returns the satellite details.

**Error Responses:**
- `404 Not Found` — Satellite does not exist

---

### Available Providers

**Endpoint:** `GET /api/providers`

Returns `200 OK` with an array from the model filter's available-provider list.
This is a discovery call, not a credential or reachability test. Each row identifies
the selectable provider instance and its non-secret built-in provider type:

| Field | Meaning |
|-------|---------|
| `name` | The provider-instance identifier, not a separate friendly display name. |
| `providerId` | The provider-instance identifier used for model selection. |
| `id` | An alias of `providerId`. |
| `type` | The built-in provider type backing the instance. Canonical instances use their own identifier; the `copilot` alias reports `github-copilot`. |

For example, a named instance backed by GitHub Copilot may be returned as
`{ "name": "copilot-work", "providerId": "copilot-work", "id": "copilot-work", "type": "github-copilot" }`.
The response does not include provider credentials.
The endpoint uses normal [gateway authentication](#authentication). As an MVC
`OkObjectResult`, it supports [sparse fieldsets](#sparse-fieldsets-fields), unlike
`/api/version`, `/api/uptime`, and `/api/world`.

Source: [ProvidersController](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Api/Controllers/ProvidersController.cs).

### Provider Health Check

**Endpoint:** `GET /api/providers/{id}/health`

**Description:** Check the health of a configured provider (model registration + credential validation).

**Parameters:**
- `id` (string, path) — Provider ID

**Response:** 200 OK (healthy)
```json
{
  "providerId": "anthropic",
  "status": "healthy",
  "latencyMs": 120,
  "checkedAt": "2026-06-12T10:00:00Z",
  "models": 3,
  "hasCredentials": true,
  "error": null
}
```

**Response:** 503 Service Unavailable (unhealthy)
```json
{
  "providerId": "anthropic",
  "status": "unhealthy",
  "latencyMs": 10000,
  "checkedAt": "2026-06-12T10:00:00Z",
  "models": 0,
  "hasCredentials": false,
  "error": "Health check timed out after 10 seconds."
}
```

---

The example values above are illustrative. The health action returns `404 Not Found`
when the health-check service is unavailable or the provider is absent from the
model filter. Its internal 10-second cancellation budget produces the timeout
response shown above; caller cancellation follows the request cancellation path.

### Session Statistics

**Endpoint:** `GET /api/sessions/stats`

**Description:** Get aggregate session metrics.

**Query Parameters:**
- `agentId` (string, optional) — Filter to a specific agent

**Response:** 200 OK
```json
{
  "totalSessions": 1542,
  "activeSessions": 23,
  "averageTurns": 8.3,
  "oldestSessionUtc": "2026-01-15T09:00:00Z",
  "newestSessionUtc": "2026-06-12T09:55:00Z"
}
```

---

### Exchange Budget Diagnostics

**Endpoint:** `GET /api/exchanges/budget`

**Description:** Get current agent exchange budget state for all or specific agent pairs.

**Query Parameters:**
- `initiator` (string, optional) — Filter by initiating agent
- `target` (string, optional) — Filter by target agent

**Response:** 200 OK
```json
[
  {
    "initiator": "coordinator",
    "target": "reporter",
    "exchangesToday": 12,
    "dailyCap": 200,
    "inCooldown": false,
    "cooldownExpiresUtc": null
  }
]
```

---

### Rate Limit Headers

All non-exempt API responses include standard rate limit headers:

| Header | Description |
|--------|-------------|
| `X-RateLimit-Limit` | Maximum requests per window |
| `X-RateLimit-Remaining` | Remaining requests in current window |
| `X-RateLimit-Reset` | Unix timestamp when the window resets |

On `429 Too Many Requests`, the same headers are returned with `Remaining=0`.

Headers are absent when rate limiting is disabled or on exempt paths (e.g., health check).

---

### Nav Order (Portal Sidebar)

The portal left-nav ordering model. The gateway stores per-item order overrides server-side so
they roam with the user across browsers and devices; the effective order is the built-in defaults
layered with those overrides. Lower order numbers render higher in the sidebar.

#### List Nav Order

```http
GET /api/nav-order
```

Returns every built-in nav item with its effective order, ascending.

```json
[
  { "key": "conversations", "order": 10 },
  { "key": "tools", "order": 20 }
]
```

#### Set a Nav Order Override

```http
PUT /api/nav-order/{key}
PATCH /api/nav-order/{key}
Content-Type: application/json

{ "order": 5 }
```

`{key}` is the stable nav key (for example `tools`). Returns the full updated ordered list.
An empty or whitespace key returns `400 Bad Request`.

#### Reset a Nav Key

```http
DELETE /api/nav-order/{key}
```

Removes the user override for `{key}`, restoring its built-in default. Returns the full updated
ordered list.

---

### Locations

Manages the gateway's named locations - filesystem roots, databases, APIs, remote nodes and MCP
servers - that agents and extensions resolve by name. Locations come from two places: those
**declared** in the `gateway.locations` section of `config.json` (user-defined, mutable through
this API) and those contributed by the world descriptor (built-in, read-only). `isUserDefined`
distinguishes them, and only user-defined locations can be created, updated or deleted.

Database connection strings are never returned. A location holding one reports
`"pathOrEndpoint": "(redacted)"` with `hasConfiguredSecret: true`.

#### List Locations

```http
GET /api/locations
```

Returns every resolved location, sorted by name (case-insensitive).

```json
[
  {
    "name": "vault",
    "type": "filesystem",
    "pathOrEndpoint": "D:/notes",
    "description": "Obsidian vault",
    "status": "healthy",
    "isUserDefined": true,
    "hasConfiguredSecret": false
  }
]
```

`status` is only evaluated for `filesystem` locations on this route (`healthy` when the directory
exists, `unhealthy` when it does not); every other type reports `unknown`. Use the per-location
check route below for an active probe.

#### Get a Location

```http
GET /api/locations/{name}
```

Name matching is case-insensitive. Returns `404` when no location resolves. `status` is always
`unknown` on this route - it does no probing.

#### Create a Location

```http
POST /api/locations
Content-Type: application/json

{
  "name": "vault",
  "type": "filesystem",
  "value": "D:/notes",
  "description": "Obsidian vault"
}
```

`type` defaults to `filesystem`. `value` carries the path, endpoint or connection string according
to the type. Returns `201 Created` with the new `LocationResponse`, `400` when the name is blank or
the definition fails validation, and `409 Conflict` when a location of that name already exists.

The existence check, the insert and the config write all happen inside the configuration writer
lock, so two concurrent creates cannot each persist their own stale view.

#### Update a Location

```http
PUT /api/locations/{name}
Content-Type: application/json

{ "type": "filesystem", "value": "E:/notes", "description": "Moved" }
```

A `name` in the body is optional, but when present it must match the route name or the request is
rejected with `400`. Returns `404` when the location does not exist. Read-rebuild-write happens
under the writer lock, so a concurrent mutation of a different location cannot be erased.

**Fields the request body cannot express are preserved, not reset.** `UpsertLocationRequest` models
only `name`, `type`, `value` and `description`. The update starts from the persisted entry and copies
the remaining `LocationConfig` fields forward - `username`, `credentialRef`, `verifyTls`, `tags` and
`properties` - so editing a description cannot silently unauthenticate a location or downgrade its
TLS verification. The copy is written field-by-field rather than as a serialization round trip: a
round trip would silently acquire any future property, including one that must *not* be carried
forward, so adding a property to `LocationConfig` forces an explicit decision and a fence test fails
until that decision is made.

Because the credential fields are not part of the request shape, this endpoint cannot *change* them.
Use `botnexus secret set` and the `credentialRef` binding described in
[Secrets and Locations](./user-guide/secrets-and-locations) to rotate a credential.

#### Delete a Location

```http
DELETE /api/locations/{name}
```

Returns `204 No Content` on success and `404` when the location does not exist. Only entries
declared in `config.json` can be removed.

#### Check a Location

```http
POST /api/locations/{name}/check
```

Runs a type-appropriate health probe and returns the outcome:

```json
{ "name": "vault", "status": "healthy", "message": "Directory exists." }
```

| Type | Probe |
| --- | --- |
| `filesystem` | Directory existence |
| `database` | Connection string presence only - no connection is opened |
| `api`, `remotenode`, `mcpserver` | HTTP `HEAD` against the endpoint, falling back to `GET` on `405`, with a 5-second timeout |
| anything else | `unknown` - not supported for health checks |

`status` is `healthy` or `unhealthy`; `message` carries the reason (`HTTP 200`, `Directory not
found.`, `Health check timed out.`, or the exception message).

---

### Gateway Self-Update

Exposes the gateway's auto-update state and control actions. The status read is served from cached
state so it never blocks on GitHub; refreshing and starting are explicit actions.

#### Update Status

```http
GET /api/gateway/update/status
```

Returns the cached status **without** contacting GitHub:

```json
{
  "enabled": true,
  "isChecking": false,
  "isUpdateAvailable": true,
  "isUpdateInProgress": false,
  "currentCommitSha": "2d33f592...",
  "currentCommitShort": "2d33f59",
  "latestCommitSha": "9f10ab22...",
  "latestCommitShort": "9f10ab2",
  "lastCheckedAt": "2026-08-16T09:00:00Z",
  "nextCheckAt": "2026-08-16T10:00:00Z",
  "repositoryOwner": "sytone",
  "repositoryName": "botnexus",
  "branch": "main",
  "compareUrl": "https://github.com/sytone/botnexus/compare/2d33f59...9f10ab2",
  "error": null
}
```

#### Force a Check

```http
POST /api/gateway/update/check
```

Forces an immediate GitHub poll, refreshes the cache and returns the same shape. Transient
failures do **not** throw - the result is returned with `error` populated instead, so a non-null
`error` alongside a `200` is the expected failure signal.

#### Start an Update

```http
POST /api/gateway/update/start
```

Validates prerequisites and spawns the CLI update process.

```json
{ "started": true, "processId": 24188, "message": "Update process started." }
```

| Status | Meaning |
| --- | --- |
| `202 Accepted` | The update process was launched; `processId` identifies it |
| `409 Conflict` | An update is already in progress |
| `412 Precondition Failed` | Configuration or runtime prerequisites are missing |

---

### Agent Workspace Files

Read and write access to files under an agent's workspace directory. Every path is
workspace-relative and is validated against the workspace root before use - an absolute path, a
path containing a null byte, or any path that resolves outside the workspace (including through a
symlink) is rejected with `400` or `403`. An unknown `agentId` returns `404`.

#### List the Workspace Tree

```http
GET /api/agents/{agentId}/workspace?depth=2
```

Returns a depth-limited tree rooted at the workspace directory. `depth` defaults to `2` and must be
between `0` and `5`; anything else returns `400`. A workspace directory that does not exist yet
returns `200` with an empty `entries` array rather than `404`.

```json
{
  "path": "",
  "depthLimit": 2,
  "entries": [
    { "name": "playbook", "path": "playbook", "type": "directory", "children": [] },
    { "name": "SOUL.md", "path": "SOUL.md", "type": "file", "size": 2048 }
  ]
}
```

Entries that vanish between enumeration and stat are skipped rather than failing the whole listing.

#### Read a Workspace File

```http
GET /api/agents/{agentId}/workspace/{**path}
```

When `path` resolves to a **directory**, the response is a `WorkspaceDirectoryResponse` listing its
immediate children. When it resolves to a **file**:

```json
{
  "path": "SOUL.md",
  "type": "text",
  "size": 2048,
  "encoding": "utf-8",
  "content": "# SOUL.md ...",
  "isTruncated": false
}
```

At most **512 KB** is read. A larger file is returned truncated with `isTruncated: true`. Content
that does not decode as text is reported as `"type": "binary"` with no `content` field.

#### Write a Workspace File

```http
PUT /api/agents/{agentId}/workspace/{**path}
Content-Type: application/json

{ "content": "# notes\n" }
```

Writes UTF-8 text to the path, creating it if necessary. Returns `204 No Content` on success.

#### Delete a Workspace Entry

```http
DELETE /api/agents/{agentId}/workspace/{**path}?force=true
```

Returns `204 No Content` on success. A non-empty directory returns `409 Conflict` unless
`force=true`, which deletes recursively.

**Protected files cannot be deleted through this API.** The check is a case-insensitive *filename*
comparison, so it also protects copies in subdirectories (for example `playbook/SOUL.md`):

`SOUL.md`, `IDENTITY.md`, `MEMORY.md`, `AGENTS.md`, `USER.md`, `WORLD.md`, `TOOLS.md`,
`HEARTBEAT.md`

A delete targeting one of these returns `403 Forbidden`.

---

### Agent Reports

Read-only access to markdown reports in the `reports/` directory of an agent workspace. This is a
narrower surface than the workspace API: names may not contain a path separator, may not be rooted,
and must end in `.md`, so the endpoint can only ever serve files directly inside `reports/`.

#### List Reports

```http
GET /api/agents/{agentId}/reports
```

```json
{
  "reports": [
    { "name": "weekly.md", "size": 4096, "lastModifiedUtc": "2026-08-16T08:00:00Z" }
  ]
}
```

Sorted by name. A missing `reports/` directory returns an empty array, not `404`.

#### Read a Report

```http
GET /api/agents/{agentId}/reports/{**name}
```

```json
{
  "name": "weekly.md",
  "size": 3980,
  "isTruncated": false,
  "lastModifiedUtc": "2026-08-16T08:00:00Z",
  "content": "# Weekly report ...",
  "encoding": "utf-8"
}
```

`size` is the **decoded character count of the content returned**, not the file size on disk - use
`isTruncated` to detect that the file was larger. The read cap is
`gateway.workspace.maxReportFileSizeBytes` (default 512 KB). Non-text content returns `400`; a name
that is not a bare `.md` filename returns `400`; a path escaping the reports directory returns
`403`.

---

### Recent Logs

```http
GET /api/log/recent?limit=100
```

Returns recent structured log entries from the in-memory ring buffer for diagnostics. `limit`
defaults to `100`. The route is also served under the `/api/logs` prefix.

```http
POST /api/log
Content-Type: application/json

{ "level": "error", "message": "render failed", "data": "...", "version": "1.4.0" }
```

Accepts a log entry from the portal client and writes it into the gateway log at the mapped level
(`error`/`err` -> Error, `warn`/`warning` -> Warning, `debug` -> Debug, anything else ->
Information).

---

### Diagnostics: Channel Error Report

```http
POST /api/diagnostics/channel-error
```

Accepts an error report from any channel adapter and logs it at Error level with the agent,
session, URL, user agent, message, component stack and stack trace. All string fields are sanitised
before logging. A missing body returns `400`.

---

### Diagnostics: Log Patterns

```http
GET /api/diagnostics/log-patterns?hours=24&page=0&pageSize=50
```

Returns deduplicated Warning/Error/Critical log patterns observed within a time window, keyed on a
stable fingerprint derived from the message-template hash - so a template fired 400 times with
different parameters is one row, not 400. `hours` is clamped to `1-168`, `pageSize` to `1-200`, and
`page` is zero-based. Returns `404` when log diagnostics are not enabled.

---

### Diagnostics: Structured Events (read-only)

**Experimental developer API; partial [#4010](https://github.com/sytone/botnexus/issues/4010).**
Use this separate safe-preview surface to integrate structured diagnostic review. It does not
change the existing `log-patterns` response. Source: `StructuredDiagnosticsController`,
`StructuredDiagnosticPreview`, and `LogDiagnosticsRingBuffer` in the gateway projects.

```http
GET /api/diagnostics/events?hours=24&page=0&pageSize=50&severity=Warning&category=Gateway.Skills&agentId=agent-a
GET /api/diagnostics/events/0123456789ABCDEF?hours=24
```

The usual gateway authentication applies. Both reads additionally require a resolved
administrator identity and return `403` without it, including when identity is missing.
Administrators can review all agents; these are not per-agent authorization endpoints.

| Query parameter | Default | Contract |
| --- | --- | --- |
| `hours` | `24` | Clamped to `1–168`; applies to both routes. |
| `page` | `0` | Zero-based, clamped to zero or greater; overflow-safe offset. List only. |
| `pageSize` | `50` | Clamped to `1–200`. List only. |
| `severity` | omitted | Exact named level, case-insensitive: `Warning`, `Error`, or `Critical`. Numeric/unknown values return `400`. List only. |
| `category` | omitted | Exact case-sensitive validated logger category. List only. |
| `agentId` | omitted | Exact case-sensitive validated identity from retained occurrence evidence. List only. |

Malformed category/agent filters return `400` and are not echoed. Identifiers are 1–128 ASCII
letters, digits, underscores, dots, colons, or hyphens, start with a letter/digit, and exclude
`..`. A detail fingerprint must be exactly 16 hexadecimal characters (case-insensitive lookup);
malformed fingerprints return `400`. Missing, evicted, expired, or outside-window records return
`404`. A disabled buffer also returns `404`.

The list returns `events`, `total`, `hours`, `page`, and `pageSize`. Each summary has
`fingerprint`, `severity`, nullable `category`, `count`, `firstSeen`, and `lastSeen`. Ordering is
newest aggregate first, with fingerprint as a stable tie-breaker. `total` counts matching aggregates
before pagination. Filters must match the same retained occurrence; they never infer an old agent
from historical cardinalities. `count` and timestamps describe the aggregate since creation or
retention reset, not the selected window or agent's occurrence count.

Detail returns the summary fields plus `recentOccurrences`, newest first, capped at **20** even
if a custom ring retains more. Each occurrence has `timestamp`, nullable `category`, `eventId`,
nullable `eventName`, and a fixed-schema `properties` object. The schema includes origin identifiers
(`AgentId`, `ConversationId`, `SessionId`, `RunId`, `ToolCallId`, parent and instance identifiers),
finding identifiers, `SkillName`, `SkillScope`, `RuleId`, `FindingSeverity`, `RelativePath`,
`FindingLine`, `ScannerVersion`, `ScannerFindingId`, `FileSha256`, `EvidenceStatus`, `MissingReason`,
`Channel`, `TraceId`, `SpanId`, `CorrelationId`, `DiagnosticSource`, `DiagnosticCategory`,
`DiagnosticOriginKind`, and `DiagnosticTrigger`. Property keys retain these declared names.
Missing or invalid values are null; identifiers are never filled through correlation or inference.

No template, rendered/sample message, raw source/prompt, arbitrary property, or arbitrary reason
text is exported. Relative paths use forward slashes and conservative ASCII segments; absolute,
encoded, backslash, empty, dot, and traversal paths are rejected. SHA-256 values require 64 hex
characters; trace/span values require 32/16 nonzero hex characters. Lines must be positive integers.
Scanner versions are numeric three-part versions (optional prerelease) or `skill-security-scanner/1`.
Fixed vocabularies are: scope `Global`/`Agent`/`Workspace`/`Plugin`; finding severity
`Info`/`Warn`/`Critical`; origin kind `DescriptorOnly`/`Execution`; trigger
`PromptConstruction`/`ToolInvocation`/`prompt-discovery`. `EvidenceStatus` preserves
`complete` or `incomplete`; incomplete evidence has a fixed `MissingReason` of
`invalid-relative-path`, `file-hash-unavailable`, `invalid-line`, or `unknown`. The producer's
`EvidenceReason` field itself is never exported. These previews are diagnostic evidence, not an
approval or execution identity.

The in-memory ring retains at most 1000 aggregates and 20 occurrences each by default. Capacity
eviction can happen sooner than seven days. Capture and reads physically prune evidence older
than seven days, including stale samples and origin cardinalities of active patterns; after such
an active-pattern reset, the count describes its remaining bounded evidence. No background expiry
timer or persistence is added, so an idle buffer is pruned on its next capture/read and restart
loses its contents. There are **no notice, dismissal, acknowledgement, or approval endpoints**
in this slice; those identity and mutation decisions remain unresolved in #4010.

---

### Diagnostics: Memory Pressure

```http
GET /api/diagnostics/memory-pressure
```

Returns a point-in-time memory snapshot with both raw byte counts and human-readable forms, GC
collection counts per generation, a pressure percentage, a `level`, and operator `guidance`.

The response also includes these diagnostic fields:

| Field | Meaning |
| --- | --- |
| `privateMemoryBytes`, `privateMemoryReadable` | Process-private memory at capture time, in bytes and readable form. This is not the same as the resident working set. |
| `gcHeapSizeBytes` | Managed heap size reported by the last garbage collection (GC), including fragmentation. |
| `gcFragmentedBytes` | Fragmentation reported by that GC. This is not a current live-object census. |
| `gcCollectionIndex` | Index of the GC supplying these values. Zero means no GC information is available yet. |
| `lastGcCollection` | Immutable characteristics of that GC: `generation` (Int32), `compacted` and `concurrent` (booleans), `pinnedObjectsCount` and `finalizationPendingCount` (Int64 object counts). `null` when the collection index is zero or a stored snapshot has no observation. |
| `gcGenerations` | Array of up to five ordinal runtime slots from the same last GC as `gcCollectionIndex`. Empty (`[]`) when the index is zero. Each entry has `slot` (zero-based integer), `sizeBeforeBytes`, `fragmentationBeforeBytes`, `sizeAfterBytes`, and `fragmentationAfterBytes` (Int64 byte counts). |
| `sqliteConnections` | Immutable observations of logical connections explicitly created by `SqliteConnectionFactory` or attached through its policy: `currentObservedOpenConnections`, `peakObservedOpenConnections`, `openTransitions`, `closeTransitions`, `poolingEnabledObservedOpenConnections`, and `poolingDisabledObservedOpenConnections` (Int64 counts). `null` only for a stored snapshot without this observation. |
| `sqliteAllocatorAvailable` | Whether the SQLite raw provider was available at capture. If false, both allocator byte counters are `null`, not zero. |
| `sqliteAllocatorCurrentBytes` | Current bytes reported by the current SQLite native library allocator, as an Int64; `null` when unavailable. An available zero is valid. |
| `sqliteAllocatorPeakBytes` | Peak allocator bytes since the native library's last high-water reset, as an Int64, read without resetting; `null` when unavailable. |
| `unattributedPrivateBytesAboveLastGcCommitment` | `max(0, privateMemoryBytes - gcCommittedBytes)`. The process and last-GC measurements are not atomic or necessarily contemporaneous. This difference does not identify native allocations, SQLite caches, or retained transcripts. |

`gcCommittedBytes` and the other GC memory values describe the last collection, not current
allocation ownership. `gcGenerations` copies the runtime's `GenerationInfo` slots in their original
order, with sizes and fragmentation on entry to and exit from that collection. Slots are ordinal
identifiers, not generation labels. These readings are not a current live-object count and are not
atomic with current process-private memory. Both endpoints return this additive field; history
preserves the immutable stored readings without resampling GC. No additional sampling timer or
collection is introduced. See the [.NET 10 GC memory information source](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/GCMemoryInfo.cs)
for the five-slot and before/after field contract.

`lastGcCollection` comes from the same `GCMemoryInfo` sample as `gcCollectionIndex` and
`gcGenerations`. `generation` identifies the collected generation, including younger generations;
`concurrent` identifies a background GC. The pinned-object and ready-for-finalization counts are
what that collection observed, not a current pinned-object population, live-object census, or
finalization queue size. An available zero count is distinct from a missing (`null`) observation.
`compacted` identifies a compacting GC but does not prove that process-private memory was reclaimed
or returned to the operating system. Both endpoints preserve the immutable observation; history
mapping does not resample GC. These fields help interpret collection and fragmentation readings,
not identify the cause of retained memory. See the [.NET GC collection characteristics](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/GCMemoryInfo.cs).

Capture does not force a collection. The pressure percentage and level
continue to use GC commitment; the extra fields do not change alert thresholds or establish a
safe memory bound. Use repeated samples and allocation profiling to investigate a peak.

`sqliteConnections` is a coherent process-local observation captured under one lock, not an
inventory of native handles. It excludes idle pooled native connections, connections that bypass
the shared factory/policy, and other processes. Pooling counts describe the connection-string
setting at entry into Open, not whether a particular database is actually pooled. An already-open
connection begins observation as one open transition when attached. Open events are counted
before open policy runs, including a policy failure or unavailable native handle; a later observed
close/dispose balances them. Opens failing before an Open event are excluded. An abandoned open
connection with no observed close cannot be reconciled by garbage collection, so the current count
means observed opens not yet balanced by observed closes, not guaranteed currently live resources.
Peak and transition counts cover the process lifetime, not the history window. Both endpoints
preserve stored observations; reading history does not resample connections. No path, connection
string, provider initialization, extra database query, pool clearing, or cache-policy change is
introduced. These counts do not attribute the process-private memory gap or establish a safe bound.

SQLite allocator counters cover only the current SQLite native library's allocator, not all
SQLite mappings or page-cache memory, connection counts, or all process-native allocations.
They do not establish that SQLite owns the private-minus-GC gap. Current and peak are separate,
non-atomic reads; the peak is not scoped to the history window. Capture does not
initialize or change the SQLite provider, open a database, release memory, or reset the peak.
Both memory-pressure endpoints expose these fields; history returns the stored readings without
resampling SQLite. These counters include SQLite allocator overhead but exclude underlying
system-allocator overhead. SQLite memory-status collection can be disabled by its build or
configuration; an available zero does not prove the absence of SQLite allocations. The sampler
does not enable memory-status collection or change library configuration. See the SQLite
[allocator statistics](https://www.sqlite.org/c3ref/memory_highwater.html) and
[memory-status configuration](https://www.sqlite.org/c3ref/c_config_covering_index_scan.html#sqliteconfigmemstatus)
contracts.

```json
{
  "capturedAt": "2026-08-16T09:00:00Z",
  "workingSetBytes": 612368384,
  "gcCommittedBytes": 402653184,
  "totalAvailableBytes": 8589934592,
  "gen0Collections": 812,
  "gen1Collections": 190,
  "gen2Collections": 12,
  "pressurePercent": 7.1,
  "workingSetReadable": "584 MB",
  "gcCommittedReadable": "384 MB",
  "totalAvailableReadable": "8 GB",
  "level": "Normal",
  "guidance": "No action required."
}
```

```http
GET /api/diagnostics/memory-pressure/history?count=10
```

Returns recent snapshots for trend analysis in the same per-snapshot shape. `count` is clamped to
`1-100` and defaults to `10`. Both routes return `404` when memory pressure monitoring is not
enabled.

---

### Diagnostics: Active Loops

```http
GET /api/diagnostics/loops
```

Returns agent loop concurrency metrics for capacity monitoring.

```json
{ "activeCount": 2, "peakCount": 9, "totalCompleted": 1483 }
```

Returns `404` when active loop tracking is not enabled.

---

## Error Handling

### Error Response Format

All error responses follow a standard format:

```json
{
  "error": "unauthenticated",
  "message": "API key is missing or invalid."
}
```

**Note:** Controller-level errors may return a simplified format:

```json
{
  "error": "Agent not found"
}
```

### Common Status Codes

| Code | Meaning |
|------|---------|
| 200 | Success |
| 201 | Created |
| 202 | Accepted (async operation queued) |
| 204 | No Content (success with no body) |
| 400 | Bad Request (invalid input) |
| 401 | Unauthorized (missing/invalid API key) |
| 404 | Not Found |
| 409 | Conflict (duplicate name, state mismatch) |
| 429 | Too Many Requests (rate limit exceeded or agent concurrency limit) |
| 500 | Internal Server Error |

### Error Codes

| Code | HTTP | Meaning |
|------|------|---------|
| INVALID_INPUT | 400 | Missing or invalid field |
| AGENT_NOT_FOUND | 404 | Agent does not exist |
| DUPLICATE_AGENT | 409 | Agent name already exists |
| SESSION_NOT_FOUND | 404 | Session does not exist |
| UNAUTHORIZED | 401 | Invalid or missing API key |
| CONCURRENCY_LIMIT | 429 | Agent concurrency limit exceeded |
| RATE_LIMITED | 429 | Per-client request rate limit exceeded |
| STATE_CONFLICT | 409 | Invalid state transition (e.g., suspend non-active session) |
| INTERNAL_ERROR | 500 | Server error |

---

## Tools Auto-Registration & DisallowedTools

### Internal Tools

Every agent automatically gets the following tools by default:

| Tool | Purpose | Default Status | Can Disable |
|------|---------|-----------------|------------|
| `filesystem` | Read/write files on disk | Enabled | Yes |
| `web_fetch` | Fetch content from URLs | Enabled | Yes |
| `send_message` | Send messages via channels | Enabled | Yes |
| `cron` | Schedule periodic tasks | Enabled | Yes |
| `get_datetime` | Get current UTC and timezone-aware local date/time | Enabled | Yes |
| `shell` | Execute shell commands | Enabled | Yes |

### Disabling Tools

To disable specific tools for an agent, add them to the `disallowedTools` array:

**Config Example:**
```json
{
  "BotNexus": {
    "Agents": {
      "Named": {
        "secure-agent": {
          "DisallowedTools": ["shell", "filesystem"]
        }
      }
    }
  }
}
```

**API Example:**
```bash
curl -X POST http://localhost:5005/api/agents \
  -H "X-Api-Key: your-api-key" \
  -H "Content-Type: application/json" \
  -d '{
    "agentId": "secure-agent",
    "displayName": "Secure Agent",
    "modelId": "gpt-4.1",
    "apiProvider": "copilot"
  }'
```

---

## Model Selector & Nullable Parameters

### Using Model Selector in WebUI

1. Open a session in the WebUI
2. Look for the **"Model:"** dropdown at the top
3. Select a model from the dropdown (or leave it blank for default)
4. Send a message — the selected model will be used for that request

### Nullable MaxTokens & Temperature

If `maxTokens` or `temperature` are not specified (null), the provider uses its own defaults:

```json
{
  "name": "my-agent",
  "model": "gpt-4o",
  "provider": "openai",
  "maxTokens": null,      // Provider uses OpenAI default
  "temperature": null     // Provider uses OpenAI default
}
```

**Fallback Order:**
1. Agent-specific setting (if set)
2. Default agent config (if set)
3. Provider's default setting

---

## Configuration & Backups

### Configuration shape

Use `botnexus config get`, `botnexus config set`, and the purpose-built provider and agent commands to manage platform settings. These commands work with both JSON-backed and SQLite-backed homes. The following JSON documents the configuration shape used by the API and by legacy JSON-backed installations:

```json
{
  "gateway": {
    "listenUrl": "http://localhost:5005",
    "defaultAgentId": "assistant"
  },
  "agents": {
    "my-agent": {
      "provider": "openai",
      "model": "gpt-4.1",
      "isolationStrategy": "in-process",
      "enabled": true
    }
  },
  "providers": {
    "openai": {
      "apiKey": "sk-...",
      "baseUrl": "https://api.openai.com/v1",
      "defaultModel": "gpt-4.1"
    }
  }
}
```

### Config Backups & Audit Logging

- **Automatic Backups:** Every config write creates `config.json.bak`
- **Token Logging:** OAuth token operations are logged with WARNING level
- **Model Logging:** The actual model used (resolved from config or provider default) is logged per provider call

Example log output:
```text
[Information] Calling provider OpenAiProvider for agent my-agent, model=gpt-4o, contextWindowTokens=128000
[Information] Provider OpenAiProvider responded in 1234ms
[Warning] OAuth token saved for provider 'copilot' at ~/.botnexus/tokens/copilot.json. Expires at 2026-02-15T10:30:00Z
```

---

## WebUI Features

### Command Palette

Type `/` in the chat input to open the command palette:

- `/help` — Show available commands and their descriptions
- `/reset` — Reset the current conversation session
- `/status` — Show system status and last heartbeat time
- `/models` — List all available models by provider (alias: `/model`)

**Usage:**
1. Type `/hel` in the chat input
2. Palette shows matching commands
3. Press Tab/Enter or click to select
4. Command is inserted into the input

### Tool Call Visibility Toggle

Use the **🔧 Tools** toggle in the toolbar to show/hide tool calls in the chat.

- **Enabled:** Tool calls are shown as collapsible summaries
- **Disabled:** Tool calls are hidden (arguments still processed normally)

Each tool call shows:
- Tool name (e.g., "filesystem")
- Action performed (e.g., "read_file")
- Arguments preview (truncated to 80 chars)
- Click to expand full details in a modal

---

## Loop Detection & Iteration Limits

### Platform configuration boundary

`MaxToolIterations` and `MaxRepeatedToolCalls` are not settings on the platform's
[`AgentDefinitionConfig`](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Configuration/PlatformConfig.cs)
or the agent-core [`AgentLoopConfig`](https://github.com/Sytone/botnexus/blob/main/src/agent/BotNexus.Agent.Core/Configuration/AgentLoopConfig.cs).
The `MaxToolIterations` property in the standalone
[`CodingAgentConfig` example](https://github.com/Sytone/botnexus/blob/main/examples/BotNexus.CodingAgent/CodingAgentConfig.cs)
is not a platform agent setting. There is no platform binding for `MaxRepeatedToolCalls`.
Do not add these keys or the obsolete `BotNexus/Agents/Named` recipe to platform configuration.

The earlier duplicate-call counter, blocking algorithm, and tuning recommendations described here
were not supported by those source contracts. They must not be relied on as a safety control.
Runtime tool timeouts, pre-tool hooks, and retry settings are distinct mechanisms, not aliases for
a universal tool-iteration limit or an identical-arguments call counter.

### Separate delegated turn budgets

These options apply to delegated work, not all tool calls in a normal agent run:

| Source contract | Scope |
|---|---|
| [`SubAgentOptions.DefaultMaxTurns` and `MaxTurnsCeiling`](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Configuration/SubAgentOptions.cs) | Default turn budget and requested-turn ceiling for sub-agent runs. |
| [`AgentExchangeOptions.MaxTurnsCeiling`](https://github.com/Sytone/botnexus/blob/main/src/gateway/BotNexus.Gateway.Configuration/AgentExchangeOptions.cs) | Upper bound on back-and-forth turns within a single `agent_converse` invocation. |

Neither contract establishes a platform-wide duplicate-tool-call guard. Consult the owning source
and the specific delegation surface rather than translating the retired knobs into similarly named settings.

---

## Secrets

A write-only REST surface over the [file-backed secrets directory](./features/file-backed-secrets)
(#3528). Each secret is one file under `~/.botnexus/secrets/`: the file name is the key, the file
content is the value.

**There is deliberately no read-by-key action.** That is the feature, not a gap. The
`ConfigSecretMerge` scheme used for schema-declared secrets has to keep a read/restore channel
open so a redacted `***` can round-trip back to the real value on save; this store has no such
channel. An architecture test asserts by reflection that no action here returns secret content, so
a future refactor cannot quietly turn a documented security property into a convenience feature.
Recovering a forgotten value requires filesystem access on the gateway host.

Keys must match `^[A-Za-z0-9._-]{1,128}$`; `.` and `..` are rejected outright. The charset is an
allowlist, so `/`, `\` and `:` are not merely filtered but unrepresentable - a directory
separator, a traversal segment and a drive-qualified path cannot be expressed. A rejected key
writes nothing, anywhere.

### GET /api/secrets

**Description:** Lists stored secret keys with their timestamps and size, ordered by key. Every
field is derived from the file name or its filesystem metadata - never from the file's content.
There is no value, no prefix, no masked form (a mask leaks the length) and no hash (a hash is an
offline-guessable oracle for a short secret).

**Response:** `200 OK` with an array of secret descriptors.

### PUT /api/secrets/{key}

**Description:** Creates a secret, or overwrites an existing one wholesale. No part of the previous
value is read, returned, or merged, so the caller must supply the complete new value.

**Request body:** `{ "value": "<complete new value>" }`

**Response:** `200 OK` with the written secret's descriptor.

| Status | Condition |
|--------|-----------|
| `400 Bad Request` | No body was supplied, or the key does not match the permitted charset. |

The key is written to the log; the value never is.

### DELETE /api/secrets/{key}

**Description:** Deletes the secret file. The key stops appearing in the list immediately.

| Status | Condition |
|--------|-----------|
| `204 No Content` | Deleted. |
| `404 Not Found` | No secret with that key exists. |
| `400 Bad Request` | The key does not match the permitted charset. |

> Secrets are files, not configuration. They do not appear in `GET /api/config`, they are not
> copied into the config backup set, and they are not part of the config revision digest - so
> nothing about a secret can leak through the config document. They are protected by owner-only
> filesystem permissions and are **not** encrypted at rest.

---

## Webhooks

Webhooks let external systems deliver a message to an agent over signed HTTP. All
routes live under `/api/webhooks`. This section is a summary; see the full
[Webhooks API reference](api/webhooks.md) and the [Webhooks guide](guides/webhooks.md)
for concepts, response modes, and worked HMAC signing examples.

### Registration management

| Method & path | Description |
|---------------|-------------|
| POST /api/webhooks/registrations | Create a registration. Returns the secret **once**. |
| GET /api/webhooks/registrations/{webhookId} | Get a registration (no secret). |
| GET /api/webhooks/registrations | List registrations (optional ?agentId=). |
| PUT /api/webhooks/registrations/{webhookId} | Update label / enabled / default response mode. |
| DELETE /api/webhooks/registrations/{webhookId} | Delete a registration (204). |
| GET /api/webhooks/runs/{runId} | Poll a run's status. |
| GET /api/webhooks/registrations/{webhookId}/runs | List recent runs (?limit=, 1–100, default 20). |

### Inbound delivery

```http
POST /api/webhooks/{agentId}/{webhookId}
X-BotNexus-Signature-256: sha256=<hex>
```

Body: `{ "message": string, "responseMode": "async"|"sync"|"callback"|null,
"agentAction": bool|null, "callbackUrl": string|null }`.

- **async** (default): 202 + Location poll URL; agent runs in background.
- **sync**: 200 with the inline response when the run record is `Completed`; 503 if execution returns without a completed run. Caught queue-timeout or cancellation paths, when the caller has not cancelled, mark the run timed out and return 202 with a Location poll URL. Poll that URL: 202 is not proof of execution or continued background processing, and a queued request may never have been dispatched. Admission can be rejected before waiting. The handler requests cancellation after 120 seconds and links caller/shutdown cancellation; this is not a guarantee that processing stops at exactly 120 seconds. Caller cancellation is not handled by those 202 catches.
- **callback**: 202; result POSTed to callbackUrl on completion.

The signature is sha256= + lowercase hex of HMAC-SHA256(secret, rawBody). An
invalid or missing signature returns 401 { "error": "Invalid signature." }.

---

## Real-Time Streaming (SignalR Hub)

Real-time agent interaction uses the SignalR hub at `/hub/gateway`. There is no raw WebSocket endpoint -- all streaming goes through ASP.NET Core SignalR.

**Hub URL:**
```text
http://localhost:5005/hub/gateway
```

**Transport:** SignalR negotiation (WebSocket / Server-Sent Events / Long Polling as available).

**Authentication:** See [Authentication](#authentication) for gateway API-key middleware rules, including the optional [no-key Origin guard](#no-key-development-mode). Separately, `GatewayHub` applies the `SignalRHubAuth` authorization policy: registered authentication schemes require an authenticated user; with no schemes, that hub requirement permits anonymous callers. No configured API keys alone is not a guarantee that a connection is allowed. See [SignalR authorization](./api/signalr.md#authorization) for the hub policy and per-method scope guards.

For the full hub method contract (client-to-server invocations and server-to-client events), see the [SignalR Hub Contract](./signalr-hub-contract.md).

---
## See Also

- [Developer Guide](getting-started-dev.md) — Local development setup and workflow
- [Configuration Guide](configuration.md) — Detailed configuration options
- [Getting Started](getting-started.md) — Quick start guide
- [Extension Development](extension-development.md) — Build custom tools and providers
