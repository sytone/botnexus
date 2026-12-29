using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Projects <see cref="PlatformConfig.Providers"/> into the provider-neutral
/// <see cref="ConfiguredProviderInstance"/> list that provider contracts consume, so provider
/// packages read their instance configuration without referencing gateway configuration types.
/// </summary>
public sealed class PlatformConfigProviderInstanceSource : IProviderInstanceSource
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;

    /// <summary>Creates a source that reads the live platform configuration on every call.</summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigProviderInstanceSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
    }

    /// <inheritdoc />
    /// <remarks>Includes disabled instances; each provider decides what a disabled instance means.</remarks>
    public IReadOnlyList<ConfiguredProviderInstance> GetConfiguredProviderInstances()
    {
        if (_platformConfig.CurrentValue.Providers is not { Count: > 0 } providers)
            return [];

        return providers
            .Select(p => new ConfiguredProviderInstance(p.Key, p.Value.Type, p.Value.Enabled, p.Value.Host, p.Value.BaseUrl)
            {
                ChatApi = p.Value.ResolveChatApi(),
                // Projected only when the operator wrote an authentication block: the API key is
                // part of that block's contract (api-key authentication), not a second copy of the
                // credential the host resolves for every other instance.
                Authentication = p.Value.Authentication is { } authentication
                    ? new ConfiguredProviderAuthentication(authentication.Type, authentication.ClientId, p.Value.ApiKey)
                    : null,
            })
            .ToList();
    }
}
