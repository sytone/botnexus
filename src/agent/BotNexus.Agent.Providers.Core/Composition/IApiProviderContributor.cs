using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.Composition;

/// <summary>
/// A provider package's API transports. Hosts discover every implementation and register the
/// transports it returns in their <see cref="ApiProviderRegistry"/>, so adding a provider never
/// edits the host's composition.
/// </summary>
/// <remarks>
/// Implementations are activated by the host container, so they take their dependencies (HTTP
/// clients, loggers, configuration ports) through their constructor. Each transport's
/// <see cref="IApiProvider.Api"/> must be unique across all contributors: a duplicate is a
/// composition error the host reports at startup rather than letting one transport silently win.
/// </remarks>
public interface IApiProviderContributor : IProviderContract
{
    /// <summary>
    /// Creates the transports this package serves. Returns an empty list when the provider has
    /// nothing to serve under the current configuration (for example no configured instance).
    /// </summary>
    IReadOnlyList<IApiProvider> CreateApiProviders();
}
