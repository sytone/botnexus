using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Reasoning section's content and source dependencies.</summary>
public sealed class ReasoningSection() : ContextSection("reasoning", "Reasoning transport", 170, ContextPlacement.Capability)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.ReasoningTagHint.ToString()];
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => GetGatewayData(context).Parameters.ReasoningTagHint;
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
        => ["## Reasoning Format", BuildReasoningHint(), string.Empty];

    private static string BuildReasoningHint()
    {
        return string.Join(" ", new[]
        {
            "ALL internal reasoning MUST be inside <think>...</think>.",
            "Do not output any analysis outside <think>.",
            "Format every reply as <think>...</think> then <final>...</final>, with no other text.",
            "Only the final user-visible reply may appear inside <final>.",
            "Only text inside <final> is shown to the user; everything else is discarded and never seen by the user.",
            "Example:",
            "<think>Short internal reasoning.</think>",
            "<final>Hey there! What would you like to do next?</final>"
        });
    }
}
