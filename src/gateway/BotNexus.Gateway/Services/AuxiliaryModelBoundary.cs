using BotNexus.Gateway.Configuration;

namespace BotNexus.Gateway.Services;

/// <summary>
/// The authority boundary for automatically selected auxiliary models (auto-title, compaction
/// summaries). A conversation on a GHE.com Copilot instance may only use that instance, and any
/// other conversation never lands on a tenant instance, so enterprise content cannot reach another
/// tenant or a public provider, and public content is not sent to a tenant (#4789).
/// </summary>
internal static class AuxiliaryModelBoundary
{
    /// <summary>
    /// Returns a predicate over provider keys that auxiliary selection may use for a call that
    /// originates from <paramref name="originProvider"/>. Without an auth manager there is no
    /// authority information and every provider stays eligible, as before.
    /// </summary>
    public static Func<string, bool> AllowedProviders(GatewayAuthManager? authManager, string? originProvider)
    {
        if (authManager is null)
            return static _ => true;

        var origin = string.IsNullOrWhiteSpace(originProvider) ? null : originProvider;
        if (origin is not null && authManager.IsTenantBoundCopilotInstance(origin))
            return provider => IsSameInstance(provider, origin);

        return provider => (origin is not null && IsSameInstance(provider, origin))
            || !authManager.IsTenantBoundCopilotInstance(provider);
    }

    // "copilot" is the supported alias of the canonical "github-copilot" instance, whose models the
    // registry holds under the canonical key; both names are one instance and one authority.
    private static bool IsSameInstance(string provider, string origin)
        => string.Equals(Canonical(provider), Canonical(origin), StringComparison.OrdinalIgnoreCase);

    private static string Canonical(string provider)
        => string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase) ? "github-copilot" : provider;
}
