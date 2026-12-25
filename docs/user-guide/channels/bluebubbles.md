# Text agents through BlueBubbles

BlueBubbles connects BotNexus to the Messages account on your Mac. You can text an
agent from an approved phone number or email address and receive its reply in the
same iMessage or SMS chat. BotNexus itself can run on Windows or Linux; the
BlueBubbles service must run on a Mac.

## Before you start

- Install [BlueBubbles Server](https://bluebubbles.app/) on your Mac and complete its
  Messages permissions setup. Confirm you can send and receive messages there.
- For SMS, configure text-message forwarding from your iPhone to the Mac.
- Keep the Mac awake and connected. The gateway must reach BlueBubbles, and
  BlueBubbles must reach the gateway.
- Use an existing chat. This extension does not create chats or download attachments.
- Have an agent configured in BotNexus and the `botnexus-bluebubbles` extension
  deployed through your installation's supported extension setup.

**Privacy:** Replies are sent as the Mac's Messages account, not a separate bot
identity. In a group, every participant can see the reply. Only explicitly
approved chats and senders can trigger an agent.

## Configure BotNexus

**CLI method:** In your terminal, set the non-secret settings below. Replace
`assistant`, the example chat GUID, and the example sender with your own values.
A chat GUID is BlueBubbles' identifier for an existing conversation; ask your
installation administrator to obtain it from BlueBubbles.

These commands update live configuration through the canonical writer. Do not
hand-edit a generated JSON projection. SQLite-first configuration cutover is
still in progress; installations without the store retain the platform's legacy
compatibility behavior.

```shell
botnexus config set gateway.extensions.botnexus-bluebubbles.serverUrl https://mac.example.net
botnexus config set gateway.extensions.botnexus-bluebubbles.agentId assistant
botnexus config set gateway.extensions.botnexus-bluebubbles.allowedChatGuids '["iMessage;-;+15555550100"]'
botnexus config set gateway.extensions.botnexus-bluebubbles.allowedSenders '["+15555550100"]'
```

Set `password` to your BlueBubbles server password and `webhookSecret` to a
**different**, randomly generated secret of at least 32 characters under
`gateway.extensions.botnexus-bluebubbles`. There is no BlueBubbles-specific CLI
secret prompt in this version. Ask your installation administrator to use the
supported configuration editor or management API; avoid putting secrets in shell
history or shared logs.

**UI method:** There is no dedicated BlueBubbles setup wizard. If your deployment's
configuration editor can write this extension bag, use it for the same settings.
Otherwise, ask your installation administrator for the supported setup path.

Both allow-lists must contain at least one entry. Each list is read from the
highest-precedence configuration source only, so removing an entry takes effect
even if an older configuration file still lists it. Phone numbers and email handles
must match the identities reported by BlueBubbles. Group members not in
`allowedSenders` cannot trigger the agent even when their chat is approved.

## Connect notifications

Have your administrator register a **new-message** webhook in BlueBubbles,
following the [integration reference](../../development/bluebubbles-channel.md).
It points to the gateway's BlueBubbles receiver and includes your separate
webhook secret. Use HTTPS and keep the URL private: anyone who knows the token
can submit notifications impersonating an approved sender.

Restart the gateway after deploying the extension. Configuration reloads update
the settings of an already loaded channel; changing the webhook secret also
requires updating the registered URL on the Mac.

## Try it

Send this example from an approved sender in an approved chat:

> Reply with a short greeting.

You should receive one complete agent reply in that chat. Then try a task your
agent already has permission and tools to perform, such as:

> Summarize the notes I saved today in three sentences.

These are example requests, not evidence that a particular agent has those tools.
The extension does not grant new tool permissions.

## Limits and troubleshooting

| Symptom | Check |
| --- | --- |
| No channel startup | All required settings are present; both allow-lists are nonempty. |
| Incoming text receives no reply | Mac is awake; webhook is registered; sender and chat match the allow-lists; target agent exists. |
| BlueBubbles reports unauthorized delivery | The registered webhook token matches `webhookSecret`. |
| Agent runs but reply fails | BlueBubbles URL/password and Mac Messages permissions. |
| SMS works differently from iMessage | iPhone forwarding and the exact SMS chat GUID reported by BlueBubbles. |

This version supports text only, not images, attachment-only messages, reactions,
edits, typing indicators, read receipts, or streaming. Messages sent by the Mac
account are ignored to prevent reply loops.
A reply of exactly `NO_REPLY` is treated as a deliberate silent turn and is not
texted. If an agent turn fails, the error message is texted to the approved chat.

Agent questions (`ask_user`) raised during a turn that started from a text
message are not delivered yet, so avoid agents that need interactive questions
on this channel. This is tracked in
[#5270](https://github.com/sytone/botnexus/issues/5270).

BlueBubbles stops waiting for a webhook response after 15 seconds and never
resends it. Long agent turns keep running after that timeout and still reply.

Notifications are best-effort: there is no history catch-up after an outage or
durable inbound queue. Recent duplicate notifications are suppressed in memory
for the last 2,048 successfully dispatched message GUIDs; restart or eviction
ends that protection. Outbound sends have a 30-second timeout and are not retried
automatically because a timed-out send may still have reached Messages.

To stop incoming texting, remove the webhook from BlueBubbles. Already queued
agent work can still reply. To stop the channel entirely, remove its deployed
extension through your installation's supported setup and restart the gateway.
Do not share logs containing webhook URLs or server passwords.
