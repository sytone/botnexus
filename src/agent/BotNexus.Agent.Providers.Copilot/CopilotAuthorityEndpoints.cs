using System.Diagnostics.CodeAnalysis;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// The single place every authority-bound Copilot URL is derived and every advertised Copilot
/// endpoint is trusted or refused. OAuth, entitlement, quota, discovery and model registration all
/// resolve through here so a GHE.com instance cannot reach github.com, another tenant, or the
/// public individual Copilot host through any one path that forgot the authority.
/// </summary>
public static class CopilotAuthorityEndpoints
{
    /// <summary>
    /// The public individual Copilot API host. Only ever used for the github.com authority; an
    /// enterprise authority never falls back to it.
    /// </summary>
    public const string GitHubDotComDefaultApiBaseUrl = "https://api.individual.githubcopilot.com";

    /// <summary>The device-code endpoint on the authority that issues and later honours the code.</summary>
    public static string DeviceCodeUrl(CopilotAuthority authority) => $"https://{authority.Value}/login/device/code";

    /// <summary>The device-flow access-token polling endpoint on the authority that issued the code.</summary>
    public static string AccessTokenUrl(CopilotAuthority authority) => $"https://{authority.Value}/login/oauth/access_token";

    /// <summary>The Copilot session-token exchange endpoint on the authority's API host.</summary>
    public static string CopilotTokenUrl(CopilotAuthority authority) => $"https://api.{authority.Value}/copilot_internal/v2/token";

    /// <summary>The entitlement, whoami and quota endpoint on the authority's API host.</summary>
    public static string UserInfoUrl(CopilotAuthority authority) => $"https://api.{authority.Value}/copilot_internal/user";

    /// <summary>
    /// The model API base used when the token exchange advertises no endpoint: the public individual
    /// host for github.com, and the tenant-local <c>copilot-api.HOST</c> for a GHE.com authority.
    /// </summary>
    public static string DefaultApiBaseUrl(CopilotAuthority authority)
        => authority.IsGitHubDotCom ? GitHubDotComDefaultApiBaseUrl : $"https://copilot-api.{authority.Value}";

    // The exact public Copilot API hosts a github.com account's session may be attributed to. Account
    // attribution is stricter than routing (any *.githubcopilot.com host), because quota and header
    // scope must only ever describe the public service the account signed in to.
    private static readonly string[] PublicAccountApiHosts =
    [
        "api.githubcopilot.com",
        "api.individual.githubcopilot.com",
        "api.business.githubcopilot.com",
        "api.enterprise.githubcopilot.com",
    ];

    /// <summary>
    /// Returns <c>true</c> when calls through <paramref name="endpoint"/> may be attributed to an
    /// account of <paramref name="authority"/>: blank (not yet exchanged), or for github.com one of
    /// the exact public API hosts over https on the default port without userinfo, and for a GHE.com
    /// authority an endpoint that passes <see cref="IsTrustedApiEndpoint"/>.
    /// </summary>
    /// <param name="authority">The account's authentication authority.</param>
    /// <param name="endpoint">The stored or configured API endpoint (may be null).</param>
    public static bool IsAccountApiEndpoint(CopilotAuthority authority, string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return true;
        if (!authority.IsGitHubDotCom)
            return IsTrustedApiEndpoint(authority, endpoint);

        return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && PublicAccountApiHosts.Contains(uri.Host, StringComparer.Ordinal)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="apiEndpoint"/> may carry this authority's Copilot
    /// session token. github.com keeps the existing <see cref="CopilotEndpointAllowlist"/> policy. An
    /// enterprise authority accepts only an https URL on the tenant host itself or one of its
    /// subdomains, with no userinfo, no explicit non-default port, and no query or fragment. Other
    /// tenants, the rest of <c>*.ghe.com</c> and the public <c>githubcopilot.com</c> hosts are refused.
    /// </summary>
    /// <param name="authority">The instance's authentication authority.</param>
    /// <param name="apiEndpoint">The candidate API base URL (may be null).</param>
    public static bool IsTrustedApiEndpoint(CopilotAuthority authority, string? apiEndpoint)
    {
        if (authority.IsGitHubDotCom)
            return CopilotEndpointAllowlist.IsAllowedApiEndpoint(apiEndpoint);

        if (!TryParseHttpsUrl(apiEndpoint, out var uri) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        var host = authority.Value;
        return string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="endpoint"/> is on a GHE.com host (the apex or any
    /// subdomain), whatever its scheme, including the DNS root form with a trailing dot. This never
    /// grants trust; it marks URLs a github.com credential must never reach, for example a github.com
    /// instance configured with a tenant base URL.
    /// </summary>
    /// <param name="endpoint">The candidate URL (may be null).</param>
    public static bool IsEnterpriseHostEndpoint(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return false;
        // "acme.ghe.com." addresses the same host; Uri keeps the root dot, so strip it before matching.
        var host = uri.Host.TrimEnd('.');
        return host.EndsWith(".ghe.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "ghe.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <c>true</c> when the device-flow verification URL is safe to show the user. For
    /// github.com every value is shown unchanged, as before. For an enterprise authority the code was
    /// issued by the tenant and can only be authorised there, so the URL must be https on exactly the
    /// tenant host; anything else would send the operator to approve a code on the wrong host.
    /// </summary>
    /// <param name="authority">The authority that issued the device code.</param>
    /// <param name="verificationUri">The peer-supplied verification URL.</param>
    public static bool IsTrustedVerificationUri(CopilotAuthority authority, string verificationUri)
    {
        if (authority.IsGitHubDotCom)
            return true;

        return TryParseHttpsUrl(verificationUri, out var uri)
            && string.Equals(uri.Host, authority.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Chooses the model API base from the token exchange's advertised <c>endpoints.api</c>.
    /// github.com keeps its existing behaviour: a rejected value becomes <c>null</c> so callers use
    /// the public default. An enterprise authority uses the tenant default when nothing is advertised
    /// and throws when an advertised value fails <see cref="IsTrustedApiEndpoint"/>, rather than
    /// silently substituting the public individual host.
    /// </summary>
    /// <param name="authority">The authority whose token exchange produced the value.</param>
    /// <param name="advertised">The advertised endpoint, or <c>null</c> when absent.</param>
    /// <returns>The validated endpoint, or <c>null</c> for github.com when none is usable.</returns>
    /// <exception cref="CopilotEndpointValidationException">An enterprise authority advertised an untrusted endpoint.</exception>
    public static string? ResolveAdvertisedApiEndpoint(CopilotAuthority authority, string? advertised)
    {
        if (authority.IsGitHubDotCom)
            return CopilotEndpointAllowlist.SanitiseApiEndpoint(advertised);

        if (string.IsNullOrWhiteSpace(advertised))
            return DefaultApiBaseUrl(authority);

        if (!IsTrustedApiEndpoint(authority, advertised))
            throw new CopilotEndpointValidationException(authority);

        return advertised;
    }

    // Shared shape check: absolute https, no userinfo and the default port, so neither credentials
    // embedded in the URL nor an unexpected listener on the right host can pass the host comparison.
    private static bool TryParseHttpsUrl(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var parsed))
            return false;

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !parsed.IsDefaultPort
            || string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        uri = parsed;
        return true;
    }
}

/// <summary>
/// Raised when a GHE.com authority's token exchange or configuration advertises a model endpoint
/// outside that tenant's trust boundary. Distinguishes endpoint validation from authorization and
/// entitlement failures, and never carries the endpoint text or any token.
/// </summary>
public sealed class CopilotEndpointValidationException : InvalidOperationException
{
    /// <summary>Creates the exception for the authority whose endpoint was refused.</summary>
    /// <param name="authority">The authority whose trust boundary was enforced.</param>
    public CopilotEndpointValidationException(CopilotAuthority authority)
        : base($"Copilot endpoint validation failed: the API endpoint advertised for authority '{authority.Value}' " +
               "is not an https host within that tenant. Requests were not sent and no public endpoint was substituted.")
    {
        Authority = authority;
    }
    /// <summary>Creates the exception with a diagnostic specific to where the endpoint was refused.</summary>
    /// <param name="authority">The authority whose trust boundary was enforced.</param>
    /// <param name="message">A diagnostic that names no token and no endpoint URL.</param>
    public CopilotEndpointValidationException(CopilotAuthority authority, string message)
        : base(message)
    {
        Authority = authority;
    }

    /// <summary>The authority whose trust boundary rejected the endpoint.</summary>
    public CopilotAuthority Authority { get; }
}
