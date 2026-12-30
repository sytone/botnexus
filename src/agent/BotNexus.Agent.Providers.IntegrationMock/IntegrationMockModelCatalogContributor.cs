using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.IntegrationMock;

/// <summary>
/// Contributes the deterministic integration-mock catalogue used by end-to-end tests.
/// </summary>
public sealed class IntegrationMockModelCatalogContributor : IModelCatalogContributor
{
    /// <inheritdoc />
    public int Precedence => 300;

    /// <inheritdoc />
    public void RegisterCatalog(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        new IntegrationMockModels().RegisterAll(context.Registry);
    }

    /// <inheritdoc />
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
}
