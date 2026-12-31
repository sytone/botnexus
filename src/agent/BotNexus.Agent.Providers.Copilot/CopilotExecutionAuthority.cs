using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Carries the authority of the credential the host resolved for a Copilot call to the transport,
/// so the transport can check it against the endpoint the model was registered with (#4789). Models
/// keep the endpoint their instance had when they were registered; after <c>login --host</c> moves
/// an instance to another authority, the fresh credential and the registered endpoint disagree
/// until the registrations are rebuilt, and the call must not leave the process.
/// </summary>
public static class CopilotExecutionAuthority
{
    /// <summary>
    /// The execution-metadata key whose value is the <see cref="CopilotAuthority"/> that issued the
    /// supplied credential. Absent for callers that do not bind credentials to an authority (for
    /// example the CLI, which talks to the saved host directly); those calls are not checked.
    /// </summary>
    public const string MetadataKey = "botnexus.copilot.authority";

    /// <summary>
    /// Throws when the options carry a credential authority and the model endpoint is outside it: an
    /// enterprise authority requires an endpoint it trusts, and github.com refuses a GHE.com tenant
    /// endpoint. github.com endpoint policy is otherwise unchanged. Nothing is sent when this throws.
    /// </summary>
    /// <exception cref="CopilotEndpointValidationException">The model endpoint belongs to another authority.</exception>
    internal static void EnsureEndpointMatches(LlmModel model, StreamOptions? options)
    {
        if (!Permits(model.BaseUrl, options?.Metadata, out var authority))
            throw new CopilotEndpointValidationException(authority,
                $"Copilot endpoint validation failed: model '{model.Id}' is registered for a different GitHub host than the credential issued by '{authority.Value}'. " +
                "No request was sent. Restart the gateway after changing an instance's host so its models are registered for the new host.");
    }

    /// <summary>
    /// Returns <c>false</c> when <paramref name="metadata"/> carries a credential authority that does
    /// not accept <paramref name="baseUrl"/>, using the same rule as <see cref="EnsureEndpointMatches"/>.
    /// Calls without a bound authority are permitted, as before.
    /// </summary>
    internal static bool Permits(string? baseUrl, IReadOnlyDictionary<string, object>? metadata, out CopilotAuthority authority)
    {
        authority = CopilotAuthority.GitHub;
        if (metadata is null
            || !metadata.TryGetValue(MetadataKey, out var value)
            || value is not CopilotAuthority bound)
            return true;

        authority = bound;
        return bound.IsGitHubDotCom
            ? !CopilotCredentialPolicy.IsTenantEndpoint(baseUrl)
            : CopilotAuthorityEndpoints.IsTrustedApiEndpoint(bound, baseUrl);
    }
}
