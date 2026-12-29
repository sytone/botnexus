using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IProviderInstanceAuthenticationSource"/> from the live platform configuration, so a
/// provider package reads its own instances' authentication without the credential travelling on the
/// instance projection every contributor sees.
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
    public IReadOnlyList<AuthenticatedProviderInstance> GetAuthenticatedInstances(string providerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerType);

        // One CurrentValue read: a reload between the endpoint and the credential must not mix revisions.
        if (_platformConfig.CurrentValue.Providers is not { Count: > 0 } providers)
            return [];

        return providers
            .Where(declaration => string.Equals(declaration.Value.Type, providerType, StringComparison.OrdinalIgnoreCase))
            .Select(declaration => new AuthenticatedProviderInstance(
                PlatformConfigProviderProjection.ToInstance(declaration),
                declaration.Value.Authentication is { } authentication
                    ? new ConfiguredProviderAuthentication(authentication.Type, authentication.ClientId, declaration.Value.ApiKey)
                    : null))
            .ToList();
    }
}