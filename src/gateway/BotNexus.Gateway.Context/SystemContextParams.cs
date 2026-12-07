using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context;

public enum SystemContextMode
{
    Full,
    Minimal,
    None
}

/// <param name="RunStartedAt">
/// Start of the current recurring run, when the conversation is driven by one (cron). Lets the todo
/// section separate this run's agenda from earlier runs' minutes (#2984). <c>null</c> for every
/// interactive caller, which preserves the original rendering exactly.
/// </param>
public sealed record ConversationContext(string ConversationId, string Title, string? Purpose, string? Instructions = null, string? Todo = null, DateTimeOffset? RunStartedAt = null);

public sealed record SystemContextParams
{
    public required string WorkspaceDir { get; init; }
    public string? ExtraSystemContext { get; init; }
    public IReadOnlyList<string>? ToolNames { get; init; }
    public string? UserTimezone { get; init; }
    public IReadOnlyList<ContextFile>? ContextFiles { get; init; }
    public string? HeartbeatPrompt { get; init; }
    public string? DocsPath { get; init; }
    public IReadOnlyList<string>? WorkspaceNotes { get; init; }
    public string? TtsHint { get; init; }
    public SystemContextMode SystemContextMode { get; init; } = SystemContextMode.Full;
    public ContextRuntimeInfo? Runtime { get; init; }
    public IReadOnlyList<string>? ModelAliasLines { get; init; }
    public string? OwnerIdentity { get; init; }
    public bool ReasoningTagHint { get; init; }
    public string? ReasoningLevel { get; init; }
    public string? MemoryContextInjection { get; init; }

    /// <summary>
    /// Whether the conversation this prompt serves is owner-private or shared with non-owner
    /// participants (issue #2846). Defaults to <see cref="ConversationScope.Private"/> so every
    /// existing caller renders an unchanged prompt. <see cref="ConversationScope.Shared"/>
    /// suppresses the memory-write guidance block, which would otherwise instruct the agent to
    /// consult and write owner-private memory that is not in its context.
    /// </summary>
    public ConversationScope Scope { get; init; } = ConversationScope.Private;
    public ConversationContext? ConversationContext { get; init; }

    /// <summary>
    /// Prompt contributors resolved from the host container (#3667). Empty for every caller that
    /// does not supply them, which renders an identical prompt to the pre-#3667 behaviour.
    /// </summary>
    /// <remarks>
    /// This is the seam that makes <see cref="IContextContributor"/> reachable from production at
    /// all. Before #3667 the builder composed its pipeline exclusively from
    /// <c>Add(IContextSection)</c>, so a contributor registered in DI was constructed and silently
    /// ignored. Threading them as a parameter rather than resolving DI inside the builder keeps
    /// <c>SystemContextBuilder</c> a static pure function of its inputs, which is what its ~40
    /// snapshot tests depend on.
    /// </remarks>
    public IReadOnlyList<IContextContributor>? ContextContributors { get; init; }

    /// <summary>Handle-local rendered snapshot cache; never an application-global private-content cache.</summary>
    public ContextSnapshotCache? SnapshotCache { get; init; }

    /// <summary>Resolved hook blocks participate in the same ordered composition as other producers.</summary>
    public IReadOnlyList<ContextContribution> HookContributions { get; init; } = [];
}
