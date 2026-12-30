using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Services;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Composes <c>botnexus provider</c> from the provider packages shipped with the CLI. Each package
/// contributes its own commands, setup flow, <c>provider add</c> form, auth display and activation
/// notice; the host supplies the console, home, configuration and credential ports they use. A new
/// provider package participates by being referenced, without any edit here.
/// </summary>
internal static class ProviderCliServiceCollectionExtensions
{
    private static readonly Type[] CliContracts =
    [
        typeof(IProviderCliContributor),
        typeof(IProviderSetupContributor),
        typeof(IProviderAddContributor),
        typeof(IProviderAuthDisplayContributor),
        typeof(IProviderActivationNotice),
    ];

    /// <summary>Registers <see cref="ProviderCommand"/> and everything it composes.</summary>
    public static IServiceCollection AddProviderCli(this IServiceCollection services)
    {
        services.AddProviderContributors(CliContracts);
        services.AddCliConfiguration();

        services.TryAddSingleton<IProviderCliDisplay, SpectreProviderCliDisplay>();
        services.TryAddSingleton<IProviderCliHome, CliProviderHome>();
        services.TryAddSingleton<IProviderConfigurationReader, CliProviderConfigurationReader>();
        services.TryAddSingleton<IOAuthCredentialStore, AuthFileCredentialStore>();
        services.TryAddSingleton<IPlatformConfigAccessor, PlatformConfigAccessor>();

        services.TryAddSingleton<ProviderActivationReceipt>();
        services.TryAddSingleton<ProviderSetupLock>();
        services.TryAddSingleton<ProviderSetupWizard>();
        services.TryAddSingleton<IProviderSetupLauncher>(sp => sp.GetRequiredService<ProviderSetupWizard>());
        services.TryAddSingleton<ProviderCommand>();
        return services;
    }
}
