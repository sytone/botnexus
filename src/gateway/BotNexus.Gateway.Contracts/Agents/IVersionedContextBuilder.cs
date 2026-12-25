using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Gateway.Abstractions.Agents;

/// <summary>Builds isolated prompt sessions that can refresh without recreating the agent or its history.</summary>
public interface IVersionedContextBuilder : IContextBuilder
{
    /// <summary>
    /// Creates handle-local source and rendered snapshot caches. Effective tools must be supplied
    /// after all providers and narrowing overlays have run, never inferred from descriptor allowlists.
    /// </summary>
    IContextPromptSession CreatePromptSession(
        AgentDescriptor descriptor, AgentExecutionContext? executionContext, EffectiveExecutionSettings? effectiveSettings);
}

/// <summary>A single handle's serialized context composition; never shared between agent sessions.</summary>
public interface IContextPromptSession
{
    /// <summary>
    /// Checks source revisions and returns a coherent prompt using the effective schema names.
    /// New interactions re-read files even if filesystem timestamps were preserved.
    /// Failures must propagate instead of serving a stale, success-shaped prompt.
    /// </summary>
    Task<string> BuildAsync(
        IReadOnlyList<string> effectiveToolNames, bool newInteraction, CancellationToken cancellationToken = default);
}
