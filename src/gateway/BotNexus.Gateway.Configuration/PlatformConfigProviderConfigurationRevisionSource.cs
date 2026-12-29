using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IProviderConfigurationRevisionSource"/> from the live platform configuration, so
/// a provider package reads its instances and the models the operator declared for them without
/// referencing gateway configuration types, and both from the same configuration revision.
/// </summary>
public sealed class PlatformConfigProviderConfigurationRevisionSource : IProviderConfigurationRevisionSource
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;

    /// <summary>Creates a source that reads the live platform configuration once per capture.</summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigProviderConfigurationRevisionSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
    }

    /// <inheritdoc />
    /// <remarks>Includes disabled instances; each provider decides what a disabled instance means.</remarks>
    public ProviderConfigurationRevision Capture()
    {
        var config = _platformConfig.CurrentValue;
        IReadOnlyList<ConfiguredProviderInstance> instances = config.Providers is { Count: > 0 } providers
            ? providers.Select(PlatformConfigProviderProjection.ToInstance).ToList()
            : [];
        return new ProviderConfigurationRevision(instances, new DeclaredModels(config));
    }

    // Bound to the captured configuration, never the monitor, so every model lookup sees the
    // revision the instances came from.
    private sealed class DeclaredModels(PlatformConfig config) : IConfiguredModelSource
    {
        public IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
            return PlatformConfigProviderLookup.Find(config, instanceName) is { } declaration
                ? ConfiguredChatModelProjection.Project(config, declaration.Key, declaration.Value, declaration.Value.ResolveChatApi() ?? string.Empty)
                : [];
        }
    }
}