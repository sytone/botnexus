using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Workspace section's content and source dependencies.</summary>
public sealed class WorkspaceSection() : ContextSection(
    "workspace", "Workspace", 90, ContextPlacement.Capability, "workspace")
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) =>
        new string?[] { context.WorkspaceDir, GetGatewayData(context).Parameters.UserTimezone }
            .Concat(GetGatewayData(context).Parameters.WorkspaceNotes ?? []).ToList();
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(data.Parameters.UserTimezone))
            lines.Add("If you need the current date, time, or day of week, run session_status (📊 session_status).");

        lines.Add($"Your working directory is: {data.Parameters.WorkspaceDir}");
        lines.Add("Treat this directory as the single global workspace for file operations unless explicitly instructed otherwise.");
        lines.AddRange((data.Parameters.WorkspaceNotes ?? []).Select(ContextText.NormalizeStructuredSection).Where(static line => !string.IsNullOrWhiteSpace(line)));
        lines.Add(string.Empty);
        return lines;
    }
}
