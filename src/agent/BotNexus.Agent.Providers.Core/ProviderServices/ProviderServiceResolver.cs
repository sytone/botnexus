using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Resolves provider-hosted services by asking every registered <see cref="IProviderServiceContributor"/>.
/// It depends only on the provider-neutral ports, so it names no provider and works unchanged for
/// providers loaded from extensions.
/// </summary>
/// <remarks>
/// A (service kind, provider instance) pair has at most one owner. When two contributors both claim
/// it, the resolver fails closed and returns <c>null</c> rather than choosing one: a binding carries
/// a credential callback, and picking a winner would let one provider receive the endpoint or
/// credential that belongs to another.
/// </remarks>
public sealed class ProviderServiceResolver : IProviderServiceResolver
{
    private readonly IReadOnlyList<IProviderServiceContributor> _contributors;
    private readonly ProviderServiceContext _context;
    private readonly ILogger<ProviderServiceResolver> _logger;

    /// <summary>
    /// Creates a resolver over the contributors discovered from DI. The ports are read live on every
    /// call, so bindings see later configuration reloads and sign-ins.
    /// </summary>
    /// <param name="contributors">The provider service contributors.</param>
    /// <param name="instances">The configured provider instances.</param>
    /// <param name="endpoints">The endpoint resolver.</param>
    /// <param name="credentials">The credential source.</param>
    /// <param name="logger">Receives the error when two contributors claim the same service.</param>
    public ProviderServiceResolver(
        IEnumerable<IProviderServiceContributor> contributors,
        IProviderInstanceSource instances,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials,
        ILogger<ProviderServiceResolver> logger)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(logger);
        // Ordered by type name so the ambiguity error names claimants in a stable order.
        _contributors = contributors
            .DistinctBy(c => c.GetType())
            .OrderBy(c => c.GetType().FullName, StringComparer.Ordinal)
            .ToList();
        _context = new ProviderServiceContext(instances, endpoints, credentials);
        _logger = logger;
    }

    /// <inheritdoc />
    public ProviderServiceBinding? Resolve(string serviceKind, string providerInstance)
    {
        if (string.IsNullOrWhiteSpace(serviceKind) || string.IsNullOrWhiteSpace(providerInstance))
            return null;

        ProviderServiceBinding? bound = null;
        List<string>? claimants = null;
        foreach (var contributor in _contributors)
        {
            if (contributor.Bind(serviceKind, providerInstance, _context) is not { } binding)
                continue;

            (claimants ??= []).Add(contributor.GetType().FullName ?? contributor.GetType().Name);
            bound = binding;
        }

        if (claimants is not { Count: > 1 })
            return bound;

        _logger.LogError(
            "Provider service {ServiceKind} for provider instance {ProviderInstance} is claimed by more than one contributor ({Contributors}); no binding is returned until only one provider package claims it.",
            serviceKind,
            providerInstance,
            string.Join(", ", claimants));
        return null;
    }
}
