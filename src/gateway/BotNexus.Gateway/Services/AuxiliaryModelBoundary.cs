using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Services;

/// <summary>
/// The authority boundary for automatically selected auxiliary models (auto-title, compaction
/// summaries). A conversation on a tenant-bound instance (for example a GHE.com Copilot instance) may
/// only use that instance, and any other conversation never lands on a tenant instance, so enterprise
/// content cannot reach another tenant or a public provider, and public content is not sent to a
/// tenant (#4789). Which instances are tenant-bound is decided by the provider packages through
/// <see cref="IProviderTenantBoundary"/>; this service only applies the rule.
/// </summary>
/// <remarks>
/// Every boundary is consulted, so registration order never decides tenancy. When boundaries name
/// different tenants for one instance its authority is unknown, so it fails closed: as an origin it
/// admits nothing, and as a candidate it is admitted for no origin.
/// </remarks>
public sealed class AuxiliaryModelBoundary
{
    private readonly IProviderInstanceSource _instances;
    private readonly IProviderTenantBoundary[] _boundaries;
    private readonly ILogger<AuxiliaryModelBoundary> _logger;

    /// <summary>Creates the boundary over the configured instances and every provider-declared boundary.</summary>
    /// <param name="instances">The live configured provider instances.</param>
    /// <param name="boundaries">Every registered provider tenant boundary; none means nothing is tenant-bound.</param>
    /// <param name="logger">Reports boundaries that disagree about an instance's tenant.</param>
    public AuxiliaryModelBoundary(
        IProviderInstanceSource instances,
        IEnumerable<IProviderTenantBoundary> boundaries,
        ILogger<AuxiliaryModelBoundary> logger)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentNullException.ThrowIfNull(logger);
        _instances = instances;
        _boundaries = boundaries.ToArray();
        _logger = logger;
    }

    /// <summary>
    /// Returns a predicate over provider keys that auxiliary selection may use for a call that
    /// originates from <paramref name="originProvider"/>. A tenant-bound origin admits only its own
    /// instance; any other origin (or none) admits every provider that is not tenant-bound. An origin
    /// whose tenant is ambiguous admits nothing. The configuration is read once per call, so one
    /// selection sees a consistent snapshot.
    /// </summary>
    /// <param name="originProvider">The provider the conversation runs on, when known.</param>
    public Func<string, bool> AllowedProviders(string? originProvider)
    {
        var configured = _instances.GetConfiguredProviderInstances();
        var origin = string.IsNullOrWhiteSpace(originProvider) ? TenantResolution.Unbound : ResolveTenant(originProvider, configured);
        if (origin.IsAmbiguous)
            return _ => false;

        if (origin.Tenant is { } originTenant)
        {
            return provider => ResolveTenant(provider, configured) is { IsAmbiguous: false, Tenant: { } tenant }
                && string.Equals(tenant, originTenant, StringComparison.OrdinalIgnoreCase);
        }

        return provider => ResolveTenant(provider, configured) is { IsAmbiguous: false, Tenant: null };
    }

    /// <summary>
    /// <c>true</c> when <paramref name="provider"/> is tenant-bound, or its tenant is ambiguous, so
    /// auxiliary selection should prefer it for its own conversations rather than any default
    /// summary provider.
    /// </summary>
    /// <param name="provider">The provider instance key.</param>
    public bool IsTenantBound(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return false;

        var resolution = ResolveTenant(provider, _instances.GetConfiguredProviderInstances());
        return resolution.IsAmbiguous || resolution.Tenant is not null;
    }

    private TenantResolution ResolveTenant(string provider, IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        string? resolved = null;
        foreach (var boundary in _boundaries)
        {
            if (boundary.ResolveTenantInstance(provider, configured) is not { } tenant)
                continue;

            if (resolved is null)
            {
                resolved = tenant;
            }
            else if (!string.Equals(resolved, tenant, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Provider tenant boundaries disagree for provider '{Provider}' ('{Tenant}' and '{OtherTenant}'); it is treated as tenant-bound and isolated from every auxiliary selection.",
                    provider, resolved, tenant);
                return TenantResolution.Ambiguous;
            }
        }

        return resolved is null ? TenantResolution.Unbound : new TenantResolution(resolved, IsAmbiguous: false);
    }

    // Tenant is the bound instance's key, null when no boundary binds it; IsAmbiguous marks
    // boundaries that named different tenants, which callers must treat as fail-closed.
    private readonly record struct TenantResolution(string? Tenant, bool IsAmbiguous)
    {
        public static TenantResolution Unbound => default;

        public static TenantResolution Ambiguous => new(null, IsAmbiguous: true);
    }
}