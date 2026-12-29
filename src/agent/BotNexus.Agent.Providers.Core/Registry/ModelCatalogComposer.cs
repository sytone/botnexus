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
        foreach (var contributor in Contributors)
            contributor.RegisterCatalog(context);
    }

    /// <summary>
    /// Collects every contributor's discovery providers, in contributor order.
    /// </summary>
    /// <param name="context">The shared discovery context.</param>
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Contributors.SelectMany(c => c.CreateDiscoveryProviders(context)).ToList();
    }
}
