using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Provider;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// Builds <c>botnexus provider</c> the way <c>CliApp</c> does, from every provider package the
/// CLI ships with, so tests exercise the composed command rather than a hand-assembled one.
/// </summary>
internal static class ProviderCliTestServices
{
    public static ServiceProvider Create() => new ServiceCollection().AddProviderCli().BuildServiceProvider();

    public static ProviderCommand Command() => Create().GetRequiredService<ProviderCommand>();
}
