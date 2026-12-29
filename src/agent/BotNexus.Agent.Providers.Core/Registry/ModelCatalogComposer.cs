namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Runs <see cref="IModelCatalogContributor"/>s in their declared order. This is the only place
/// catalogue order is decided, so the gateway and the CLI compose identical registries whatever
/// order DI happens to enumerate the contributors in.
/// </summary>
public sealed class ModelCatalogComposer
{
    /// <summary>
    /// Captures the contributors in their composition order: ascending
    /// <see cref="IModelCatalogContributor.Precedence"/>, then the ordinal full name of their type,
    /// with duplicate registrations of the same type dropped.
    /// </summary>
    /// <param name="contributors">The contributors, in any order (typically every one registered in DI).</param>
    public ModelCatalogComposer(IEnumerable<IModelCatalogContributor> contributors)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        Contributors = contributors
            .DistinctBy(c => c.GetType())
            .OrderBy(c => c.Precedence)
            .ThenBy(c => c.GetType().FullName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The contributors in the order they register and discover.</summary>
    public IReadOnlyList<IModelCatalogContributor> Contributors { get; }

    /// <summary>
    /// Registers every contributor's static catalogue in order. Earlier contributors win an
    /// unqualified model-id lookup (<see cref="ModelRegistry.FindModel"/>).
    /// </summary>
    /// <param name="context">The shared registration context.</param>
    public void RegisterCatalogs(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ApplyProviderAliases(context.Registry, context.ConfiguredInstances);
        foreach (var contributor in Contributors)
            contributor.RegisterCatalog(context);
    }

    /// <summary>
    /// Replaces the registry's provider-key aliases with those every contributor claims under
    /// <paramref name="configured"/>. Hosts call it again whenever the configuration reloads, so an
    /// alias follows the instances' current ownership rather than the configuration at startup. When
    /// two contributors claim the same alias, the earlier one in composition order wins. A claim that
    /// would redirect a key that has models of its own to a key that has none is not applied: static
    /// catalogues are composed once, so after a reload such an alias would hide working models.
    /// </summary>
    /// <param name="registry">The registry whose aliases are replaced.</param>
    /// <param name="configured">Every configured provider instance, in configuration order.</param>
    public void ApplyProviderAliases(ModelRegistry registry, IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(configured);
        var withModels = registry.GetProviders().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var contributor in Contributors)
        {
            foreach (var (alias, canonical) in contributor.GetProviderAliases(configured))
            {
                if (withModels.Contains(alias) && !withModels.Contains(canonical))
                    continue;
                aliases.TryAdd(alias, canonical);
            }
        }

        registry.ReplaceProviderAliases(aliases);
    }

    /// <summary>
    /// Registers every contributor's static catalogue and collects its discovery providers, in
    /// contributor order, reserving each discovery provider's key in the registry as it goes. The
    /// reservation is what gives a discovery-only provider (a GHE.com Copilot tenant has no static
    /// catalogue) its contributor's precedence for unqualified model ids (#5295); its models arrive
    /// later, when discovery runs, but rank where the contributor does. Within one contributor, keys
    /// with a static catalogue rank ahead of keys known only through discovery.
    /// </summary>
    /// <param name="catalog">The shared registration context.</param>
    /// <param name="discovery">The shared discovery context.</param>
    /// <returns>Every contributor's discovery providers, in contributor order.</returns>
    public IReadOnlyList<IModelDiscoveryProvider> ComposeCatalogs(ModelCatalogContext catalog, ModelDiscoveryContext discovery)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(discovery);
        ApplyProviderAliases(catalog.Registry, catalog.ConfiguredInstances);
        var providers = new List<IModelDiscoveryProvider>();
        foreach (var contributor in Contributors)
        {
            contributor.RegisterCatalog(catalog);
            foreach (var provider in contributor.CreateDiscoveryProviders(discovery))
            {
                catalog.Registry.ReserveProvider(provider.ProviderKey);
                providers.Add(provider);
            }
        }

        return providers;
    }
}
