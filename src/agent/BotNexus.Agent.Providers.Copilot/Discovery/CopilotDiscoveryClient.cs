using System.Net.Http.Json;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Agent.Providers.Core.Utilities;
using BotNexus.Agent.Providers.Copilot.Headers;

namespace BotNexus.Agent.Providers.Copilot.Discovery;

/// <summary>
/// Read-only client for GitHub Copilot's discovery endpoints. Used by CLI
/// diagnostics (<c>provider copilot whoami|models|quota</c>) and any caller
/// that needs to inspect the authenticated user's entitlement before invoking
/// an LLM. The client is intentionally stateless — callers supply the
/// credentials and (where relevant) the resolved API endpoint per request so
/// the same instance can serve enterprise and individual users side by side.
/// </summary>
public sealed class CopilotDiscoveryClient
{

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Byte cap for discovery JSON bodies. The user-info and model-list payloads are small
    /// (a few KiB to low MiB), so the shared 16 MiB cap is generous while still aborting a
    /// hostile / MITM'd / malfunctioning endpoint streaming a multi-GB body before it is
    /// buffered. The discovery host is config/auth-derived (<c>endpoints.api</c> from
    /// <c>auth.json</c>), so these reads sit on a trust boundary worth bounding (issue #1653).
    /// </summary>
    private const long MaxDiscoveryResponseBytes = BoundedHttpContent.DefaultMaxResponseBytes;

    private readonly HttpClient _httpClient;

    public CopilotDiscoveryClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    /// <summary>
    /// Fetches the authenticated user's Copilot entitlement and endpoint
    /// configuration from github.com's user-info endpoint. The <paramref name="githubToken"/>
    /// must be a GitHub OAuth token (gho_* / ghu_*) — Copilot-exchanged session
    /// tokens are rejected by this endpoint.
    /// </summary>
    public Task<CopilotUserInfo> GetUserAsync(string githubToken, CancellationToken cancellationToken = default)
        => GetUserAsync(githubToken, CopilotAuthority.GitHub, cancellationToken);

    /// <summary>
    /// Fetches entitlement and endpoint configuration from the user-info endpoint of
    /// <paramref name="authority"/>, so a GHE.com OAuth token is only ever presented to its own
    /// tenant's API host.
    /// </summary>
    /// <param name="githubToken">The OAuth token issued by <paramref name="authority"/>.</param>
    /// <param name="authority">The authority that issued the token.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<CopilotUserInfo> GetUserAsync(
        string githubToken, CopilotAuthority authority, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(githubToken))
        {
            throw new ArgumentException("GitHub OAuth token is required.", nameof(githubToken));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, CopilotAuthorityEndpoints.UserInfoUrl(authority));
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {githubToken}");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "BotNexus-CLI/1.0");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // Bounded read: a hostile/malfunctioning endpoint cannot force the whole body to buffer
        // before parsing (OOM-DoS guard, #1653). JsonOptions is passed so deserialization semantics
        // (CamelCase + case-insensitive) are unchanged from the prior ReadFromJsonAsync call.
        var info = await BoundedHttpContent
            .ReadFromJsonWithLimitAsync<CopilotUserInfo>(response.Content, JsonOptions, MaxDiscoveryResponseBytes, cancellationToken)
            .ConfigureAwait(false);
        return info ?? throw new InvalidOperationException("Copilot user-info response was empty.");
    }

    /// <summary>Fetches only a safe quota projection with a 256 KiB payload cap. CLI behavior is unchanged.</summary>
    public Task<IReadOnlyList<ProviderQuotaSnapshot>> GetAccountQuotaAsync(
        string githubToken, DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
        => GetAccountQuotaAsync(githubToken, CopilotAuthority.GitHub, observedAtUtc, cancellationToken);

    /// <summary>
    /// Fetches the safe quota projection from <paramref name="authority"/>'s user-info endpoint, so
    /// quota for a GHE.com instance is read from, and its token sent to, that tenant only.
    /// </summary>
    /// <param name="githubToken">The OAuth token issued by <paramref name="authority"/>.</param>
    /// <param name="authority">The authority that issued the token.</param>
    /// <param name="observedAtUtc">The observation timestamp stamped onto each quota.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<IReadOnlyList<ProviderQuotaSnapshot>> GetAccountQuotaAsync(
        string githubToken, CopilotAuthority authority, DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CopilotAuthorityEndpoints.UserInfoUrl(authority));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", githubToken);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "BotNexus/1.0");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var root = await BoundedHttpContent.ReadFromJsonWithLimitAsync<JsonElement>(
            response.Content, JsonOptions, 256 * 1024, cancellationToken).ConfigureAwait(false);
        return CopilotAccountQuotaParser.Parse(root, observedAtUtc);
    }

    /// <summary>
    /// Fetches current qualified metadata using the supplied credential and allowlisted endpoint.
    /// Authentication, version, network, malformed and oversized responses fail without /models fallback.
    /// Cancellation propagates. Standard eligibility is evidence only, not invocation authorization.
    /// </summary>
    public Task<CopilotMetadataResponse> GetMetadataAsync(
        string endpointBase, string copilotSessionToken, CancellationToken cancellationToken = default)
        => GetMetadataAsync(endpointBase, copilotSessionToken, CopilotAuthority.GitHub, cancellationToken);

    /// <summary>
    /// Fetches qualified metadata from an endpoint that <paramref name="authority"/>'s trust policy
    /// accepts. A GHE.com authority accepts only hosts inside its own tenant.
    /// </summary>
    /// <param name="endpointBase">The instance's validated model API base.</param>
    /// <param name="copilotSessionToken">The Copilot session token for that instance.</param>
    /// <param name="authority">The instance's authority.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<CopilotMetadataResponse> GetMetadataAsync(
        string endpointBase, string copilotSessionToken, CopilotAuthority authority, CancellationToken cancellationToken = default)
    {
        if (!CopilotAuthorityEndpoints.IsTrustedApiEndpoint(authority, endpointBase))
            throw new ArgumentException("Copilot metadata endpoint is unsupported.", nameof(endpointBase));
        ArgumentException.ThrowIfNullOrWhiteSpace(copilotSessionToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpointBase.TrimEnd('/') + "/meta");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", copilotSessionToken);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        CopilotClientPolicy.Apply(request, CopilotClientPolicy.MetadataVersion);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Copilot metadata request failed.", null, response.StatusCode);
        var json = await BoundedHttpContent.ReadStringWithLimitAsync(response.Content, MaxDiscoveryResponseBytes, cancellationToken).ConfigureAwait(false);
        return CopilotMetadataParser.Parse(json);
    }

    /// <summary>
    /// Lists every model the authenticated user can invoke through GitHub Copilot.
    /// <paramref name="endpointBase"/> must be the <c>endpoints.api</c> value
    /// returned by <see cref="GetUserAsync"/> (enterprise vs individual);
    /// <paramref name="copilotSessionToken"/> must be the short-lived Copilot
    /// session token returned by <see cref="CopilotOAuth.RefreshAsync"/>.
    /// </summary>
    public Task<CopilotModelsResponse> GetModelsAsync(
        string endpointBase,
        string copilotSessionToken,
        CancellationToken cancellationToken = default)
        => GetModelsAsync(endpointBase, copilotSessionToken, null, cancellationToken);

    /// <summary>
    /// Lists models for an instance bound to <paramref name="authority"/>. A GHE.com authority only
    /// accepts an endpoint inside its own tenant and refuses anything else before sending the
    /// session token; <c>null</c> keeps the legacy github.com behaviour unchanged.
    /// </summary>
    /// <param name="endpointBase">The instance's model API base.</param>
    /// <param name="copilotSessionToken">The Copilot session token for that instance.</param>
    /// <param name="authority">The instance's authority, or <c>null</c> for github.com.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<CopilotModelsResponse> GetModelsAsync(
        string endpointBase,
        string copilotSessionToken,
        CopilotAuthority? authority,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpointBase))
        {
            throw new ArgumentException("Copilot API endpoint base URL is required.", nameof(endpointBase));
        }

        if (authority is { IsGitHubDotCom: false } enterprise
            && !CopilotAuthorityEndpoints.IsTrustedApiEndpoint(enterprise, endpointBase))
        {
            throw new CopilotEndpointValidationException(enterprise);
        }

        // A github.com session token must never reach a GHE.com tenant, even through a cached endpoint.
        if (authority is null or { IsGitHubDotCom: true }
            && CopilotAuthorityEndpoints.IsEnterpriseHostEndpoint(endpointBase))
        {
            throw new CopilotEndpointValidationException(CopilotAuthority.GitHub);
        }

        if (string.IsNullOrWhiteSpace(copilotSessionToken))
        {
            throw new ArgumentException("Copilot session token is required.", nameof(copilotSessionToken));
        }

        var url = endpointBase.TrimEnd('/') + "/models";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {copilotSessionToken}");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        CopilotClientPolicy.Apply(request, CopilotClientPolicy.InferenceVersion);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // Bounded read (OOM-DoS guard, #1653) -- see GetUserAsync for rationale. JsonOptions passed
        // so deserialization semantics are unchanged from the prior ReadFromJsonAsync call.
        var models = await BoundedHttpContent
            .ReadFromJsonWithLimitAsync<CopilotModelsResponse>(response.Content, JsonOptions, MaxDiscoveryResponseBytes, cancellationToken)
            .ConfigureAwait(false);
        return models ?? throw new InvalidOperationException("Copilot models response was empty.");
    }
}
