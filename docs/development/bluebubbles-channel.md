# Integrate the BlueBubbles channel

This reference is for developers and installation administrators connecting a
Mac-hosted BlueBubbles server to BotNexus. For everyday use, see
[Text agents through BlueBubbles](../user-guide/channels/bluebubbles.md).

## Deployment and configuration

Build `src/extensions/BotNexus.Extensions.Channels.BlueBubbles` and deploy its
output and `botnexus-extension.json` as a flat extension folder using the
[extension deployment conventions](../extension-development.md).
The manifest declares `channel` and `endpoint-contributor`; the loader discovers
both implementations. No BlueBubbles process runs on the gateway host.

The adapter binds only `gateway.extensions.botnexus-bluebubbles` from the central
`IConfiguration` pipeline, using `LateBoundChannelOptions`. It does not open
configuration files or select a backend. The following is a **configuration
shape**, not an instruction to edit a JSON projection:

```json
{
  "gateway": {
    "extensions": {
      "botnexus-bluebubbles": {
        "serverUrl": "https://mac.example.net",
        "password": "<BlueBubbles server password>",
        "webhookSecret": "<separate random secret, at least 32 characters>",
        "agentId": "assistant",
        "allowedChatGuids": ["iMessage;-;+15555550100"],
        "allowedSenders": ["+15555550100"]
      }
    }
  }
}
```

Use the canonical CLI/API writer or supported editor to persist these values.
`agentId` is optional: absent means normal binding/default routing. Every other
field is required. Server URLs must be HTTP(S), without embedded credentials,
query strings or fragments. Webhook secrets must be 32 to 1,024 characters.
Use HTTPS outside a trusted private network.
Chats are matched exactly; sender handles are matched case-insensitively.
Both allow-lists apply to incoming messages; the chat allow-list also applies
to outbound delivery. When the adapter binds its extension bag directly, each
allow-list takes its entries only from the highest-precedence configuration
provider that defines it. Standard binding merges list indices across providers,
so a shorter or empty list in `config.sqlite` would otherwise keep stale
trailing entries from a lower-precedence `config.json` projection. An explicitly
empty authoritative list fails startup validation.

Manifest-marked sensitive settings (`password`, `webhookSecret`) are not yet
redacted by the config API, like other extension secrets; see
[#5269](https://github.com/sytone/botnexus/issues/5269).

## Register the webhook on the Mac

In BlueBubbles Server's webhook settings, register only the **new-message** event:

```text
https://gateway.example.net/bluebubbles/webhook?token=<URL-encoded webhookSecret>
```

BlueBubbles POSTs `{ "type": "new-message", "data": { ... } }`. It supports a
webhook URL, but not a custom authentication header. The extension marks its
`POST /bluebubbles/webhook` endpoint to use its own authentication instead of
the gateway API key. It checks the independent URL token in constant time **before
reading the body**. Other methods and child routes retain gateway authentication.
No gateway API key belongs in this URL.

**Keep the webhook URL secret.** Configure gateway hosting/request logs, reverse
proxies and BlueBubbles diagnostics to omit/redact query strings. BlueBubbles
itself can log registered webhook URLs. The token authenticates the webhook
source; it is not a per-message signature or proof of sender identity.
Do not expose the Mac's BlueBubbles API directly to the internet without an
appropriate private network or authenticated HTTPS boundary.

### Incoming payload and status codes

```json
{
  "type": "new-message",
  "data": {
    "guid": "message-guid",
    "text": "Hello",
    "isFromMe": false,
    "dateCreated": 1700000000000,
    "handle": { "address": "+15555550100" },
    "chats": [{ "guid": "iMessage;-;+15555550100" }],
    "associatedMessageGuid": null,
    "itemType": 0
  }
}
```

The receiver requires an unambiguous single chat, a message GUID, sender handle,
explicit `isFromMe`, and Unix-millisecond timestamp. It ignores self messages,
reactions, system events, updates, and non-text messages. Text accompanying an
attachment is delivered without the attachment. Reactions are recognised by
`associatedMessageType`: numeric tapback codes 2000-3999 or a non-empty string
such as `love` or `-love`. A missing association or `0` (number or string) is a
threaded reply and reaches the agent.

BlueBubbles posts webhooks fire-and-forget with a 15-second timeout and no
retries, so the response status never causes redelivery. Dispatch therefore does
not use the request's cancellation token: an aborted request must not cancel the
agent turn. The message GUID stays in flight until dispatch settles, so a
concurrent duplicate receives 503, and is then recorded as received.

| Status | Meaning |
| --- | --- |
| 200 | Routed, duplicate, or intentionally ignored event. |
| 400 | Invalid JSON or missing/invalid required message fields. |
| 403 | Invalid webhook token or sender/chat outside the allow-lists. |
| 404 | Extension adapter is not loaded. |
| 413 | Body exceeds 65,536 bytes, including chunked bodies. |
| 503 | Adapter is stopped or the message is already being dispatched/capacity is exhausted. |
| 500 | Dispatch failed; it is not recorded as successfully delivered. |

Dispatch uses the existing channel pipeline with `ChannelKey("bluebubbles")`,
the native chat GUID as `ChannelAddress`, and a typed user citizen identity.
The gateway owns conversation binding and agent execution. Duplicate suppression
is bounded and memory-only, not an exactly-once or offline-delivery guarantee.

## Outbound text

The adapter calls BlueBubbles:

```text
POST <serverUrl>/api/v1/message/text?password=<URL-encoded server password>
```

```json
{
  "chatGuid": "iMessage;-;+15555550100",
  "message": "Agent reply",
  "tempGuid": "<fresh UUID>",
  "method": "apple-script"
}
```

AppleScript is intentional: basic texting does not require BlueBubbles' private
API or disabling System Integrity Protection. The request requires both HTTP
success and a 2xx `status` in the response envelope. Transport errors are surfaced
without credential-bearing URLs or response bodies. Redirects are disabled so
the password cannot be forwarded to another host; the adapter owns its HTTP
transport to avoid HTTP-client-factory URL logging.

Only consolidated replies are sent. Runtime-context envelopes are removed using
the shared channel projection helper. The response body is bounded to 65,536
bytes, and the request timeout is 30 seconds. There is no automatic send retry
or delivery-receipt tracking. A reply whose trimmed text is exactly `NO_REPLY`
is a successful no-op, because the blocking gateway path relies on adapters to
suppress deliberately silent turns.

The adapter also implements `IConversationEventSink`, using the shared binding
snapshot routing helper. It projects persisted assistant posts from other
surfaces and execution `Error` events to bound chats, because the gateway
publishes turn failures only as conversation events. Muted/unrelated bindings
and persisted-post origin echoes are excluded. User posts are not echoed. Live
token/message-end events are ignored so consolidated gateway delivery is not
duplicated.

`ask_user` checkpoints are not rendered by the adapter: on streamed turns the
gateway already sends its text fallback prompt to adapters without structured
stream events, and rendering it again would duplicate the question. Two gateway
gaps limit this channel today: blocking turns (which BlueBubbles uses) do not
deliver `ask_user` and numbered text replies are not mapped to choices
([#5270](https://github.com/sytone/botnexus/issues/5270)), and ordinary agent
assistant posts do not yet publish the persisted-item event that cross-surface
projection relies on ([#5271](https://github.com/sytone/botnexus/issues/5271)).

## Verification and operational limits

Channel tests use an injected HTTP handler and fake dispatcher. Configuration
tests use isolated SQLite stores with absent, corrupt and conflicting JSON
projections. Gateway middleware tests pin the exact POST exemption.
In cloud sessions, use the PR's CORE validation; do not launch a local gateway
or test host on a shared machine.

These tests verify the protocol boundary, not a live Mac. After deployment,
exercise an approved iMessage chat and, if configured, an approved SMS chat.
Check both an incoming text and the resulting reply before relying on the
integration. Remove the webhook to stop new incoming messages.

The upstream protocol reference is
[BlueBubbles REST API and webhooks](https://docs.bluebubbles.app/server/developer-guides/rest-api-and-webhooks).
The historical OpenClaw adapter also distinguishes tapbacks by
`associatedMessageType`, not merely by an associated message GUID: a normal
threaded text reply still reaches the agent. Current OpenClaw has
[removed BlueBubbles support](https://github.com/openclaw/openclaw/blob/main/docs/channels/imessage-from-bluebubbles.md)
in favor of its direct iMessage plugin; this extension deliberately retains the
Mac-hosted BlueBubbles REST/webhook transport.
