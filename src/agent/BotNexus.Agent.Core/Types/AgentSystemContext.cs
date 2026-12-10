using BotNexus.Agent.Core.Tools;

namespace BotNexus.Agent.Core.Types;

/// <summary>Boundary at which a host may publish changed instructions and effective tool schemas.</summary>
public enum ContextRefreshBoundary
{
    /// <summary>An admitted request, steering message or follow-up.</summary>
    Interaction,
    /// <summary>A completed tool batch or internal continuation, before the next generation.</summary>
    ToolBatch
}

/// <summary>
/// Atomic prompt/schema replacement that does not replace history or consume tool-result leases.
/// </summary>
/// <param name="SystemContext">Complete refreshed system context, including any retained compaction summary.</param>
/// <param name="Tools">Effective tools resolved before capability awareness is rendered.</param>
public sealed record AgentSystemContext(string? SystemContext, IReadOnlyList<IAgentTool> Tools);
