using BotNexus.Agent.Providers.Core.AccountUsage;

namespace BotNexus.Gateway.Api.Services;

/// <summary>
/// Routes a quota or usage request to the provider that reports on the named instance, so the API
/// serves every provider's account usage through one neutral surface without knowing which
/// providers are registered.
/// </summary>
public sealed class ProviderAccountUsageSources
{
    private const int MaxInstances = 64;
    private readonly IReadOnlyList<IProviderAccountUsageSource> _sources;

    /// <summary>Creates the router over every registered provider usage source, in registration order.</summary>
    /// <param name="sources">The provider usage sources.</param>
    public ProviderAccountUsageSources(IEnumerable<IProviderAccountUsageSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToList();
    }

    /// <summary>The instance a request that names none reads, or <c>null</c> when no provider reports usage.</summary>
    public string? DefaultInstance => _sources.FirstOrDefault()?.DefaultInstance;

    /// <summary>Responses observed without verified account attribution across all providers; not quota units.</summary>
    public long LegacyUnattributedObservations => _sources.Sum(s => s.LegacyUnattributedObservations);

    /// <summary>
    /// Every instance a caller can choose between with its provider type, ordinal-sorted and capped,
    /// independent of credential availability.
    /// </summary>
    public IReadOnlyList<ProviderUsageInstance> ListInstances() => _sources
        .SelectMany(s => s.ListInstances().Select(instance => new ProviderUsageInstance(instance, s.ProviderType)))
        .DistinctBy(x => x.Instance, StringComparer.Ordinal)
        .OrderBy(x => x.Instance, StringComparer.Ordinal)
        .Take(MaxInstances)
        .ToList();

    /// <summary>
    /// Finds the provider that reports on <paramref name="instance"/>, or on the default instance
    /// when none is named. An instance no provider serves resolves to a source that reports it as
    /// unavailable, so the request is never reflected and callers need no special case.
    /// </summary>
    /// <param name="instance">The requested instance, or <c>null</c> for the default.</param>
    public (IProviderAccountUsageSource Source, string Instance) Resolve(string? instance)
    {
        if (string.IsNullOrWhiteSpace(instance))
            return _sources.FirstOrDefault() is { } fallback ? (fallback, fallback.DefaultInstance) : (Unserved.Instance, string.Empty);

        return _sources.FirstOrDefault(s => s.Serves(instance)) is { } serving ? (serving, instance) : (Unserved.Instance, instance);
    }
    // Reports every instance as unavailable: the source for instances no provider serves.
    private sealed class Unserved : IProviderAccountUsageSource
    {
        public static readonly Unserved Instance = new();
        public string ProviderType => string.Empty;
        public string DefaultInstance => string.Empty;
        public long LegacyUnattributedObservations => 0;
        public IReadOnlyList<string> ListInstances() => [];
        public bool Serves(string instance) => false;
        public ProviderAccountQuotaState ReadQuota(string instance) => new();
        public Task<ProviderAccountQuotaState> RefreshQuotaAsync(string instance, bool force, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderAccountQuotaState());
        public ProviderAccountUsage? ReadUsage(string instance, CancellationToken cancellationToken) => null;
    }
}

/// <summary>Configured instance name and provider type only, without auth references or endpoints.</summary>
/// <param name="Instance">Normalized configured instance or canonical default.</param>
/// <param name="Type">The provider type that reports on the instance.</param>
public sealed record ProviderUsageInstance(string Instance, string Type);
