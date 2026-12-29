using System.IO.Abstractions;
using BotNexus.Gateway.Configuration.Store;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// The single composition root for the platform configuration read pipeline (#3504).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> Before it, the gateway built the provider pipeline in <c>Program.cs</c>
/// while seventeen other call sites - fourteen of them CLI commands - read and bound
/// the JSON projection by hand through <c>PlatformConfigLoader</c>. Those hand-loads could not see
/// the SQLite store, got no hot reload, and did not benefit from the last-known-good protection in
/// <see cref="ResilientJsonConfigurationSource"/> (#2358), because all three of those live in the
/// provider pipeline rather than in the file read.
/// </para>
/// <para>
/// <b>Provider order is the precedence rule.</b> JSON first, store second, so any key the store
/// holds wins. That is the whole of the rule - there is no flag, no gate, and no BotNexus code that
/// decides which source is authoritative. Registering the store only when <c>config.db</c> exists
/// keeps an installation that never enabled it byte-identical to file-only behaviour.
/// </para>
/// <para>
/// <b>Everything after this point is framework.</b> Binding, change tokens, reload, and
/// <c>IOptionsMonitor</c> notification are all <c>Microsoft.Extensions.Configuration</c>'s job. This
/// class adds sources and stops.
/// </para>
/// </remarks>
public static class PlatformConfigurationSources
{
    private const string GeneratedProjectionFileName = "config.json";

    /// <summary>
    /// Resolves where the generated projection lives inside <paramref name="homePath"/>. Kept
    /// internal so the projection filename stays a detail of this assembly's composition and
    /// writer factories rather than becoming a caller-held configuration identity.
    /// </summary>
    internal static string ProjectionPathForHome(string homePath) => Path.Combine(homePath, GeneratedProjectionFileName);

    /// <summary>
    /// Builds the effective configuration rooted at a BotNexus home.
    /// </summary>
    /// <remarks>
    /// This is the ordinary runtime composition boundary. Backend names are resolved here rather
    /// than accepted from callers, so generated projections cannot become configuration identity.
    /// </remarks>
    public static IOptionsMonitor<PlatformConfig> BuildMonitorForHome(
        string homePath,
        Action<string, Exception?>? onLoadFailure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homePath);

        return BuildMonitor(ProjectionPathForHome(homePath), onLoadFailure);
    }

    /// <summary>
    /// Adds the platform configuration sources for <paramref name="configPath"/>, in precedence
    /// order.
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="configPath">Absolute path to the generated configuration projection.</param>
    /// <param name="onLoadFailure">
    /// Invoked with a human-readable reason when a source rejects a load and retains its previously
    /// loaded values. Null discards the diagnostic, which is appropriate for short-lived processes
    /// with no logging pipeline yet.
    /// </param>
    /// <param name="fileSystem">
    /// Filesystem used for the store-existence probe. Callers that inject a filesystem - the CLI
    /// commands under test do - must pass it, or the probe hits the real disk while everything else
    /// reads the mock, and the resulting configuration is neither.
    /// </param>
    /// <param name="providerAuth">
    /// The provider-owned rules a reloaded configuration file must also satisfy before it replaces the
    /// last-known-good configuration. Required so a read-only composition that applies none says so
    /// with an explicit <c>null</c>.
    /// </param>
    public static IConfigurationBuilder AddPlatformConfiguration(
        this IConfigurationBuilder builder,
        string configPath,
        ProviderAuthConfigurationValidator? providerAuth,
        Action<string, Exception?>? onLoadFailure = null,
        IFileSystem? fileSystem = null)
    {
        AddPlatformConfigurationCore(builder, configPath, onLoadFailure, onLoadFailure, fileSystem, reloadOnChange: true, providerAuth);
        return builder;
    }

    // The projection and the store report load failures separately so a strict read can tell an
    // unreadable authority from a stale or corrupt compatibility projection. Returns whether the
    // store was registered.
    private static bool AddPlatformConfigurationCore(
        IConfigurationBuilder builder,
        string configPath,
        Action<string, Exception?>? onProjectionLoadFailure,
        Action<string, Exception?>? onStoreLoadFailure,
        IFileSystem? fileSystem,
        bool reloadOnChange,
        ProviderAuthConfigurationValidator? providerAuth)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        var fs = fileSystem ?? new FileSystem();

        builder.AddResilientJsonFile(
            configPath,
            providerAuth,
            optional: true,
            reloadOnChange: reloadOnChange,
            onLoadFailure: onProjectionLoadFailure);

        // #3514: registered whenever the store FILE exists, and the file is created by an explicit
        // operator action (`botnexus config store enable`) rather than by a startup side effect.
        //
        // The existence check is a genuine signal, not a guard against cost: the store file existing
        // IS the opt-in. What was broken was that nothing could ever create it - the only writer was
        // the shadow migration deleted in #3510 - so this branch was unreachable by any supported
        // action. Providing the writer is what makes the check meaningful.
        var directory = fs.Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, fs);
            if (fs.File.Exists(storePath))
            {
                builder.AddSqliteConfigStore(
                    new SqliteConfigStore($"Data Source={storePath}"),
                    onStoreLoadFailure);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads a one-shot configuration snapshot rooted at a BotNexus home, releasing its providers
    /// before returning. Use this for short-lived CLI reads that do not observe reloads.
    /// </summary>
    /// <remarks>
    /// Unlike the reloadable pipeline, a one-shot read has no previous values to retain, so an
    /// unreadable authority would otherwise bind as an empty configuration and be reported as
    /// "nothing configured". The store is the authority when it exists; a projection that fails to
    /// load beside it is ignored because the store already wins every key it holds. Without a store
    /// the projection is the only source, so its failure is the authority's failure.
    /// </remarks>
    /// <exception cref="PlatformConfigUnreadableException">The authoritative source could not be read.</exception>
    public static PlatformConfig BuildSnapshotForHome(string homePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homePath);

        Exception? projectionFailure = null;
        Exception? storeFailure = null;
        var builder = new ConfigurationBuilder();
        var storeRegistered = AddPlatformConfigurationCore(
            builder,
            ProjectionPathForHome(homePath),
            // A report without an exception is a readable projection that failed semantic
            // validation; its parsed document is retained and is what an operator lists while
            // repairing it, so only a failure to read the projection makes it unreadable.
            (message, ex) =>
            {
                if (ex is not null)
                    projectionFailure ??= new PlatformConfigUnreadableException(message, ex);
            },
            (message, ex) => storeFailure ??= new PlatformConfigUnreadableException(message, ex),
            fileSystem: null,
            reloadOnChange: false,
            // A one-shot read reports what is configured, including a binding the gateway would
            // refuse, so an operator can see and repair it; writers and the gateway enforce the rules.
            providerAuth: null);
        var configuration = builder.Build();

        var failure = storeRegistered ? storeFailure : projectionFailure;
        if (failure is not null)
        {
            ((IDisposable)configuration).Dispose();
            throw failure;
        }

        return BuildSnapshot(configuration, ProjectionPathForHome(homePath));
    }

    /// <summary>
    /// Reads a one-shot configuration snapshot without retaining file watchers or store polling.
    /// </summary>
    public static PlatformConfig BuildSnapshot(string configPath)
    {
        var builder = new ConfigurationBuilder();
        AddPlatformConfigurationCore(builder, configPath, null, null, null, reloadOnChange: false, providerAuth: null);
        return BuildSnapshot(builder.Build(), configPath);
    }

    /// <summary>
    /// Reads a one-shot configuration snapshot through an injected filesystem.
    /// </summary>
    public static PlatformConfig BuildSnapshot(string configPath, IFileSystem fileSystem)
        => BuildSnapshot(BuildInjectedConfiguration(configPath, fileSystem, null), configFilePath: null);

    /// <summary>
    /// Builds a bound, reloadable <see cref="PlatformConfig"/> monitor for a process with no host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Callers that need a single read rather than reload notifications should use
    /// <see cref="BuildSnapshot(string)"/> so its providers are released after binding.
    /// </para>
    /// <para>
    /// This is composition, not loading. Every step - parse, bind, validate, fall back to
    /// last-known-good - is performed by the framework and by the sources added above.
    /// </para>
    /// </remarks>
    public static IOptionsMonitor<PlatformConfig> BuildMonitor(
        string configPath,
        Action<string, Exception?>? onLoadFailure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddPlatformConfiguration(configPath, providerAuth: null, onLoadFailure)
            .Build();

        return BuildMonitor(configuration, configPath);
    }

    /// <summary>
    /// Builds a bound <see cref="PlatformConfig"/> reading through an injected
    /// <paramref name="fileSystem"/> rather than the physical disk (#3824).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a second overload rather than a parameter on the first.</b> The framework's JSON file
    /// provider is backed by a PHYSICAL file provider and cannot read an
    /// <see cref="IFileSystem"/> abstraction. Two CLI call sites take an injected filesystem, and
    /// that is precisely why they were left behind when the other twelve migrated: routing them
    /// through the physical pipeline would read the real disk while the caller supplied a mock.
    /// </para>
    /// <para>
    /// The fix is to feed the framework a STREAM obtained from the injected filesystem
    /// (<c>AddJsonStream</c>), then add the SQLite store in the same precedence order as everywhere
    /// else. Parsing, binding and precedence remain the framework's job; this still adds sources and
    /// stops. What it gives up relative to the physical overload is hot reload and the
    /// last-known-good retention of <see cref="ResilientJsonConfigurationSource"/>, neither of which
    /// is reachable for a stream in a short-lived CLI process anyway - and unlike the hand-load it
    /// replaces, it can see the store.
    /// </para>
    /// </remarks>
    public static IOptionsMonitor<PlatformConfig> BuildMonitor(
        string configPath,
        IFileSystem fileSystem,
        Action<string, Exception?>? onLoadFailure = null)
        => BuildMonitor(BuildInjectedConfiguration(configPath, fileSystem, onLoadFailure), configFilePath: null);

    private static IConfigurationRoot BuildInjectedConfiguration(
        string configPath,
        IFileSystem fileSystem,
        Action<string, Exception?>? onLoadFailure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(fileSystem);

        var builder = new ConfigurationBuilder();

        if (fileSystem.File.Exists(configPath))
        {
            // Copied into memory deliberately. AddJsonStream does not read at Add time - the provider
            // reads when the builder is built, which happens below - so handing it a stream we then
            // close yields an empty, silently wrong configuration.
            var buffer = new MemoryStream(fileSystem.File.ReadAllBytes(configPath));
            builder.AddAcceptedRawJsonStream(buffer);
        }

        var directory = fileSystem.Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, fileSystem);
            if (fileSystem.File.Exists(storePath))
            {
                builder.AddSqliteConfigStore(
                    new SqliteConfigStore($"Data Source={storePath}"),
                    onLoadFailure);
            }
        }

        // The stream provider retains the exact parsed document, so post-configuration can perform
        // raw-shape normalization without rereading a physical file that may not exist (or may be
        // stale relative to a higher-precedence SQLite provider).
        return builder.Build();
    }

    private static PlatformConfig BuildSnapshot(IConfigurationRoot configuration, string? configFilePath)
    {
        using var rootLifetime = (IDisposable)configuration;
        using var services = BuildServices(configuration, configFilePath);
        return services.GetRequiredService<IOptionsMonitor<PlatformConfig>>().CurrentValue;
    }

    private static IOptionsMonitor<PlatformConfig> BuildMonitor(
        IConfiguration configuration,
        string? configFilePath)
        => BuildServices(configuration, configFilePath).GetRequiredService<IOptionsMonitor<PlatformConfig>>();

    private static ServiceProvider BuildServices(IConfiguration configuration, string? configFilePath)
    {
        var services = new ServiceCollection();
        // IConfiguration must be registered, not merely used to bind: PlatformConfigPostConfigure
        // resolves it to re-read raw JSON for the parts of the document a POCO binding cannot carry
        // (agent raw elements, and the absent-vs-explicit-null distinction). Omitting it produced
        // "Unable to resolve service for type 'IConfiguration'" at the first options access, which
        // surfaced to the operator as "Unable to load config".
        services.AddSingleton<IConfiguration>(configuration);
        services.Configure<PlatformConfig>(configuration);
        services.AddSingleton<IPostConfigureOptions<PlatformConfig>>(
            new PlatformConfigPostConfigure(configuration, configFilePath));

        return services.BuildServiceProvider();
    }
}
