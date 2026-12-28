using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.GitHubModels;

/// <summary>
/// Contributes the GitHub Models catalogue. GitHub Models has no live discovery.
/// </summary>
public sealed class GitHubModelsModelCatalogContributor : IModelCatalogContributor
{
    /// <inheritdoc />
    public int Precedence => 400;

    /// <inheritdoc />
    public void RegisterCatalog(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        GitHubModelsProvider.RegisterModels(context.Registry);
    }

    /// <inheritdoc />
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
}
