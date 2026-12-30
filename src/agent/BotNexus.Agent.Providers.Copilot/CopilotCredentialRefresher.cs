using BotNexus.Agent.Providers.Core.Authentication;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Refreshes a stored Copilot sign-in by re-exchanging its GitHub OAuth token on the authority that
/// issued it. This is the one mapping between stored credentials and <see cref="OAuthCredentials"/>,
/// shared by the gateway's credential policy and the CLI's diagnostic commands, so both always present
/// the refresh token to the credential's own host and keep that host on the refreshed credential.
/// </summary>
public sealed class CopilotCredentialRefresher
{
    private readonly Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> _exchange;

    /// <summary>Creates a refresher that exchanges through the real GitHub Copilot token endpoint.</summary>
    public CopilotCredentialRefresher()
        : this(CopilotOAuth.RefreshAsync)
    {
    }

    /// <summary>
    /// Creates a refresher over an explicit exchange, so the whole mapping runs against an in-memory
    /// transport in tests.
    /// </summary>
    /// <param name="exchange">The token exchange.</param>
    public CopilotCredentialRefresher(Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        _exchange = exchange;
    }

    /// <summary>
    /// Exchanges <paramref name="credential"/> for a fresh Copilot session. The caller must already
    /// have bound the credential's host to the instance configuration; the credential's own host
    /// decides where the refresh token is presented, and the result keeps that host.
    /// </summary>
    /// <param name="credential">The stored sign-in to refresh.</param>
    /// <param name="cancellationToken">Cancellation for the exchange.</param>
    /// <returns>The refreshed sign-in.</returns>
    /// <exception cref="Vogen.ValueObjectValidationException">The credential's host is not a Copilot authority.</exception>
    public async Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var authority = CopilotAuthority.FromOptional(credential.Host);
        var current = new OAuthCredentials(
            AccessToken: credential.Access,
            RefreshToken: credential.Refresh,
            ExpiresAt: credential.ExpiresAtUnixMs / 1000,
            ApiEndpoint: credential.Endpoint,
            Authority: authority.IsGitHubDotCom ? null : authority);

        var refreshed = await _exchange(current, cancellationToken).ConfigureAwait(false);

        return credential with
        {
            Refresh = refreshed.RefreshToken,
            Access = refreshed.AccessToken,
            ExpiresAtUnixMs = refreshed.ExpiresAt * 1000,
            Endpoint = refreshed.ApiEndpoint ?? credential.Endpoint,
        };
    }
}
