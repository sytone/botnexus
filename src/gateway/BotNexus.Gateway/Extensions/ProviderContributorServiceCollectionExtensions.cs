using System.Reflection;
using System.Runtime.Loader;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Gateway.Extensions;

/// <summary>
/// Discovers the provider contracts (every interface deriving from <see cref="IProviderContract"/>,
/// such as <see cref="IModelCatalogContributor"/> and <see cref="IProviderServiceContributor"/>)
/// shipped by every provider package deployed with the host, so the host never names a provider.
/// Adding a provider package to the build is enough for it to participate, and adding a contract
/// needs no edit here; extension-loaded providers contribute the same contracts through the
/// extension loader.
/// </summary>
public static class ProviderContributorServiceCollectionExtensions
{
    /// <summary>The file-name prefix every built-in provider package assembly carries.</summary>
    public const string ProviderAssemblyPrefix = "BotNexus.Agent.Providers.";

    /// <summary>
    /// Registers, as singletons, every public parameterless implementation of the provider
    /// contracts found in the provider package assemblies next to the host, plus the
    /// <see cref="ModelCatalogComposer"/> that orders and runs the catalogue contributors.
    /// Registration is idempotent; ordering is decided by the composers, never by DI order.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddProviderContributors(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (var assembly in ProviderAssemblies())
            AddProviderContributors(services, assembly);
        services.TryAddSingleton<ModelCatalogComposer>();
        return services;
    }

    /// <summary>
    /// Registers the provider-contract implementations declared in <paramref name="assembly"/>.
    /// Exposed for hosts and tests that compose an explicit assembly set.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The provider package assembly to scan.</param>
    public static IServiceCollection AddProviderContributors(this IServiceCollection services, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        RegisterImplementations(services, assembly, ProviderContracts, type => type.GetConstructor(Type.EmptyTypes) is not null);
        return services;
    }

    /// <summary>
    /// The provider contracts <paramref name="implementation"/> implements: every interface that
    /// derives from <see cref="IProviderContract"/>, excluding the marker itself.
    /// </summary>
    /// <param name="implementation">A candidate implementation type.</param>
    public static IEnumerable<Type> ProviderContracts(Type implementation)
    {
        ArgumentNullException.ThrowIfNull(implementation);
        return implementation.GetInterfaces().Where(contract =>
            contract != typeof(IProviderContract) && typeof(IProviderContract).IsAssignableFrom(contract));
    }

    /// <summary>
    /// Registers, as singletons, every public concrete implementation of <paramref name="contracts"/>
    /// found in the provider package assemblies next to the host. Unlike the provider contracts,
    /// these implementations may take constructor dependencies, which the host satisfies from the
    /// container; a host uses this for its own provider-facing extension points (for example the
    /// CLI's provider commands) without naming any provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="contracts">The contract types to discover implementations of.</param>
    public static IServiceCollection AddProviderContracts(this IServiceCollection services, IReadOnlyCollection<Type> contracts)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(contracts);
        foreach (var assembly in ProviderAssemblies())
            AddProviderContracts(services, assembly, contracts);
        return services;
    }

    /// <summary>
    /// Registers the implementations of <paramref name="contracts"/> declared in
    /// <paramref name="assembly"/>. Exposed for hosts and tests that compose an explicit assembly set.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The provider package assembly to scan.</param>
    /// <param name="contracts">The contract types to discover implementations of.</param>
    public static IServiceCollection AddProviderContracts(this IServiceCollection services, Assembly assembly, IReadOnlyCollection<Type> contracts)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(contracts);
        RegisterImplementations(
            services,
            assembly,
            type => contracts.Where(contract => contract.IsAssignableFrom(type)),
            type => type.GetConstructors().Length > 0);
        return services;
    }

    private static void RegisterImplementations(
        IServiceCollection services,
        Assembly assembly,
        Func<Type, IEnumerable<Type>> contractsOf,
        Func<Type, bool> isConstructible)
    {
        foreach (var type in ExportedTypes(assembly))
        {
            if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters || !isConstructible(type))
                continue;

            foreach (var contract in contractsOf(type))
                services.TryAddEnumerable(ServiceDescriptor.Singleton(contract, type));
        }
    }

    // The provider packages are ordinary project references of the host, so they sit next to it in
    // the application base directory and are resolvable by name from the default load context.
    // Core is the contract assembly itself and contributes nothing.
    private static IEnumerable<Assembly> ProviderAssemblies()
    {
        var coreName = typeof(IModelCatalogContributor).Assembly.GetName().Name;
        var baseDirectory = AppContext.BaseDirectory;
        if (!Directory.Exists(baseDirectory))
            yield break;

        foreach (var path in Directory.EnumerateFiles(baseDirectory, ProviderAssemblyPrefix + "*.dll").Order(StringComparer.Ordinal))
        {
            AssemblyName name;
            try
            {
                name = AssemblyName.GetAssemblyName(path);
            }
            catch (BadImageFormatException)
            {
                continue;
            }

            if (string.Equals(name.Name, coreName, StringComparison.Ordinal))
                continue;

            if (TryLoad(name) is { } assembly)
                yield return assembly;
        }
    }

    // A provider DLL left in the output directory by an earlier build is not in the host's
    // dependency graph and may not resolve by name. It is not part of this host, so skip it
    // instead of letting an unrelated stale file abort startup.
    internal static Assembly? TryLoad(AssemblyName name)
    {
        try
        {
            return AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    // GetExportedTypes throws the raw loader exception for a single unloadable public type, which
    // would discard every other contributor in the assembly. GetTypes reports the loadable types
    // alongside the failures, matching the extension loader's partial-result handling.
    internal static IEnumerable<Type> ExportedTypes(Assembly assembly)
    {
        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
        }

        return types.OfType<Type>().Where(type => type.IsVisible);
    }
}
