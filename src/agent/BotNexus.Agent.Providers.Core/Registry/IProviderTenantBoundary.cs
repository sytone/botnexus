namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Identifies provider instances that are bound to a single tenant's authority, so content that
/// originates there never leaves that instance and other content never lands on it. Hosts consult
/// every registered boundary when they pick a model on the caller's behalf (auxiliary auto-title and
/// compaction calls), and a provider package registers one only when its instances can be
/// tenant-bound.
/// </summary>
/// <remarks>
/// Implementations are pure functions of the configuration they are given, so hosts may call them
/// for every candidate provider without caching.
/// </remarks>
public interface IProviderTenantBoundary : IProviderContract
{
    /// <summary>
    /// Returns the key that identifies the tenant-bound instance <paramref name="providerInstance"/>
    /// belongs to, or <c>null</c> when this boundary does not consider it tenant-bound. Two keys that
    /// name the same instance (for example an alias and its canonical key) must return the same
    /// identity, compared case-insensitively. An instance whose tenancy cannot be established, such as
    /// one with an invalid configured authority, must be reported as tenant-bound so it fails closed.
    /// </summary>
    /// <param name="providerInstance">The provider instance key.</param>
    /// <param name="configured">Every configured provider instance, including disabled ones.</param>
    string? ResolveTenantInstance(string providerInstance, IReadOnlyList<ConfiguredProviderInstance> configured);
}
