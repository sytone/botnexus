using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Messaging section's content and source dependencies.</summary>
public sealed class MessagingSection() : ContextSection("messaging", "Messaging", 150, ContextPlacement.Capability, "messaging")
{
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal, data.NormalizedTools, data.RuntimeChannel, data.InlineButtonsEnabled);
    }

    private const string SilentReplyToken = "NO_REPLY";

    /// <summary>Renders the Messaging block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(
        bool isMinimal,
        IReadOnlySet<string> availableTools,
        string? runtimeChannel,
        bool inlineButtonsEnabled)
    {
        if (isMinimal)
            return [];

        var lines = new List<string>
        {
            "- Reply in current session → automatically routes to the source channel (Signal, Telegram, etc.)",
            "- Cross-session messaging → use sessions_send(sessionKey, message)",
            "- Sub-agent orchestration: use spawn_subagent, list_subagents, and manage_subagent (status/wait/kill/result/history); live steering is unsupported",
            $"- Runtime-generated completion events may ask for a user update. Rewrite those in your normal assistant voice and send the update (do not forward raw internal metadata or default to {SilentReplyToken}).",
            "- LLM requests must use BotNexus platform LLM providers, not direct calls to external LLM provider APIs. Skills, agents, and scripts may use the BotNexus API to automate interactions.",
            "- Separately user-authorized SMS, iMessage, or email integrations are not LLM-provider messaging; use available sanctioned integration tools or the BotNexus API where supported, subject to security safeguards, recipient and message authorization, credentials, and verification of delivery."
        };

        if (availableTools.Contains("conversation"))
        {
            // #2938: this list previously routed only to sessions_send and subagents, i.e. away from
            // conversations, reinforcing the single-conversation model the <conversations> section
            // corrects. Insert the cross-reference next to the other routing choices.
            lines.Insert(2, "- Another of your own conversations → use the `conversation` tool (`new` to start one, `message` to speak into it, `list` to see them); see <conversations>.");
        }

        if (availableTools.Contains("message"))
        {
            lines.Add(string.Empty);
            lines.Add("### message tool");
            lines.Add("- Use `message` for proactive sends + channel actions (polls, reactions, etc.).");
            lines.Add("- For `action=send`, include `to` and `message`.");
            lines.Add("- If multiple channels are configured, pass `channel` (discord|signal|slack|telegram|webchat).");
            lines.Add($"- If you use `message` (`action=send`) to deliver your user-visible reply, respond with ONLY: {SilentReplyToken} (avoid duplicate replies).");
            lines.Add(inlineButtonsEnabled
                ? "- Inline buttons supported. Use `action=send` with `buttons=[[{text,callback_data,style?}]]`; `style` can be `primary`, `success`, or `danger`."
                : !string.IsNullOrWhiteSpace(runtimeChannel)
                    ? $"- Inline buttons not enabled for {runtimeChannel}. If you need them, ask to set {runtimeChannel}.capabilities.inlineButtons (\"dm\"|\"group\"|\"all\"|\"allowlist\")."
                    : string.Empty);
        }

        lines.Add(string.Empty);
        return lines.Where(static line => !string.IsNullOrWhiteSpace(line)).ToList();
    }
}
