using BotNexus.Agent.Providers.Core.ProviderServices;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Resolves provider-hosted services (see <see cref="ProviderServiceKinds"/>) for a provider
/// instance by asking every registered <see cref="IProviderServiceContributor"/>. Consumers ask for
/// a capability on the agent's provider; this class and its callers never name a provider.
/// </summary>
public sealed class ProviderServiceResolver
{
    private readonly IReadOnlyList<IProviderServiceContributor> _contributors;
    private readonly ProviderServiceContext _context;

    /// <summary>
    /// Creates a resolver over the contributors discovered from DI, reading configuration and
    /// credentials live from <paramref name="authManager"/> so bindings see later reloads and sign-ins.
    /// </summary>
    /// <param name="contributors">The provider service contributors.</param>
    /// <param name="authManager">The gateway's credential and endpoint authority.</param>
    public ProviderServiceResolver(IEnumerable<IProviderServiceContributor> contributors, GatewayAuthManager authManager)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        ArgumentNullException.ThrowIfNull(authManager);
        // Ordered by type name so that, if two providers ever claim the same instance, the winner
        // does not depend on DI registration order.
        _contributors = contributors
            .GroupBy(c => c.GetType())
            .Select(g => g.First())
            .OrderBy(c => c.GetType().FullName, StringComparer.Ordinal)
            .ToList();
        _context = new ProviderServiceContext(
            authManager.GetConfiguredProviderInstances,
            authManager.GetApiEndpoint,
            (provider, ct) => authManager.ResolveProviderCredentialAsync(provider, ct));
    }

    /// <summary>
    /// Returns the first binding a contributor offers for <paramref name="serviceKind"/> on
    /// <paramref name="providerInstance"/>, or <c>null</c> when no provider offers it.
    /// </summary>
    /// <param name="serviceKind">The requested service kind.</param>
    /// <param name="providerInstance">The provider-instance key.</param>
    public ProviderServiceBinding? Resolve(string serviceKind, string providerInstance)
    {
        if (string.IsNullOrWhiteSpace(serviceKind) || string.IsNullOrWhiteSpace(providerInstance))
            return null;

        foreach (var contributor in _contributors)
        {
            if (contributor.Bind(serviceKind, providerInstance, _context) is { } binding)
                return binding;
        }

        return null;
    }
}
