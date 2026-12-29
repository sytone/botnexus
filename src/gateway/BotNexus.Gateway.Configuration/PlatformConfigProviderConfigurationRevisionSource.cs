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
/// The source numbers provider-configuration generations, for the whole providers section and for each
/// declaration: a reload advances a generation only when those values actually changed, so a reload
/// that rewrites identical values (a repeated file-watcher event, a regenerated projection) never
/// invalidates a captured revision, and an edit to one instance never invalidates another's.
/// </remarks>
public sealed class PlatformConfigProviderConfigurationRevisionSource : IProviderConfigurationRevisionSource, IDisposable
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;
    private readonly IDisposable? _subscription;
    private readonly Lock _gate = new();
    // Fingerprints of the latest observed configuration; null until the first observation.
    private string? _section;
    private long _sectionGeneration;
    // Per declaration key: its latest fingerprint (null once removed) and the generation it changed at.
    private readonly Dictionary<string, (string? Fingerprint, long Generation)> _declarations = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;
    // Counts the reload notifications observed, so a capture can tell one arrived while it read.
    private long _reloads;

    /// <summary>
    /// Creates a source that reads the live platform configuration once per capture and observes its
    /// reloads, so a captured revision can tell when the live configuration has moved on.
    /// </summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigProviderConfigurationRevisionSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
        _subscription = platformConfig.OnChange((config, _) => OnReload(config));
    }

    /// <summary>Stops observing configuration reloads.</summary>
    public void Dispose() => _subscription?.Dispose();

    /// <inheritdoc />
    /// <remarks>Includes disabled instances; each provider decides what a disabled instance means.</remarks>
    public ProviderConfigurationRevision Capture()
    {
        while (true)
        {
            long reloads;
            lock (_gate)
                reloads = _reloads;

            var config = _platformConfig.CurrentValue;
            IReadOnlyList<ConfiguredProviderInstance> instances = config.Providers is { Count: > 0 } providers
                ? providers.Select(PlatformConfigProviderProjection.ToInstance).ToList()
                : [];
            if (TrySnapshot(config, reloads) is { } liveness)
                return new ProviderConfigurationRevision(instances, new DeclaredModels(config), new DeclaredAuthentication(config), liveness);
        }
    }

    // Records the captured configuration's generations, unless a reload was observed after it was read:
    // that reload may be newer than the captured configuration, and observing the older value after it
    // would make the newer one look like a change that never happened. The caller then reads again.
    private Liveness? TrySnapshot(PlatformConfig config, long reloads)
    {
        lock (_gate)
        {
            if (_reloads != reloads)
                return null;
            Observe(config);
            var declarations = _declarations
                .Where(declaration => declaration.Value.Fingerprint is not null)
                .ToDictionary(declaration => declaration.Key, declaration => declaration.Value.Generation, StringComparer.OrdinalIgnoreCase);
            return new Liveness(this, _sectionGeneration, declarations);
        }
    }

    private void OnReload(PlatformConfig config)
    {
        lock (_gate)
        {
            _reloads++;
            Observe(config);
        }
    }

    // Every reload is observed (the monitor's change callback), not only the configuration seen when
    // a caller asks, so a change that a later reload reverts still advances the generations.
    // The lock is re-entrant, so TrySnapshot and IsUnchanged observe and read atomically.
    private void Observe(PlatformConfig config)
    {
        var section = Fingerprint(config.Providers);
        var declarations = (config.Providers ?? [])
            .GroupBy(declaration => declaration.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => Fingerprint(group.OrderBy(declaration => declaration.Key, StringComparer.Ordinal).ToList()),
                StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            if (string.Equals(section, _section, StringComparison.Ordinal))
                return;
            _section = section;
            _sectionGeneration++;
            foreach (var key in declarations.Keys.Union(_declarations.Keys, StringComparer.OrdinalIgnoreCase).ToList())
            {
                var fingerprint = declarations.GetValueOrDefault(key);
                if (!_declarations.TryGetValue(key, out var previous) || !string.Equals(previous.Fingerprint, fingerprint, StringComparison.Ordinal))
                    _declarations[key] = (fingerprint, ++_clock);
            }
        }
    }

    private bool IsUnchanged(string providerInstance, long sectionGeneration, IReadOnlyDictionary<string, long> declarations)
    {
        lock (_gate)
        {
            Observe(_platformConfig.CurrentValue);
            return declarations.TryGetValue(providerInstance, out var generation)
                ? _declarations.TryGetValue(providerInstance, out var current) && current.Generation == generation
                : _sectionGeneration == sectionGeneration;
        }
    }

    // Credentials included, so a change that only selects another credential is still a new
    // generation. Hashed so the source never keeps another copy of the credentials.
    private static string Fingerprint<T>(T value)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // A declared instance is current while its own declaration is unchanged. Any other name may
    // resolve through any declaration (an alias, or a key renamed to the name), so it is current only
    // while the whole section is. Also observes the configuration it is asked about, so it stays
    // correct for a monitor that does not raise change callbacks.
    private sealed class Liveness(
        PlatformConfigProviderConfigurationRevisionSource source,
        long sectionGeneration,
        IReadOnlyDictionary<string, long> declarations)
        : IProviderConfigurationRevisionLiveness
    {
        public bool IsCurrent(string providerInstance)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerInstance);
            return source.IsUnchanged(providerInstance, sectionGeneration, declarations);
        }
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