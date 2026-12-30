namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Resolves the API endpoint a provider instance should use, from its credentials or configuration.
/// It is the single answer to "which host does this instance talk to", so catalogues, discovery and
/// provider services always agree on it.
/// </summary>
public interface IProviderEndpointResolver
{
    /// <summary>
    /// Returns the effective API endpoint override for <paramref name="providerInstance"/>, or
    /// <c>null</c> when the instance declares none and the provider's own default applies.
    /// </summary>
    /// <param name="providerInstance">The provider-instance key.</param>
    string? GetApiEndpoint(string providerInstance);
}
