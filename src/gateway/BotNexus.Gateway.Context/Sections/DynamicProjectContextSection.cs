using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the DynamicProjectContext section's content and source dependencies.</summary>
public sealed class DynamicProjectContextSection() : ContextSection(
    "dynamic-project-context", "Dynamic project context", 210, ContextPlacement.Conversation,
    owner: "agent-owner", scope: ContextScope.Conversation, kind: ContextKind.Context)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) =>
        FileDependencies(GetGatewayData(context).DynamicContextFiles
                .Where(static file => ContextFileOrdering.GetPlacement(file) != ContextPlacement.Memory).ToList())
            .Append((GetGatewayData(context).StableContextFiles.Count > 0).ToString()).ToList();
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return RenderFiles(
            data.DynamicContextFiles.Where(static file => ContextFileOrdering.GetPlacement(file) != ContextPlacement.Memory).ToList(),
            data.StableContextFiles.Count > 0 ? "# Dynamic Project Context" : "# Project Context",
            dynamic: true);
    }
}
