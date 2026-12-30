using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.AccountUsage;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Copilot.AccountUsage;

/// <summary>
/// Copilot's account quota: a bounded process-local cache of the account API, isolated by configured
/// instance and non-secret credential generation, plus the response-header observations the
/// transports record. Upstream is read only on an explicit refresh.
/// </summary>
public sealed class CopilotAccountUsageSource : IProviderAccountUsageSource
{
    private const int MaxAccounts = 64;
    private const int MaxInstanceLength = 128;
    private static readonly TimeSpan SuccessDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UpstreamTimeout = TimeSpan.FromSeconds(10);
    private static readonly (CopilotQuotaDimension Dimension, string Id)[] HeaderDimensions =
        [(CopilotQuotaDimension.Chat, "chat"), (CopilotQuotaDimension.Completions, "completions"), (CopilotQuotaDimension.PremiumInteractions, "premium_interactions")];

    private readonly IProviderAccountCredentialSource _credentials;
    private readonly IProviderInstanceSource _instances;
    private readonly CopilotDiscoveryClient _discoveryClient;
    private readonly CopilotHeaderQuotaStore _headerStore;
    private readonly ILogger<CopilotAccountUsageSource> _logger;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Creates the source over the host's credentials and configured instances.</summary>
    /// <param name="credentials">The host's local account sign-ins.</param>
    /// <param name="instances">The configured provider instances.</param>
    /// <param name="discoveryClient">The redirect-refusing account API client.</param>
    /// <param name="headerStore">The transports' response-header observations.</param>
    /// <param name="logger">Receives sanitized refresh failures.</param>
    /// <param name="timeProvider">The clock; the system clock when <c>null</c>.</param>
    public CopilotAccountUsageSource(
        IProviderAccountCredentialSource credentials,
        IProviderInstanceSource instances,
        CopilotDiscoveryClient discoveryClient,
        CopilotHeaderQuotaStore headerStore,
        ILogger<CopilotAccountUsageSource> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(discoveryClient);
        ArgumentNullException.ThrowIfNull(headerStore);
        ArgumentNullException.ThrowIfNull(logger);
        _credentials = credentials;
        _instances = instances;
        _discoveryClient = discoveryClient;
        _headerStore = headerStore;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string ProviderType => CopilotProviderInstances.Canonical;

    /// <inheritdoc />
    public string DefaultInstance => CopilotProviderInstances.Canonical;

    /// <inheritdoc />
    public long LegacyUnattributedObservations => _headerStore.LegacyUnattributedResponses;

    /// <inheritdoc />
    /// <remarks>
    /// Every enabled Copilot-typed instance by normalized key, ordinal-sorted and capped at
    /// <see cref="MaxAccounts"/>. The canonical keys are listed as the canonical instance while they
    /// name one instance, and the canonical instance is listed unconfigured while it is served and no
    /// Copilot-typed canonical key is configured. While another provider owns the canonical key, an
    /// enabled Copilot-typed legacy key is listed under its own name. Keys too long or containing
    /// control characters to be echoed safely are left out.
    /// </remarks>
    public IReadOnlyList<AdvertisedUsageInstance> ListInstances()
    {
        var configured = _instances.GetConfiguredProviderInstances();
        var canonicalServed = CopilotProviderInstances.IsCopilotInstance(configured, CopilotProviderInstances.Canonical);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var canonicalConfigured = false;
        foreach (var instance in configured)
        {
            if (!CopilotProviderInstances.IsCopilotType(instance.Type ?? instance.Name))
                continue;

            var canonical = CopilotProviderInstances.IsCopilotType(instance.Name);
            canonicalConfigured |= canonical;
            if (!instance.Enabled || instance.Name.Length > MaxInstanceLength || instance.Name.Any(char.IsControl))
                continue;

            names.Add(canonical && canonicalServed ? CopilotProviderInstances.Canonical : instance.Name.Trim().ToLowerInvariant());
        }

        var advertised = names.Select(name => new AdvertisedUsageInstance(name, IsConfigured: true)).ToList();
        // Another provider's entry under a canonical key does not configure the canonical instance,
        // so it is still advertised while it is served.
        if (canonicalServed && !canonicalConfigured)
            advertised.Add(new AdvertisedUsageInstance(CopilotProviderInstances.Canonical, IsConfigured: false));
        return advertised.OrderBy(a => a.Name, StringComparer.Ordinal).Take(MaxAccounts).ToList();
    }

    /// <inheritdoc />
    public bool Serves(string instance) =>
        !string.IsNullOrWhiteSpace(instance) && instance.Length <= MaxInstanceLength &&
        CopilotProviderInstances.IsCopilotInstance(_instances.GetConfiguredProviderInstances(), instance);

    /// <inheritdoc />
    public ProviderAccountQuotaState ReadQuota(string instance)
    {
        lock (_sync)
        {
            var credential = ResolveOwnedAccount(instance);
            var entry = ResolveEntry(instance, credential);
            return entry is null ? Unavailable(credential) : Project(entry);
        }
    }

    /// <inheritdoc />
    public ProviderAccountUsage? ReadUsage(string instance, CancellationToken cancellationToken)
    {
        // One retry prevents facts from before and after a credential rotation being combined.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = ResolveOwnedAccount(instance);
            if (before is null) return null;
            var scope = new CopilotHeaderScope(before.Instance, before.Generation);
            var quota = ReadForScope(scope);
            var headers = HeaderDimensions
                .Select(d => (d.Id, Observation: _headerStore.GetLatest(scope, d.Dimension)))
                .Where(x => x.Observation is not null)
                .Select(x => Project(x.Id, x.Observation ?? throw new InvalidOperationException()))
                .ToList();
            var after = ResolveOwnedAccount(instance);
            if (after?.Instance == before.Instance && after.Generation == before.Generation)
                return new ProviderAccountUsage(before.Instance, quota, headers);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<ProviderAccountQuotaState> RefreshQuotaAsync(string instance, bool force, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProviderAccountCredential? credential;
        Entry entry;
        lock (_sync)
        {
            credential = ResolveOwnedAccount(instance);
            var resolved = ResolveEntry(instance, credential);
            if (resolved is null || credential is null) return Unavailable(credential);
            entry = resolved;
            var now = _clock.GetUtcNow();
            if (entry.Busy) return Project(entry);
            if (now < entry.NextAttempt)
            {
                entry.Throttled = true;
                return Project(entry);
            }
            if (!force && entry.LastSuccess is not null && now < entry.LastSuccess + SuccessDuration && entry.AttemptState == "success")
                return Project(entry);
            entry.Throttled = false;
            entry.Busy = true;
            entry.AttemptState = "loading";
            entry.LastAttempt = now;
            entry.NextAttempt = now + MinimumInterval;
        }
        using var deadline = new CancellationTokenSource(UpstreamTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        Task<IReadOnlyList<ProviderQuotaSnapshot>>? upstream = null;
        try
        {
            upstream = _discoveryClient.GetAccountQuotaAsync(credential.Token, CopilotAuthority.FromOptional(credential.IssuerHost), _clock.GetUtcNow(), linked.Token);
            var snapshots = await upstream.WaitAsync(UpstreamTimeout, _clock, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                var current = ResolveOwnedAccount(instance);
                ResolveEntry(instance, current);
                if (current?.Generation == credential.Generation && entry.Generation == credential.Generation)
                {
                    entry.Snapshots = snapshots;
                    entry.LastSuccess = _clock.GetUtcNow();
                    entry.AttemptState = "success";
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_sync) { if (entry.Generation == credential.Generation) entry.AttemptState = "cancelled"; }
            throw;
        }
        catch (Exception)
        {
            // Never log exception messages, type names, bodies or credential/profile data.
            _logger.LogWarning("Copilot account quota lookup unavailable.");
            lock (_sync)
            {
                ResolveEntry(instance, ResolveOwnedAccount(instance));
                if (entry.Generation == credential.Generation) entry.AttemptState = "error";
            }
        }
        finally
        {
            linked.Cancel();
            lock (_sync)
            {
                if (entry.Generation == credential.Generation) entry.NextAttempt = _clock.GetUtcNow() + MinimumInterval;
                if (upstream is null || upstream.IsCompleted) entry.Busy = false;
                else _ = DrainAsync(upstream, entry);
            }
        }
        lock (_sync)
        {
            var currentCredential = ResolveOwnedAccount(instance);
            var current = ResolveEntry(instance, currentCredential);
            return current is null ? Unavailable(currentCredential) : Project(current);
        }
    }

    // The account API and these caches belong to GitHub, so only an account Copilot attributed is sent to it or
    // keys a cached observation; another provider's credential is never presented, whatever its authority.
    private ProviderAccountCredential? ResolveOwnedAccount(string instance)
        => _credentials.ResolveAccountCredential(instance) is { Provider: CopilotProviderInstances.Canonical } account ? account : null;

    // Composite reads capture credential attribution outside this cache and verify it again after
    // header reads. Read only that exact generation; never resolve a newer credential here.
    private ProviderAccountQuotaState ReadForScope(CopilotHeaderScope scope)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(scope.Instance, out var entry) && entry.Generation == scope.Generation
                ? Project(entry) : new ProviderAccountQuotaState { Instance = scope.Instance, RefreshState = "not-requested", Reason = "not-yet-requested" };
        }
    }

    private async Task DrainAsync(Task<IReadOnlyList<ProviderQuotaSnapshot>> upstream, Entry entry)
    {
        try { await upstream.ConfigureAwait(false); }
        catch (Exception) { /* Observe detached transport failure without leaking details. */ }
        finally { lock (_sync) entry.Busy = false; }
    }

    private Entry? ResolveEntry(string requested, ProviderAccountCredential? credential)
    {
        var scope = credential?.Instance ?? UnattributedScope(requested);
        if (credential is null)
        {
            if (_entries.TryGetValue(scope, out var unavailable))
            {
                unavailable.Snapshots = [];
                unavailable.LastSuccess = null;
                unavailable.Generation = string.Empty;
                unavailable.LastAttempt = null;
                unavailable.AttemptState = "unavailable";
                unavailable.NextAttempt = default;
                unavailable.Throttled = false;
            }
            return null;
        }
        if (_entries.TryGetValue(scope, out var entry))
        {
            if (entry.Generation != credential.Generation)
            {
                // Preserve the old in-flight slot until it drains, but never its account data.
                entry.Generation = credential.Generation;
                entry.Snapshots = [];
                entry.LastSuccess = null;
                entry.LastAttempt = null;
                entry.AttemptState = "unavailable";
                entry.NextAttempt = default;
                entry.Throttled = false;
            }
            return entry;
        }
        // Admission fails closed instead of evicting a busy entry and permitting another flight.
        if (_entries.Count >= MaxAccounts) return null;
        entry = new Entry { Scope = scope, Generation = credential.Generation };
        _entries.Add(scope, entry);
        return entry;
    }

    // Without an attributed account the requested key still names its cache entry: a canonical key
    // shares the canonical entry only while both canonical keys are Copilot's one instance and the
    // canonical account is unavailable too. Authentication would otherwise have attributed the alias
    // to that account, so an alias another provider owns, or one it refuses because several providers
    // claim it, never clears the canonical account's cached quota.
    private string UnattributedScope(string requested)
    {
        var key = requested.Trim().ToLowerInvariant();
        var configured = _instances.GetConfiguredProviderInstances();
        return CopilotProviderInstances.IsCopilotType(key)
            && CopilotProviderInstances.IsCopilotInstance(configured, CopilotProviderInstances.Canonical)
            && CopilotProviderInstances.IsCopilotInstance(configured, key)
            && (key == CopilotProviderInstances.Canonical || ResolveOwnedAccount(CopilotProviderInstances.Canonical) is null)
                ? CopilotProviderInstances.Canonical
                : key;
    }
    private static ProviderAccountQuotaState Unavailable(ProviderAccountCredential? credential) => new()
    {
        Reason = credential is null ? "identity-unavailable" : "capacity-unavailable"
    };

    private ProviderAccountQuotaState Project(Entry entry)
    {
        var stale = entry.LastSuccess is not null && (entry.AttemptState != "success" || _clock.GetUtcNow() >= entry.LastSuccess + SuccessDuration);
        var throttled = entry.Throttled && _clock.GetUtcNow() < entry.NextAttempt;
        var refreshState = entry.AttemptState == "loading" ? "refreshing" : throttled ? "throttled" :
            entry.LastAttempt is null ? "not-requested" : entry.AttemptState;
        var reason = refreshState switch
        {
            "refreshing" => "refresh-in-progress",
            "throttled" => "refresh-throttled",
            "not-requested" => "not-yet-requested",
            "error" => "upstream-error",
            "cancelled" => "refresh-cancelled",
            "success" when stale => "success-stale",
            "success" when entry.Snapshots.Count == 0 => "success-empty",
            "success" when entry.Snapshots.Any(x => x.IsPartial) => "success-partial",
            "success" => "success",
            _ => "identity-unavailable"
        };
        return new()
        {
            Instance = entry.Scope,
            Snapshots = entry.Snapshots,
            LastSuccessAtUtc = entry.LastSuccess,
            LastAttemptAtUtc = entry.LastAttempt,
            AttemptState = entry.AttemptState,
            IsStale = stale,
            RefreshState = refreshState,
            Reason = reason,
            NextRefreshAtUtc = entry.NextAttempt == default ? null : entry.NextAttempt
        };
    }

    private static ProviderHeaderQuotaObservation Project(string quotaId, CopilotHeaderObservation observation) => new(
        quotaId, observation.ObservedAt, observation.Quota.Entitlement, observation.Quota.RemainingPercent,
        observation.Quota.TotalRemainingCount, observation.Quota.OverageCount, observation.Quota.OveragePermitted,
        observation.Quota.ResetAt, observation.Quota.IsUnlimited);

    private sealed class Entry
    {
        public required string Scope { get; init; }
        public required string Generation { get; set; }
        public IReadOnlyList<ProviderQuotaSnapshot> Snapshots { get; set; } = [];
        public DateTimeOffset? LastSuccess { get; set; }
        public DateTimeOffset? LastAttempt { get; set; }
        public DateTimeOffset NextAttempt { get; set; }
        public string AttemptState { get; set; } = "unavailable";
        public bool Busy { get; set; }
        public bool Throttled { get; set; }
    }
}
