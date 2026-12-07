using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Canvas section's content and source dependencies.</summary>
public sealed class CanvasSection() : ContextSection("canvas", "Canvas", 155, ContextPlacement.Capability, "canvas")
{
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => HasCanvasTool(context);
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal, data.NormalizedTools);
    }

    /// <summary>Renders the Canvas block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(bool isMinimal, IReadOnlySet<string> availableTools)
    {
        ArgumentNullException.ThrowIfNull(availableTools);

        if (isMinimal || !availableTools.Contains("canvas"))
            return [];

        return
        [
            "The canvas is a rendered HTML panel in the portal, alongside the conversation. It is for output the user LOOKS AT rather than processes.",
            "Use it for: tabular or comparative data (especially sortable/filterable), anything graphable (trends, distributions, dependency or flow diagrams), and forms or choices the user hands back to you.",
            "Do NOT use the canvas for: short prose answers; content the user will grep, diff, or feed to another tool -- a file is the right surface for that; or anything that must outlive the conversation, because canvas state is per-conversation.",
            "The canvas is only visible in the portal. On other channels the reply must still carry the answer -- never respond with only a pointer to a render.",
            ""
        ];
    }

    private static bool HasCanvasTool(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return !data.IsMinimal && data.NormalizedTools.Contains("canvas");
    }
}
