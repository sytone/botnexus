using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Runtime section's content and source dependencies.</summary>
public sealed class RuntimeSection() : ContextSection(
    "runtime", "Effective runtime", 240, ContextPlacement.Runtime, "runtime",
    owner: "runtime", scope: ContextScope.Session, kind: ContextKind.Context)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => Build(context);
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        List<string> lines =
        [
            RuntimeLineFormatter.RuntimeContextBeginDelimiter,
            RuntimeLineFormatter.BuildRuntimeLine(data.Parameters.Runtime)
        ];

        // #2874: the old wording described an off|on|stream reasoning DISPLAY mode that no code
        // implements - the client's thinking visibility is a bool defaulting to true applied as a
        // CSS filter, and /reasoning is a per-conversation thinking-LEVEL override, not a toggle.
        // Report only the resolved level, and omit the subject entirely when it is unresolvable.
        var reasoningLevel = data.Parameters.ReasoningLevel;
        if (!string.IsNullOrWhiteSpace(reasoningLevel) &&
            !string.Equals(reasoningLevel, "off", StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"Reasoning: thinking level {reasoningLevel.Trim()} (per-conversation override: /reasoning <minimal|low|medium|high|xhigh|max> or /reasoning clear).");
        }

        lines.Add(RuntimeLineFormatter.RuntimeContextEndDelimiter);
        return lines;
    }
}
