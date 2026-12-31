namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// A provider package's model catalogue. Hosts discover every implementation from DI and run them
/// through <see cref="ModelCatalogComposer"/>, so adding a provider never edits core or the host's
/// composition: the provider ships its contributor and is picked up with the rest.
/// </summary>
/// <remarks>
/// Implementations must be stateless and have a public parameterless constructor: the CLI composes
/// catalogues without the gateway's ports, and discovery rejects an implementation that needs them.
/// </remarks>
public interface IModelCatalogContributor : IStatelessProviderContract
{
    /// <summary>
    /// The contributor's position in registration order; lower registers first. Every provider key the
    /// contributor registers statically or discovers ranks at this position, so this decides which
    /// provider an unqualified model id resolves to when several providers register the same id (see
    /// <see cref="ModelRegistry.FindModel"/>); it is part of the contract, not a tie-breaker. Within
    /// one contributor, keys with a static catalogue rank ahead of keys known only through discovery.
    /// Contributors with equal precedence register in ordinal order of their type's full name.
    /// </summary>
    int Precedence { get; }

    /// <summary>
    /// Registers the provider's static catalogue (possibly nothing) for the instances it owns.
    /// Must not perform I/O.
    /// </summary>
    /// <param name="context">The registry and provider-neutral configuration inputs.</param>
    void RegisterCatalog(ModelCatalogContext context);

    /// <summary>
    /// Returns the provider-key aliases (alias → canonical provider key) this provider claims under
    /// <paramref name="configured"/>, or none. The host re-evaluates them on every catalogue build and
    /// configuration reload and replaces the registry's whole alias set, so an alias must be a pure
    /// function of the configuration: claim one only while both keys are still this provider's.
    /// Must not perform I/O.
    /// </summary>
    /// <param name="configured">Every provider instance the operator configured, in configuration order.</param>
    IReadOnlyDictionary<string, string> GetProviderAliases(IReadOnlyList<ConfiguredProviderInstance> configured)
        => NoProviderAliases;

    private static readonly IReadOnlyDictionary<string, string> NoProviderAliases = new Dictionary<string, string>();

    /// <summary>
    /// Returns one live discovery provider per configured instance this provider can discover, or
    /// an empty list. Discovery is invoked by the host after every catalogue is registered and
    /// overlays the static entries.
    /// </summary>
    /// <param name="context">Credential, endpoint, HTTP and logging inputs.</param>
    IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context);
}
