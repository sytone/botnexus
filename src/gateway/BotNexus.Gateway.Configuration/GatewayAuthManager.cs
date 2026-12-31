using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Gateway.Abstractions.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Resolves provider credentials for Gateway-hosted agents. Credential storage, selection, refresh
/// orchestration and account attribution are provider-neutral here; every provider-specific rule
/// (instance aliases, authority binding, endpoint trust, refresh exchange) comes from the
/// <see cref="IProviderAuthPolicy"/> of the provider package that owns the instance.
/// </summary>
public sealed class GatewayAuthManager : IProviderEndpointResolver, IProviderCredentialSource, IProviderAccountCredentialSource
{
    private readonly IOptionsMonitor<PlatformConfig> _platformConfig;
    private readonly ILogger<GatewayAuthManager> _logger;
    private readonly IProviderHealthObserver _healthObserver;
    private readonly AuthFileCredentialCache _store;
    private readonly ProviderAuthPolicyResolver _policies;

    // Process-random key for account generations: a generation proves "same sign-in" within this
    // process without being a reusable fingerprint of the refresh credential outside it.
    private readonly byte[] _accountGenerationKey = RandomNumberGenerator.GetBytes(32);

    // Each conflicting instance is reported once, not on every credential resolution.
    private readonly ConcurrentDictionary<string, byte> _reportedConflicts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the auth manager the host composes. The credential store and the policy resolver are
    /// process singletons: the resolver is the one the configuration validator uses, so a binding a
    /// write refuses is refused here too, and the store is the single cache of <c>auth.json</c>.
    /// </summary>
    /// <param name="platformConfig">The live platform configuration.</param>
    /// <param name="logger">Receives credential diagnostics; never credentials or auth paths.</param>
    /// <param name="store">The process's cache of stored sign-ins.</param>
    /// <param name="policies">Finds the provider package that owns each instance.</param>
    /// <param name="healthObserver">Receives every refresh outcome (#3281), so repeated upstream failures can become a <c>health.degraded</c> event.</param>
    public GatewayAuthManager(
        IOptionsMonitor<PlatformConfig> platformConfig,
        ILogger<GatewayAuthManager> logger,
        AuthFileCredentialCache store,
        ProviderAuthPolicyResolver policies,
        IProviderHealthObserver healthObserver)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(healthObserver);
        _platformConfig = platformConfig;
        _logger = logger;
        _store = store;
        _policies = policies;
        _healthObserver = healthObserver;
    }

    // Test compositions: each builds a private store over the given files and a resolver over the
    // given contributors, which a host never does because it shares both process-wide.
    internal GatewayAuthManager(
        IOptionsMonitor<PlatformConfig> platformConfig,
        ILogger<GatewayAuthManager> logger,
        IFileSystem fileSystem,
        IEnumerable<IProviderAuthContributor> contributors,
        IProviderHealthObserver? healthObserver = null)
        : this(platformConfig, logger, fileSystem, contributors, healthObserver, AuthFilePaths.Default(fileSystem))
    {
    }

    internal GatewayAuthManager(
        IOptionsMonitor<PlatformConfig> platformConfig,
        ILogger<GatewayAuthManager> logger,
        IFileSystem fileSystem,
        IEnumerable<IProviderAuthContributor> contributors,
        IProviderHealthObserver? healthObserver,
        AuthFilePaths authFiles)
        : this(
            platformConfig,
            logger,
            new AuthFileCredentialCache(fileSystem, logger, authFiles),
            new ProviderAuthPolicyResolver(contributors),
            healthObserver ?? NullProviderHealthObserver.Instance)
    {
    }

    /// <summary>
    /// Resolves a provider credential and reports why the attempt ended as it did (#3281).
    ///
    /// <para>
    /// Prefer this over <see cref="GetApiKeyAsync"/> when the caller needs to distinguish an upstream
    /// outage from a provider that was simply never configured. <see cref="GetApiKeyAsync"/> remains
    /// the convenience projection that drops the reason.
    /// </para>
    /// </summary>
    public async Task<ProviderCredentialOutcome> ResolveCredentialAsync(string provider, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return ProviderCredentialOutcome.NotConfigured();

        var resolved = await ResolveSelectedCredentialAsync(provider, cancellationToken, stopOnRefreshFailure: true).ConfigureAwait(false);
        return resolved.Outcome;
    }

    /// <summary>
    /// Returns the API endpoint override for a provider from auth.json or platform config, used to
    /// override a model's BaseUrl (for example a tenant or plan-specific endpoint). Returns
    /// <c>null</c> when there is no override, or when the owning provider refuses the credential or
    /// the candidate endpoint (fail closed).
    /// </summary>
    public string? GetApiEndpoint(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return null;

        lock (_store.SyncRoot)
        {
            var (context, selection) = Select(provider);
            var stored = selection.Entry?.ToStoredCredential();
            if (context.Policy.Bind(null) is not null || (stored is not null && context.Policy.Bind(stored) is not null))
                return null;

            var endpoint = context.Policy.ResolveApiEndpoint(stored);
            return IsCurrent(context) ? endpoint : null;
        }
    }

    /// <summary>
    /// Returns the OAuth credential of the instance's attributable account without refreshing it or
    /// exposing the short-lived access token. This is for read-only account discovery endpoints that
    /// require the original OAuth credential; unknown or unattributable instances return <c>null</c>.
    /// </summary>
    /// <param name="instance">The provider instance key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<string?> GetAccountOAuthTokenAsync(string instance, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ResolveAccountCredential(instance)?.Token);
    }

    /// <summary>
    /// Reads the instance's attributable account from local auth state without any token exchange.
    /// Returns <c>null</c> when the owning provider cannot attribute the stored credential to a
    /// single account of this instance (unsupported authority, ambiguous aliases, failed refresh).
    /// </summary>
    /// <param name="instance">The provider instance key.</param>
    public ProviderAccountCredential? ResolveAccountCredential(string instance)
    {
        if (string.IsNullOrWhiteSpace(instance) || instance.Length > 128)
            return null;

        lock (_store.SyncRoot)
        {
            var (context, selection) = Select(instance);
            var account = CreateAccountCredential(context, selection);
            return IsCurrent(context) ? account : null;
        }
    }

    /// <summary>
    /// Resolves an API key from <c>~/.botnexus/auth.json</c>, environment variables, or platform config.
    /// </summary>
    public async Task<string?> GetApiKeyAsync(string provider, CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveSelectedCredentialAsync(provider, cancellationToken).ConfigureAwait(false);
        return resolved.ApiKey;
    }

    /// <summary>
    /// Resolves a provider's credential together with the stored sign-in that issued it, so a provider
    /// package can bind the credential to that sign-in's authority (for example, refuse to send a
    /// token to an endpoint outside the tenant that issued it). The key and the issuer come from one
    /// credential snapshot. Resolution is otherwise identical to <see cref="GetApiKeyAsync"/>.
    /// </summary>
    /// <param name="provider">The provider instance key.</param>
    /// <param name="cancellationToken">Cancellation for credential resolution.</param>
    public async Task<ProviderCredential> ResolveProviderCredentialAsync(string provider, CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveSelectedCredentialAsync(provider, cancellationToken).ConfigureAwait(false);
        return new ProviderCredential(
            resolved.ApiKey,
            resolved.Issuer is { } issuer ? new ProviderCredentialIssuer(issuer.Host) : null);
    }

    /// <summary>
    /// Creates the provider-owned execution policy used by foreground and background LLM calls.
    /// The resolved credential and configured stream-idle timeout are applied without overwriting
    /// explicit base options. A blank credential sentinel is preserved to suppress ambient fallback.
    /// Caller metadata is kept except under the keys any provider reserves for attribution, which carry
    /// only the owning policy's binding, so attribution from an earlier call, owner or instance cannot be reused.
    /// </summary>
    /// <param name="provider">The model provider whose execution policy is required.</param>
    /// <param name="baseOptions">Optional provider policy to copy and enrich.</param>
    /// <param name="cancellationToken">Cancellation for credential resolution.</param>
    /// <returns>A fresh execution-policy value with gateway authentication and timeout policy applied.</returns>
    public async Task<ProviderExecutionOptions> CreateExecutionOptionsAsync(
        string provider,
        ProviderExecutionOptions? baseOptions = null,
        CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveSelectedCredentialAsync(provider, cancellationToken).ConfigureAwait(false);

        // The key is bound and attributed under the context that selected it, never one read later.
        var context = resolved.Context ?? Context(provider);
        var options = baseOptions ?? new ProviderExecutionOptions();
        if (options.StreamIdleTimeoutMs is null)
            options = options with { StreamIdleTimeoutMs = ResolveStreamIdleTimeoutMs(context.Source, provider) };

        // Under the keys any provider reserves only the owning policy's binding survives, so a stale or
        // forged attribution from an earlier call, owner or instance cannot ride along; other caller
        // metadata is kept.
        var unboundBinding = context.Policy.BindExecution(ProviderExecutionEvidence.Unbound);
        var unbound = StampBinding(options.Metadata, unboundBinding);
        var attribution = ResolveAttribution(context, resolved);
        var binding = context.Policy.BindExecution(new ProviderExecutionEvidence(
            resolved.CredentialRejected,
            resolved.Issuer?.ToStoredCredential(),
            attribution.Account));
        var metadata = StampBinding(unbound, binding);
        if (resolved.ApiKey is not null)
            options = options with { ApiKey = resolved.ApiKey };
        // A refused credential, or none resolved where the policy denies ambient credentials, keeps the
        // blank sentinel so neither a caller key nor the transport's ambient lookup stands in.
        if (binding.WithholdCredential || resolved.CredentialRejected
            || (resolved.ApiKey is null && !context.Policy.AllowsAmbientCredentials))
            options = options with { ApiKey = string.Empty };

        cancellationToken.ThrowIfCancellationRequested();
        // Configuration is not guarded by the store lock. If the instance was reconfigured since the key
        // was selected, the key is withheld and the call is unattributed rather than released under an
        // owner or declaration that never chose it.
        if (resolved.Context is { } selectedUnder && !IsCurrent(selectedUnder))
        {
            _logger.LogWarning(
                "Provider '{Provider}' was reconfigured while its credential was being resolved; no credential was sent.",
                provider.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal));
            return options with { ApiKey = string.Empty, Metadata = unbound, AccountIdentity = null };
        }

        return options with { Metadata = metadata, AccountIdentity = attribution.Identity };
    }

    /// <summary>Checks whether a prepared invocation still belongs to the current authoritative selected supplier and policy.</summary>
    /// <param name="provider">Exact configured provider instance.</param>
    /// <param name="identity">Previously resolved typed identity; public labels are not authority.</param>
    /// <returns>True only for a currently attributable unchanged supplier and execution policy.</returns>
    public bool IsExecutionIdentityCurrent(string provider, ProviderAccountIdentity? identity)
    {
        if (identity is null || identity.Instance != provider)
            return false;

        lock (_store.SyncRoot)
        {
            var (context, selection) = Select(provider);
            var current = CreateAccountCredential(context, selection) is { } account
                ? CreateExecutionIdentity(context, selection, account)
                : null;
            return current is not null && identity.IsCurrent(current)
                && IsCurrent(context);
        }
    }

    /// <summary>
    /// Resolves a stable, non-secret identifier for the credential currently backing a provider (#3015).
    /// </summary>
    /// <remarks>
    /// This is the <b>auth profile</b> half of a suspension's scope. A quota/billing/credential
    /// exhaustion is a property of one credential, not of the provider and not of the instance, so a
    /// suspension keyed on the provider alone would black-hole every agent the moment any one of
    /// them ran out of credit.
    /// <para>
    /// The returned value is deliberately <b>derived, never the secret itself</b>: it is a truncated
    /// SHA-256 digest of the resolved key. It is used as a dictionary key and may be
    /// logged, so returning the credential would turn a diagnostics aid into a secret leak. A digest
    /// is sufficient because the only question ever asked of it is "is this the same credential as
    /// last time".
    /// </para>
    /// <para>
    /// Returns <c>"default"</c> when no key is resolvable, so a provider using ambient/implicit
    /// credentials still gets a single consistent scope rather than a null key.
    /// </para>
    /// </remarks>
    /// <param name="provider">The provider whose credential is being identified.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<string> GetAuthProfileIdAsync(string provider, CancellationToken cancellationToken = default)
    {
        var apiKey = await GetApiKeyAsync(provider, cancellationToken).ConfigureAwait(false);
        return DeriveAuthProfileId(apiKey);
    }

    /// <summary>
    /// Derives the stable, non-secret auth-profile identifier from a resolved credential (#3015).
    /// Pure and separately testable so the "never emit the secret" property can be pinned directly.
    /// </summary>
    /// <param name="apiKey">The resolved credential, or null/blank when none is configured.</param>
    public static string DeriveAuthProfileId(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return "default";

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// Runs a provider call with a single, bounded invalidate-and-retry on an authentication
    /// failure (#3833).
    ///
    /// <para>
    /// #3673 shortened the stale-credential window from "until a gateway restart" to "until the next
    /// resolution", but it could not remove the call that <i>discovers</i> the staleness: a turn
    /// already in flight when the credential rotates still spends a real provider round trip and
    /// surfaces an opaque 403 that advises rotating a key which has already been rotated. This is
    /// the seam that closes that gap - it hands the resolved credential to the operation, and on a
    /// 401/403 drops the cache via <see cref="InvalidateCache"/>, re-resolves from disk and runs the
    /// operation exactly once more.
    /// </para>
    ///
    /// <para>
    /// The bound is <b>structural, not configured</b>. There is no loop and no retry count: the
    /// second attempt is a straight-line second call, so "at most one forced reload per failed call"
    /// is a property of the shape of this method rather than of a policy object someone could later
    /// widen. A second failure propagates unmodified, so the caller sees the provider's own message
    /// and not a wrapper.
    /// </para>
    ///
    /// <para>
    /// Only <see cref="ProviderAuthenticationException"/> triggers the retry. A 500 or a timeout is
    /// not evidence that the cached credential is wrong, and spending an invalidation on one would
    /// turn every upstream outage into a disk re-read storm across every in-flight turn.
    /// </para>
    /// </summary>
    /// <typeparam name="TResult">The provider call's result type.</typeparam>
    /// <param name="provider">The provider whose credential backs the call.</param>
    /// <param name="operation">
    /// The provider call, receiving the freshly resolved API key (null when none is configured, so
    /// the provider's own environment fallback still applies) and the cancellation token.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<TResult> InvokeWithAuthRetryAsync<TResult>(
        string provider,
        Func<string?, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var apiKey = await GetApiKeyAsync(provider, cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(apiKey, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderAuthenticationException ex)
        {
            _logger.LogWarning(
                "Provider '{Provider}' rejected the cached credential (HTTP {StatusCode}); invalidating " +
                "the auth cache and retrying once (#3833).",
                provider,
                ex.StatusCode is { } status ? (int)status : 0);

            InvalidateCache();
        }

        // Outside the catch deliberately: the retry's own failure must reach the caller as itself,
        // not as an exception thrown while handling another one.
        var refreshedKey = await GetApiKeyAsync(provider, cancellationToken).ConfigureAwait(false);
        return await operation(refreshedKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a provider call with the same bounded invalidate-and-retry as
    /// <see cref="InvokeWithAuthRetryAsync{TResult}(string, Func{string?, CancellationToken, Task{TResult}}, CancellationToken)"/>,
    /// but rebuilds the complete execution options for every attempt (#4789). The credential and the
    /// authority stamped beside it are resolved together, so a retry after a host change never pairs
    /// the new host's token with the previous host's authority.
    /// </summary>
    /// <typeparam name="TResult">The provider call's result type.</typeparam>
    /// <param name="provider">The provider whose credential backs the call.</param>
    /// <param name="baseOptions">Caller policy copied into each attempt's options.</param>
    /// <param name="operation">The provider call, receiving that attempt's execution options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<TResult> InvokeWithAuthRetryAsync<TResult>(
        string provider,
        ProviderExecutionOptions? baseOptions,
        Func<ProviderExecutionOptions, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var options = await CreateExecutionOptionsAsync(provider, baseOptions, cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(options, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderAuthenticationException ex)
        {
            _logger.LogWarning(
                "Provider '{Provider}' rejected the cached credential (HTTP {StatusCode}); invalidating " +
                "the auth cache and retrying once (#3833).",
                provider,
                ex.StatusCode is { } status ? (int)status : 0);

            InvalidateCache();
        }

        var refreshed = await CreateExecutionOptionsAsync(provider, baseOptions, cancellationToken).ConfigureAwait(false);
        return await operation(refreshed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops the cached <c>auth.json</c> entries so the next resolution re-reads from disk (#3673).
    ///
    /// <para>
    /// The last-write check already covers the ordinary rotation case. This is the explicit escape
    /// hatch for a caller that has independent evidence the cache is wrong - most usefully a provider
    /// that just answered 401/403 - and does not want to depend on filesystem timestamp granularity
    /// to find out.
    /// </para>
    /// </summary>
    public void InvalidateCache() => _store.Invalidate();

    private ProviderAuthContext Context(string provider)
    {
        var context = _policies.Resolve(provider, _platformConfig.CurrentValue);
        if (context.IsConflicted && _reportedConflicts.TryAdd(provider, 0))
        {
            // The key can come from a request, so line breaks are removed to keep it on one log line.
            _logger.LogError(
                "Provider instance '{Provider}' is claimed by more than one provider package; every credential for it is refused.",
                provider.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal));
        }

        return context;
    }

    // The auth file is synchronized and locked before the context is resolved, so a selection never
    // pairs a policy captured before a blocking reload with the credential that reload produced.
    // Configuration is not guarded by the store lock, so every caller confirms the pair with
    // IsCurrent before it releases anything the pair decided.
    private CredentialSnapshot Select(string provider, bool skipExact = false)
    {
        _store.Synchronize();
        lock (_store.SyncRoot)
        {
            var context = Context(provider);
            return new(context, SelectCredential(context, skipExact));
        }
    }

    // A context is still current while its snapshot is and no provider entry was edited in place; a
    // reload or an in-place edit of any entry, selected or alias, is resolved again and compared by ownership.
    private bool IsCurrent(ProviderAuthContext context)
    {
        var current = _platformConfig.CurrentValue;
        return context.IsUnchangedIn(current) || context.HasSameOwnership(_policies.Resolve(context.Key, current));
    }

    private Dictionary<string, object> StampBinding(IReadOnlyDictionary<string, object>? metadata, ProviderExecutionBinding binding)
    {
        var stamped = metadata is null ? new Dictionary<string, object>() : new Dictionary<string, object>(metadata);
        foreach (var key in _policies.ReservedExecutionMetadataKeys)
            stamped.Remove(key);
        foreach (var (key, value) in binding.Metadata)
            stamped[key] = value;
        return stamped;
    }

    private sealed record CredentialSnapshot(ProviderAuthContext Context, CredentialSelection Selection);

    // The supplier decision is shared by inference, account discovery and header attribution.
    // An unusable exact entry may fall through, but a raw/blank declaration never becomes ambient.
    private CredentialSelection SelectCredential(ProviderAuthContext context, bool skipExact = false)
    {
        lock (_store.SyncRoot)
        {
            if (!skipExact
                && _store.TryGet(context.Key, context.EquivalentKeys, out var exactKey, out var exact)
                && IsUsable(context, exact))
                return new(exactKey, exact, true, null);

            if (context.Declaration is not { } declaration)
                return new(null, null, false, null);
            if (context.AuthReference is not { } reference)
                return new(null, null, true, declaration);

            if (reference.Length > 0
                && _store.TryGet(reference, context.AuthReferenceKeys, out var authKey, out var entry)
                && IsUsable(context, entry))
                return new(authKey, entry, true, null);

            return new(null, null, true, string.Empty);
        }
    }

    // The owning policy decides whether the snapshot identifies one account; the gateway only
    // supplies the evidence and keys the non-secret generation to this process. A credential the
    // policy refuses to send is never exposed as an account either.
    private ProviderAccountCredential? CreateAccountCredential(ProviderAuthContext context, CredentialSelection selection)
    {
        if (selection.Entry is not { AttributionUnavailable: false } entry || selection.AuthKey is null
            || (context.Policy.Bind(null) ?? BindEntry(context, entry)) is not null)
            return null;

        var distinctEquivalents = new List<StoredProviderCredential>();
        foreach (var equivalentKey in context.EquivalentKeys)
        {
            if (SelectCredential(_policies.Resolve(equivalentKey, context.Source)).Entry is { } other && !ReferenceEquals(other, entry))
                distinctEquivalents.Add(other.ToStoredCredential());
        }

        var scope = context.Policy.BindAccount(new ProviderAccountEvidence(entry.ToStoredCredential(), distinctEquivalents, context.EquivalentKeys));
        if (scope is null || string.IsNullOrWhiteSpace(scope.AccountToken))
            return null;

        var generation = Convert.ToHexString(HMACSHA256.HashData(
            _accountGenerationKey, Encoding.UTF8.GetBytes(selection.AuthKey.ToLowerInvariant() + "\n" + scope.AccountToken)));
        return new ProviderAccountCredential(scope.Provider, scope.Scope, generation, scope.AccountToken, scope.IssuerHost);
    }

    // Identity, not equal token text, proves which auth snapshot supplied this call. The account the
    // policy binds the call to and the identity a prepared invocation carries come from one current
    // selection of that supplier. A refresh superseded by an external rotation has no attributable supplier.
    private ExecutionAttribution ResolveAttribution(ProviderAuthContext context, CredentialResolution resolved)
    {
        if (string.IsNullOrWhiteSpace(resolved.ApiKey) || resolved.Supplier?.Entry is null)
            return ExecutionAttribution.None;

        lock (_store.SyncRoot)
        {
            var (current, selection) = Select(context.Key);
            if (!current.HasSameOwnership(context) || !IsSameSupplier(selection, resolved.Supplier))
                return ExecutionAttribution.None;

            var account = CreateAccountCredential(current, selection);
            var identity = account is null ? null : CreateExecutionIdentity(current, selection, account);
            return IsCurrent(current) ? new(account, identity) : ExecutionAttribution.None;
        }
    }

    private sealed record ExecutionAttribution(ProviderAccountCredential? Account, ProviderAccountIdentity? Identity)
    {
        public static ExecutionAttribution None { get; } = new(null, null);
    }

    private static bool IsSameSupplier(CredentialSelection current, CredentialSelection supplier)
        => ReferenceEquals(current.Entry, supplier.Entry)
            && string.Equals(current.AuthKey, supplier.AuthKey, StringComparison.OrdinalIgnoreCase);

    // Only a credential the owning policy can describe as account-attributed qualifies here. Other
    // providers keep their static execution path; missing attribution never inherits a caller identity.
    private static ProviderAccountIdentity? CreateExecutionIdentity(
        ProviderAuthContext context, CredentialSelection selection, ProviderAccountCredential account)
    {
        if (selection.Entry is not { AttributionUnavailable: false } entry || NeedsRefresh(context, entry)
            || string.IsNullOrWhiteSpace(entry.Access)
            || context.Policy.DescribeExecution(entry.ToStoredCredential()) is not { } route)
            return null;

        return entry.ExecutionSnapshot.Issue(context.Key, account.Generation, route.Endpoint,
            route.AuthenticationMode, new ExecutionOwnership(context));
    }

    // Compare the immutable selection captured by the policy resolver, not the mutable options object.
    private sealed class ExecutionOwnership(ProviderAuthContext context)
    {
        private readonly ProviderAuthContext _context = context;

        public override bool Equals(object? obj) => obj is ExecutionOwnership other
            && _context.HasSameOwnership(other._context);

        public override int GetHashCode() => _context.PolicyInstance.GetHashCode();
    }

    private static int? ResolveStreamIdleTimeoutMs(PlatformConfig config, string provider)
    {
        var providers = config.Providers;
        if (providers is null)
            return null;

        foreach (var (name, providerConfig) in providers)
        {
            if (string.Equals(name, provider, StringComparison.OrdinalIgnoreCase))
                return providerConfig.ResolveStreamIdleTimeoutMs();
        }

        return null;
    }

    private static bool IsUsable(ProviderAuthContext context, AuthFileEntry entry)
        => !string.IsNullOrWhiteSpace(entry.Access) || NeedsRefresh(context, entry);

    private sealed record CredentialSelection(string? AuthKey, AuthFileEntry? Entry, bool IsDeclared, string? ApiKey);

    // Issuer is the auth entry whose host issued ApiKey. It is kept even when the result cannot be
    // attributed (Supplier is null, for example a refresh superseded by a concurrent login), so the
    // key is always bound to the authority that issued it and never to the configuration that replaced it.
    // Context is the one the key was selected under (null when nothing was selected), so a caller that
    // releases the key can confirm the instance is still governed that way.
    private sealed record CredentialResolution(
        string? ApiKey,
        CredentialSelection? Supplier,
        ProviderCredentialOutcome Outcome,
        AuthFileEntry? Issuer = null,
        bool CredentialRejected = false,
        ProviderAuthContext? Context = null);

    private async Task<CredentialResolution> ResolveSelectedCredentialAsync(
        string provider, CancellationToken cancellationToken, bool stopOnRefreshFailure = false)
    {
        var resolved = await ResolveSelectedCredentialUncheckedAsync(provider, cancellationToken, stopOnRefreshFailure).ConfigureAwait(false);
        // Selection and binding run under a configuration that may since have been reloaded, so a key is
        // checked against the context that selected it before it is released.
        return resolved.ApiKey is not null && resolved.Context is { } selectedUnder && !IsCurrent(selectedUnder)
            ? Rejected(provider, ReconfiguredDuringResolution(provider))
            : resolved;
    }

    private async Task<CredentialResolution> ResolveSelectedCredentialUncheckedAsync(
        string provider, CancellationToken cancellationToken, bool stopOnRefreshFailure)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return new(null, null, ProviderCredentialOutcome.NotConfigured());

        var (context, selection) = Select(provider);
        if ((context.Policy.Bind(null) ?? BindEntry(context, selection.Entry)) is { } rejection)
            return Rejected(provider, rejection);

        if (selection.Entry is not null && selection.AuthKey is not null)
        {
            var resolved = await ResolveAuthEntryCredentialAsync(context, selection, cancellationToken).ConfigureAwait(false);
            // A refusal is terminal, as it is before the refresh: falling through would let the
            // configured authority alone look bindable with no credential behind it.
            if (stopOnRefreshFailure || resolved.CredentialRejected || !string.IsNullOrWhiteSpace(resolved.ApiKey))
                return resolved;

            // GetApiKey falls through on both refresh failure and successful-but-blank refresh.
            // ResolveCredential keeps the original refresh outcome, including successful blanks.
            // The configuration may have been reloaded while the refresh was pending, so the
            // fallback is chosen from the current context, never the one captured before it.
            var attemptedEntry = selection.Entry;
            (context, selection) = Select(provider, skipExact: true);
            if (context.Policy.Bind(null) is { } reloadedRejection)
                return Rejected(provider, reloadedRejection);
            if (BindEntry(context, selection.Entry) is { } fallbackRejection)
                return Rejected(provider, fallbackRejection);
            if (selection.Entry is not null && selection.AuthKey is not null && !ReferenceEquals(selection.Entry, attemptedEntry))
            {
                resolved = await ResolveAuthEntryCredentialAsync(context, selection, cancellationToken).ConfigureAwait(false);
                if (resolved.CredentialRejected || !string.IsNullOrWhiteSpace(resolved.ApiKey))
                    return resolved;
            }
        }

        // #4789: an instance bound to a private authority never falls back to ambient (environment)
        // credentials issued for the public one; only its own declaration counts.
        if (!context.Policy.AllowsAmbientCredentials && !selection.IsDeclared)
            return new(null, null, ProviderCredentialOutcome.NotConfigured(), Context: context);

        var credential = ProviderCredentialResolver.Resolve(provider,
            selection.IsDeclared ? selection.ApiKey ?? string.Empty : null, _logger);
        var apiKey = credential.Source == CredentialSource.Declared || credential.HasValue ? credential.Value : null;
        return new(apiKey, null, string.IsNullOrWhiteSpace(apiKey)
            ? ProviderCredentialOutcome.NotConfigured() : ProviderCredentialOutcome.Success(apiKey), Context: context);
    }

    private static ProviderCredentialRejection? BindEntry(ProviderAuthContext context, AuthFileEntry? entry)
        => entry is null ? null : context.Policy.Bind(entry.ToStoredCredential());

    private static ProviderCredentialRejection ReconfiguredDuringResolution(string provider) => new(
        "ProviderConfigurationChanged",
        $"Provider '{provider}' was reconfigured while its credential was being resolved; no credential was sent.",
        "Retry the request; it resolves under the current configuration.");

    // A refreshed credential is refused when the instance is no longer governed as it was when the
    // refresh began, or when its current owner no longer binds it. Concurrent token rotation is not
    // a configuration change, so it never trips this check.
    private CredentialResolution? Superseded(ProviderAuthContext context, AuthFileEntry refreshed)
    {
        var current = Context(context.Key);
        if (!context.HasSameOwnership(current))
            return Rejected(context.Key, ReconfiguredDuringResolution(context.Key));
        return (current.Policy.Bind(null) ?? BindEntry(current, refreshed)) is { } rejection
            ? Rejected(context.Key, rejection)
            : null;
    }

    private CredentialResolution Rejected(string provider, ProviderCredentialRejection rejection)
    {
        _logger.LogWarning(
            "Provider '{Provider}' refused its stored credential ({FailureClass}); no credential was sent. To fix: {Remedy}",
            provider, rejection.FailureClass, rejection.Remedy);
        return new(null, null, ProviderCredentialOutcome.Failed(rejection.FailureClass, null, rejection.Message), CredentialRejected: true);
    }

    private async Task<CredentialResolution> ResolveAuthEntryCredentialAsync(
        ProviderAuthContext context, CredentialSelection selection, CancellationToken cancellationToken, bool retryLostSave = true)
    {
        var entry = selection.Entry ?? throw new InvalidOperationException("Missing credential supplier.");
        var authKey = selection.AuthKey ?? throw new InvalidOperationException("Missing credential supplier key.");
        if (!NeedsRefresh(context, entry))
            return new(entry.Access, selection, ProviderCredentialOutcome.Success(entry.Access), entry, Context: context);

        try
        {
            var refreshed = AuthFileEntry.FromStoredCredential(
                await context.Policy.RefreshAsync(entry.ToStoredCredential(), cancellationToken).ConfigureAwait(false));

            // The exchange was awaited, so the configuration may now hand the instance to another owner,
            // alias set or credential declaration. The ownership check runs inside the replacement,
            // after the auth file is re-read and immediately before the write, so a reload during that
            // read is caught before anything is persisted. The refreshed key is stored only if the
            // instance is still governed as it was and its current owner binds it.
            CredentialResolution? refused = null;
            cancellationToken.ThrowIfCancellationRequested();
            var updated = _store.Replace(authKey, entry, refreshed, () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (refused = Superseded(context, refreshed)) is null;
            });

            if (refused is not null)
                return refused;

            // A concurrent login won the save, so the refreshed key belongs to the replaced sign-in and is
            // never released. The configuration is not guarded by the store lock and may have moved since
            // the check, so it is rechecked before the sign-in that won is resolved instead.
            if (!updated)
                return Superseded(context, refreshed)
                    ?? await ResolveSaveWinnerAsync(context, selection, authKey, entry, retryLostSave, cancellationToken).ConfigureAwait(false);

            // Only an accepted, persisted credential counts as a recovery. A reload during the write
            // itself cannot be excluded without a configuration lock, so the checks run again before the
            // observer and before the key is released; the stored entry stays bound to its own authority.
            if (Superseded(context, refreshed) is { } supersededDuringWrite)
                return supersededDuringWrite;
            var success = ProviderCredentialOutcome.Success(refreshed.Access);
            await NotifyHealthObserverAsync(authKey, success, cancellationToken).ConfigureAwait(false);
            if (Superseded(context, refreshed) is { } superseded)
                return superseded;

            return new(refreshed.Access, selection with { Entry = refreshed }, success, refreshed, Context: context);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep inference retry/fallback semantics, but never expose this failed snapshot as
            // the account behind a later call. State is bounded by the snapshot's own lifetime.
            lock (_store.SyncRoot)
                entry.AttributionUnavailable = true;
            var failure = ProviderCredentialOutcome.Failed(ex.GetType().Name, ExtractStatusCode(ex), null);
            _logger.LogWarning("Failed refreshing auth credentials for provider '{Provider}' ({FailureClass}, HTTP {StatusCode}).",
                authKey, failure.FailureClass, failure.StatusCode);
            await NotifyHealthObserverAsync(authKey, failure, cancellationToken).ConfigureAwait(false);
            return new(null, null, failure, Context: context);
        }
    }

    // Resolves the sign-in that replaced the refreshed snapshot, once: a second lost save means the
    // entry keeps changing, which is reported as a failed refresh rather than chased indefinitely.
    private async Task<CredentialResolution> ResolveSaveWinnerAsync(
        ProviderAuthContext context, CredentialSelection selection, string authKey, AuthFileEntry superseded,
        bool retry, CancellationToken cancellationToken)
    {
        if (!retry)
            return new(null, null, ProviderCredentialOutcome.Failed(
                "ProviderCredentialSuperseded", null, $"The sign-in for provider '{context.Key}' changed while it was being refreshed."), Context: context);
        if (!_store.TryGet(authKey, [], out _, out var winner) || ReferenceEquals(winner, superseded))
            return new(null, null, ProviderCredentialOutcome.NotConfigured(), Context: context);
        if (BindEntry(context, winner) is { } rejection)
            return Rejected(context.Key, rejection);

        return await ResolveAuthEntryCredentialAsync(context, selection with { Entry = winner }, cancellationToken, retryLostSave: false)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reports an outcome to the health observer without ever letting it break credential
    /// resolution. An observer fault must not escalate a recoverable provider outage into a
    /// failure of the code attempting to report that outage.
    /// </summary>
    private async Task NotifyHealthObserverAsync(string provider, ProviderCredentialOutcome outcome, CancellationToken cancellationToken)
    {
        try
        {
            await _healthObserver.RecordAsync(provider, outcome, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider health observer failed for provider '{Provider}'.", provider);
        }
    }

    /// <summary>
    /// Best-effort extraction of the upstream HTTP status code from a refresh failure.
    ///
    /// <para>
    /// <see cref="HttpRequestException.StatusCode"/> is populated when the failure came from
    /// <c>EnsureSuccessStatusCode</c>, which is the path the observed outage took. It is left null
    /// for transport-level faults (DNS, connection reset) where no status exists - null means "no
    /// status observed", never zero, so that a missing measurement is not presented as a real one.
    /// </para>
    /// </summary>
    private static int? ExtractStatusCode(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
                return (int)status;
        }

        return null;
    }

    // Whether a stored sign-in must be exchanged before use is the owning provider's decision.
    private static bool NeedsRefresh(ProviderAuthContext context, AuthFileEntry entry)
        => context.Policy.NeedsRefresh(entry.ToStoredCredential(), DateTimeOffset.UtcNow);
}
