using BotNexus.Agent.Providers.Core;

namespace BotNexus.Agent.Providers.Core.Authentication;

/// <summary>
/// Supplies a provider package's authentication rules to the host. The host keeps credential storage,
/// selection and refresh orchestration provider-neutral and asks every contributor which one owns an
/// instance, so adding a provider never requires a host change.
/// </summary>
/// <remarks>
/// Implementations must be stateless and have a public parameterless constructor so hosts can
/// discover them without provider-specific wiring. If two contributors claim the same instance, the
/// host treats it as a wiring fault and refuses every credential for that instance. Only deployed
/// provider packages may contribute auth rules, because they also validate configuration before
/// extensions load.
/// </remarks>
public interface IProviderAuthContributor : IDeployedProviderContract
{
    /// <summary>
    /// Metadata the host stamps on every provider call before the owning policy binds its own, so a
    /// caller-supplied value can never survive a resolution that produced a different credential.
    /// Empty when the provider stamps no execution metadata.
    /// </summary>
    IReadOnlyDictionary<string, object> UnboundExecutionMetadata { get; }

    /// <summary>
    /// Returns the other instance keys that name the same instance as <paramref name="instanceKey"/>
    /// (legacy aliases), in lookup order. Used for configuration and stored-credential lookup when
    /// nothing is recorded under the exact key. Empty when the key has no aliases or is not owned.
    /// </summary>
    /// <param name="instanceKey">The provider-instance key.</param>
    IReadOnlyList<string> GetEquivalentInstanceKeys(string instanceKey);

    /// <summary>
    /// Returns the authentication policy for <paramref name="instance"/>, or <c>null</c> when this
    /// provider does not own it. Must not perform I/O.
    /// </summary>
    /// <param name="instance">The instance and its selected configuration.</param>
    IProviderAuthPolicy? GetPolicy(ProviderAuthInstance instance);
}
