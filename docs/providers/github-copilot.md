# GitHub Copilot Provider

The GitHub Copilot provider connects BotNexus to models available through the GitHub Copilot API. It uses your existing Copilot subscription — no separate API key required. BotNexus supports both the Completions and Responses API paths, and includes dynamic model discovery.

## Prerequisites

- An active GitHub Copilot subscription (Individual, Business, or Enterprise)
- BotNexus CLI for the device-code login and provider diagnostics
- Network access for authorization, token exchange and model requests

GitHub CLI (`gh`) is not required. Its authenticated state is not a BotNexus credential source.

## Configuration

Set the provider on your agent in `config.json`:

```json
{
  "agents": {
    "my-agent": {
      "provider": "github-copilot",
      "model": "claude-sonnet-4"
    }
  }
}
```

`provider` names the model-registry provider instance. `model` is the registered model ID, not an API name. These are platform configuration keys; tool and template contracts can separately use `apiProvider` and `modelId`.

### Accounts, provider instances and the `copilot` alias

The canonical default instance is `github-copilot`. `copilot` is an alias for that default, not a second subscription. Existing named-provider seams support configured Copilot instances for model discovery/routing and the Portal Usage selection. The Usage view isolates account and header observations by the selected instance and credential generation; unknown or unsupported identity is unavailable, never an implicit default-account fallback.

Canonical CLI login and diagnostics still use `github-copilot`; named-instance Usage support does not promise the complete provisioning/feature matrix tracked by [#4192](https://github.com/sytone/botnexus/issues/4192). An instance can sign in to github.com or to a GHE.com tenant; see [GHE.com (data residency) instances](#ghe-com-data-residency-instances). Do not manually craft auth entries or assume that changing an instance name establishes another account. There is no automatic account fallback or subscription rotation.

### Authentication

The gateway's `GatewayAuthManager.GetApiKeyAsync` resolves credentials in this order:

1. A usable BotNexus `auth.json` entry for `github-copilot` takes precedence.
2. Otherwise, resolve `providers.github-copilot.apiKey`, including an `auth:<entry>` reference. Any explicit declaration blocks ambient fallback when it is blank or cannot resolve.
3. Only when no provider credential was declared, try ambient credentials: the first nonblank value of `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, then `GITHUB_TOKEN`.

For stored OAuth credentials, BotNexus refreshes the Copilot session token by re-exchanging the retained GitHub credential directly over HTTP through `CopilotOAuth.RefreshAsync`. It does not invoke `gh` or read GitHub CLI auth state.

The CLI diagnostics have a different entry point: `CopilotCredentialResolver` in `BotNexus.Agent.Providers.Copilot.Cli` loads the `github-copilot` entry from BotNexus `auth.json` in the selected target directory. It does not fall back to gateway provider configuration, environment variables or GitHub CLI auth state. When necessary it refreshes the session token over HTTP and attempts to persist the refreshed credentials. An ambient variable that works for the gateway therefore does not by itself configure these diagnostics.

### CLI Setup

Use BotNexus's device-code login to create the `github-copilot` entry in its `auth.json` store (normally under the BotNexus home directory). `botnexus provider copilot login` is an alias for `botnexus provider setup --provider github-copilot`; follow the displayed authorization URL and code. Rerunning either setup command overwrites the existing `github-copilot` auth entry with the newly authorized account. It does not add another Copilot account. Treat the auth file as a secret and do not commit it.

```bash
# Authorize BotNexus and save its OAuth credentials
botnexus provider copilot login

# Check the stored Copilot authentication, plan, and endpoint
botnexus provider copilot whoami

# List the models your account is entitled to
botnexus provider copilot models
```

`whoami`, `models`, `quota`, and `test` read only the selected instance's auth entry (default `github-copilot`, chosen with `--instance`) in the selected BotNexus home. `whoami` validates account identity, plan and endpoint; `models` projects the discovered catalog into the effective BotNexus model descriptors; `quota` reads its reported quota snapshots; and `test` resolves from that same discovered projection before sending a request. A newly entitled model therefore does not require a BotNexus release before the diagnostic can invoke it. `botnexus provider list` is different: it reports saved provider configuration and does not validate credentials or connectivity.

See the [CLI Reference](../cli-reference.md#provider-copilot) for the full `provider copilot` diagnostic subcommand group (`login`, `whoami`, `models`, `quota`, `test`).

### GHE.com (data residency) instances

GitHub Enterprise Cloud with data residency runs on its own `SUBDOMAIN.ghe.com` host, and its accounts, tokens and Copilot models never use github.com. Bind a named Copilot instance to that host when you sign in:

```bash
botnexus provider copilot login --instance copilot-enterprise --host SUBDOMAIN.ghe.com
botnexus provider copilot whoami --instance copilot-enterprise
botnexus provider copilot models --instance copilot-enterprise
botnexus provider copilot quota  --instance copilot-enterprise
botnexus provider copilot test   --instance copilot-enterprise --model <entitled-model>
```

- **Accepted hosts.** `--host` accepts `github.com` or `SUBDOMAIN.ghe.com`, either as a bare host or as an `https://` origin with no path. Case is normalised. Ports, credentials, paths, query strings, `http://`, the bare `ghe.com` apex and lookalikes such as `acme.ghe.com.evil` are rejected.
- **Where the host is stored.** Login saves the host as `providers.<instance>.host` in configuration and as `host` on the instance's `auth.json` entry. github.com is the default and is not written, so existing configurations and credentials keep their exact shape and meaning.
- **Relogin.** Without `--host`, `login` reuses the instance's saved host. Passing a different host always runs a fresh device-code authorization on the new host; the old host's tokens are never reused. A failed or abandoned login leaves the existing credentials untouched.
- **Fail closed.** If the configured host and the host recorded with the credential differ, the CLI and gateway refuse to use the credential before any token is sent. Sign in again with `login --instance <name>` to repair it.
- **Tenant-only endpoints.** For host `H`, authorization uses `https://H/login/...`, token exchange and user, quota and entitlement reads use `https://api.H/copilot_internal/...`, and model requests use the endpoint advertised by the token exchange only when it is `https://H` or an `https://` subdomain of `H`. When nothing is advertised the default is `https://copilot-api.H`. An endpoint on another tenant, another `*.ghe.com` host or the public `githubcopilot.com` hosts is refused; BotNexus never falls back to the public individual endpoint for a GHE.com instance.
- **Models.** A GHE.com instance advertises only the models its tenant returns from discovery. The public built-in catalogue is not registered for it, and if discovery fails no model is advertised. The interactive login therefore skips default-model selection; use `models` and then set the agent's model.
- **Fusion Standard.** Fusion Standard works for a GHE.com instance when the tenant's Standard tier is enabled. Routing (`POST /auto`) and the selected model's requests go to the tenant's validated endpoint with the tenant's token only.
- **Titles and compaction summaries.** For an agent on a GHE.com instance, conversation titles and compaction summaries use only that instance's models, even if another provider has a model with the same id. If the instance has no suitable model, that step is skipped or fails instead of moving to another provider. Agents on other providers never use a GHE.com instance for these steps. An explicit `summarizationProvider` sets the boundary for compaction.

Limitations:

- Sign-in and host binding are CLI-only. The Portal has no Copilot provisioning UI and does not run the device-code flow. Changing `host` by any other route needs a fresh `login` before the instance works again.
- **Restart after a host change.** The gateway registers each instance's models for the host it had at startup. After `login --host` moves a running instance to another host, requests for that instance are refused with an endpoint validation error, and nothing is sent, until you restart the gateway.
- Provider rate-limit observability attributes only `githubcopilot.com` traffic, so GHE.com requests are not attributed to Copilot there.
- The GHE.com protocol support is tested against an in-memory fake of the documented endpoints. Verify a real tenant with the commands above before relying on it.

## Supported Models

The following examples are a subset of BotNexus's built-in Copilot registrations in `CopilotModelCatalog.RegisterInstance`, which the Copilot provider package contributes per configured instance through `CopilotModelCatalogContributor`. The limits are registry metadata, not a guarantee of account entitlement or current upstream availability.

| Model | API path | Context Window | Max Output Tokens |
|-------|----------|---------------:|------------------:|
| `claude-sonnet-4` | Messages | 216,000 | 16,000 |
| `claude-sonnet-4.5` | Messages | 144,000 | 32,000 |
| `claude-opus-4.5` | Messages | 160,000 | 32,000 |
| `claude-opus-5` | Messages | 200,000 | 64,000 |
| `gpt-4o` | Completions | 128,000 | 4,096 |
| `gpt-4.1` | Completions | 128,000 | 16,384 |
| `gpt-5.6` | Responses | 922,000 | 128,000 |
| `gpt-6-astra` | Responses | 922,000 | 128,000 |
| `gpt-6-luna` | Responses | 922,000 | 128,000 |
| `gpt-6-sol` | Responses | 922,000 | 128,000 |

Run `botnexus provider copilot models` to inspect the catalog returned for your account. An ID absent from this built-in catalog requires a discovered or custom registration before use; absence from the built-ins does not establish upstream unavailability.

## Features

### Dynamic Model Discovery

At gateway startup, BotNexus queries Copilot's `/meta` catalog and overlays discovered conversation models and capabilities onto the built-in registry. Auxiliary cards for decisions, image generation, embeddings, and legacy text completion are not conversation models. They are not registered and do not prevent discovery of the conversation models in the same response. Discovery can add IDs or replace metadata for an existing ID. It is best-effort: failures leave the built-in entries available as a fallback. The CLI discovery command also lets you inspect the account catalog.

### API and transport selection

- **Messages API** — Claude models are accessed via the Messages-compatible path.
- **Completions API** — built-in `gpt-4o`, `gpt-4.1`, Gemini and Grok entries use the Completions path.
- **Responses API** — built-in GPT-5- and GPT-6-family entries use the Responses path for native tool call flow.

The selected model registration determines the API; model family alone is not sufficient.

For Responses models, discovery also records the endpoints advertised for each model. When a model advertises `ws:/responses`, BotNexus uses the WebSocket transport automatically; otherwise it keeps the Server-Sent Events (SSE) path. If the WebSocket fails before producing any semantic output, the provider safely retries over SSE. After output begins, it does not replay the request, avoiding duplicated text or tool calls.

Transport selection is capability-driven and has no user-facing configuration setting.

### Fusion Standard (automatic model selection)

When your account's Copilot **Standard** auto tier is enabled, discovery also registers a synthetic model, `copilot-fusion-standard`. Select it like any other model:

```json
{ "agents": { "my-agent": { "provider": "github-copilot", "model": "copilot-fusion-standard" } } }
```

At the start of each run, BotNexus asks Copilot's router (`POST /auto`, the `balance` tier) to choose a concrete model for the latest user message. It then runs the turn on that model through its normal Messages, Responses or Completions path, attaching the routing session token Copilot returned.

- **Your instance's host only.** Routing uses the instance's own validated Copilot endpoint. For a GHE.com instance that is the tenant endpoint; a public or other-tenant endpoint is refused.
- **Registered models only.** The router's choice must already be registered for the same Copilot instance through discovery. The agent and provider model allowlists must also permit it. Otherwise the run fails before inference.
- **One choice per run.** Every turn in a run uses the same concrete model and session. The next run routes again; BotNexus does not re-route part-way through a run.
- **Fails closed.** A refused or malformed routing response, or a session token that expires mid-run, stops the run with a preparation error. BotNexus never falls back to an unattributed request.
- **Not offered:** the High and Max tiers, and hydrafusion (`/model/fusion`).

`botnexus provider copilot models` lists only concrete models; Fusion Standard appears in the gateway's model registry.

### Client identity

BotNexus identifies itself to Copilot with the same client headers as the GitHub Copilot app: `Copilot-Integration-Id: copilot-developer-app`, `Editor-Version: github/autopilot/<version>`, the app's `copilot/<version>` user agent, and `Copilot-Harness-Id`/`Copilot-Harness-Version`. The identity is fixed in `CopilotClientPolicy` and cannot be configured.

### Conversation recovery after reconnecting

If Copilot rejects a Responses request with a `bad_request` error whose message is `input item ID
does not belong to this connection`, BotNexus retries once over SSE without the saved provider item
IDs. Other failures, such as rate limits that mention the same text, are reported unchanged. This
recovery applies only before the current response produces text, reasoning or tool-call output, and
only while the run's prepared provider binding is still live.

The retry preserves conversation text and completed tool calls and results, including their
call/result links. It retains encrypted reasoning but omits reasoning items that require
server-side identity. Item IDs are removed after any payload customization hook runs, so a hook
cannot reintroduce them. Your saved conversation is not modified, and completed tools are not
executed again. The provider logs the recovery attempt.

If the retry also fails, BotNexus reports the error rather than retrying indefinitely. If output
has already begun, it retains that output and reports the failure without replaying the request.

After a rejection, the gateway remembers the session and sends its later requests without the saved
item IDs from the start, so each turn and tool round does not repeat the failed attempt. If such a
request is still rejected, BotNexus reports the error instead of retrying. The gateway forgets
remembered sessions when it restarts; each affected session then recovers once more.

A Fusion-routed request or retry never goes out without its routing session token: if the run ends
before it is sent, it fails instead.

### Messages stream completion

A Messages response completes only when the stream includes `message_stop`. If the connection ends before that event, BotNexus reports `Copilot streaming error: stream ended before message_stop.` instead of successful completion, even if a stop reason has already arrived. Text already received and the response ID are retained; an unfinished text block does not receive a synthetic end event.

### Context Window

Context and output limits are model-specific; use the named registration rather than a fixed 200K assumption. The table above shows built-in values. Runtime discovery or custom registration may replace those values. The Copilot built-ins do not opt into `SupportsExtendedContextWindow`; do not infer an Anthropic-direct 1M tier from a Claude model name.

### Usage Tracking

BotNexus parses Copilot usage billing snapshots and emits activity tags for observability. Monitor per-agent token consumption through the platform diagnostics.

### Prompt Caching

Copilot supports prompt caching for compatible models. The `<!-- BOTNEXUS_CACHE_BOUNDARY -->` marker is respected.

## Known Limitations

- Model availability varies by Copilot subscription tier
- Rate limits are managed by GitHub — not configurable per-user
- Some models may not support all features (e.g., extended thinking availability depends on the model)
- Built-in limits are fallback metadata; inspect the effective registration after discovery rather than assuming every Claude model has the same context window
- OAuth refresh requires a retained GitHub credential and access to the HTTP token-exchange endpoint, not an installed/authenticated `gh` CLI
- Copilot CLI diagnostics require the BotNexus `auth.json` entry; gateway ambient fallback is not a diagnostic login substitute

## Read quota and activity

**CLI:** `botnexus provider copilot quota` reads quota for the canonical stored account. It does not select a named Portal instance or report gateway-wide scheduled activity.

**Portal:** Open **Usage**, then choose the configured Copilot instance in **Provider account quota**. Account API quota and response-header observations appear separately, with their units and observation times. **Refresh account** requests a throttled refresh; ordinary panel reads do not contact GitHub. Closing the panel stops its polling and cancels panel-owned requests.

Fractional quota values are preserved. Unknown, partial, stale and unlimited states are explicit. The latest header may disagree with the account API; do not add those observations together. Header percentage and count fields are distinct. Neither quota nor local tokens is converted into a bill.

**Observed local activity** is a bounded process-local view of requests, failures and rate-limit-counter-derived burn, not authoritative model-token usage. **Gateway-wide scheduled activity** separately shows retained scheduled-run measurements for the last 24 hours or a calendar UTC day. Its displayed UTC bounds, truncation and per-field coverage explain what is known. Totals include all matching jobs, not only the top-job list. Historical runs lack provider identity, and delegated activity can overlap. Cache-token splits and all-conversation burn are unsupported.

Account-wide quota and gateway-wide activity require admin access. Missing credentials or an unsupported account scope produce unavailable observations, not zero consumption. Header observations are process-local and remain unavailable after restart until another attributed response arrives. This view does not add a polling cron or modify model execution. Developers can read the [Usage API contract](../api/provider-usage.md).
