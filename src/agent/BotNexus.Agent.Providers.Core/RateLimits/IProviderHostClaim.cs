namespace BotNexus.Agent.Providers.Core.RateLimits;

/// <summary>
/// Declares the API host domains a provider serves, so host-level HTTP observers (rate-limit and
/// usage capture) can attribute a request to a provider without the host naming any provider.
/// </summary>
/// <remarks>
/// A domain matches itself and every subdomain, case-insensitively. When a host matches domains
/// claimed by different providers, the most specific (longest) claimed domain wins, so a provider
/// may claim a subdomain of another provider's domain. Two providers must never claim the same
/// domain; hosts reject that at startup rather than let registration order decide.
/// </remarks>
public interface IProviderHostClaim : IProviderContract
{
    /// <summary>The canonical provider id requests to these hosts are attributed to.</summary>
    string ProviderId { get; }

    /// <summary>The registrable domains (for example <c>api.example.com</c>) this provider serves.</summary>
    IReadOnlyList<string> Domains { get; }
}
