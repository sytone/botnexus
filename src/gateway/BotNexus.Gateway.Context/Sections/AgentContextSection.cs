using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the AgentContext section's content and source dependencies.</summary>
public sealed class AgentContextSection() : ContextSection(
    "agent-context", "Agent descriptors", 180, ContextPlacement.Agent,
    owner: "agent-owner", scope: ContextScope.Agent)
{
    private static IReadOnlyList<ContextFile> Files(ContextResolutionContext context) =>
        GetGatewayData(context).StableContextFiles.Where(file =>
            ContextFileOrdering.GetPlacement(file) != ContextPlacement.World
            && (!context.IsShared || ContextFileOrdering.GetInstructionBaseName(file.Path) != "user.md")).ToList();
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => FileDependencies(Files(context));
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context) =>
        RenderFiles(Files(context), "# Project Context", dynamic: false);
}
