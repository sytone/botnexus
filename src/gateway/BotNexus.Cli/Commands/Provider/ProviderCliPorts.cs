using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Diagnostics;
using BotNexus.Gateway.Configuration;
using Spectre.Console;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// The CLI console as provider packages see it. The console is read on every use rather than
/// captured, so a caller that redirects <see cref="AnsiConsole.Console"/> (tests, recordings) is
/// honoured by commands built before the redirect.
/// </summary>
internal sealed class SpectreProviderCliDisplay : IProviderCliDisplay
{
    public IAnsiConsole Console => AnsiConsole.Console;

    public string Safe(string value) => CliText.SafeDisplay(value);

    public string ProjectUrl(string url) => GatewayDiagnosticsProjection.ProjectUrl(url);

    public string ProjectMessage(string message) => GatewayDiagnosticsProjection.ProjectMessage(message);
}

/// <summary>Resolves the BotNexus home a provider command targets, honouring <c>--target</c>.</summary>
internal sealed class CliProviderHome : IProviderCliHome
{
    public string Resolve(string? target) => CliPaths.ResolveTarget(target);
}

/// <summary>
/// Reads provider settings through the CLI's home-rooted configuration authority, so provider
/// packages never open a configuration file themselves and a SQLite-only home still answers.
/// </summary>
internal sealed class CliProviderConfigurationReader : IProviderConfigurationReader
{
    public async Task<IProviderConfigurationSnapshot> ReadAsync(string home, CancellationToken cancellationToken)
        => new Snapshot(await CliConfigMutation.ReadAsync(ProviderConfigPath.For(home), cancellationToken).ConfigureAwait(false));

    private sealed class Snapshot(ConfigDocument document) : IProviderConfigurationSnapshot
    {
        public string? FindProviderKey(string instance) => document.FindEntryKey(ProviderConfigPath.ProvidersSection, instance);

        public string? GetSetting(string providerKey, string setting)
            => document.TryGetString($"{ProviderConfigPath.ProvidersSection}.{providerKey}.{setting}", out var value) ? value : null;
    }
}
