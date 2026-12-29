using System.CommandLine;

namespace BotNexus.Agent.Providers.Core.Cli;

/// <summary>
/// Contributes a provider's own subcommand group under <c>botnexus provider</c> (for example
/// diagnostics such as <c>models</c> or <c>quota</c>). The CLI discovers implementations in the
/// deployed provider CLI assemblies and adds each command it builds, so the host never names a
/// provider. Implementations are resolved from the CLI's service container, so they may take the
/// host ports (<see cref="IProviderCliHome"/>, <see cref="IProviderCliDisplay"/> and so on) as
/// constructor dependencies.
/// </summary>
public interface IProviderCliContributor
{
    /// <summary>
    /// Ordering key among contributed commands; lower values are listed first in help output.
    /// </summary>
    int Order { get; }

    /// <summary>
    /// Builds a fresh command tree. Called once per root-command build, so the returned command
    /// must not be shared between calls.
    /// </summary>
    /// <param name="context">The root options and host services the command binds to.</param>
    Command BuildCommand(ProviderCliContext context);
}

/// <summary>
/// What the composing <c>provider</c> command hands each contributor: the global options its
/// handlers read and the setup flow a provider may launch (for example a sign-in alias that runs
/// the shared setup wizard for one instance).
/// </summary>
/// <param name="VerboseOption">The root <c>--verbose</c> option.</param>
/// <param name="TargetOption">The root <c>--target</c> option naming the BotNexus home.</param>
/// <param name="Setup">Runs a provider setup through the shared wizard and persistence path.</param>
public sealed record ProviderCliContext(
    Option<bool> VerboseOption,
    Option<string?> TargetOption,
    IProviderSetupLauncher Setup);
