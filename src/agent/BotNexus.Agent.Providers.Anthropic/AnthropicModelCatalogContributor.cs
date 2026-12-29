using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>
/// Contributes the direct Anthropic built-in catalogue and the live discovery overlay that replaces
/// retired ids with the account's real models.
/// </summary>
public sealed class AnthropicModelCatalogContributor : IModelCatalogContributor
{
    /// <inheritdoc />
    public int Precedence => 100;

    /// <inheritdoc />
    public void RegisterCatalog(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        AnthropicModelCatalog.Register(context.Registry);
    }

    /// <inheritdoc />
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return
        [
            new AnthropicModelDiscoveryProvider(
                context.CreateHttpClient(ModelDiscoveryContext.DefaultHttpClientName),
                ct => context.Credentials.GetApiKeyAsync(AnthropicModelCatalog.ProviderKey, ct),
                context.LoggerFactory.CreateLogger<AnthropicModelDiscoveryProvider>())
        ];
    }
}
