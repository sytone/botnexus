using System.CommandLine;

namespace BotNexus.Agent.Providers.Core.Cli.Testing;

/// <summary>
/// Hosts one provider contributor under a root command carrying the CLI's global
/// <c>--verbose</c> and <c>--target</c> options, the way the composing <c>provider</c> command
/// hands them to every contributor.
/// </summary>
public static class ProviderCliRoot
{
    /// <summary>Builds a root whose only subcommand is <paramref name="contributor"/>'s command.</summary>
    public static RootCommand For(IProviderCliContributor contributor, IProviderSetupLauncher launcher)
    {
        ArgumentNullException.ThrowIfNull(contributor);
        var verbose = new Option<bool>("--verbose");
        var target = new Option<string?>("--target");
        var root = new RootCommand();
        root.AddGlobalOption(verbose);
        root.AddGlobalOption(target);
        root.AddCommand(contributor.BuildCommand(new ProviderCliContext(verbose, target, launcher)));
        return root;
    }

    /// <summary>The command <paramref name="contributor"/> builds, without a root.</summary>
    public static Command CommandOf(IProviderCliContributor contributor)
    {
        ArgumentNullException.ThrowIfNull(contributor);
        return contributor.BuildCommand(new ProviderCliContext(
            new Option<bool>("--verbose"), new Option<string?>("--target"), new CapturingSetupLauncher()));
    }
}
