using System.Collections.Concurrent;

namespace BotNexus.Agent.Providers.Core.Cli.Testing;

/// <summary>
/// The provider section of one BotNexus home, held in memory. Instance names match
/// case-insensitively, as they do in the host's configuration authority. The home argument of
/// <see cref="ReadAsync"/> is ignored: a test configures exactly one home.
/// </summary>
public sealed class InMemoryProviderConfiguration : IProviderConfigurationReader
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _providers =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sets <paramref name="setting"/> of <paramref name="instance"/>; a null value clears it, which
    /// reads back as unset just as the host's explicitly written null does.
    /// </summary>
    public InMemoryProviderConfiguration Set(string instance, string setting, string? value)
    {
        var provider = _providers.GetOrAdd(instance, static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        if (value is null)
            provider.TryRemove(setting, out _);
        else
            provider[setting] = value;
        return this;
    }

    /// <summary>Returns the stored value, or <see langword="null"/> when the instance or setting is absent.</summary>
    public string? Get(string instance, string setting)
        => _providers.TryGetValue(instance, out var provider) && provider.TryGetValue(setting, out var value) ? value : null;

    /// <inheritdoc />
    public Task<IProviderConfigurationSnapshot> ReadAsync(string home, CancellationToken cancellationToken)
        => Task.FromResult<IProviderConfigurationSnapshot>(new Snapshot(_providers.ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(entry.Value, StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase)));

    private sealed class Snapshot(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> providers)
        : IProviderConfigurationSnapshot
    {
        public string? FindProviderKey(string instance)
            => providers.Keys.FirstOrDefault(key => string.Equals(key, instance, StringComparison.OrdinalIgnoreCase));

        public string? GetSetting(string providerKey, string setting)
            => providers.TryGetValue(providerKey, out var provider) && provider.TryGetValue(setting, out var value) ? value : null;
    }
}

/// <summary>
/// OAuth sign-ins held in memory, keyed case-insensitively by entry as the host's store is. The
/// home argument is ignored: a test configures exactly one home.
/// </summary>
public sealed class InMemoryOAuthCredentialStore : IOAuthCredentialStore
{
    private readonly ConcurrentDictionary<string, OAuthCredentialRecord> _entries = new(StringComparer.OrdinalIgnoreCase);
    private int _saves;

    /// <summary>The stored entries.</summary>
    public IReadOnlyDictionary<string, OAuthCredentialRecord> Entries => _entries;

    /// <summary>How many times <see cref="SaveAsync"/> has written an entry.</summary>
    public int Saves => Volatile.Read(ref _saves);

    /// <summary>Stores <paramref name="record"/> without counting it as a save by the code under test.</summary>
    public InMemoryOAuthCredentialStore Seed(string entry, OAuthCredentialRecord record)
    {
        _entries[entry] = record;
        return this;
    }

    /// <inheritdoc />
    public Task<OAuthCredentialRecord?> ReadAsync(string home, string entry, CancellationToken cancellationToken)
        => Task.FromResult(_entries.TryGetValue(entry, out var record) ? record : null);

    /// <inheritdoc />
    public Task SaveAsync(string home, string entry, OAuthCredentialRecord record, CancellationToken cancellationToken)
    {
        _entries[entry] = record;
        Interlocked.Increment(ref _saves);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> ReplaceAsync(
        string home,
        string entry,
        OAuthCredentialRecord expected,
        OAuthCredentialRecord replacement,
        CancellationToken cancellationToken)
    {
        if (!_entries.TryUpdate(entry, replacement, expected))
            return Task.FromResult(false);

        Interlocked.Increment(ref _saves);
        return Task.FromResult(true);
    }
}

/// <summary>Resolves <c>--target</c> when given and a fixed home otherwise.</summary>
/// <param name="home">The home used when <c>--target</c> is omitted.</param>
public sealed class FixedProviderCliHome(string home) : IProviderCliHome
{
    /// <inheritdoc />
    public string Resolve(string? target) => target ?? home;
}

/// <summary>Records the setups a provider command launches without running them.</summary>
public sealed class CapturingSetupLauncher : IProviderSetupLauncher
{
    private readonly ConcurrentQueue<ProviderSetupLaunch> _launches = new();

    /// <summary>Every launch, in order.</summary>
    public IReadOnlyList<ProviderSetupLaunch> Launches => [.. _launches];

    /// <summary>The most recent launch, or <see langword="null"/> when none happened.</summary>
    public ProviderSetupLaunch? Launch => _launches.LastOrDefault();

    /// <inheritdoc />
    public Task<int> RunAsync(ProviderSetupLaunch launch, CancellationToken cancellationToken)
    {
        _launches.Enqueue(launch);
        return Task.FromResult(0);
    }
}

/// <summary>
/// Runs a provider setup the way the <see cref="IProviderSetupSession"/> contract obliges the
/// host to: configure, persist the result to <see cref="InMemoryProviderConfiguration"/>, and
/// commit only after the write succeeded. <see cref="RejectWrites"/> simulates a failed write.
/// </summary>
/// <param name="configuration">Where the provider entry is written.</param>
public sealed class ContractSetupLauncher(InMemoryProviderConfiguration configuration) : IProviderSetupLauncher
{
    /// <summary>When set, the provider entry is not written and the session is not committed.</summary>
    public bool RejectWrites { get; init; }

    /// <inheritdoc />
    public async Task<int> RunAsync(ProviderSetupLaunch launch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var session = await launch.Setup.BeginAsync(new ProviderSetupRequest(launch.Instance, launch.Home), cancellationToken);
        if (session is null)
            return 1;

        var result = await session.ConfigureAsync(cancellationToken);
        if (result is null || RejectWrites)
            return 1;

        configuration
            .Set(launch.Instance, "apiKey", result.ApiKey)
            .Set(launch.Instance, "type", launch.ProviderType);
        foreach (var (setting, value) in new[] { ("baseUrl", result.BaseUrl), ("api", result.Api), ("defaultModel", result.DefaultModel) })
        {
            if (value is not null)
                configuration.Set(launch.Instance, setting, value);
        }

        foreach (var (setting, value) in result.AdditionalSettings)
            configuration.Set(launch.Instance, setting, value?.ToString());

        await session.CommitAsync(cancellationToken);
        return 0;
    }
}
