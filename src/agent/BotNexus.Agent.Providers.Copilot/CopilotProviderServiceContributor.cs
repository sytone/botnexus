using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Binds the GitHub Copilot MCP server as the <see cref="ProviderServiceKinds.WebSearchMcp"/> service
/// for Copilot provider instances, so web search can use the agent's Copilot sign-in without any
/// host or extension naming Copilot.
/// </summary>
/// <remarks>
/// <para>
/// The MCP endpoint is derived from the instance's API endpoint (enterprise override or GHE.com
/// tenant default) by appending <c>/mcp</c>, and falls back to the public
/// <see cref="PublicMcpEndpoint"/> for github.com instances with no override (#1797).
/// </para>
/// <para>
/// The endpoint is fixed when the binding is created (when an agent's tools are built) while the
/// token is resolved at first use. If the instance was re-authorised against another authority in
/// between, the new token must not travel to the old endpoint (#4789): the token and its issuing
/// authority come from one credential snapshot, and no token is returned when that authority does
/// not trust the bound endpoint.
/// </para>
/// </remarks>
public sealed class CopilotProviderServiceContributor : IProviderServiceContributor
{
    /// <summary>
    /// The individual/fallback GitHub Copilot MCP endpoint. Distinct from the chat host
    /// (<c>api.individual.githubcopilot.com</c>): the MCP surface lives on <c>api.githubcopilot.com</c>.
    /// </summary>
    public const string PublicMcpEndpoint = "https://api.githubcopilot.com/mcp";

    // The Copilot MCP server selects its host profile and toolset from these headers; without them it
    // does not expose web_search to an agent caller.
    private static readonly IReadOnlyDictionary<string, string> WebSearchHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["X-MCP-Toolsets"] = "web_search",
        ["X-MCP-Host"] = "github-coding-agent",
        ["X-Initiator"] = "agent"
    }.AsReadOnly();

    /// <inheritdoc />
    public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(serviceKind, ProviderServiceKinds.WebSearchMcp, StringComparison.Ordinal) ||
            !CopilotProviderInstances.IsCopilotInstance(context.Instances.GetConfiguredProviderInstances(), providerInstance))
        {
            return null;
        }

        var boundEndpoint = ResolveMcpEndpoint(providerInstance, context);
        return new ProviderServiceBinding(
            boundEndpoint,
            ct => GetTokenForBoundEndpointAsync(providerInstance, boundEndpoint, context, ct))
        {
            Headers = WebSearchHeaders
        };
    }

    private static string ResolveMcpEndpoint(string providerInstance, ProviderServiceContext context)
    {
        var endpoint = context.Endpoints.GetApiEndpoint(providerInstance);
        // #4789: the public MCP fallback is only valid for github.com. A GHE.com instance whose
        // endpoint is unusable derives from its own tenant default so its token never leaves it.
        if (endpoint is null
            && CopilotProviderInstances.ConfiguredAuthority(context.Instances.GetConfiguredProviderInstances(), providerInstance) is { IsGitHubDotCom: false } authority)
        {
            endpoint = CopilotAuthorityEndpoints.DefaultApiBaseUrl(authority);
        }

        return DeriveMcpEndpoint(endpoint);
    }

    private static async Task<string?> GetTokenForBoundEndpointAsync(
        string providerInstance,
        string boundEndpoint,
        ProviderServiceContext context,
        CancellationToken cancellationToken)
    {
        var credential = await context.Credentials.ResolveProviderCredentialAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        var configured = context.Instances.GetConfiguredProviderInstances();
        if (!CopilotProviderInstances.TryParseHost(CopilotProviderInstances.FindConfiguration(configured, providerInstance)?.Host, out var authority))
            return null;
        if (credential.Issuer is { } issuer
            && (!CopilotProviderInstances.TryParseHost(issuer.Host, out var issued) || issued != authority))
        {
            return null;
        }

        var trusted = authority.IsGitHubDotCom
            // github.com keeps any endpoint it was already configured with, but never a tenant one,
            // whether left over from a previous enterprise binding or configured as its base URL.
            ? !CopilotAuthorityEndpoints.IsEnterpriseHostEndpoint(boundEndpoint)
                && (CopilotEndpointAllowlist.IsAllowedApiEndpoint(boundEndpoint)
                    || string.Equals(boundEndpoint, ResolveMcpEndpoint(providerInstance, context), StringComparison.OrdinalIgnoreCase))
            : CopilotAuthorityEndpoints.IsTrustedApiEndpoint(authority, boundEndpoint);
        return trusted ? credential.ApiKey : null;
    }

    // Turns a raw provider endpoint override (the chat host) into the MCP endpoint by appending the
    // /mcp path, or returns the public fallback when no override is present. Pure and null-safe.
    private static string DeriveMcpEndpoint(string? baseEndpoint)
    {
        if (string.IsNullOrWhiteSpace(baseEndpoint))
            return PublicMcpEndpoint;

        if (Uri.TryCreate(baseEndpoint, UriKind.Absolute, out var absoluteUri))
        {
            var path = absoluteUri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
                return absoluteUri.ToString().TrimEnd('/');

            var builder = new UriBuilder(absoluteUri)
            {
                Path = string.IsNullOrEmpty(path) || path == "/" ? "/mcp" : $"{path}/mcp"
            };

            return builder.Uri.ToString().TrimEnd('/');
        }

        var trimmed = baseEndpoint.TrimEnd('/');
        return trimmed.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}/mcp";
    }
}
