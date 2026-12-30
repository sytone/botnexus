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
        foreach (var instance in CopilotProviderInstances.Enumerate(context.ConfiguredInstances))
        {
            if (CopilotProviderInstances.ConfiguredAuthority(context.ConfiguredInstances, instance) is { IsGitHubDotCom: true })
                CopilotModelCatalog.RegisterInstance(context.Registry, instance, context.Endpoints.GetApiEndpoint);
        }
    }

    /// <summary>
    /// Lets operators keep writing the legacy <c>copilot</c> key for the canonical
    /// <c>github-copilot</c> instance, even when that instance is a GHE.com tenant whose models arrive
    /// only through discovery. Claimed only while both keys are Copilot instances: a key configured
    /// for another provider is a separate instance, as it is for credentials, so its model lookups
    /// never select Copilot models.
    /// </summary>
    /// <param name="configured">Every configured provider instance.</param>
    public IReadOnlyDictionary<string, string> GetProviderAliases(IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        return CopilotProviderInstances.IsCopilotInstance(configured, CopilotProviderInstances.LegacyAlias)
            && CopilotProviderInstances.IsCopilotInstance(configured, CopilotProviderInstances.Canonical)
                ? new Dictionary<string, string> { [CopilotProviderInstances.LegacyAlias] = CopilotProviderInstances.Canonical }
                : new Dictionary<string, string>();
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
