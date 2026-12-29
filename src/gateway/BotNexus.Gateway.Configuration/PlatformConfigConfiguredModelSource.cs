using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IConfiguredModelSource"/> from the live platform configuration, so a provider
/// package reads the models the operator declared for its instances without referencing gateway
/// configuration types.
/// </summary>
public sealed class PlatformConfigConfiguredModelSource : IConfiguredModelSource
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;

    /// <summary>Creates a source that reads the live platform configuration on every call.</summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigConfiguredModelSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
    }

    /// <inheritdoc />
    public IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        var config = _platformConfig.CurrentValue;
        if (config.Providers is not { Count: > 0 } providers)
            return [];

        // The same exact-then-case-insensitive lookup ConfiguredProviderInstance.Find applies, so a
        // provider and this source never disagree about which declaration an instance key names.
        var declaration = providers.FirstOrDefault(p => string.Equals(p.Key, instanceName, StringComparison.Ordinal));
        if (declaration.Value is null)
            declaration = providers.FirstOrDefault(p => string.Equals(p.Key, instanceName, StringComparison.OrdinalIgnoreCase));
        return declaration.Value is null
            ? []
            : ConfiguredChatModelProjection.Project(config, declaration.Key, declaration.Value, declaration.Value.ResolveChatApi() ?? string.Empty);
    }
}
