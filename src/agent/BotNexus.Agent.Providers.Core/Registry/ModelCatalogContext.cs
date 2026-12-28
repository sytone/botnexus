namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// What a <see cref="IModelCatalogContributor"/> needs to register its static catalogue. Kept to
/// provider-neutral inputs so the host never has to know which provider is asking.
/// </summary>
/// <param name="Registry">The registry to populate.</param>
/// <param name="ConfiguredInstances">Every provider instance the operator configured, in configuration order.</param>
/// <param name="ResolveEndpoint">
/// Resolves the effective API endpoint override for a provider-instance key (from credentials or
/// configuration), or <c>null</c> when the instance declares none and the provider's default applies.
/// </param>
public sealed record ModelCatalogContext(
    ModelRegistry Registry,
    IReadOnlyList<ConfiguredProviderInstance> ConfiguredInstances,
    Func<string, string?> ResolveEndpoint);
