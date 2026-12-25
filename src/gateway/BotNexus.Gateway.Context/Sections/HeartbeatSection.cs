using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Heartbeat section's content and source dependencies.</summary>
public sealed class HeartbeatSection() : ContextSection(
    "heartbeat", "Heartbeat mode", 230, ContextPlacement.Conversation,
    owner: "operator", scope: ContextScope.Conversation)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.HeartbeatPrompt];
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => !context.IsMinimal;
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        var heartbeatPrompt = ContextText.NormalizeStructuredSection(data.Parameters.HeartbeatPrompt);
        if (string.IsNullOrWhiteSpace(heartbeatPrompt))
        {
            return [];
        }

        return
        [
            "## Heartbeats",
            $"Heartbeat prompt: {heartbeatPrompt}",
            "If you receive a heartbeat poll (a user message matching the heartbeat prompt above), and there is nothing that needs attention, reply exactly:",
            "HEARTBEAT_OK",
            "BotNexus treats a leading/trailing \"HEARTBEAT_OK\" as a heartbeat ack (and may discard it).",
            "If something needs attention, do NOT include \"HEARTBEAT_OK\"; reply with the alert text instead.",
            ""
        ];
    }
}
