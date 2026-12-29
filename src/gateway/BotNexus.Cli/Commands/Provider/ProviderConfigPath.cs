namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// The configuration location the provider commands read and patch through
/// <see cref="CliConfigMutation"/>. The CLI's configuration authority resolves the live store from
/// this home-rooted path; the provider commands never open the file themselves.
/// </summary>
internal static class ProviderConfigPath
{
    /// <summary>The configuration section that holds provider instances.</summary>
    public const string ProvidersSection = "providers";

    /// <summary>Returns the configuration path rooted at <paramref name="home"/>.</summary>
    public static string For(string home) => Path.Combine(home, "config.json");
}
