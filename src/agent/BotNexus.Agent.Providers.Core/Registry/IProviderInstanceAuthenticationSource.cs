namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The authentication an operator configured for one provider instance, projected by the host from its
/// own configuration. It is kept off <see cref="ConfiguredProviderInstance"/> on purpose: that projection
/// is shared with every catalogue, discovery and service contributor, while an instance's credentials
/// are read only by the provider that owns the instance, by name, when it builds its transport.
/// </summary>
public interface IProviderInstanceAuthenticationSource
{
    /// <summary>
    /// Returns the authentication block configured for <paramref name="instanceName"/>, or <c>null</c>
    /// when the operator wrote none and the instance relies on the host's credential resolution.
    /// </summary>
    /// <param name="instanceName">The provider-instance key.</param>
    ConfiguredProviderAuthentication? GetAuthentication(string instanceName);
}
