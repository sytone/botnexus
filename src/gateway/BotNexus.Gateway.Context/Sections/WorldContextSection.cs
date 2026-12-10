using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the WorldContext section's content and source dependencies.</summary>
public sealed class WorldContextSection() : ContextSection(
    "world-context", "World guidelines", 180, ContextPlacement.World,
    owner: "operator", scope: ContextScope.World)
{
    private static IReadOnlyList<ContextFile> Files(ContextResolutionContext context) =>
        GetGatewayData(context).StableContextFiles.Where(static file =>
            ContextFileOrdering.GetPlacement(file) == ContextPlacement.World).ToList();
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => FileDependencies(Files(context));
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context) =>
        RenderFiles(Files(context), "# World Context", dynamic: false);
}
