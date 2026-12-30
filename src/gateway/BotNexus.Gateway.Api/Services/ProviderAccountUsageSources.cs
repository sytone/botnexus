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

    /// <summary>Responses observed without verified account attribution across all providers; not quota units.</summary>
    public long LegacyUnattributedObservations => _sources.Sum(s => s.LegacyUnattributedObservations);

    /// <summary>
    /// Reads every provider's advertised instances once and returns the view one request routes
    /// through, so the instance picker, the default and the resolved source can never disagree
    /// even when configuration changes mid-request.
    /// </summary>
    public ProviderUsageSnapshot Snapshot()
    {
        var offered = _sources
            .SelectMany(s => s.ListInstances().Select(instance => (Instance: instance.Name, Source: s, instance.IsConfigured)))
            .DistinctBy(x => x.Instance, StringComparer.Ordinal)
            .OrderBy(x => x.Instance, StringComparer.Ordinal)
            .ToList();
        var defaultRoute = SelectDefault(offered);
        // The cap keeps the default and then configured instances ahead of implicit ones, so a
        // provider offering many implicit accounts cannot push the operator's accounts out of the
        // picker; the retained instances are then shown in ordinal order.
        var advertised = offered
            .OrderBy(x => defaultRoute is { } d && string.Equals(d.Instance, x.Instance, StringComparison.Ordinal) ? 0 : x.IsConfigured ? 1 : 2)
            .ThenBy(x => x.Instance, StringComparer.Ordinal)
            .Take(MaxInstances)
            .OrderBy(x => x.Instance, StringComparer.Ordinal)
            .Select(x => (x.Instance, x.Source))
            .ToList();
        return new ProviderUsageSnapshot(_sources, advertised, defaultRoute);
    }

    // Providers the operator configured outrank providers that only offer an implicit account, so a
    // provider that always offers its canonical account never takes the default from one the operator
    // configured; when nothing is configured every provider is a candidate. Among the candidates: the
    // first provider's own default when it is offered for that provider (implicit or not, so a
    // configured provider keeps its canonical default), otherwise the first offered instance. A
    // disabled default is not advertised, so an omitted-instance request always reads an instance the
    // picker offers. Credential availability plays no part.
    private (IProviderAccountUsageSource Source, string Instance)? SelectDefault(
        IReadOnlyList<(string Instance, IProviderAccountUsageSource Source, bool IsConfigured)> advertised)
    {
        var configuredSources = advertised.Where(a => a.IsConfigured).Select(a => a.Source).ToHashSet();
        var candidates = configuredSources.Count > 0
            ? advertised.Where(a => configuredSources.Contains(a.Source)).ToList()
            : advertised;
        foreach (var source in _sources)
        {
            if (candidates.Any(a => ReferenceEquals(a.Source, source) && string.Equals(a.Instance, source.DefaultInstance, StringComparison.Ordinal)))
                return (source, source.DefaultInstance);
        }

        return candidates.Count > 0 ? (candidates[0].Source, candidates[0].Instance) : null;
    }
}

/// <summary>
/// One request's consistent view of the provider usage instances: what the picker offers, which
/// instance an omitted request reads, and which provider serves a named instance.
/// </summary>
public sealed class ProviderUsageSnapshot
{
    private readonly IReadOnlyList<IProviderAccountUsageSource> _sources;
    private readonly IReadOnlyList<(string Instance, IProviderAccountUsageSource Source)> _advertised;
    private readonly (IProviderAccountUsageSource Source, string Instance)? _default;

    internal ProviderUsageSnapshot(
        IReadOnlyList<IProviderAccountUsageSource> sources,
        IReadOnlyList<(string Instance, IProviderAccountUsageSource Source)> advertised,
        (IProviderAccountUsageSource Source, string Instance)? defaultRoute)
    {
        _sources = sources;
        _advertised = advertised;
        _default = defaultRoute;
        Instances = advertised.Select(a => new ProviderUsageInstance(a.Instance, a.Source.ProviderType)).ToList();
    }

    /// <summary>
    /// Every instance a caller can choose between with its provider type, ordinal-sorted and capped,
    /// independent of credential availability.
    /// </summary>
    public IReadOnlyList<ProviderUsageInstance> Instances { get; }

    /// <summary>
    /// The instance a request that names none reads: always one of <see cref="Instances"/>, or
    /// <c>null</c> when no provider advertises an instance.
    /// </summary>
    public string? DefaultInstance => _default?.Instance;

    /// <summary>
    /// Finds the provider that reports on <paramref name="instance"/>, or on the default instance
    /// when none is named. An instance no provider serves resolves to a source that reports it as
    /// unavailable, so the request is never reflected and callers need no special case. An advertised
    /// instance resolves to the provider that advertised it, so a configuration change after the
    /// snapshot cannot label one provider's response with another provider's type; only aliases and
    /// unadvertised instances are resolved against the providers' live state.
    /// </summary>
    /// <param name="instance">The requested instance, or <c>null</c> for the default.</param>
    public (IProviderAccountUsageSource Source, string Instance) Resolve(string? instance)
    {
        if (string.IsNullOrWhiteSpace(instance))
            return _default ?? (Unserved.Instance, string.Empty);

        foreach (var (advertisedInstance, source) in _advertised)
        {
            if (string.Equals(advertisedInstance, instance, StringComparison.Ordinal))
                return (source, instance);
        }

        return _sources.FirstOrDefault(s => s.Serves(instance)) is { } serving ? (serving, instance) : (Unserved.Instance, instance);
    }

    // Reports every instance as unavailable: the source for instances no provider serves.
    private sealed class Unserved : IProviderAccountUsageSource
    {
        public static readonly Unserved Instance = new();
        public string ProviderType => string.Empty;
        public string DefaultInstance => string.Empty;
        public long LegacyUnattributedObservations => 0;
        public IReadOnlyList<AdvertisedUsageInstance> ListInstances() => [];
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
