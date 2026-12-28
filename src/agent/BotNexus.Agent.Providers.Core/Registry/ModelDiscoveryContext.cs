using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// What a <see cref="IModelCatalogContributor"/> needs to build live discovery for its configured
/// instances. Discovery runs after every static catalogue is registered; constructing a discovery
/// provider must not perform I/O.
/// </summary>
/// <param name="ConfiguredInstances">Every provider instance the operator configured, in configuration order.</param>
/// <param name="ResolveEndpoint">Resolves the effective API endpoint override for a provider-instance key, or <c>null</c>.</param>
/// <param name="ResolveApiKeyAsync">Resolves the current credential for a provider-instance key, or <c>null</c> when none is available.</param>
/// <param name="CreateHttpClient">
/// Creates the host-configured HTTP client with the given logical name. A provider that needs its
/// own handler pipeline names it; <see cref="DefaultHttpClientName"/> selects the shared client.
/// </param>
/// <param name="LoggerFactory">Creates loggers for the discovery providers.</param>
public sealed record ModelDiscoveryContext(
    IReadOnlyList<ConfiguredProviderInstance> ConfiguredInstances,
    Func<string, string?> ResolveEndpoint,
    Func<string, CancellationToken, Task<string?>> ResolveApiKeyAsync,
    Func<string, HttpClient> CreateHttpClient,
    ILoggerFactory LoggerFactory)
{
    /// <summary>The logical name of the host's shared provider HTTP client.</summary>
    public const string DefaultHttpClientName = "BotNexus";
}
