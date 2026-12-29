using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IPlatformConfigSnapshotSource"/> from the platform configuration's options monitor,
/// numbering the configurations it observes so a snapshot's currency is a reference and generation
/// compare rather than a re-read of the configuration.
/// </summary>
/// <remarks>
/// Every reload is observed through the monitor's change callback, and the live value is observed again
/// whenever currency is asked about, so a monitor that raises no callbacks is still tracked and a change
/// that a later reload reverts still advances the generations. Provider declarations are fingerprinted
/// only when a new configuration instance is observed, and a declaration's generation advances only when
/// its values change, so rewriting identical values never invalidates a provider-scoped snapshot and an
/// edit to one instance never invalidates another's.
/// </remarks>
public sealed class PlatformConfigSnapshotSource : IPlatformConfigSnapshotSource, IDisposable
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;
    private readonly IDisposable? _subscription;
    // Re-entrant: a monitor may raise its change callback on the reading thread while the lock is held.
    private readonly Lock _gate = new();
    private PlatformConfig? _last;
    private long _generation;
    // Counts the change callbacks observed, so a snapshot can tell one arrived while it read.
    private long _reloads;
    // Fingerprint of the latest observed providers section; null until the first observation.
    private string? _section;
    // Per declaration key: its latest fingerprint (null once removed) and the section clock it changed at.
    private readonly Dictionary<string, (string? Fingerprint, long Generation)> _declarations = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;
    // The declared keys' generations, republished only when a declaration changes, so taking a snapshot
    // never copies them.
    private IReadOnlyDictionary<string, long> _declared = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a source over the live platform configuration and starts observing its reloads.
    /// </summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigSnapshotSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        _platformConfig = platformConfig;
        _subscription = platformConfig.OnChange((config, _) => OnReload(config));
    }

    /// <inheritdoc />
    public PlatformConfigSnapshot Current
    {
        get
        {
            while (true)
            {
                long reloads;
                lock (_gate)
                    reloads = _reloads;

                var config = _platformConfig.CurrentValue;
                lock (_gate)
                {
                    // A reload observed after the read may be newer than the value read; observing the
                    // older value after it would look like a change that never happened. Read again.
                    if (_reloads != reloads)
                        continue;
                    Observe(config);
                    return new PlatformConfigSnapshot(this, config, _generation, _clock, _declared);
                }
            }
        }
    }

    /// <inheritdoc />
    public bool IsCurrent(PlatformConfigSnapshot snapshot) => IsCurrent(snapshot, PlatformConfigScope.Whole);

    /// <inheritdoc />
    public bool IsCurrent(PlatformConfigSnapshot snapshot, PlatformConfigScope scope)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(scope);
        if (!ReferenceEquals(snapshot.Source, this))
            throw new ArgumentException("The snapshot was taken from another configuration snapshot source.", nameof(snapshot));

        lock (_gate)
        {
            Observe(_platformConfig.CurrentValue);
            return scope switch
            {
                PlatformConfigScope.WholeConfiguration => _generation == snapshot.Generation,
                PlatformConfigScope.ProviderInstanceDeclaration provider => IsUnchanged(snapshot, provider.Key),
                _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown configuration scope."),
            };
        }
    }

    /// <summary>Stops observing configuration reloads.</summary>
    public void Dispose() => _subscription?.Dispose();

    private void OnReload(PlatformConfig config)
    {
        lock (_gate)
        {
            _reloads++;
            Observe(config);
        }
    }

    // A declared key is current while its own declaration is unchanged, and an undeclared key while it
    // stays undeclared. Callers holding the lock only.
    private bool IsUnchanged(PlatformConfigSnapshot snapshot, string key)
    {
        var observed = _declarations.TryGetValue(key, out var current);
        return snapshot.ProviderGenerations.TryGetValue(key, out var generation)
            ? observed && current.Generation == generation
            : !observed || current.Generation <= snapshot.SectionClock;
    }

    // Numbers each new configuration instance; the options monitor publishes a new instance per reload,
    // so the same instance is never fingerprinted twice. Callers hold the lock.
    private void Observe(PlatformConfig config)
    {
        if (ReferenceEquals(config, _last))
            return;
        _last = config;
        _generation++;

        var section = Fingerprint(config.Providers);
        if (string.Equals(section, _section, StringComparison.Ordinal))
            return;
        _section = section;

        var declarations = (config.Providers ?? [])
            .GroupBy(declaration => declaration.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => Fingerprint(group.OrderBy(declaration => declaration.Key, StringComparer.Ordinal).ToList()),
                StringComparer.OrdinalIgnoreCase);
        foreach (var key in declarations.Keys.Union(_declarations.Keys, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var fingerprint = declarations.GetValueOrDefault(key);
            if (!_declarations.TryGetValue(key, out var previous) || !string.Equals(previous.Fingerprint, fingerprint, StringComparison.Ordinal))
                _declarations[key] = (fingerprint, ++_clock);
        }

        _declared = _declarations
            .Where(declaration => declaration.Value.Fingerprint is not null)
            .ToDictionary(declaration => declaration.Key, declaration => declaration.Value.Generation, StringComparer.OrdinalIgnoreCase);
    }

    // Credentials included, so a change that only selects another credential is still a new generation.
    // Hashed so the source never keeps another copy of the credentials.
    private static string Fingerprint<T>(T value)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
