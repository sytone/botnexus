using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Agent Conversation Communication section's content and source dependencies.</summary>
public sealed class MessagingSection() : ContextSection("messaging", "Agent Conversation Communication", 150, ContextPlacement.Capability, "messaging")
{
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal, data.NormalizedTools);
    }

    private const string SilentReplyToken = "NO_REPLY";

    /// <summary>Renders the Agent Conversation Communication block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(
        bool isMinimal,
        IReadOnlySet<string> availableTools)
    {
        if (isMinimal)
            return [];

        var lines = new List<string>
        {
            "- Scope: agent conversation replies, cross-conversation communication, and sub-agent orchestration only.",
            "- All communication is conversation-based. Each conversation manages its own session; do not use session-level communication or session identifiers to route messages.",
            "- Reply in the current conversation → automatically routes to the source chat channel (Signal, Telegram, etc.)",
            "- Sub-agent orchestration: use spawn_subagent, list_subagents, and manage_subagent (status/wait/kill/result/history); live steering is unsupported",
            $"- Runtime-generated completion events may ask for a user update. Rewrite those in your normal assistant voice and send the update (do not forward raw internal metadata or default to {SilentReplyToken}).",
            "- LLM requests must use BotNexus platform LLM providers, not direct calls to external LLM provider APIs. Skills, agents, and scripts may use the BotNexus API to automate interactions.",
            "- Separately user-authorized SMS, iMessage, or email integrations are not LLM-provider messaging; use available sanctioned integration tools or the BotNexus API where supported, subject to security safeguards, recipient and message authorization, credentials, and verification of delivery."
        };

        if (availableTools.Contains("conversation"))
        {
            lines.Insert(3, "- Cross-conversation communication → use the `conversation` tool (`new` to start a conversation, `message` to send into another conversation, `list` to see your conversations). Route by conversation, not session; see <conversations>.");
        }

        lines.Add(string.Empty);
        return lines.Where(static line => !string.IsNullOrWhiteSpace(line)).ToList();
    }
}
