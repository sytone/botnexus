using BotNexus.Agent.Providers.Copilot;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Gateway.Api;

/// <summary>
/// The named HttpClient behind every gateway Copilot request: the three inference transports,
/// Fusion routing and model discovery. It shares the provider diagnostics, retry, logging and
/// rate-limit handlers with the general provider client, but its primary handler never follows
/// redirects (#4789). A 307/308 from a trusted Copilot endpoint would otherwise replay the
/// conversation body to whatever host it names, bypassing the authority check made on the original
/// URL even though .NET strips the Authorization header.
/// </summary>
public static class CopilotProviderHttpClient
{
    /// <summary>
    /// The named-client key registered with <see cref="IHttpClientFactory"/>. Owned by the Copilot
    /// package so its catalogue contributor asks for the same client by name.
    /// </summary>
    public const string Name = CopilotHttpClient.Name;

    /// <summary>
    /// Installs the redirect-refusing primary handler on the Copilot client. Call this on the
    /// builder returned for <see cref="Name"/>; the provider handlers are added separately.
    /// </summary>
    /// <param name="builder">The builder for the Copilot named client.</param>
    public static IHttpClientBuilder UseNoRedirectPrimaryHandler(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.ConfigurePrimaryHttpMessageHandler(static () => CopilotOAuth.CreateNoRedirectHandler());
    }
}
