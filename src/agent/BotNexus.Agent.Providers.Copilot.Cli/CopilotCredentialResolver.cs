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
    internal async Task<CopilotResolvedAuth?> LoadAsync(
        string home,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        providerInstance = CopilotProviderInstance.Normalize(providerInstance);
        var configuredHost = await ReadConfiguredHostAsync(home, providerInstance, cancellationToken).ConfigureAwait(false);
        var entry = await _store.ReadAsync(home, providerInstance, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        var authority = ResolveBoundAuthority(providerInstance, configuredHost, entry.Host);

        // The GitHub OAuth token lives in Refresh; if that's empty (older auth.json
        // shape) Access doubles as the GitHub token until the first refresh.
        var githubToken = !string.IsNullOrWhiteSpace(entry.Refresh) ? entry.Refresh : entry.Access;
        if (string.IsNullOrWhiteSpace(githubToken))
        {
            return null;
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

            entry = entry with
            {
                Refresh = refreshed.RefreshToken,
                Access = refreshed.AccessToken,
                ExpiresUnixMs = refreshed.ExpiresAt * 1000,
                Endpoint = refreshed.ApiEndpoint ?? entry.Endpoint,
            };

            try
            {
                await _store.SaveAsync(home, providerInstance, entry, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Non-fatal: even if we cannot persist, the in-memory tokens
                // remain usable for the current invocation.
            }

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

        return new CopilotResolvedAuth(
            GitHubToken: githubToken,
            CopilotSessionToken: entry.Access,
            ApiEndpoint: apiEndpoint,
            ExpiresAtUnixMs: entry.ExpiresUnixMs,
            Authority: authority);
    }

    /// <summary>
    /// Validates the instance type and returns the GitHub host bound to the instance in
    /// configuration (#4789), or <see langword="null"/> when none is set (github.com).
    /// </summary>
    private async Task<string?> ReadConfiguredHostAsync(
        string home,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        var configuration = await _configuration.ReadAsync(home, cancellationToken).ConfigureAwait(false);
        var configuredKey = CopilotProviderInstance.FindProviderKey(configuration, providerInstance);

        if (!CopilotProviderInstance.IsDefault(providerInstance))
        {
            var hasCopilotType = configuredKey is not null &&
                string.Equals(configuration.GetSetting(configuredKey, "type"), CopilotProviderInstance.DefaultKey, StringComparison.OrdinalIgnoreCase);
            if (!hasCopilotType)
            {
                throw new InvalidOperationException(
                    $"Provider instance '{providerInstance}' is not configured with type '{CopilotProviderInstance.DefaultKey}'.");
            }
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
        if (!CopilotAuthority.TryFrom(string.IsNullOrWhiteSpace(configuredHost) ? "github.com" : configuredHost, out var configured))
        {
            throw new InvalidOperationException(
                $"Provider instance '{providerInstance}' has an invalid host. Use github.com or SUBDOMAIN.ghe.com.");
        }

        if (!CopilotAuthority.TryFrom(string.IsNullOrWhiteSpace(credentialHost) ? "github.com" : credentialHost, out var stored)
            || stored != configured)
        {
            throw new InvalidOperationException(
                $"The saved sign-in for provider instance '{providerInstance}' belongs to a different GitHub host than its configuration. " +
                $"Run 'botnexus provider copilot login --instance {providerInstance}' to sign in again.");
        }

        return configured;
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
    internal const string DefaultKey = "github-copilot";
    private const string ShortKey = "copilot";

    internal static bool IsDefault(string providerInstance)
        => string.Equals(providerInstance, DefaultKey, StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string providerInstance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerInstance);
        var normalized = providerInstance.Trim();
        return string.Equals(normalized, ShortKey, StringComparison.OrdinalIgnoreCase)
            ? DefaultKey
            : normalized;
    }

    internal static string? FindProviderKey(IProviderConfigurationSnapshot configuration, string providerInstance)
        => configuration.FindProviderKey(providerInstance)
           ?? (IsDefault(providerInstance) ? configuration.FindProviderKey(ShortKey) : null);

    internal static string? ReadHost(IProviderConfigurationSnapshot configuration, string? providerKey)
        => providerKey is null ? null : configuration.GetSetting(providerKey, "host");

    /// <summary>
    /// Returns the GitHub host saved for <paramref name="providerInstance"/>, or
    /// <see langword="null"/> when the instance is absent or has no host (github.com). Reads through
    /// the host's configuration authority, so a SQLite-only home without a JSON projection still
    /// reports its binding (#4789).
    /// </summary>
    internal static async Task<string?> ReadSavedHostAsync(
        IProviderConfigurationReader reader,
        string home,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        var configuration = await reader.ReadAsync(home, cancellationToken).ConfigureAwait(false);
        return ReadHost(configuration, FindProviderKey(configuration, providerInstance));
    }
}
