namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Tells whether the host's live provider configuration is still the revision a
/// <see cref="ProviderConfigurationRevision"/> was captured from. Live host authorities (endpoint and
/// credential resolution) read the current configuration, so a consumer that combines them with a
/// captured revision checks this around each lookup to never pair values from two revisions.
/// </summary>
public interface IProviderConfigurationRevisionLiveness
{
    /// <summary>
    /// <c>true</c> while no reload has changed the provider configuration since the capture.
    /// Implementations must be monotonic: once <c>false</c>, it stays <c>false</c>, even if a later
    /// reload restores the captured values, because a lookup in between may have read the other revision.
    /// </summary>
    bool IsCurrent { get; }
}