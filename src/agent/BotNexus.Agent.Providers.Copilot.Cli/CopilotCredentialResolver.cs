using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Agent.Providers.Copilot.Cli;

/// <summary>
/// Turns a GitHub Copilot provider instance's stored sign-in into usable credentials: the
/// long-lived GitHub OAuth token (for <c>/copilot_internal/user</c>) and a short-lived Copilot
/// session token (for the model endpoints). The session token is refreshed when it is missing or
/// near expiry, and the refreshed sign-in is written back so the next command reuses it.
/// </summary>
internal sealed class CopilotCredentialResolver
{
    private readonly IOAuthCredentialStore _store;
    private readonly IProviderConfigurationReader _configuration;
    private readonly Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> _refresh;

    internal CopilotCredentialResolver(
        IOAuthCredentialStore store,
        IProviderConfigurationReader configuration,
        Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> refresh)
    {
        _store = store;
        _configuration = configuration;
        _refresh = refresh;
    }

    /// <summary>
    /// Resolves the credentials of <paramref name="providerInstance"/>. Returns
    /// <see langword="null"/> when the instance has no usable sign-in. Throws
    /// <see cref="InvalidOperationException"/> before any token is sent when the instance is not a
    /// Copilot instance or its sign-in is bound to a different GitHub host (#4789).
    /// </summary>
    /// <remarks>
    /// A sign-in or reconfiguration that lands while a session token is exchanged supersedes the
    /// exchange, so the current state is resolved once more instead of releasing the superseded
    /// account's tokens or binding them to an authority the instance no longer uses.
    /// </remarks>
    internal async Task<CopilotResolvedAuth?> LoadAsync(
        string home,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolution = await ResolveOnceAsync(home, providerInstance, cancellationToken).ConfigureAwait(false);
            if (!resolution.Superseded)
                return resolution.Auth;
        }

        throw new InvalidOperationException(
            $"The sign-in or configuration of provider instance '{providerInstance}' kept changing while it was refreshed. Run the command again.");
    }

    private async Task<(CopilotResolvedAuth? Auth, bool Superseded)> ResolveOnceAsync(
        string home,
        string requestedInstance,
        CancellationToken cancellationToken)
    {
        var configuration = await _configuration.ReadAsync(home, cancellationToken).ConfigureAwait(false);
        var providerInstance = CopilotProviderInstance.Normalize(configuration, requestedInstance);
        var configuredHost = ReadConfiguredHost(configuration, providerInstance);
        var entry = await _store.ReadAsync(home, providerInstance, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return (null, false);
        }

        var authority = ResolveBoundAuthority(providerInstance, configuredHost, entry.Host);

        // A reconfiguration that lands while the sign-in is read could pair it with a selection that
        // no longer holds, so the selection is confirmed before any token is exchanged or released.
        if (!await IsStillBoundAsync(home, requestedInstance, providerInstance, authority, entry.Host, cancellationToken).ConfigureAwait(false))
            return (null, true);

        // The GitHub OAuth token lives in Refresh; if that's empty (older auth.json
        // shape) Access doubles as the GitHub token until the first refresh.
        var githubToken = !string.IsNullOrWhiteSpace(entry.Refresh) ? entry.Refresh : entry.Access;
        if (string.IsNullOrWhiteSpace(githubToken))
        {
            return (null, false);
        }

        // Refresh the Copilot session token when it's missing, near expiry, or
        // the endpoint hasn't been resolved yet. Mirrors GatewayAuthManager.
        var needsRefresh = string.IsNullOrWhiteSpace(entry.Access)
            || string.IsNullOrWhiteSpace(entry.Endpoint)
            || entry.ExpiresUnixMs <= 0
            || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= entry.ExpiresUnixMs - 60_000;

        if (needsRefresh)
        {
            var credentials = new OAuthCredentials(
                AccessToken: entry.Access,
                RefreshToken: githubToken,
                ExpiresAt: entry.ExpiresUnixMs / 1000,
                ApiEndpoint: entry.Endpoint,
                Authority: authority.IsGitHubDotCom ? null : authority);

            var refreshed = await _refresh(credentials, cancellationToken).ConfigureAwait(false);

            var stored = entry;
            entry = entry with
            {
                Refresh = refreshed.RefreshToken,
                Access = refreshed.AccessToken,
                ExpiresUnixMs = refreshed.ExpiresAt * 1000,
                Endpoint = refreshed.ApiEndpoint ?? entry.Endpoint,
            };

            bool replaced;
            try
            {
                // A sign-in that completed during the refresh is newer than this exchange, so it is kept.
                replaced = await _store.ReplaceAsync(home, providerInstance, stored, entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Persisting is best-effort, but a failed write does not show that this sign-in is still
                // the stored one; the refreshed tokens serve this invocation only while it is.
                replaced = Equals(await _store.ReadAsync(home, providerInstance, cancellationToken).ConfigureAwait(false), stored);
            }

            if (!replaced || !await IsStillBoundAsync(home, requestedInstance, providerInstance, authority, entry.Host, cancellationToken).ConfigureAwait(false))
                return (null, true);

            githubToken = entry.Refresh;
        }

        // #4789: an enterprise session must never be pointed at a host outside its own tenant, so a
        // stored endpoint that fails the trust check is replaced by the tenant default rather than used.
        // A github.com session is equally refused a cached GHE.com endpoint, so its token never reaches a tenant.
        var apiEndpoint = authority.IsGitHubDotCom
            ? (CopilotAuthorityEndpoints.IsEnterpriseHostEndpoint(entry.Endpoint)
                ? throw new CopilotEndpointValidationException(authority)
                : entry.Endpoint)
            : CopilotAuthorityEndpoints.ResolveAdvertisedApiEndpoint(authority, entry.Endpoint)
                ?? throw new CopilotEndpointValidationException(authority);

        return (new CopilotResolvedAuth(
            GitHubToken: githubToken,
            CopilotSessionToken: entry.Access,
            ApiEndpoint: apiEndpoint,
            ExpiresAtUnixMs: entry.ExpiresUnixMs,
            Authority: authority), false);
    }

    // The configuration may move during any awaited read or exchange; a sign-in is used only while the
    // request still names the same Copilot instance and that instance still binds the same authority.
    private async Task<bool> IsStillBoundAsync(
        string home,
        string requestedInstance,
        string providerInstance,
        CopilotAuthority authority,
        string? credentialHost,
        CancellationToken cancellationToken)
    {
        var current = await _configuration.ReadAsync(home, cancellationToken).ConfigureAwait(false);
        return string.Equals(CopilotProviderInstance.Normalize(current, requestedInstance), providerInstance, StringComparison.OrdinalIgnoreCase)
            && ResolveBoundAuthority(providerInstance, ReadConfiguredHost(current, providerInstance), credentialHost).Equals(authority);
    }

    /// <summary>
    /// Validates the instance type and returns the GitHub host bound to the instance in
    /// configuration (#4789), or <see langword="null"/> when none is set (github.com).
    /// </summary>
    private static string? ReadConfiguredHost(IProviderConfigurationSnapshot configuration, string providerInstance)
    {
        var configuredKey = CopilotProviderInstance.FindProviderKey(configuration, providerInstance);

        // A configured entry must be Copilot-typed whatever its name, so another provider's entry
        // under a Copilot key is never read for a sign-in. Only the reserved Copilot keys may be
        // used unconfigured, where they mean the github.com default.
        var isCopilotInstance = configuredKey is null
            ? CopilotProviderInstances.IsCopilotType(providerInstance)
            : CopilotProviderInstance.IsCopilotTyped(configuration, configuredKey);
        if (!isCopilotInstance)
        {
            throw new InvalidOperationException(
                $"Provider instance '{providerInstance}' is not configured with type '{CopilotProviderInstance.DefaultKey}'.");
        }

        return CopilotProviderInstance.ReadHost(configuration, configuredKey);
    }

    /// <summary>
    /// Binds a stored credential to its authority, failing closed before any token is sent when the
    /// configured host and the host recorded with the credential disagree. Legacy entries and
    /// configurations without a host both mean github.com.
    /// </summary>
    internal static CopilotAuthority ResolveBoundAuthority(string providerInstance, string? configuredHost, string? credentialHost)
    {
        if (!CopilotProviderInstances.TryParseHost(configuredHost, out _))
        {
            throw new InvalidOperationException(
                $"Provider instance '{providerInstance}' has an invalid host. Use github.com or SUBDOMAIN.ghe.com.");
        }

        if (!CopilotProviderInstances.TryBindCredentialHost(configuredHost, credentialHost, out var authority))

        {
            throw new InvalidOperationException(
                $"The saved sign-in for provider instance '{providerInstance}' belongs to a different GitHub host than its configuration. " +
                $"Run 'botnexus provider copilot login --instance {providerInstance}' to sign in again.");
        }

        return authority;
    }
}

/// <summary>
/// Resolved Copilot credentials ready for use by the CLI diagnostic commands.
/// </summary>
internal sealed record CopilotResolvedAuth(
    string GitHubToken,
    string CopilotSessionToken,
    string? ApiEndpoint,
    long ExpiresAtUnixMs,
    CopilotAuthority Authority);

/// <summary>
/// How the CLI names GitHub Copilot provider instances: the canonical <c>github-copilot</c> key,
/// the <c>copilot</c> shorthand operators may type, and the legacy <c>providers.copilot</c> entry
/// the gateway still accepts for the canonical instance.
/// </summary>
internal static class CopilotProviderInstance
{
    internal const string DefaultKey = CopilotProviderInstances.Canonical;
    private const string ShortKey = CopilotProviderInstances.LegacyAlias;

    internal static bool IsDefault(string providerInstance)
        => string.Equals(providerInstance, DefaultKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Names the instance an operator typed. The <c>copilot</c> shorthand means the canonical
    /// instance only while neither key is owned by another provider; otherwise <c>copilot</c> is
    /// its own instance, so its sign-in and configuration never land on another provider's entry
    /// and a foreign <c>copilot</c> entry is refused rather than redirected.
    /// </summary>
    internal static string Normalize(IProviderConfigurationSnapshot configuration, string providerInstance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerInstance);
        var normalized = providerInstance.Trim();
        if (!string.Equals(normalized, ShortKey, StringComparison.OrdinalIgnoreCase))
            return normalized;

        return IsForeign(configuration, ShortKey) || IsForeign(configuration, DefaultKey) ? normalized : DefaultKey;
    }

    /// <summary>
    /// <see cref="Normalize(IProviderConfigurationSnapshot, string)"/> against the current
    /// configuration of <paramref name="home"/>.
    /// </summary>
    internal static async Task<string> NormalizeAsync(
        IProviderConfigurationReader reader,
        string home,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        var configuration = await reader.ReadAsync(home, cancellationToken).ConfigureAwait(false);
        return Normalize(configuration, providerInstance);
    }

    private static bool IsForeign(IProviderConfigurationSnapshot configuration, string instance)
        => configuration.FindProviderKey(instance) is { } key && !IsCopilotTyped(configuration, key);

    /// <summary>
    /// <c>true</c> when the instance stored under <paramref name="providerKey"/> is a Copilot
    /// instance: its type, or its key when no type is set, names Copilot.
    /// </summary>
    internal static bool IsCopilotTyped(IProviderConfigurationSnapshot configuration, string providerKey)
        => CopilotProviderInstances.IsCopilotType(configuration.GetSetting(providerKey, "type") ?? providerKey);

    /// <summary>
    /// Finds the configured key of <paramref name="providerInstance"/>. The canonical instance falls
    /// back to the legacy <c>copilot</c> entry only while that entry is a Copilot instance, matching
    /// the gateway, so another provider's <c>copilot</c> entry never supplies the canonical host.
    /// </summary>
    internal static string? FindProviderKey(IProviderConfigurationSnapshot configuration, string providerInstance)
        => configuration.FindProviderKey(providerInstance)
           ?? (IsDefault(providerInstance) && configuration.FindProviderKey(ShortKey) is { } legacyKey
               && IsCopilotTyped(configuration, legacyKey)
                ? legacyKey
                : null);

    internal static string? ReadHost(IProviderConfigurationSnapshot configuration, string? providerKey)
        => providerKey is null ? null : configuration.GetSetting(providerKey, "host");
}
