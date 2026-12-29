using System.Text;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// One provider instance's authentication context: the key the caller asked for, the configuration
/// selected for it and the policy of the provider that owns it.
/// </summary>
/// <param name="Key">The provider-instance key the caller asked for.</param>
/// <param name="Config">The selected configuration, or <c>null</c> when none is configured.</param>
/// <param name="Policy">The owning provider's policy, or the neutral default when no provider owns it.</param>
/// <param name="Owner">The contributor that owns the instance, or <c>null</c> when none or more than one claims it.</param>
/// <param name="EquivalentKeys">The other keys the owner treats as this instance, excluding any configured for another provider.</param>
/// <param name="ConfigKey">The configured key whose entry was selected, or <c>null</c> when none was.</param>
/// <param name="Declaration">
/// The selected entry's credential declaration, captured at resolution because <see cref="ProviderConfig"/> is mutable.
/// </param>
/// <param name="AuthReference">
/// The auth entry key the declaration references (blank when the reference names none), or <c>null</c> when the declaration is not a reference.
/// </param>
/// <param name="AuthReferenceKeys">The other keys the referenced entry's owner treats as that entry, under the same rules as <paramref name="EquivalentKeys"/>.</param>
/// <param name="PolicyInstance">
/// The immutable instance the policy was created from. Every provider-facing setting (type, host, base URL,
/// authentication mode) is in it, so a reload that changes any of them yields a different context.
/// </param>
/// <param name="Source">The configuration snapshot the context was resolved from.</param>
/// <param name="Entries">
/// Every provider entry's ownership-relevant settings at resolution. <see cref="ProviderConfig"/> is
/// mutable and ownership depends on alias entries too, so an in-place edit of any of them is detected
/// without resolving the context again.
/// </param>
internal sealed record ProviderAuthContext(
    string Key,
    ProviderConfig? Config,
    IProviderAuthPolicy Policy,
    IProviderAuthContributor? Owner,
    IReadOnlyList<string> EquivalentKeys,
    string? ConfigKey,
    string? Declaration,
    string? AuthReference,
    IReadOnlyList<string> AuthReferenceKeys,
    ProviderAuthInstance PolicyInstance,
    PlatformConfig Source,
    IReadOnlyList<ProviderEntryStamp> Entries)
{
    /// <summary>
    /// True when <paramref name="other"/> is still governed by the same owner, policy kind and
    /// provider-facing configuration, aliases, selected configuration key, credential declaration and
    /// referenced-entry aliases, so a decision made under this context still applies.
    /// </summary>
    public bool HasSameOwnership(ProviderAuthContext other)
        => ReferenceEquals(Owner, other.Owner)
            && Policy.GetType() == other.Policy.GetType()
            && PolicyInstance.Equals(other.PolicyInstance)
            && string.Equals(ConfigKey, other.ConfigKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Declaration, other.Declaration, StringComparison.Ordinal)
            && SameKeys(EquivalentKeys, other.EquivalentKeys)
            && SameKeys(AuthReferenceKeys, other.AuthReferenceKeys);

    /// <summary>
    /// True when <paramref name="current"/> is the snapshot this context was resolved from and none of
    /// its provider entries was edited in place since, so every ownership input reads as it did then.
    /// </summary>
    public bool IsUnchangedIn(PlatformConfig current)
        => ReferenceEquals(current, Source) && Entries.SequenceEqual(ProviderEntryStamp.Of(current));

    /// <summary>
    /// True when more than one provider package claims the instance, so every credential for it is
    /// refused. Holders report the conflict; the resolver itself stays free of side effects.
    /// </summary>
    public bool IsConflicted => Policy is ConflictingProviderAuthPolicy;

    private static bool SameKeys(IReadOnlyList<string> keys, IReadOnlyList<string> others)
        => keys.Count == others.Count && keys.All(key => others.Contains(key, StringComparer.OrdinalIgnoreCase));

    // A declaration can be a raw API key and every entry stamp carries one, so diagnostic text names
    // only the instance, its selected configuration key and the auth entry it references.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Key = ").Append(Key)
            .Append(", ConfigKey = ").Append(ConfigKey)
            .Append(", AuthReference = ").Append(AuthReference);
        return true;
    }
}

/// <summary>The ownership-relevant settings of one provider entry: its key, credential declaration and provider-facing instance.</summary>
internal sealed record ProviderEntryStamp(string Key, string? Declaration, ConfiguredProviderInstance? Instance)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Key = ").Append(Key);
        return true;
    }

    public static IReadOnlyList<ProviderEntryStamp> Of(PlatformConfig config)
        => config.Providers is not { } providers
            ? []
            : providers.Select(p => new ProviderEntryStamp(p.Key, p.Value?.ApiKey, p.Value?.ToConfiguredProviderInstance(p.Key))).ToArray();
}

/// <summary>
/// Finds which provider owns an instance and selects its configuration, consulting every registered
/// <see cref="IProviderAuthContributor"/>. The gateway never names a provider: aliases, authority
/// binding and refresh all come from the owning contributor.
/// </summary>
/// <remarks>
/// One instance serves the whole process: the configuration validator and the credential manager
/// share it, so what a write refuses and what the runtime refuses come from the same contributors.
/// Resolution is pure; it holds no per-call state and reports nothing.
/// </remarks>
public sealed class ProviderAuthPolicyResolver
{
    private const string AuthReferencePrefix = "auth:";

    private readonly IReadOnlyList<IProviderAuthContributor> _contributors;

    /// <summary>Creates the resolver over every registered provider authentication contributor.</summary>
    /// <param name="contributors">The provider authentication contributors.</param>
    public ProviderAuthPolicyResolver(IEnumerable<IProviderAuthContributor> contributors)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        _contributors = contributors.ToArray();
        ReservedExecutionMetadataKeys = _contributors.SelectMany(c => c.ExecutionMetadataKeys).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// The execution-metadata keys any provider's policies stamp. Callers never supply them: the host
    /// drops them from caller metadata on every call before the owning policy stamps its binding.
    /// </summary>
    public IReadOnlyList<string> ReservedExecutionMetadataKeys { get; }

    /// <summary>
    /// Returns every key a provider treats as naming the same instance as <paramref name="key"/>. An
    /// alias applies only while no other provider claims any key involved and that provider claims
    /// every configured one: a key configured for, or also claimed by, another provider is a separate
    /// instance, so neither credentials nor auxiliary work follow the alias around its own ownership or
    /// conflict rules.
    /// </summary>
    private IReadOnlyList<string> EquivalentKeys(string key, IReadOnlyDictionary<string, ProviderConfig>? providers)
    {
        var keys = new List<string>();
        foreach (var contributor in _contributors)
        {
            var aliases = contributor.GetEquivalentInstanceKeys(key);
            if (aliases.Count == 0 || !Claims(contributor, key, providers))
                continue;

            foreach (var equivalent in aliases)
            {
                if (!string.Equals(equivalent, key, StringComparison.OrdinalIgnoreCase)
                    && !keys.Contains(equivalent, StringComparer.OrdinalIgnoreCase)
                    && Claims(contributor, equivalent, providers))
                    keys.Add(equivalent);
            }
        }

        return keys;
    }

    // No other contributor may claim the key, configured or not, so an alias never bypasses another
    // owner or the conflict policy. A configured key must also be claimed by this contributor; an
    // unconfigured one is named only by the alias, so there is no configuration for it to claim.
    private bool Claims(
        IProviderAuthContributor contributor, string key, IReadOnlyDictionary<string, ProviderConfig>? providers)
    {
        var configured = false;
        var instance = new ProviderAuthInstance(key, null);
        if (providers is not null && TryGetConfig(providers, key, out var match) && match.Config is { } config)
        {
            configured = true;
            instance = new ProviderAuthInstance(key, config.ToConfiguredProviderInstance(match.Key ?? key));
        }

        var claimedBySelf = false;
        foreach (var candidate in _contributors)
        {
            if (candidate.GetPolicy(instance) is null)
                continue;
            if (!ReferenceEquals(candidate, contributor))
                return false;
            claimedBySelf = true;
        }

        return claimedBySelf || !configured;
    }

    /// <summary>
    /// Resolves the instance's context. The exact configuration wins (ordinal, then ignoring case);
    /// only keys a provider declares equivalent may fall back to each other's configuration, so
    /// credentials, endpoints and attribution all apply the same selection.
    /// </summary>
    internal ProviderAuthContext Resolve(string key, PlatformConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var providers = config.Providers;
        var selection = SelectOwned(key, providers);
        var declaration = selection.Config?.ApiKey;
        var reference = AuthReferenceOf(declaration);
        return new ProviderAuthContext(key, selection.Config, selection.Policy, selection.Owner, selection.EquivalentKeys,
            selection.ConfigKey, declaration, reference,
            string.IsNullOrEmpty(reference) ? [] : SelectOwned(reference, providers).EquivalentKeys, selection.Instance, config,
            ProviderEntryStamp.Of(config));
    }

    // Aliases are kept only while the provider that ends up owning the instance declares every one of
    // them. Otherwise the instance is resolved again without aliases, so an alias never reaches a
    // configuration or a stored credential under a policy that does not govern it (fail closed).
    private OwnedSelection SelectOwned(string key, IReadOnlyDictionary<string, ProviderConfig>? providers)
    {
        var equivalentKeys = EquivalentKeys(key, providers);
        var selection = Select(key, equivalentKeys, providers);
        if (equivalentKeys.Count == 0 || (selection.Owner is { } owner && Declares(owner, key, equivalentKeys)))
            return selection;

        return Select(key, [], providers);
    }

    private static bool Declares(IProviderAuthContributor owner, string key, IReadOnlyList<string> equivalentKeys)
    {
        var declared = owner.GetEquivalentInstanceKeys(key);
        return equivalentKeys.All(equivalent => declared.Contains(equivalent, StringComparer.OrdinalIgnoreCase));
    }

    private OwnedSelection Select(
        string key, IReadOnlyList<string> equivalentKeys, IReadOnlyDictionary<string, ProviderConfig>? providers)
    {
        var (configKey, config) = SelectConfig(key, equivalentKeys, providers);
        var instance = new ProviderAuthInstance(key, config?.ToConfiguredProviderInstance(configKey ?? key));
        var (policy, owner) = SelectPolicy(instance);
        return new OwnedSelection(equivalentKeys, configKey, config, policy, owner, instance);
    }

    private sealed record OwnedSelection(
        IReadOnlyList<string> EquivalentKeys,
        string? ConfigKey,
        ProviderConfig? Config,
        IProviderAuthPolicy Policy,
        IProviderAuthContributor? Owner,
        ProviderAuthInstance Instance);

    // `auth:<key>` declares that the instance uses the stored auth entry <key>. A blank reference is
    // still a reference (to nothing), so it never degrades into a raw key declaration.
    private static string? AuthReferenceOf(string? declaration)
        => declaration is not null && declaration.StartsWith(AuthReferencePrefix, StringComparison.OrdinalIgnoreCase)
            ? declaration[AuthReferencePrefix.Length..].Trim()
            : null;

    private static (string? Key, ProviderConfig? Config) SelectConfig(
        string key, IReadOnlyList<string> equivalentKeys, IReadOnlyDictionary<string, ProviderConfig>? providers)
    {
        if (providers is null)
            return (null, null);
        if (TryGetConfig(providers, key, out var exact))
            return exact;

        foreach (var equivalent in equivalentKeys)
        {
            if (TryGetConfig(providers, equivalent, out var aliased))
                return aliased;
        }

        return (null, null);
    }

    private static bool TryGetConfig(
        IReadOnlyDictionary<string, ProviderConfig> providers, string key, out (string? Key, ProviderConfig? Config) match)
    {
        if (providers.TryGetValue(key, out var exact))
        {
            match = (key, exact);
            return true;
        }

        foreach (var (name, value) in providers)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                match = (name, value);
                return true;
            }
        }

        match = (null, null);
        return false;
    }

    private (IProviderAuthPolicy Policy, IProviderAuthContributor? Owner) SelectPolicy(ProviderAuthInstance instance)
    {
        IProviderAuthPolicy? owner = null;
        IProviderAuthContributor? ownerContributor = null;
        foreach (var contributor in _contributors)
        {
            if (contributor.GetPolicy(instance) is not { } policy)
                continue;
            if (owner is not null)
                return (new ConflictingProviderAuthPolicy(instance.Key), null);

            owner = policy;
            ownerContributor = contributor;
        }

        return owner is null ? (new DefaultProviderAuthPolicy(instance), null) : (owner, ownerContributor);
    }
}

/// <summary>
/// The rules for an instance no provider package claims: stored and ambient credentials are used as
/// they are, nothing is refreshed and no call is attributed to an account. A host binding cannot be
/// interpreted without its provider, so any host refuses the credential (fail closed).
/// </summary>
internal sealed class DefaultProviderAuthPolicy : IProviderAuthPolicy
{
    private readonly ProviderAuthInstance _instance;

    public DefaultProviderAuthPolicy(ProviderAuthInstance instance) => _instance = instance;

    public bool AllowsAmbientCredentials => true;

    public bool NeedsRefresh(StoredProviderCredential credential, DateTimeOffset now) => credential.IsNearExpiry(now);

    public ProviderExecutionRoute? DescribeExecution(StoredProviderCredential credential) => null;

    public ProviderCredentialRejection? Bind(StoredProviderCredential? credential)
    {
        if (string.IsNullOrWhiteSpace(_instance.Configuration?.Host) && string.IsNullOrWhiteSpace(credential?.Host))
            return null;

        return new ProviderCredentialRejection(
            "ProviderAuthorityUnsupported",
            $"Provider '{_instance.Key}' has a host binding its provider does not support; no credential was sent.",
            $"Remove the host from provider '{_instance.Key}' or sign in again for this instance.");
    }

    public string? ResolveApiEndpoint(StoredProviderCredential? credential)
    {
        if (!string.IsNullOrWhiteSpace(credential?.Endpoint))
            return credential.Endpoint;
        var configured = _instance.Configuration?.BaseUrl;
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    public Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<StoredProviderCredential>(new InvalidOperationException(
            $"No provider package refreshes credentials for provider '{_instance.Key}'."));
    }

    public ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence) => null;

    public ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence) => ProviderExecutionBinding.Unchanged;

    public IReadOnlyList<string> ValidateConfiguration(string configurationPath)
        => string.IsNullOrWhiteSpace(_instance.Configuration?.Host)
            ? []
            : [$"{configurationPath}.host is not supported by this provider type."];
}

/// <summary>
/// The rules for an instance more than one provider package claims. Which provider's authority rules
/// apply is unknowable, so every credential is refused and nothing is attributed.
/// </summary>
internal sealed class ConflictingProviderAuthPolicy : IProviderAuthPolicy
{
    private readonly string _key;

    public ConflictingProviderAuthPolicy(string key) => _key = key;

    public bool AllowsAmbientCredentials => false;

    public bool NeedsRefresh(StoredProviderCredential credential, DateTimeOffset now) => credential.IsNearExpiry(now);

    public ProviderExecutionRoute? DescribeExecution(StoredProviderCredential credential) => null;

    public ProviderCredentialRejection? Bind(StoredProviderCredential? credential) => new(
        "ProviderAuthPolicyConflict",
        $"Provider '{_key}' is claimed by more than one provider package; no credential was sent.",
        "Remove the duplicate provider package registration.");

    public string? ResolveApiEndpoint(StoredProviderCredential? credential) => null;

    public Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken)
        => Task.FromException<StoredProviderCredential>(new InvalidOperationException(
            $"Provider '{_key}' is claimed by more than one provider package."));

    public ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence) => null;

    public ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence)
        => new(new Dictionary<string, object>(), WithholdCredential: true);

    public IReadOnlyList<string> ValidateConfiguration(string configurationPath)
        => [$"{configurationPath} is claimed by more than one provider package."];
}
