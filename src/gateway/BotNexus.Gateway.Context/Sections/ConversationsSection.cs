using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Conversations section's content and source dependencies.</summary>
public sealed class ConversationsSection() : ContextSection(
    "conversations", "Conversations", 145, ContextPlacement.Capability, "conversations")
{
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => HasConversationTool(context);
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal, data.NormalizedTools);
    }

    /// <summary>Renders the Conversations block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(bool isMinimal, IReadOnlySet<string> availableTools)
    {
        ArgumentNullException.ThrowIfNull(availableTools);

        if (isMinimal || !availableTools.Contains("conversation"))
            return [];

        return
        [
            "- You can hold many conversations at once. Turns in different conversations are NOT serialised against each other - they run concurrently, so work split across conversations does not queue up.",
            "- You can start one yourself: `conversation new`, and an opening message with `speak_as: user` begins a turn there. No cron job and no sub-agent is needed just to start work.",
            "- `conversation list` (filter by `status`, read title and purpose) shows what you are already doing across your own conversations - use it to avoid duplicate work and to check coverage before starting something new.",
            "- Conversations are durable: they survive session restarts and context compaction, unlike the session-scoped sub-agent registry, which is blind across sessions.",
            "- Every one of your conversations is the SAME agent identity - you. Opening one and speaking into it is not a second agent, and never narrate that work as someone else's. `spawn_subagent` remains the separate-worker primitive.",
            string.Empty
        ];
    }

    private static bool HasConversationTool(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return !data.IsMinimal && data.NormalizedTools.Contains("conversation");
    }
}
