using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.Authentication;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// The authentication rules for one GitHub Copilot instance. The instance's configured host is its
/// authority: a credential issued by another host is refused before anything is sent, a GHE.com
/// instance never falls back to ambient github.com tokens, and endpoints outside the authority are
/// never used (#4789).
/// </summary>
internal sealed class CopilotProviderAuthPolicy : IProviderAuthPolicy
{
    /// <summary>The authentication mode whose calls are attributed to the signed-in account.</summary>
    internal const string ExchangedMode = "copilot-exchanged";

    private const string AuthorityMismatchFailureClass = "CopilotAuthorityMismatch";

    // The header scope and the execution authority are the Copilot attribution a caller must never supply.

    private readonly ProviderAuthInstance _instance;
    private readonly CopilotCredentialRefresher _refresher;

    public CopilotProviderAuthPolicy(ProviderAuthInstance instance, CopilotCredentialRefresher refresher)
    {
        _instance = instance;
        _refresher = refresher;
    }

    private string? ConfiguredHost => _instance.Configuration?.Host;

    public bool AllowsAmbientCredentials
        => CopilotProviderInstances.TryParseHost(ConfiguredHost, out var authority) && authority.IsGitHubDotCom;

    // The token exchange advertises the API endpoint; until it has, the instance has nowhere to send calls.
    public bool NeedsRefresh(StoredProviderCredential credential, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return credential.IsNearExpiry(now) || (credential.IsOAuth && string.IsNullOrWhiteSpace(credential.Endpoint));
    }

    // Calls are attributed only under the exchanged mode, to the endpoint the exchange advertised, and
    // only while the configured base URL (when set) is that same endpoint.
    public ProviderExecutionRoute? DescribeExecution(StoredProviderCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var configuration = _instance.Configuration;
        if (string.IsNullOrWhiteSpace(credential.Endpoint)
            || (configuration?.AuthenticationMode is { } configuredMode && configuredMode != ExchangedMode)
            || !Uri.TryCreate(credential.Endpoint, UriKind.Absolute, out var endpoint)
            || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
            return null;

        var configuredBaseUrl = configuration?.BaseUrl;
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl)
            && (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var configuredEndpoint)
                || configuredEndpoint.AbsoluteUri.TrimEnd('/') != endpoint.AbsoluteUri.TrimEnd('/')))
            return null;

        return new ProviderExecutionRoute(endpoint.AbsoluteUri, ExchangedMode);
    }

    public ProviderCredentialRejection? Bind(StoredProviderCredential? credential)
        => TryBindAuthority(credential, out _) ? null : AuthorityMismatch();

    public string? ResolveApiEndpoint(StoredProviderCredential? credential)
    {
        if (!TryBindAuthority(credential, out var authority))
            return null;

        var stored = string.IsNullOrWhiteSpace(credential?.Endpoint) ? null : credential.Endpoint;
        var configured = string.IsNullOrWhiteSpace(_instance.Configuration?.BaseUrl) ? null : _instance.Configuration.BaseUrl;
        if (authority.IsGitHubDotCom)
            return stored ?? configured;

        // A GHE.com instance only ever routes inside its tenant. A stored or configured endpoint
        // outside it yields no endpoint (fail closed), never the public default.
        var candidate = stored ?? configured ?? CopilotAuthorityEndpoints.DefaultApiBaseUrl(authority);
        return CopilotAuthorityEndpoints.IsTrustedApiEndpoint(authority, candidate) ? candidate : null;
    }

    public Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken)
        => _refresher.RefreshAsync(credential, cancellationToken);

    public ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var key = _instance.Key;
        var configuration = _instance.Configuration;
        var canonical = CopilotProviderInstances.IsCopilotType(key);
        if (configuration is null && !canonical)
            return null;
        if (!TryBindAuthority(evidence.Credential, out var authority))
            return null;
        if (configuration is not null && (!configuration.Enabled
            || !CopilotProviderInstances.IsCopilotType(configuration.Type ?? key)
            || !CopilotAuthorityEndpoints.IsAccountApiEndpoint(authority, configuration.BaseUrl)))
            return null;

        var credential = evidence.Credential;
        if (!credential.IsRefreshableOAuth || !CopilotAuthorityEndpoints.IsAccountApiEndpoint(authority, credential.Endpoint))
            return null;

        // The canonical keys share one quota/header scope only while the host still treats them as one
        // instance; a canonical key whose partner another provider owns is scoped on its own, so its
        // quota never lands in (or is cleared through) the other instance's cache. Distinct OAuth
        // snapshots cannot prove a single supplier, even with equal refresh text, so attribution fails
        // closed. Inference keeps using the exact-first credential.
        var shared = canonical && evidence.EquivalentKeys.Any(CopilotProviderInstances.IsCopilotType);
        if (shared && evidence.DistinctEquivalentCredentials.Any(other => other.IsRefreshableOAuth))
            return null;

        // Copilot's account APIs take the GitHub OAuth token, which a sign-in stores as the refresh
        // credential; the access token is the exchanged Copilot session token.
        return new ProviderAccountScope(
            CopilotProviderInstances.Canonical,
            shared ? CopilotProviderInstances.Canonical : key.ToLowerInvariant(),
            authority.IsGitHubDotCom ? null : authority.Value,
            credential.Refresh);
    }

    public ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var metadata = new Dictionary<string, object>
        {
            [CopilotHeaderScope.MetadataKey] = evidence.Account is { } account
                ? new CopilotHeaderScope(account.Instance, account.Generation)
                : CopilotHeaderAttribution.Unavailable,
        };

        // Models keep the endpoint their instance had when registered. Telling the transport which
        // authority issued this credential lets it refuse a model registered for another host before
        // the token is sent anywhere. A refused credential resolves no supplier, so the configured
        // authority alone would look bindable; withhold the key so no ambient token can stand in.
        if (evidence.CredentialRejected || !TryBindAuthority(evidence.Issuer, out var authority))
            return new ProviderExecutionBinding(metadata, WithholdCredential: true);

        metadata[CopilotExecutionAuthority.MetadataKey] = authority;
        return new ProviderExecutionBinding(metadata, WithholdCredential: false);
    }

    public IReadOnlyList<string> ValidateConfiguration(string configurationPath)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredHost) || CopilotAuthority.TryFrom(ConfiguredHost, out _))
            return [];

        return
        [
            $"{configurationPath}.host must be github.com or a SUBDOMAIN.ghe.com host (bare host or https origin, " +
            "without credentials, port, path, query or fragment).",
        ];
    }

    // Without a credential only the configuration is checked; with one, its issuing host must match.
    private bool TryBindAuthority(StoredProviderCredential? credential, out CopilotAuthority authority)
        => credential is null
            ? CopilotProviderInstances.TryParseHost(ConfiguredHost, out authority)
            : CopilotProviderInstances.TryBindCredentialHost(ConfiguredHost, credential.Host, out authority);

    // The message is identical whichever side was edited and never echoes either host.
    private ProviderCredentialRejection AuthorityMismatch() => new(
        AuthorityMismatchFailureClass,
        $"Copilot provider '{_instance.Key}' is configured for a different GitHub host than its stored credential. Sign in again for this instance.",
        $"botnexus provider copilot login --instance {_instance.Key}");
}
