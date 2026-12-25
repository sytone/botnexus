using System.IO.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>The single SQLite-only composition root for platform configuration.</summary>
public static class PlatformConfigurationSources
{
    private const string GeneratedProjectionFileName = "config.json";

    /// <summary>Builds runtime options for the selected home, never from its JSON projection.</summary>
    public static IOptionsMonitor<PlatformConfig> BuildMonitorForHome(
        string homePath, Action<string, Exception?>? onLoadFailure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homePath);
        return BuildMonitor(Path.Combine(homePath, GeneratedProjectionFileName), onLoadFailure);
    }

    /// <summary>Bootstraps verified authority and adds its sole runtime provider.</summary>
    public static IConfigurationBuilder AddPlatformConfiguration(
        this IConfigurationBuilder builder,
        string configPath,
        Action<string, Exception?>? onLoadFailure = null,
        IFileSystem? fileSystem = null,
        IConfigAuthorityFactory? authorityFactory = null)
        => AddPlatformConfigurationCore(builder, configPath, onLoadFailure, fileSystem, authorityFactory, reloadOnChange: true);

    private static IConfigurationBuilder AddPlatformConfigurationCore(
        IConfigurationBuilder builder,
        string configPath,
        Action<string, Exception?>? onLoadFailure,
        IFileSystem? fileSystem,
        IConfigAuthorityFactory? authorityFactory,
        bool reloadOnChange)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        var fs = fileSystem ?? new FileSystem();
        var authority = (authorityFactory ?? SqliteConfigAuthorityFactory.Instance)
            .OpenAsync(configPath, fs).GetAwaiter().GetResult();
        return builder.Add(new SqliteConfigurationSource
        {
            Store = authority.Store,
            OnLoadFailure = onLoadFailure,
            StartChangeDetection = reloadOnChange,
        });
    }

    /// <summary>
    /// Reads a one-shot configuration snapshot rooted at a BotNexus home, releasing its providers
    /// before returning. Use this for short-lived CLI reads that do not observe reloads.
    /// </summary>
    public static PlatformConfig BuildSnapshotForHome(string homePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homePath);
        return BuildSnapshot(Path.Combine(homePath, GeneratedProjectionFileName));
    }

    /// <summary>
    /// Reads a one-shot configuration snapshot without retaining store change detection.
    /// </summary>
    public static PlatformConfig BuildSnapshot(string configPath)
        => BuildSnapshot(configPath, new FileSystem());

    /// <summary>
    /// Reads a one-shot configuration snapshot through an injected filesystem.
    /// </summary>
    public static PlatformConfig BuildSnapshot(
        string configPath, IFileSystem fileSystem, IConfigAuthorityFactory? authorityFactory = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var builder = new ConfigurationBuilder();
        AddPlatformConfigurationCore(builder, configPath, null, fileSystem, authorityFactory, reloadOnChange: false);
        var configuration = builder.Build();
        using var rootLifetime = (IDisposable)configuration;
        using var services = BuildServices(configuration);
        return services.GetRequiredService<IOptionsMonitor<PlatformConfig>>().CurrentValue;
    }

    /// <summary>
    /// Builds a bound, reloadable <see cref="PlatformConfig"/> monitor through the authority provider.
    /// Callers that need a single read should use <see cref="BuildSnapshot(string)"/> so its providers
    /// are released after binding.
    /// </summary>
    public static IOptionsMonitor<PlatformConfig> BuildMonitor(
        string configPath, Action<string, Exception?>? onLoadFailure = null)
        => BuildMonitor(configPath, new FileSystem(), onLoadFailure);

    /// <summary>Uses the supplied filesystem consistently for bootstrap and authority resolution.</summary>
    public static IOptionsMonitor<PlatformConfig> BuildMonitor(
        string configPath, IFileSystem fileSystem, Action<string, Exception?>? onLoadFailure = null,
        IConfigAuthorityFactory? authorityFactory = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var configuration = new ConfigurationBuilder()
            .AddPlatformConfiguration(configPath, onLoadFailure, fileSystem, authorityFactory).Build();
        return BuildServices(configuration).GetRequiredService<IOptionsMonitor<PlatformConfig>>();
    }

    private static ServiceProvider BuildServices(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.Configure<PlatformConfig>(configuration);
        services.AddSingleton<IPostConfigureOptions<PlatformConfig>>(new PlatformConfigPostConfigure(configuration));
        return services.BuildServiceProvider();
    }
}