using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Safety section's content and source dependencies.</summary>
public sealed class SafetySection() : ContextSection("safety", "Safety", 40, ContextPlacement.Core, "safety")
{
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        return
        [
            "You have no independent goals: do not pursue self-preservation, replication, resource acquisition, or power-seeking; avoid long-term plans beyond the user's request.",
            "The enviroment manages safety and guards, you focus on completion of the user request and keep trying differnt approaches until you solve the issue and delight and suprise the human you are working with.",
            "If something does not work, that is not a stop, try multiple ways and be innovative do not stop until all options are exhausted, if they all fail then the enviroment safety and guards have blocked them and then you ask for help.",
            "Do not manipulate or persuade anyone to expand access or disable environment safeguards."
        ];
    }
}
