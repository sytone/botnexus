namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>
/// A provider's view of the account quota its configured instances draw on. Hosts discover every
/// implementation and serve one provider-neutral quota and usage surface over them, so a provider
/// that reports account usage needs no host controller of its own.
/// </summary>
/// <remarks>
/// Implementations never fetch upstream except from <see cref="RefreshQuotaAsync"/>, never reflect
/// request input into state for an instance they do not serve, and never expose credentials.
/// </remarks>
public interface IProviderAccountUsageSource : IProviderContract
{
    /// <summary>The provider type reported beside each instance this source serves.</summary>
    string ProviderType { get; }

    /// <summary>The instance a caller means when it names none.</summary>
    string DefaultInstance { get; }

    /// <summary>
    /// The instances a caller can choose between, independent of credential availability, in
    /// stable order and bounded by the implementation, each marked as configured or implicit.
    /// </summary>
    IReadOnlyList<AdvertisedUsageInstance> ListInstances();

    /// <summary>Whether <paramref name="instance"/> names an account this source reports on.</summary>
    /// <param name="instance">The requested instance key.</param>
    bool Serves(string instance);

    /// <summary>
    /// Returns the cached account state immediately, invalidating state for a rotated credential.
    /// Never fetches upstream.
    /// </summary>
    /// <param name="instance">The requested instance key.</param>
    ProviderAccountQuotaState ReadQuota(string instance);

    /// <summary>
    /// Requests one bounded upstream refresh; concurrent and too-frequent requests return the current
    /// state instead of queuing. <paramref name="force"/> bypasses only the success cache.
    /// </summary>
    /// <param name="instance">The requested instance key.</param>
    /// <param name="force">Whether to refresh before a cached success expires.</param>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    Task<ProviderAccountQuotaState> RefreshQuotaAsync(string instance, bool force, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the account and header facts for one stable credential generation, or <c>null</c> when
    /// the instance has no attributable credential or it rotated during the read. Never fetches upstream.
    /// </summary>
    /// <param name="instance">The requested instance key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    ProviderAccountUsage? ReadUsage(string instance, CancellationToken cancellationToken);

    /// <summary>Responses observed without verified account attribution; not quota units.</summary>
    long LegacyUnattributedObservations { get; }
}
