using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Cli.Commands;

/// <summary>
/// Composes the CLI's configuration authority once per process: the provider-owned configuration
/// rules, built from the provider packages the CLI ships with, and the <see cref="CliConfigMutation"/>
/// every command reads and writes through. A CLI write therefore refuses exactly the provider bindings
/// the running gateway refuses.
/// </summary>
internal static class CliConfigurationServiceCollectionExtensions
{
    /// <summary>Registers the provider rules and the configuration mutation pipeline. Idempotent.</summary>
    public static IServiceCollection AddCliConfiguration(this IServiceCollection services)
    {
        services.AddProviderContributors();
        services.TryAddSingleton<ProviderAuthPolicyResolver>();
        services.TryAddSingleton<ProviderAuthConfigurationValidator>();
        services.TryAddSingleton<CliConfigMutation>();
        return services;
    }
}
