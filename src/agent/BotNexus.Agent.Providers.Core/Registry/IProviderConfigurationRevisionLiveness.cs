namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Tells whether the host's live provider configuration is still the revision a
/// <see cref="ProviderConfigurationRevision"/> was captured from. Live host authorities (endpoint and
/// credential resolution) read the current configuration, so a consumer that combines them with a
/// captured revision checks this around each lookup to never pair values from two revisions.
/// Liveness is scoped per instance, so editing one instance never withholds another's values.
/// </summary>
public interface IProviderConfigurationRevisionLiveness
{
    /// <summary>
    /// <c>true</c> while no reload has changed what <paramref name="providerInstance"/> resolves to since
    /// the capture. For an instance the revision declares, only an edit to that declaration counts; any
    /// other name (one a provider resolves through an alias or a default) may resolve through any
    /// declaration, so any provider edit counts. Implementations must be monotonic: once <c>false</c>,
    /// it stays <c>false</c>, even if a later reload restores the captured values, because a lookup in
    /// between may have read the other revision.
    /// </summary>
    /// <param name="providerInstance">The instance key a lookup was made for.</param>
    bool IsCurrent(string providerInstance);
}