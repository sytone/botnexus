using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Projects <see cref="PlatformConfig.Providers"/> into the provider-neutral
/// <see cref="ConfiguredProviderInstance"/> list that provider contracts consume, so provider
/// packages can read instance configuration without referencing gateway configuration types.
/// </summary>
public static class ConfiguredProviderInstances
{
    /// <summary>
    /// Returns every configured provider instance (enabled or not) in configuration order, or an
    /// empty list when no providers are configured.
    /// </summary>
    /// <param name="platformConfig">The platform configuration.</param>
    public static IReadOnlyList<ConfiguredProviderInstance> From(PlatformConfig? platformConfig)
    {
        if (platformConfig?.Providers is not { Count: > 0 } providers)
            return [];

        return providers
            .Select(p => new ConfiguredProviderInstance(p.Key, p.Value.Type, p.Value.Enabled, p.Value.Host, p.Value.BaseUrl))
            .ToList();
    }
}
