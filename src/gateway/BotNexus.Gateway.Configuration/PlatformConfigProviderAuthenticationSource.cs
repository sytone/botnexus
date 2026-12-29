using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IProviderInstanceAuthenticationSource"/> from the live platform configuration, so a
/// provider package reads its own instance's authentication block without the credential travelling on
/// the instance projection every contributor sees.
/// </summary>
public sealed class PlatformConfigProviderAuthenticationSource : IProviderInstanceAuthenticationSource
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;

    /// <summary>Creates a source that reads the live platform configuration on every call.</summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigProviderAuthenticationSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The API key is projected only with an authentication block: it is part of that block's contract
    /// (api-key authentication), not a second copy of the credential the host resolves for every other
    /// instance.
    /// </remarks>
    public ConfiguredProviderAuthentication? GetAuthentication(string instanceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        return PlatformConfigProviderLookup.Find(_platformConfig.CurrentValue, instanceName) is { Value.Authentication: { } authentication } declaration
            ? new ConfiguredProviderAuthentication(authentication.Type, authentication.ClientId, declaration.Value.ApiKey)
            : null;
    }
}
