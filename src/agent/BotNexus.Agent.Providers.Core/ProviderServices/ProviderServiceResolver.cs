using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Resolves provider-hosted services by asking every registered <see cref="IProviderServiceContributor"/>.
/// It depends only on the provider-neutral ports, so it names no provider and works unchanged for
/// providers loaded from extensions.
/// </summary>
public sealed class ProviderServiceResolver : IProviderServiceResolver
{
    private readonly IReadOnlyList<IProviderServiceContributor> _contributors;
    private readonly ProviderServiceContext _context;

    /// <summary>
    /// Creates a resolver over the contributors discovered from DI. The ports are read live on every
    /// call, so bindings see later configuration reloads and sign-ins.
    /// </summary>
    /// <param name="contributors">The provider service contributors.</param>
    /// <param name="instances">The configured provider instances.</param>
    /// <param name="endpoints">The endpoint resolver.</param>
    /// <param name="credentials">The credential source.</param>
    public ProviderServiceResolver(
        IEnumerable<IProviderServiceContributor> contributors,
        IProviderInstanceSource instances,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(credentials);
        // Ordered by type name so that, if two providers ever claim the same instance, the winner
        // does not depend on DI registration order.
        _contributors = contributors
            .DistinctBy(c => c.GetType())
            .OrderBy(c => c.GetType().FullName, StringComparer.Ordinal)
            .ToList();
        _context = new ProviderServiceContext(instances, endpoints, credentials);
    }

    /// <inheritdoc />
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
