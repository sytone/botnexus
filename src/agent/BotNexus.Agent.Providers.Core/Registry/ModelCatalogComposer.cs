namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Runs <see cref="IModelCatalogContributor"/>s in their declared order. This is the only place
/// catalogue order is decided, so the gateway and the CLI compose identical registries whatever
/// order DI happens to enumerate the contributors in.
/// </summary>
public static class ModelCatalogComposer
{
    /// <summary>
    /// Orders contributors by <see cref="IModelCatalogContributor.Precedence"/> and then by the
    /// ordinal full name of their type, dropping duplicate registrations of the same type.
    /// </summary>
    /// <param name="contributors">The contributors, in any order.</param>
    public static IReadOnlyList<IModelCatalogContributor> Order(IEnumerable<IModelCatalogContributor> contributors)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        return contributors
            .GroupBy(c => c.GetType())
            .Select(g => g.First())
            .OrderBy(c => c.Precedence)
            .ThenBy(c => c.GetType().FullName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Registers every contributor's static catalogue in order.
    /// </summary>
    /// <param name="contributors">The contributors, in any order.</param>
    /// <param name="context">The shared registration context.</param>
    public static void RegisterCatalogs(IEnumerable<IModelCatalogContributor> contributors, ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var contributor in Order(contributors))
            contributor.RegisterCatalog(context);
    }

    /// <summary>
    /// Collects every contributor's discovery providers, in contributor order.
    /// </summary>
    /// <param name="contributors">The contributors, in any order.</param>
    /// <param name="context">The shared discovery context.</param>
    public static IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(
        IEnumerable<IModelCatalogContributor> contributors,
        ModelDiscoveryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Order(contributors).SelectMany(c => c.CreateDiscoveryProviders(context)).ToList();
    }
}
