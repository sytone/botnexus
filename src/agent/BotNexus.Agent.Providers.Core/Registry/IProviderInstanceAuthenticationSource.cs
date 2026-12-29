namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The instances an operator configured for one provider type, each paired with its authentication,
/// projected by the host from its own configuration. Credentials are kept off
/// <see cref="ConfiguredProviderInstance"/> on purpose: that projection is shared with every catalogue,
/// discovery and service contributor, while an instance's credentials are read only by the provider that
/// owns its type, when it builds its transport. Hosts serve it from <see cref="ProviderConfigurationRevision"/>,
/// so the transport and the catalogue read the same revision.
/// </summary>
public interface IProviderInstanceAuthenticationSource
{
    /// <summary>
    /// Returns every configured instance of <paramref name="providerType"/>, in configuration order, each
    /// with the authentication block configured for it. Implementations must read every pair from one
    /// configuration revision, so a reload can never pair one revision's endpoint with another's credential.
    /// </summary>
    /// <param name="providerType">The provider type, matched case-insensitively.</param>
    IReadOnlyList<AuthenticatedProviderInstance> GetAuthenticatedInstances(string providerType);
}