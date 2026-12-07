using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Cli section's content and source dependencies.</summary>
public sealed class CliSection() : ContextSection("cli", "CLI", 42, ContextPlacement.Capability, "cli")
{
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        return
        [
            "BotNexus is controlled via subcommands. Do not invent commands.",
            "To manage the Gateway daemon service (start/stop/restart):",
            "- botnexus gateway status",
            "- botnexus gateway start",
            "- botnexus gateway stop",
            "- botnexus gateway restart",
            "If unsure, ask the user to run `botnexus help` (or `botnexus gateway --help`) and paste the output."
        ];
    }
}
