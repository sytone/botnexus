using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Agent.Core.Tools;

namespace BotNexus.Gateway.Abstractions.Agents;

/// <summary>
/// Contributes runtime tools for a specific agent session during handle creation.
/// This allows extensions to add per-agent tools without compile-time Gateway references.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Shared core and extension contract.</strong> The
/// #3539 platform direction is that built-in capabilities should use the same contracts as
/// extensions, so the extension path cannot rot. Core skills use this contract for tools
/// that depend on per-agent settings and filesystem state.
/// </para>
/// <para>
/// The audit's original premise was that built-in tools are global and static and therefore cannot
/// reach per-agent context. That is true of only one of the two built-in paths. The gateway has
/// THREE tool paths, and <c>InProcessIsolationStrategy</c> composes all three into one list per
/// handle:
/// </para>
/// <list type="number">
///   <item><description>
///   <c>IAgentToolFactory.CreateTools</c> - the per-agent built-in path. It already receives the
///   resolved workspace directory, the agent's <c>IPathValidator</c> and the agent's shell command,
///   and constructs fresh tool instances per handle. That is the same per-agent context an
///   <see cref="AgentToolContributionContext"/> carries, so the file, shell and search tools are
///   not missing anything by not implementing this interface.
///   </description></item>
///   <item><description>
///   <c>IToolRegistry</c> - the flat, global path for tools that are genuinely agent-invariant.
///   See the rationale on <c>IToolRegistry</c> for why that path stays flat.
///   </description></item>
///   <item><description>
///   This interface - the extension path. Its distinguishing capability over
///   <c>IAgentToolFactory</c> is not per-agent context but ASYNCHRONY (<c>ContributeAsync</c>,
///   needed to start out-of-process backends such as MCP),
///   <see cref="AgentToolContribution.ResourcesToDispose"/> tied to the handle lifecycle, and the
///   ability to build tools with no compile-time reference to the Gateway assembly.
///   </description></item>
/// </list>
/// <para>
/// A built-in has, by definition, a compile-time Gateway reference, so the third capability is
/// not required by it, and a built-in needing per-agent context may also use
/// <c>IAgentToolFactory</c>. Core skills retain their contribution and disposal lifecycle through this
/// shared seam. <strong>If a built-in needs asynchronous construction
/// or handle-scoped disposal, this is the contract it should move to</strong> - that migration is
/// in scope and needs no new decision; it is the recorded intent.
/// </para>
/// <para>
/// The rot risk the direction warns about is real, and is mitigated structurally rather than by
/// convention: <c>ContributorBuiltInParticipationFenceArchitectureTests</c> fails the build when a
/// newly added contributor interface has neither a built-in implementation nor a written exemption,
/// so this scan never has to be run by hand again.
/// </para>
/// </remarks>
public interface IAgentToolContributor
{
    /// <summary>
    /// Builds tools and optional lifetime resources for a specific agent/session context.
    /// </summary>
    Task<AgentToolContribution> ContributeAsync(
        AgentToolContributionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Session-scoped context passed to extension contributors when building agent tools.
/// </summary>
/// <param name="Descriptor">Agent descriptor being materialized into a runtime handle.</param>
/// <param name="ExecutionContext">Execution context containing session metadata/history.</param>
/// <param name="WorkspacePath">Resolved workspace directory for the agent.</param>
/// <param name="PathValidator">Path policy validator for workspace-safe file access.</param>
/// <param name="GetProviderApiKeyAsync">Resolves an API key for a provider key.</param>
public sealed record AgentToolContributionContext(
    AgentDescriptor Descriptor,
    AgentExecutionContext ExecutionContext,
    string WorkspacePath,
    IPathValidator PathValidator,
    Func<string, CancellationToken, Task<string?>> GetProviderApiKeyAsync)
{
    /// <summary>
    /// Resolves a provider-hosted service (identified by a provider-neutral service kind such as
    /// <c>web-search-mcp</c>) for the agent's
    /// provider instance, or returns <c>null</c> when that provider does not offer it. The binding's
    /// endpoint is fixed when this is called and its credential function is bound to that endpoint,
    /// so contributors call it while building tools and invoke the credential at first use. The
    /// default (no host binding) offers no services. A missing binding never authorizes sending
    /// <see cref="GetProviderApiKeyAsync"/> to a fallback or public endpoint: that key belongs to
    /// the provider's own authority, so a contributor using a fallback endpoint sends no credential.
    /// </summary>
    public Func<string, CancellationToken, Task<ProviderServiceEndpoint?>> ResolveProviderServiceAsync { get; init; }
        = static (_, _) => Task.FromResult<ProviderServiceEndpoint?>(null);
}

/// <summary>
/// A provider-hosted service resolved for the agent's provider instance, exposed to tool
/// contributors without publishing the provider layer's own binding type from this abstraction.
/// </summary>
/// <param name="Endpoint">The absolute endpoint, fixed at resolution. Send requests only here.</param>
/// <param name="GetCredentialAsync">
/// Resolves the credential for <see cref="Endpoint"/> at the time of use. <c>null</c> means "send
/// nothing" (for example the instance was re-authorised against another tenant), never "fall back
/// to another credential".
/// </param>
public sealed record ProviderServiceEndpoint(
    string Endpoint,
    Func<CancellationToken, Task<string?>> GetCredentialAsync)
{
    /// <summary>
    /// Extra request headers the provider's service requires besides the credential. Send them only
    /// to <see cref="Endpoint"/>, and never let them replace the credential header. Empty when the
    /// service needs none, so a contributor applies whatever the provider supplies without knowing it.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>
/// Result returned by an <see cref="IAgentToolContributor"/> containing tools and
/// optional session-scoped resources that should be disposed with the agent handle.
/// </summary>
/// <param name="Tools">Tools contributed for the target agent session.</param>
/// <param name="ResourcesToDispose">Additional resources to dispose with the handle lifecycle.</param>
public sealed record AgentToolContribution(
    IReadOnlyList<IAgentTool> Tools,
    IReadOnlyList<object>? ResourcesToDispose = null);
