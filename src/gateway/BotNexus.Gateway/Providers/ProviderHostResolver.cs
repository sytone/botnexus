using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Gateway.Providers;

/// <summary>
/// Attributes an outgoing provider request to a canonical provider id from its host, using the
/// <see cref="IProviderHostClaim"/>s the provider packages declare.
/// </summary>
/// <remarks>
/// Host-based rather than configuration-based on purpose: HTTP observers sit below the provider
/// abstraction and have no provider identity passed to them, and the host is the one thing that is
/// always true about where a call actually went. The claims are flattened once at construction so
/// resolution on the request path allocates nothing.
/// </remarks>
public sealed class ProviderHostResolver
{
    private readonly (string Domain, string ProviderId)[] _claims;

    /// <summary>Creates the resolver over every registered host claim.</summary>
    /// <param name="claims">The provider host claims; evaluated in ordinal order of their type's full name.</param>
    public ProviderHostResolver(IEnumerable<IProviderHostClaim> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        _claims =
        [
            .. claims
                .OrderBy(claim => claim.GetType().FullName, StringComparer.Ordinal)
                .SelectMany(claim => claim.Domains.Select(domain => (domain, claim.ProviderId))),
        ];
    }

    /// <summary>
    /// Maps a request host onto a canonical provider id.
    /// </summary>
    /// <param name="uri">The request URI.</param>
    /// <returns>The provider id, or null when no provider claims the host.</returns>
    public string? ResolveProvider(Uri? uri)
    {
        var host = uri?.Host;
        if (string.IsNullOrWhiteSpace(host))
            return null;

        foreach (var (domain, providerId) in _claims)
        {
            if (IsDomainOrSubdomain(host, domain))
                return providerId;
        }

        return null;
    }

    private static bool IsDomainOrSubdomain(string host, string domain)
    {
        if (!host.EndsWith(domain, StringComparison.OrdinalIgnoreCase))
            return false;

        var prefixLength = host.Length - domain.Length;
        return prefixLength == 0 || host[prefixLength - 1] == '.';
    }
}
