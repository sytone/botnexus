namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// The configuration section that holds provider instances, shared by the provider commands that
/// read and patch it through <see cref="CliConfigMutation"/>.
/// </summary>
internal static class ProviderConfigSection
{
    /// <summary>The section name, also declared to the destructive-section guard on every write.</summary>
    public const string Name = "providers";
}