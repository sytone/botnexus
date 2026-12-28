using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Feeds the gateway's configuration and credentials to every registered
/// <see cref="IModelCatalogContributor"/>. This is the gateway's only model-catalogue composition
/// point and it names no provider: a provider package contributes its catalogue by registering a
/// contributor, never by editing this class or the host.
/// </summary>
public static class ProviderModelCatalogComposition
{
    /// <summary>
    /// Registers every contributor's static catalogue into <paramref name="models"/> in precedence
    /// order (see <see cref="ModelCatalogComposer"/>) and returns their discovery providers, in the
    /// same order, for the caller to run through the gateway's model discovery service.
    /// </summary>
    /// <param name="contributors">The contributors discovered from DI.</param>
    /// <param name="models">The registry to populate.</param>
    /// <param name="platformConfig">The platform configuration naming the provider instances.</param>
    /// <param name="authManager">Resolves each instance's credential and endpoint.</param>
    /// <param name="createHttpClient">Creates a host-configured HTTP client by logical name.</param>
    /// <param name="loggerFactory">Creates per-provider loggers.</param>
    public static IReadOnlyList<IModelDiscoveryProvider> Compose(
        IEnumerable<IModelCatalogContributor> contributors,
        ModelRegistry models,
        PlatformConfig platformConfig,
        GatewayAuthManager authManager,
        Func<string, HttpClient> createHttpClient,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(platformConfig);
        ArgumentNullException.ThrowIfNull(authManager);
        ArgumentNullException.ThrowIfNull(createHttpClient);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        var ordered = ModelCatalogComposer.Order(contributors);
        var instances = ConfiguredProviderInstances.From(platformConfig);
        ModelCatalogComposer.RegisterCatalogs(ordered, new ModelCatalogContext(models, instances, authManager.GetApiEndpoint));
        return ModelCatalogComposer.CreateDiscoveryProviders(
            ordered,
            new ModelDiscoveryContext(
                instances,
                authManager.GetApiEndpoint,
                (provider, ct) => authManager.GetApiKeyAsync(provider, ct),
                createHttpClient,
                loggerFactory));
    }
}
