using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Populates the gateway's model registry from every registered <see cref="IModelCatalogContributor"/>:
/// static catalogues in precedence order, with each contributor's discovery-only providers ranked at
/// its precedence, then each contributor's live discovery overlaid on top. This is the gateway's only model-catalogue composition point and it names no provider, so a
/// provider package contributes its catalogue by registering a contributor, never by editing the host.
/// </summary>
public sealed class ProviderModelCatalogComposition
{
    private readonly ModelCatalogComposer _composer;
    private readonly ProviderConfigurationRevision _configuration;
    private readonly RevisionBoundProviderPorts _ports;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>Creates the composition over the provider-neutral ports registered in DI.</summary>
    /// <param name="composer">Orders and runs the catalogue contributors.</param>
    /// <param name="configuration">
    /// The startup configuration revision; provider transports are built from the same revision, so each
    /// model's BaseUrl is an endpoint its transport serves.
    /// </param>
    /// <param name="liveInstances">
    /// The live instances; an instance changed since the revision gets no endpoint or credential, so a
    /// reload never pairs the revision's authority with another revision's endpoint or token.
    /// </param>
    /// <param name="endpoints">Resolves each instance's endpoint override.</param>
    /// <param name="credentials">Resolves each instance's credential for discovery.</param>
    /// <param name="httpClientFactory">Supplies the host-configured named HTTP clients.</param>
    /// <param name="loggerFactory">Creates per-provider loggers.</param>
    public ProviderModelCatalogComposition(
        ModelCatalogComposer composer,
        ProviderConfigurationRevision configuration,
        IProviderInstanceSource liveInstances,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(composer);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(liveInstances);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _composer = composer;
        _configuration = configuration;
        _ports = new RevisionBoundProviderPorts(configuration, liveInstances, endpoints, credentials);
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    /// <summary>
    /// Registers every contributor's static catalogue into <paramref name="models"/> and then runs
    /// their discovery, in contributor order. Discovery is best-effort: a failing provider keeps its
    /// static catalogue and does not stop the others. Each model is born with its instance's correct
    /// BaseUrl (#1639), so no downstream consumer patches it. The instances and their declared models come
    /// from the startup revision the transports were built from, so a reload cannot mix revisions.
    /// </summary>
    /// <param name="models">The registry to populate.</param>
    /// <param name="cancellationToken">Cancels discovery.</param>
    public Task ComposeAsync(ModelRegistry models, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(models);
        var configured = _configuration.Instances;
        var discoveries = _composer.ComposeCatalogs(
            new ModelCatalogContext(models, configured, _ports) { ConfiguredModels = _configuration.ConfiguredModels },
            new ModelDiscoveryContext(
                configured,
                _ports,
                _ports,
                _httpClientFactory.CreateClient,
                _loggerFactory));
        return new ModelDiscoveryService(models, discoveries, _loggerFactory.CreateLogger<ModelDiscoveryService>())
            .DiscoverAndRegisterAsync(cancellationToken);
    }
}
