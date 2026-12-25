using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Time section's content and source dependencies.</summary>
public sealed class TimeSection() : ContextSection(
    "time-zone", "Time zone", 120, ContextPlacement.Agent,
    owner: "agent-owner", scope: ContextScope.Agent, kind: ContextKind.Preference)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.UserTimezone];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.Parameters.UserTimezone);
    }

    /// <summary>Renders the Time block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(string? userTimezone)
    {
        if (string.IsNullOrWhiteSpace(userTimezone))
            return [];

        return ["## Current Date & Time", $"Time zone: {userTimezone.Trim()}", ""];
    }
}
