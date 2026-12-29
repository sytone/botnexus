namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Binds provider-hosted services (see <see cref="ProviderServiceKinds"/>) for the provider
/// instances a provider package owns. Hosts discover every implementation from DI and ask each in
/// turn, so a consumer such as a tool extension asks for a capability on the agent's provider and
/// never names a provider.
/// </summary>
/// <remarks>
/// Implementations must be stateless and have a public parameterless constructor so hosts and
/// extension load contexts can activate them without provider-specific wiring. Return a binding only
/// for instances this provider owns: if two contributors bind the same service on the same instance,
/// the host treats it as a wiring fault and offers no binding at all.
/// </remarks>
public interface IProviderServiceContributor : IProviderContract
{
    /// <summary>
    /// Returns the binding for <paramref name="serviceKind"/> on <paramref name="providerInstance"/>,
    /// or <c>null</c> when this provider does not own the instance or does not offer the service.
    /// Must not perform I/O; credentials are resolved by the binding when it is used.
    /// </summary>
    /// <param name="serviceKind">The requested service kind.</param>
    /// <param name="providerInstance">The agent's provider-instance key.</param>
    /// <param name="context">Provider-neutral configuration, endpoint and credential inputs.</param>
    ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context);
}
