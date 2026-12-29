using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Services;

/// <summary>
/// The authority boundary for automatically selected auxiliary models (auto-title, compaction
/// summaries). A conversation on a tenant-bound instance (for example a GHE.com Copilot instance) may
/// only use that instance, and any other conversation never lands on a tenant instance, so enterprise
/// content cannot reach another tenant or a public provider, and public content is not sent to a
/// tenant (#4789). Which instances are tenant-bound is decided by the provider packages through
/// <see cref="IProviderTenantBoundary"/>; this service only applies the rule.
/// </summary>
public sealed class AuxiliaryModelBoundary
{
    private readonly IProviderInstanceSource _instances;
    private readonly IProviderTenantBoundary[] _boundaries;

    /// <summary>Creates the boundary over the configured instances and every provider-declared boundary.</summary>
    /// <param name="instances">The live configured provider instances.</param>
    /// <param name="boundaries">Every registered provider tenant boundary; none means nothing is tenant-bound.</param>
    public AuxiliaryModelBoundary(IProviderInstanceSource instances, IEnumerable<IProviderTenantBoundary> boundaries)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(boundaries);
        _instances = instances;
        _boundaries = boundaries.ToArray();
    }

    /// <summary>
    /// Returns a predicate over provider keys that auxiliary selection may use for a call that
    /// originates from <paramref name="originProvider"/>. A tenant-bound origin admits only its own
    /// instance; any other origin (or none) admits every provider that is not tenant-bound. The
    /// configuration is read once per call, so one selection sees a consistent snapshot.
    /// </summary>
    /// <param name="originProvider">The provider the conversation runs on, when known.</param>
    public Func<string, bool> AllowedProviders(string? originProvider)
    {
        var configured = _instances.GetConfiguredProviderInstances();
        var originTenant = string.IsNullOrWhiteSpace(originProvider) ? null : ResolveTenant(originProvider, configured);
        if (originTenant is not null)
            return provider => string.Equals(ResolveTenant(provider, configured), originTenant, StringComparison.OrdinalIgnoreCase);

        return provider => ResolveTenant(provider, configured) is null;
    }

    /// <summary>
    /// <c>true</c> when <paramref name="provider"/> is tenant-bound, so auxiliary selection should
    /// prefer it for its own conversations rather than any default summary provider.
    /// </summary>
    /// <param name="provider">The provider instance key.</param>
    public bool IsTenantBound(string provider)
        => !string.IsNullOrWhiteSpace(provider) && ResolveTenant(provider, _instances.GetConfiguredProviderInstances()) is not null;

    private string? ResolveTenant(string provider, IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        foreach (var boundary in _boundaries)
        {
            if (boundary.ResolveTenantInstance(provider, configured) is { } tenant)
                return tenant;
        }

        return null;
    }
}