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
    private readonly IProviderConfigurationRevisionSource _revisions;
    private readonly IProviderEndpointResolver _endpoints;
    private readonly IProviderCredentialSource _credentials;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;

    /// <summary>Creates the composition over the provider-neutral ports registered in DI.</summary>
    /// <param name="composer">Orders and runs the catalogue contributors.</param>
    /// <param name="configuration">
    /// The startup configuration revision; provider transports are built from the same revision, so each
    /// model's BaseUrl is an endpoint its transport serves. Once a reload changes the provider
    /// configuration, endpoints and credentials are withheld for the changed instances, so the
    /// revision's authority is never paired with another revision's endpoint or token.
    /// </param>
    /// <param name="revisions">Captures a newer revision to recompose instances that changed during startup.</param>
    /// <param name="endpoints">Resolves each instance's endpoint override.</param>
    /// <param name="credentials">Resolves each instance's credential for discovery.</param>
    /// <param name="httpClientFactory">Supplies the host-configured named HTTP clients.</param>
    /// <param name="loggerFactory">Creates per-provider loggers.</param>
    public ProviderModelCatalogComposition(
        ModelCatalogComposer composer,
        ProviderConfigurationRevision configuration,
        IProviderConfigurationRevisionSource revisions,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(composer);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(revisions);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _composer = composer;
        _configuration = configuration;
        _revisions = revisions;
        _endpoints = endpoints;
        _credentials = credentials;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ProviderModelCatalogComposition>();
    }

    /// <summary>
    /// Registers every contributor's static catalogue into <paramref name="models"/> and then runs
    /// their discovery, in contributor order. Discovery is best-effort: a failing provider keeps its
    /// static catalogue and does not stop the others. Each model is born with its instance's correct
    /// BaseUrl (#1639), so no downstream consumer patches it. The instances and their declared models come
    /// from the startup revision the transports were built from, so a reload cannot mix revisions.
    /// </summary>
    /// <remarks>
    /// An instance whose configuration a reload changed while composition ran (before a lookup, or
    /// after it while its answer was still in use) loses the catalogue composed for it. When its
    /// transports are unaffected (<see cref="ProviderTransportInputs"/>), that instance alone is
    /// recomposed once from a newly captured revision, so the latest configuration wins; every other
    /// instance keeps what it composed and discovered. An instance whose transports are affected, or
    /// that changes again while it is recomposed, is left without models and named in a warning until
    /// the next restart.
    /// </remarks>
    /// <param name="models">The registry to populate.</param>
    /// <param name="cancellationToken">Cancels discovery.</param>
    public async Task ComposeAsync(ModelRegistry models, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(models);
        var refused = await ComposeAsync(models, _configuration, recompose: null, cancellationToken).ConfigureAwait(false);
        if (refused.Count == 0)
            return;

        foreach (var instance in refused)
            models.RemoveBaseRegistrations(instance);

        var latest = _revisions.Capture();
        var recompose = refused
            .Where(instance => ProviderTransportInputs.AreUnchanged(_configuration, latest, instance))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = refused.Where(instance => !recompose.Contains(instance)).ToList();
        if (recompose.Count > 0)
        {
            // Composed apart from the live registry, so a second failure or refusal can never touch the
            // instances that already composed; only the recomposed instances' models are taken from it.
            var staging = new ModelRegistry();
            var refusedAgain = await ComposeAsync(staging, latest, recompose, cancellationToken).ConfigureAwait(false);
            foreach (var instance in recompose)
            {
                if (refusedAgain.Contains(instance, StringComparer.OrdinalIgnoreCase))
                {
                    skipped.Add(instance);
                    continue;
                }

                foreach (var model in staging.GetModels(instance))
                    models.Register(instance, model);
            }
        }

        if (skipped.Count > 0)
        {
            _logger.LogWarning(
                "Provider configuration changed during catalogue composition; {Instances} have no models until the next restart",
                string.Join(", ", skipped.Order(StringComparer.OrdinalIgnoreCase)));
        }
    }

    // Composes every contributor's static catalogue from the revision and runs the discovery of every
    // instance, or only of the recompose set. Returns the instances whose lookups were refused, including
    // those whose configuration moved on after a lookup while its answer was in use.
    private async Task<IReadOnlyCollection<string>> ComposeAsync(
        ModelRegistry models,
        ProviderConfigurationRevision revision,
        IReadOnlySet<string>? recompose,
        CancellationToken cancellationToken)
    {
        var ports = new RevisionBoundProviderPorts(revision.Liveness, _endpoints, _credentials);
        var configured = revision.Instances;
        var discoveries = _composer.ComposeCatalogs(
            new ModelCatalogContext(models, configured, ports) { ConfiguredModels = revision.ConfiguredModels },
            new ModelDiscoveryContext(
                configured,
                ports,
                ports,
                _httpClientFactory.CreateClient,
                _loggerFactory));
        if (recompose is not null)
            discoveries = discoveries.Where(discovery => recompose.Contains(discovery.ProviderKey)).ToList();
        await new ModelDiscoveryService(models, discoveries, _loggerFactory.CreateLogger<ModelDiscoveryService>())
            .DiscoverAndRegisterAsync(cancellationToken)
            .ConfigureAwait(false);
        ports.Reconfirm();
        return ports.Refused;
    }
}
