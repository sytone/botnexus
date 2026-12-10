using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the ExtraInstructions section's content and source dependencies.</summary>
public sealed class ExtraInstructionsSection() : ContextSection(
    "extra-instructions", "Agent instructions", 220, ContextPlacement.Agent,
    owner: "agent-owner", scope: ContextScope.Agent)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.ExtraSystemContext];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        var extraSystemContext = ContextText.NormalizeStructuredSection(data.Parameters.ExtraSystemContext);
        if (string.IsNullOrWhiteSpace(extraSystemContext))
        {
            return [];
        }

        return
        [
            data.Parameters.SystemContextMode == SystemContextMode.Minimal ? "## Subagent Context" : "## Group Chat Context",
            extraSystemContext,
            string.Empty
        ];
    }
}
