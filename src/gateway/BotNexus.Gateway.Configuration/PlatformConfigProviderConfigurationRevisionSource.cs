using System.Security.Cryptography;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IProviderConfigurationRevisionSource"/> from the live platform configuration, so
/// a provider package reads its instances, the models the operator declared for them and their
/// authentication without referencing gateway configuration types, all from the same revision.
/// </summary>
/// <remarks>
/// The source numbers provider-configuration generations: a reload advances the generation only when
/// the providers section actually changed, so a reload that rewrites identical values (a repeated
/// file-watcher event, a regenerated projection) never invalidates a captured revision.
/// </remarks>
public sealed class PlatformConfigProviderConfigurationRevisionSource : IProviderConfigurationRevisionSource, IDisposable
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;
    private readonly IDisposable? _subscription;
    private readonly Lock _gate = new();
    // The providers section of the latest observed configuration; null until the first observation.
    private string? _providers;
    private long _generation;

    /// <summary>
    /// Creates a source that reads the live platform configuration once per capture and observes its
    /// reloads, so a captured revision can tell when the live configuration has moved on.
    /// </summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigProviderConfigurationRevisionSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
        _subscription = platformConfig.OnChange((config, _) => Observe(config));
    }

    /// <summary>Stops observing configuration reloads.</summary>
    public void Dispose() => _subscription?.Dispose();

    /// <inheritdoc />
    /// <remarks>Includes disabled instances; each provider decides what a disabled instance means.</remarks>
    public ProviderConfigurationRevision Capture()
    {
        var config = _platformConfig.CurrentValue;
        var generation = Observe(config);
        IReadOnlyList<ConfiguredProviderInstance> instances = config.Providers is { Count: > 0 } providers
            ? providers.Select(PlatformConfigProviderProjection.ToInstance).ToList()
            : [];
        return new ProviderConfigurationRevision(instances, new DeclaredModels(config), new DeclaredAuthentication(config), new Liveness(this, generation));
    }

    // Every reload is observed (the monitor's change callback), not only the configuration seen when
    // a caller asks, so a change that a later reload reverts still advances the generation. Returns
    // the generation of config.
    private long Observe(PlatformConfig config)
    {
        var providers = Fingerprint(config);
        lock (_gate)
        {
            if (_providers is not null && !string.Equals(providers, _providers, StringComparison.Ordinal))
                _generation++;
            _providers = providers;

            return _generation;
        }
    }

    // The whole providers section, credentials included, so a change that only selects another
    // credential, or that renames the key an alias resolves through, is still a new generation. Hashed
    // so the source never keeps another copy of the credentials.
    private static string Fingerprint(PlatformConfig config)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(config.Providers)));

    // Also observes the configuration it is asked about, so it stays correct for a monitor that does
    // not raise change callbacks.
    private sealed class Liveness(PlatformConfigProviderConfigurationRevisionSource source, long generation)
        : IProviderConfigurationRevisionLiveness
    {
        public bool IsCurrent => source.Observe(source._platformConfig.CurrentValue) == generation;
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

    // The API key is projected only with an authentication block: it is part of that block's contract
    // (api-key authentication), not a second copy of the credential the host resolves for every other
    // instance.
    private sealed class DeclaredAuthentication(PlatformConfig config) : IProviderInstanceAuthenticationSource
    {
        public IReadOnlyList<AuthenticatedProviderInstance> GetAuthenticatedInstances(string providerType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerType);
            if (config.Providers is not { Count: > 0 } providers)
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
}