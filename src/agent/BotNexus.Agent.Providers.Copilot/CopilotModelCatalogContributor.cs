using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Contributes every configured GitHub Copilot instance's built-in catalogue and live discovery,
/// bound to the instance's authentication authority (#4789).
/// </summary>
/// <remarks>
/// <para>
/// A github.com instance keeps the public built-in catalogue as its fallback when discovery fails.
/// A GHE.com instance gets no built-ins: the public catalogue says nothing about what that tenant
/// is entitled to, so a failed discovery must leave the instance without models rather than
/// advertising public ones as confirmed. Its discovery provider only trusts the tenant's endpoints.
/// </para>
/// <para>
/// Precedence 0 registers Copilot ahead of every other built-in catalogue, so an unqualified model
/// id shared with another provider (for example <c>gpt-4o</c>, also an OpenAI id) resolves to
/// Copilot. That includes a GHE.com instance: its discovery key is reserved at this precedence, so
/// the models it discovers rank after the github.com built-ins but ahead of other packages.
/// </para>
/// </remarks>
public sealed class CopilotModelCatalogContributor : IModelCatalogContributor
{
    /// <inheritdoc />
    public int Precedence => 0;

    /// <inheritdoc />
    public void RegisterCatalog(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        CopilotModelCatalog.RegisterLegacyAlias(context.Registry);
        foreach (var instance in CopilotProviderInstances.Enumerate(context.ConfiguredInstances))
        {
            if (CopilotProviderInstances.ConfiguredAuthority(context.ConfiguredInstances, instance) is { IsGitHubDotCom: true })
                CopilotModelCatalog.RegisterInstance(context.Registry, instance, context.Endpoints.GetApiEndpoint);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var instances = CopilotProviderInstances.Enumerate(context.ConfiguredInstances);
        var discoveryClient = new CopilotDiscoveryClient(context.CreateHttpClient(CopilotHttpClient.Name));
        var discoveries = new List<IModelDiscoveryProvider>(instances.Count);
        foreach (var instance in instances)
        {
            var authority = CopilotProviderInstances.ConfiguredAuthority(context.ConfiguredInstances, instance);
            var providerInstance = instance;
            discoveries.Add(new CopilotModelDiscoveryProvider(
                discoveryClient,
                async ct =>
                {
                    var apiKey = await context.Credentials.GetApiKeyAsync(providerInstance, ct).ConfigureAwait(false);
                    var endpoint = context.Endpoints.GetApiEndpoint(providerInstance);
                    return (apiKey, endpoint);
                },
                context.LoggerFactory.CreateLogger<CopilotModelDiscoveryProvider>(),
                providerInstance,
                authority is { IsGitHubDotCom: false } enterprise ? enterprise : null));
        }

        return discoveries;
    }
}
