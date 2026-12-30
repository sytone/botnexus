namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Answers "does the agent's provider offer this service, and where" for consumers such as tool
/// contributors. Consumers ask for a capability by <see cref="ProviderServiceKinds">kind</see> on a
/// provider instance and never name a provider.
/// </summary>
public interface IProviderServiceResolver
{
    /// <summary>
    /// Returns the binding a provider offers for <paramref name="serviceKind"/> on
    /// <paramref name="providerInstance"/>, or <c>null</c> when no provider offers it. A missing
    /// binding never authorizes sending the provider's credential to some other endpoint.
    /// </summary>
    /// <param name="serviceKind">The requested service kind.</param>
    /// <param name="providerInstance">The provider-instance key.</param>
    ProviderServiceBinding? Resolve(string serviceKind, string providerInstance);
}
