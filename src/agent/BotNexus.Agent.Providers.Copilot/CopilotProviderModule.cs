using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Copilot.AccountUsage;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.AccountUsage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Registers the services the Copilot transports share: the redirect-refusing provider HTTP client
/// (#4789), the process-local store of quota observations the transports read from response
/// headers, and the account usage source the host's provider-neutral quota surface reads.
/// </summary>
public sealed class CopilotProviderModule : IProviderModule
{
    /// <inheritdoc />
    public void ConfigureServices(IProviderModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // A 307/308 from a trusted Copilot endpoint would otherwise replay the conversation body to
        // whatever host it names, bypassing the authority check made on the original URL even though
        // .NET strips the Authorization header.
        builder.AddProviderHttpClient(CopilotHttpClient.Name, new ProviderHttpClientOptions
        {
            PrimaryHandlerFactory = CopilotOAuth.CreateNoRedirectHandler,
        });
        builder.Services.TryAddSingleton<CopilotHeaderQuotaStore>();
        // Account API reads bypass the provider pipeline: a quota refresh is a single bounded
        // request, never retried, and must not follow a redirect to a host that was not checked.
        builder.Services.AddHttpClient<CopilotDiscoveryClient>().ConfigurePrimaryHttpMessageHandler(CopilotOAuth.CreateNoRedirectHandler);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderAccountUsageSource, CopilotAccountUsageSource>());
    }
}
