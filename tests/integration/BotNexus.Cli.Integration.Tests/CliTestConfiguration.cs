using BotNexus.Cli.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Integration.Tests;

/// <summary>
/// The CLI's configuration mutation pipeline composed exactly as <c>CliApp</c> composes it, with the
/// provider rules of every provider package the CLI ships with, shared by tests that construct
/// commands directly.
/// </summary>
internal static class CliTestConfiguration
{
    private static readonly Lazy<CliConfigMutation> Composed = new(() =>
        new ServiceCollection().AddCliConfiguration().BuildServiceProvider().GetRequiredService<CliConfigMutation>());

    public static CliConfigMutation Mutation => Composed.Value;
}
