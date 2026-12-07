using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the MemoryContext section's content and source dependencies.</summary>
public sealed class MemoryContextSection() : ContextSection(
    "memory-context", "Selected memory", 0, ContextPlacement.Memory,
    owner: "memory-owner", scope: ContextScope.Agent, kind: ContextKind.Context,
    visibility: ContextVisibility.OwnerPrivate)
{
    private static IReadOnlyList<ContextFile> Files(ContextResolutionContext context) =>
        GetGatewayData(context).DynamicContextFiles.Where(static file => ContextFileOrdering.GetPlacement(file) == ContextPlacement.Memory).ToList();
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => FileDependencies(Files(context));
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context) =>
        RenderFiles(Files(context), "# Memory Context", dynamic: true);
}
