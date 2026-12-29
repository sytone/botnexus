using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Provider;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// Builds <c>botnexus provider</c> the way <c>CliApp</c> does, from every provider package the
/// CLI ships with, so tests exercise the composed command rather than a hand-assembled one.
/// </summary>
internal static class ProviderCliTestServices
{
    public static ServiceProvider Create() => new ServiceCollection().AddProviderCli().BuildServiceProvider();

    public static ProviderCommand Command() => Create().GetRequiredService<ProviderCommand>();

    /// <summary>The <c>provider</c> command exactly as <c>CliApp</c> composes it.</summary>
    public static System.CommandLine.Command ComposedByCliApp()
        => CliApp.CreateRootCommandForTesting().Subcommands.Single(command => command.Name == "provider");

    /// <summary>
    /// Composes the host with only <see cref="AcmeProviderCliFixture"/>'s contributions in place of
    /// the shipped provider packages' commands, setups and <c>provider add</c> forms.
    /// </summary>
    public static ServiceProvider CreateWithAcmeOnly()
    {
        var services = new ServiceCollection().AddProviderCli();
        services.RemoveAll<IProviderCliContributor>();
        services.RemoveAll<IProviderSetupContributor>();
        services.RemoveAll<IProviderAddContributor>();
        services.AddSingleton<IProviderCliContributor, AcmeProviderCliFixture.Commands>();
        services.AddSingleton<IProviderSetupContributor, AcmeProviderCliFixture.Setup>();
        services.AddSingleton<IProviderAddContributor, AcmeProviderCliFixture.AddForm>();
        return services.BuildServiceProvider();
    }
}
