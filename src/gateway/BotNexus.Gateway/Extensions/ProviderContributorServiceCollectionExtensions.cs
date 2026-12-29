using System.Reflection;
using System.Runtime.Loader;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Embeddings;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Gateway.Extensions;

/// <summary>
/// Discovers the provider contracts (every interface deriving from <see cref="IProviderContract"/>,
/// such as <see cref="IModelCatalogContributor"/>, <see cref="IApiProviderContributor"/>,
/// <see cref="IEmbeddingProviderFactory"/> and <see cref="IProviderAuthContributor"/>) and the
/// <see cref="IProviderModule"/> shipped by every provider package deployed with the host, so the host
/// never names a provider. Adding a provider package to the build is enough for its transports,
/// catalogue, services and authentication rules to participate, and adding a contract needs no edit
/// here. Extension-loaded providers contribute the same contracts through the extension loader, except
/// an <see cref="IDeployedProviderContract"/>, which only this deployed set may supply.
/// </summary>
public static class ProviderContributorServiceCollectionExtensions
{
    /// <summary>The file-name prefix every built-in provider package assembly carries.</summary>
    public const string ProviderAssemblyPrefix = "BotNexus.Agent.Providers.";

    /// <summary>
    /// Registers, as singletons, every implementation of the provider contracts found in the provider
    /// package assemblies next to the host, and adds the <see cref="ModelCatalogComposer"/> that
    /// orders and runs the catalogue contributors. Provider modules are applied separately by
    /// <see cref="AddProviderModules(IServiceCollection)"/>.
    /// Registration is idempotent; catalogue ordering is decided by the composer, never by DI order.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddProviderContributors(this IServiceCollection services)
        => AddProviderContributors(services, hostContracts: []);

    /// <summary>
    /// Registers the provider contracts as <see cref="AddProviderContributors(IServiceCollection)"/>
    /// does and, in the same pass over the provider assemblies, every public concrete
    /// implementation of <paramref name="hostContracts"/>. Host contracts are a host's own
    /// provider-facing extension points (for example the CLI's provider commands); unlike the
    /// provider contracts, their implementations may take constructor dependencies, which the host
    /// satisfies from the container. The host still never names a provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="hostContracts">The host-owned contract types to discover implementations of.</param>
    public static IServiceCollection AddProviderContributors(this IServiceCollection services, IReadOnlyCollection<Type> hostContracts)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(hostContracts);
        foreach (var assembly in ProviderAssemblies())
            AddProviderContributors(services, assembly, hostContracts);
        services.TryAddSingleton<ModelCatalogComposer>();
        return services;
    }

    /// <summary>
    /// Activates every implementation of <typeparamref name="TContract"/> shipped by the provider
    /// packages deployed with the host. A deployed contract is consulted before the host's container
    /// exists (for example the configuration source's reload guard), so a composition root activates
    /// it here, once, and hands the same instances to everything that needs them.
    /// </summary>
    /// <typeparam name="TContract">A contract deriving from <see cref="IDeployedProviderContract"/>.</typeparam>
    /// <exception cref="InvalidOperationException">An implementation has no public parameterless constructor.</exception>
    public static IReadOnlyList<TContract> CreateDeployedContracts<TContract>()
        where TContract : class, IDeployedProviderContract
    {
        var contracts = new List<TContract>();
        foreach (var assembly in ProviderAssemblies())
        {
            foreach (var type in ExportedTypes(assembly))
            {
                if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters || !typeof(TContract).IsAssignableFrom(type))
                    continue;

                contracts.Add((TContract)Activator.CreateInstance(RequireParameterlessConstructor(type))!);
            }
        }

        return contracts;
    }

    /// <summary>
    /// Registers the provider-contract implementations declared in <paramref name="assembly"/>.
    /// Exposed for hosts and tests that compose an explicit assembly set.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The provider package assembly to scan.</param>
    public static IServiceCollection AddProviderContributors(this IServiceCollection services, Assembly assembly)
        => AddProviderContributors(services, assembly, hostContracts: []);

    /// <summary>
    /// Registers the provider-contract and <paramref name="hostContracts"/> implementations
    /// declared in <paramref name="assembly"/>, reflecting over its types once.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The provider package assembly to scan.</param>
    /// <param name="hostContracts">The host-owned contract types to discover implementations of.</param>
    public static IServiceCollection AddProviderContributors(
        this IServiceCollection services, Assembly assembly, IReadOnlyCollection<Type> hostContracts)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(hostContracts);
        foreach (var type in ExportedTypes(assembly))
        {
            if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
                continue;

            // The container activates each provider-contract implementation, so it takes its
            // dependencies (HTTP clients, loggers, configuration ports) through its constructor.
            // Host contracts are a host's own extension points, resolved from its container too.
            Register(services, type, ProviderContracts(type));
            if (type.GetConstructors().Length > 0)
                Register(services, type, hostContracts.Where(contract => contract.IsAssignableFrom(type)));
        }

        return services;
    }

    /// <summary>
    /// Runs the <see cref="IProviderModule"/> of every provider package deployed with the host, so
    /// each package registers the runtime services its transports use, including its provider HTTP
    /// clients and the host's provider HTTP pipeline. Only a host that runs provider transports (the
    /// gateway) calls this; a host that merely composes provider contracts, such as the CLI, must not
    /// take on the pipeline, which replaces the container's unnamed <see cref="HttpClient"/>.
    /// Idempotent: each module runs once per container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddProviderModules(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (var assembly in ProviderAssemblies())
            AddProviderModules(services, assembly);
        return services;
    }

    /// <summary>
    /// Runs the <see cref="IProviderModule"/>s declared in <paramref name="assembly"/>, as
    /// <see cref="AddProviderModules(IServiceCollection)"/> does for the deployed provider packages.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The provider package assembly to scan.</param>
    public static IServiceCollection AddProviderModules(this IServiceCollection services, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in ExportedTypes(assembly))
        {
            if (type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters)
                TryApplyProviderModule(services, type);
        }

        return services;
    }

    /// <summary>
    /// The provider contracts <paramref name="implementation"/> implements: every interface that
    /// derives from <see cref="IProviderContract"/>, excluding the markers themselves.
    /// </summary>
    /// <param name="implementation">A candidate implementation type.</param>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="implementation"/> implements an <see cref="IStatelessProviderContract"/> but has no
    /// public parameterless constructor, so a host without the gateway's ports could not activate it.
    /// </exception>
    public static IReadOnlyList<Type> ProviderContracts(Type implementation)
    {
        ArgumentNullException.ThrowIfNull(implementation);
        var contracts = ImplementedProviderContracts(implementation);
        if (typeof(IStatelessProviderContract).IsAssignableFrom(implementation))
            RequireStatelessConstructor(implementation);
        if (typeof(IDeployedProviderContract).IsAssignableFrom(implementation))
            RequireParameterlessConstructor(implementation);

        return contracts;
    }

    private static IReadOnlyList<Type> ImplementedProviderContracts(Type implementation)
        => implementation.GetInterfaces().Where(contract =>
            contract != typeof(IProviderContract) && contract != typeof(IStatelessProviderContract)
            && contract != typeof(IDeployedProviderContract)
            && typeof(IProviderContract).IsAssignableFrom(contract)).ToArray();

    private static void RequireStatelessConstructor(Type implementation)
    {
        if (implementation.GetConstructor(Type.EmptyTypes) is null)
        {
            throw new InvalidOperationException(
                $"'{implementation.FullName}' implements a stateless provider contract but has no public parameterless constructor. "
                + "Hosts such as the CLI activate these contracts without the gateway's ports.");
        }
    }

    private static Type RequireParameterlessConstructor(Type implementation)
        => implementation.GetConstructor(Type.EmptyTypes) is not null
            ? implementation
            : throw new InvalidOperationException(
                $"'{implementation.FullName}' implements a deployed provider contract but has no public parameterless constructor. "
                + "Hosts activate these contracts before their container exists.");

    private static void Register(IServiceCollection services, Type type, IEnumerable<Type> contracts)
    {
        foreach (var contract in contracts)
            services.TryAddEnumerable(ServiceDescriptor.Singleton(contract, type));
    }

    // A module runs once per container even though hosts call AddProviderModules from several
    // composition roots and the extension loader applies extension modules through the same path:
    // its descriptor marks it as applied, because running it twice would attach the provider handlers
    // to its HTTP clients twice. Returns whether this call applied the module. A module that cannot be
    // activated fails loudly: skipping it would load its provider without the clients and options it
    // configures (such as redirect refusal), and the extension loader rolls back on the exception.
    internal static bool TryApplyProviderModule(IServiceCollection services, Type moduleType)
    {
        if (!typeof(IProviderModule).IsAssignableFrom(moduleType))
            return false;

        if (moduleType.GetConstructor(Type.EmptyTypes) is null)
        {
            throw new InvalidOperationException(
                $"Provider module '{moduleType.FullName}' has no public parameterless constructor, so it cannot configure its services.");
        }

        if (services.Any(d => d.ServiceType == typeof(IProviderModule) && d.ImplementationType == moduleType))
            return false;

        if (Activator.CreateInstance(moduleType) is not IProviderModule module)
            return false;

        services.Add(ServiceDescriptor.Singleton(typeof(IProviderModule), moduleType));
        module.ConfigureServices(new ProviderModuleBuilder(services));
        return true;
    }

    private sealed class ProviderModuleBuilder(IServiceCollection services) : IProviderModuleBuilder
    {
        public IServiceCollection Services => services;

        public IProviderModuleBuilder AddProviderHttpClient(string name, ProviderHttpClientOptions options)
        {
            services.AddProviderHttpPipeline().AddProviderHttpClient(name, options);
            return this;
        }
    }

    /// <summary>
    /// The provider contracts an extension-loaded <paramref name="implementation"/> may supply: every
    /// provider contract except an <see cref="IDeployedProviderContract"/>, which the host has already
    /// consulted before extensions load. Only the contracts that will be registered are held to the
    /// constructor rules, so a refused deployed-only contract never fails the extension's load.
    /// </summary>
    /// <param name="implementation">A candidate implementation type from an extension assembly.</param>
    /// <exception cref="InvalidOperationException">
    /// A supplied contract is an <see cref="IStatelessProviderContract"/> but <paramref name="implementation"/>
    /// has no public parameterless constructor.
    /// </exception>
    public static IReadOnlyList<Type> ExtensionProviderContracts(Type implementation)
    {
        ArgumentNullException.ThrowIfNull(implementation);
        var contracts = ImplementedProviderContracts(implementation)
            .Where(contract => !typeof(IDeployedProviderContract).IsAssignableFrom(contract)).ToArray();
        if (contracts.Any(contract => typeof(IStatelessProviderContract).IsAssignableFrom(contract)))
            RequireStatelessConstructor(implementation);

        return contracts;
    }

    /// <summary>
    /// The deployed-only provider contracts <paramref name="implementation"/> implements. An extension's
    /// implementation of these is refused, never activated, so no constructor rule applies.
    /// </summary>
    /// <param name="implementation">A candidate implementation type from an extension assembly.</param>
    public static IReadOnlyList<Type> HostOnlyProviderContracts(Type implementation)
    {
        ArgumentNullException.ThrowIfNull(implementation);
        return ImplementedProviderContracts(implementation)
            .Where(contract => typeof(IDeployedProviderContract).IsAssignableFrom(contract)).ToArray();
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
