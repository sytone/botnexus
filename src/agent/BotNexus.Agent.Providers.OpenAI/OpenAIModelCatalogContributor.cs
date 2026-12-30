using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// Contributes the direct OpenAI built-in catalogue. OpenAI has no live discovery.
/// </summary>
public sealed class OpenAIModelCatalogContributor : IModelCatalogContributor
{
    /// <inheritdoc />
    public int Precedence => 200;

    /// <inheritdoc />
    public void RegisterCatalog(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        OpenAIModelCatalog.Register(context.Registry);
    }

    /// <inheritdoc />
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
}
