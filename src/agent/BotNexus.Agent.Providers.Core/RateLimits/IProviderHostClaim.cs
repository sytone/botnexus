namespace BotNexus.Agent.Providers.Core.RateLimits;

/// <summary>
/// Declares the API host domains a provider serves, so host-level HTTP observers (rate-limit and
/// usage capture) can attribute a request to a provider without the host naming any provider.
/// </summary>
/// <remarks>
/// A domain matches itself and every subdomain, case-insensitively. Claims must not overlap: a host
/// claimed by two providers is attributed to whichever the observer evaluates first.
/// </remarks>
public interface IProviderHostClaim : IProviderContract
{
    /// <summary>The canonical provider id requests to these hosts are attributed to.</summary>
    string ProviderId { get; }

    /// <summary>The registrable domains (for example <c>api.example.com</c>) this provider serves.</summary>
    IReadOnlyList<string> Domains { get; }
}
