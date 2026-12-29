using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// OAuth credentials for GitHub Copilot.
/// AccessToken holds the current usable token (Copilot session token after exchange).
/// RefreshToken holds the long-lived GitHub OAuth token for re-exchange.
/// ExpiresAt is Unix epoch seconds.
/// ApiEndpoint is the Copilot API base URL (enterprise vs individual).
/// Authority is the GHE.com authentication authority the tokens were issued by; <c>null</c> means
/// github.com, so legacy credentials keep their meaning and github.com values stay unchanged.
/// </summary>
public record OAuthCredentials(
    string AccessToken,
    string RefreshToken,
    long ExpiresAt,
    string? ApiEndpoint = null,
    CopilotAuthority? Authority = null)
{
    /// <summary>The authority these credentials belong to, treating an unset authority as github.com.</summary>
    public CopilotAuthority EffectiveAuthority => Authority ?? CopilotAuthority.GitHub;
}

/// <summary>
/// GitHub Copilot OAuth device code flow and token management.
/// </summary>
public static class CopilotOAuth
{
    private const string ClientId = "Iv1.b507a08c87ecfe98";
    private const string DeviceCodeUrl = "https://github.com/login/device/code";
    private const string AccessTokenUrl = "https://github.com/login/oauth/access_token";

    // Cap for the peer-controlled OAuth token-exchange JSON bodies (device-code, access-token,
    // copilot-token). A GitHub OAuth device/token response is a few hundred bytes; 256 KiB is
    // generous headroom yet small enough that a hostile or malfunctioning endpoint cannot force the
    // runtime to buffer an unbounded body before JsonDocument.Parse (OOM-DoS hardening, #1772).
    // Matches the OpenClaw Google-Meet OAuth token cap the issue cites. Kept far below the shared
    // BoundedHttpContent.DefaultMaxResponseBytes (16 MiB) used for larger model/search payloads.
    private const long OAuthResponseMaxBytes = 256 * 1024;

    /// <summary>
    /// Maximum valid Unix timestamp (seconds) for an expiry claim.
    /// Values beyond this exceed <see cref="DateTimeOffset.MaxValue"/> and will cause
    /// <see cref="DateTimeOffset.FromUnixTimeSeconds"/> to throw.
    /// A crafted JWT with an out-of-range <c>exp</c> is treated as invalid and forces a refresh.
    /// </summary>
    public static readonly long MaxValidExpiresAt = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>
    /// Environment variable that redirects the device-code and access-token requests of
    /// <see cref="LoginAsync"/> to a loopback stand-in for <c>https://github.com</c>. It exists so
    /// packaged-CLI tests can drive the real device-code prompt without depending on github.com,
    /// whose availability and rate limits are outside the test's control. Only loopback hosts are
    /// honoured, so the variable cannot route a user's OAuth flow to a remote host.
    /// </summary>
    public const string OAuthBaseUrlOverrideVariable = "BOTNEXUS_COPILOT_OAUTH_BASE_URL";

    private static readonly HttpClient SharedClient = new(CreateNoRedirectHandler())
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    /// <summary>
    /// Builds the OAuth transport. Redirects are never followed: a 3xx from a device-code, polling
    /// or token-exchange endpoint is a failure, so neither a form body carrying a device code nor a
    /// bearer OAuth token can be replayed to a host outside the selected authority. Every other
    /// client that carries a Copilot credential (discovery, the model transports, the CLI
    /// diagnostics) uses this handler for the same reason (#4789).
    /// </summary>
    public static SocketsHttpHandler CreateNoRedirectHandler() => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false
    };

    /// <summary>
    /// Perform GitHub device code OAuth flow for Copilot access.
    /// Returns credentials with the GitHub OAuth token (requires exchange before API use).
    /// </summary>
    public static Task<OAuthCredentials> LoginAsync(
        Func<string, string?, Task> onAuth,
        Func<string, Task<string>>? onPrompt = null,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
        => LoginAsync(CopilotAuthority.GitHub, onAuth, onPrompt, onProgress, ct);

    /// <summary>
    /// Performs the device-code flow against <paramref name="authority"/>: the code is issued, shown
    /// and polled on that host only, and the returned credentials remember the authority so every
    /// later exchange, refresh and entitlement read stays on it. A verification URL that is not on
    /// an enterprise authority's own host is refused before the user is prompted.
    /// </summary>
    /// <param name="authority">The authentication authority (github.com or a GHE.com tenant).</param>
    /// <param name="onAuth">Shows the verification URL and user code.</param>
    /// <param name="onPrompt">Unused; retained for call-site compatibility with other OAuth flows.</param>
    /// <param name="onProgress">Optional progress callback while polling.</param>
    /// <param name="ct">Cancels the flow.</param>
    public static Task<OAuthCredentials> LoginAsync(
        CopilotAuthority authority,
        Func<string, string?, Task> onAuth,
        Func<string, Task<string>>? onPrompt = null,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
        => LoginAsync(
            SharedClient, authority, Environment.GetEnvironmentVariable(OAuthBaseUrlOverrideVariable),
            static (delay, token) => Task.Delay(delay, token), onAuth, onProgress, ct);

    /// <summary>
    /// Transport- and clock-injectable device flow used by the public overloads and by tests that
    /// must observe every request without waiting on real poll intervals.
    /// </summary>
    internal static async Task<OAuthCredentials> LoginAsync(
        HttpClient client,
        CopilotAuthority authority,
        string? overrideBaseUrl,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<string, string?, Task> onAuth,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var (deviceCodeUrl, accessTokenUrl) = ResolveOAuthEndpoints(authority, overrideBaseUrl);
        var deviceCodeEndpoint = CopilotAuthorityEndpoints.DeviceCodeUrl(authority);

        // Step 1: Request device code
        using var codeResponse = await PostFormAsync(client, deviceCodeUrl, new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = "read:user"
        }, ct);

        var codeJson = await ReadJsonAsync(codeResponse, ct);
        // The envelope is already known to be a JSON object (ReadBoundedJsonAsync enforces that),
        // but the individual fields are still peer-controlled: a well-formed object missing
        // device_code used to slip a null past ! and surface as a NullReferenceException far
        // downstream. Fail here, by field name, with no body text. (#2894)
        var deviceCode = RequireStringProperty(codeJson, "device_code", deviceCodeEndpoint);
        var userCode = RequireStringProperty(codeJson, "user_code", deviceCodeEndpoint);
        var verificationUri = RequireStringProperty(codeJson, "verification_uri", deviceCodeEndpoint);
        var interval = codeJson.TryGetProperty("interval", out var intervalEl) ? intervalEl.GetInt32() : 5;
        var expiresIn = codeJson.TryGetProperty("expires_in", out var expiresEl) ? expiresEl.GetInt32() : 900;

        // The code can only be authorised on the authority that issued it. Never send an enterprise
        // operator to approve it elsewhere; the message names the authority, never the peer URL or code.
        if (!CopilotAuthorityEndpoints.IsTrustedVerificationUri(authority, verificationUri))
        {
            throw new InvalidOperationException(
                $"GitHub device authorization for authority '{authority.Value}' returned a verification URL " +
                "that is not an https URL on that host. Sign-in was stopped before the code was shown.");
        }

        // Step 2: Present auth URL and code to user
        await onAuth(verificationUri, userCode);

        // Step 3: Poll for authorization
        var pollInterval = Math.Max(interval, 1);
        // #3738: the device-code window is bounded monotonically. A backwards host clock step would
        // otherwise extend polling past the code's real expiry (the server rejects the code anyway, so
        // the loop would spin until cancelled); a forward step would abandon a still-valid code early.
        var expiry = TimeSpan.FromSeconds(expiresIn);
        var elapsed = Stopwatch.StartNew();

        while (elapsed.Elapsed < expiry)
        {
            ct.ThrowIfCancellationRequested();
            await delay(TimeSpan.FromSeconds(pollInterval), ct);
            onProgress?.Invoke("Waiting for authorization...");

            using var tokenResponse = await PostFormAsync(client, accessTokenUrl, new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            }, ct);

            var tokenJson = await ReadJsonAsync(tokenResponse, ct);

            if (tokenJson.TryGetProperty("access_token", out var accessTokenEl))
            {
                var accessToken = accessTokenEl.GetString()!;
                // Return credentials with ExpiresAt = 0 to force Copilot token exchange on first use.
                // github.com leaves Authority unset so its credentials are identical to before.
                return new OAuthCredentials(accessToken, "", 0, null, authority.IsGitHubDotCom ? null : authority);
            }

            var error = tokenJson.TryGetProperty("error", out var errorEl) ? errorEl.GetString() : null;

            switch (error)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    pollInterval += 5;
                    continue;
                case "access_denied":
                    throw new InvalidOperationException("GitHub device authorization was denied by the user.");
                case "expired_token":
                    throw new TimeoutException("GitHub device code expired before authorization was completed.");
            }

            // Do NOT embed the peer-supplied error_description: GitHub's OAuth error bodies
            // can reflect the just-submitted credential (refresh_token / device_code) back inside
            // error_description, which would then leak into the exception text and any log/telemetry
            // sink that captures it. Throw with the machine error code only. (#1884)
            throw new InvalidOperationException(BuildOAuthErrorMessage(error));
        }

        throw new TimeoutException("Timed out waiting for GitHub device code authorization.");
    }

    /// <summary>
    /// Refresh expired Copilot credentials by re-exchanging the GitHub token on the API host of the
    /// credentials' own authority. The authority is carried into the result so a refresh can never
    /// detach a GHE.com credential from its tenant.
    /// </summary>
    public static Task<OAuthCredentials> RefreshAsync(
        OAuthCredentials credentials, CancellationToken ct = default)
        => RefreshAsync(SharedClient, credentials, ct);

    /// <summary>Transport-injectable refresh used by <see cref="RefreshAsync(OAuthCredentials, CancellationToken)"/> and tests.</summary>
    internal static async Task<OAuthCredentials> RefreshAsync(
        HttpClient client, OAuthCredentials credentials, CancellationToken ct)
    {
        // Use RefreshToken (GitHub OAuth token) if available, otherwise AccessToken is the GitHub token
        var githubToken = !string.IsNullOrEmpty(credentials.RefreshToken)
            ? credentials.RefreshToken
            : credentials.AccessToken;

        var (copilotToken, expiresAt, apiEndpoint) = await ExchangeForCopilotTokenAsync(
            client, credentials.EffectiveAuthority, githubToken, ct);
        return new OAuthCredentials(copilotToken, githubToken, expiresAt, apiEndpoint, credentials.Authority);
    }

    /// <summary>
    /// Get a usable Copilot API key, auto-refreshing if expired.
    /// Returns null if the provider has no credentials.
    /// </summary>
    public static async Task<(OAuthCredentials NewCredentials, string ApiKey)?> GetApiKeyAsync(
        string provider, Dictionary<string, OAuthCredentials> credentialsMap, CancellationToken ct = default)
    {
        if (!credentialsMap.TryGetValue(provider, out var credentials))
            return null;

        // Refresh if expired, within 60s of expiry, or if ExpiresAt is out of the valid range.
        // An out-of-range ExpiresAt (e.g. from a crafted JWT with a huge exp claim) would cause
        // DateTimeOffset.FromUnixTimeSeconds to throw - treat it as invalid and force a refresh.
        if (!IsExpiresAtInRange(credentials.ExpiresAt) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= credentials.ExpiresAt - 60)
        {
            credentials = await RefreshAsync(credentials, ct);
        }

        return (credentials, credentials.AccessToken);
    }

    /// <summary>
    /// Returns true when <paramref name="expiresAt"/> is within the range accepted by
    /// <see cref="DateTimeOffset.FromUnixTimeSeconds"/>: strictly positive and not greater than
    /// <see cref="MaxValidExpiresAt"/>.  Values outside this range indicate a malformed or
    /// deliberately crafted token and must be treated as immediately expired.
    /// </summary>
    public static bool IsExpiresAtInRange(long expiresAt)
        => expiresAt > 0 && expiresAt <= MaxValidExpiresAt;

    private static async Task<(string Token, long ExpiresAt, string? ApiEndpoint)> ExchangeForCopilotTokenAsync(
        HttpClient client, CopilotAuthority authority, string githubToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CopilotAuthorityEndpoints.CopilotTokenUrl(authority));
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {githubToken}");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "BotNexus/0.1");
        request.Headers.TryAddWithoutValidation("Editor-Version", "vscode/1.99.0");
        request.Headers.TryAddWithoutValidation("Editor-Plugin-Version", "copilot-chat/0.26.0");

        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await ReadJsonAsync(response, ct);
        var token = json.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("Copilot token exchange returned no token.");

        string? advertisedEndpoint = null;
        if (json.TryGetProperty("endpoints", out var endpoints) &&
            endpoints.TryGetProperty("api", out var apiEl))
        {
            advertisedEndpoint = apiEl.GetString();
        }

        // #2006: the advertised endpoints.api host is peer-controlled. Gate it through the authority's
        // trust policy before it may flow onto LlmModel.BaseUrl and carry the bearer token. github.com
        // keeps the allowlist-or-null behaviour; a GHE.com authority throws on an untrusted value and
        // never falls back to the public individual host.
        var apiEndpoint = CopilotAuthorityEndpoints.ResolveAdvertisedApiEndpoint(authority, advertisedEndpoint);

        long expiresAt;
        if (json.TryGetProperty("expires_at", out var expiresAtEl) && expiresAtEl.ValueKind == JsonValueKind.Number)
        {
            var rawExpiresAt = expiresAtEl.GetInt64();
            // Reject out-of-range exp claims: a value <= 0 or beyond DateTimeOffset.MaxValue indicates a
            // malformed or crafted response. Fall back to the refresh_in-derived expiry instead.
            if (IsExpiresAtInRange(rawExpiresAt))
            {
                expiresAt = rawExpiresAt;
            }
            else
            {
                var refreshIn = json.TryGetProperty("refresh_in", out var refreshInEl) ? refreshInEl.GetInt32() : 1500;
                expiresAt = DateTimeOffset.UtcNow.AddSeconds(refreshIn).ToUnixTimeSeconds();
            }
        }
        else
        {
            var refreshIn = json.TryGetProperty("refresh_in", out var refreshInEl) ? refreshInEl.GetInt32() : 1500;
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(refreshIn).ToUnixTimeSeconds();
        }

        return (token, expiresAt, apiEndpoint);
    }

    /// <summary>
    /// Chooses the device-code and access-token endpoints for <see cref="LoginAsync"/>. A blank
    /// <paramref name="overrideBaseUrl"/> keeps the production github.com endpoints. A non-blank
    /// value must be an absolute http(s) loopback URI; anything else throws rather than silently
    /// falling back, so a misconfigured test never reaches the real endpoint by accident.
    /// </summary>
    internal static (string DeviceCodeUrl, string AccessTokenUrl) ResolveOAuthEndpoints(string? overrideBaseUrl)
        => ResolveOAuthEndpoints(CopilotAuthority.GitHub, overrideBaseUrl);

    /// <summary>
    /// Chooses the device-code and access-token endpoints for <paramref name="authority"/>. The
    /// loopback override is a github.com test seam only; combining it with an enterprise authority
    /// throws so a test can never silently redirect, or appear to exercise, a tenant flow.
    /// </summary>
    internal static (string DeviceCodeUrl, string AccessTokenUrl) ResolveOAuthEndpoints(
        CopilotAuthority authority, string? overrideBaseUrl)
    {
        if (!authority.IsGitHubDotCom)
        {
            if (!string.IsNullOrWhiteSpace(overrideBaseUrl))
            {
                throw new InvalidOperationException(
                    $"{OAuthBaseUrlOverrideVariable} applies to github.com only and cannot be combined with a GHE.com authority.");
            }

            return (CopilotAuthorityEndpoints.DeviceCodeUrl(authority), CopilotAuthorityEndpoints.AccessTokenUrl(authority));
        }

        if (string.IsNullOrWhiteSpace(overrideBaseUrl))
            return (DeviceCodeUrl, AccessTokenUrl);

        if (!Uri.TryCreate(overrideBaseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps)
            || !baseUri.IsLoopback)
        {
            throw new InvalidOperationException(
                $"{OAuthBaseUrlOverrideVariable} must be an absolute http(s) loopback URI.");
        }

        var root = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return ($"{root}/login/device/code", $"{root}/login/oauth/access_token");
    }

    private static Task<HttpResponseMessage> PostFormAsync(
        string url, IReadOnlyDictionary<string, string> fields, CancellationToken ct)
        => PostFormAsync(SharedClient, url, fields, ct);

    internal static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string url, IReadOnlyDictionary<string, string> fields, CancellationToken ct,
        TimeProvider? timeProvider = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // ResponseHeadersRead ends HttpClient's timeout at the headers. Keep the SAME
        // whole-request budget over sending AND body consumption, not a fresh per-chunk
        // or body-only timeout. Infinite client timeouts remain infinite.
        using var deadline = new CancellationTokenSource(client.Timeout, timeProvider ?? TimeProvider.System);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var readToken = operation.Token;
        HttpResponseMessage? response = null;
        try
        {
            // Read headers first so the cap applies before any unbounded buffering.
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readToken);
            if (response.IsSuccessStatusCode)
            {
                // Buffer within the deadline before transferring ownership. This preserves the
                // original content, bytes, charset and headers, and no network reads escape the
                // request budget when callers subsequently parse the successful response.
                await response.Content.LoadIntoBufferAsync(OAuthResponseMaxBytes, readToken);
                readToken.ThrowIfCancellationRequested();
                return response;
            }

            var code = await ReadRejectionCodeAsync(response.Content, readToken);
            readToken.ThrowIfCancellationRequested();
            // Only production-owned endpoint literals may enter diagnostics, never redirected
            // RequestMessage URIs, reason phrases, headers, descriptions, or arbitrary error values.
            var endpoint = url switch
            {
                DeviceCodeUrl => DeviceCodeUrl,
                AccessTokenUrl => AccessTokenUrl,
                _ => DescribeAuthorityOAuthEndpoint(url)
            };
            throw new HttpRequestException(
                $"GitHub OAuth request to {endpoint} failed with HTTP {(int)response.StatusCode}: {code}.",
                inner: null, statusCode: response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            response?.Dispose();
            // Do not expose the linked operation/idle token as the caller's identity.
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            response?.Dispose();
            throw new TaskCanceledException("GitHub OAuth request exceeded the configured HttpClient timeout.",
                new TimeoutException("The whole-request deadline elapsed.", error), readToken);
        }
        catch
        {
            // Until successful buffering completes, this method owns the response on ALL failures.
            response?.Dispose();
            throw;
        }
    }

    // Re-derives the URL from a validated GHE.com authority so only production-built endpoint text
    // reaches diagnostics; anything else keeps the generic label.
    private static string DescribeAuthorityOAuthEndpoint(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && CopilotAuthority.TryFrom(uri.Host, out var authority)
            && !authority.IsGitHubDotCom)
        {
            var deviceCode = CopilotAuthorityEndpoints.DeviceCodeUrl(authority);
            if (string.Equals(url, deviceCode, StringComparison.Ordinal))
                return deviceCode;
            var accessToken = CopilotAuthorityEndpoints.AccessTokenUrl(authority);
            if (string.Equals(url, accessToken, StringComparison.Ordinal))
                return accessToken;
        }

        return "the GitHub OAuth endpoint";
    }

    private static async Task<string> ReadRejectionCodeAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            var body = await BoundedHttpContent.ReadStringWithLimitAsync(content, OAuthResponseMaxBytes, ct);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                // Return fixed literals, not the peer string, even when it resembles an error code.
                return error.GetString() switch
                {
                    "authorization_pending" => "authorization_pending",
                    "slow_down" => "slow_down",
                    "expired_token" => "expired_token",
                    "unsupported_grant_type" => "unsupported_grant_type",
                    "incorrect_client_credentials" => "incorrect_client_credentials",
                    "incorrect_device_code" => "incorrect_device_code",
                    "access_denied" => "access_denied",
                    "device_flow_disabled" => "device_flow_disabled",
                    _ => "unknown_error"
                };
            }
        }
        catch (JsonException)
        {
            // A malformed diagnostic body must not replace the original HTTP rejection.
        }
        catch (ResponseContentTooLargeException)
        {
            // Oversized diagnostics are discarded, not parsed as a potentially valid prefix.
        }

        // Cancellation and unrelated transport/read failures deliberately propagate unchanged.
        return "unknown_error";
    }

    // All three OAuth reads funnel through this choke-point, so capping here bounds every
    // peer-controlled token-exchange body in the file.
    private static Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
        => ReadBoundedJsonAsync(response, OAuthResponseMaxBytes, ct);

    /// <summary>
    /// Reads an OAuth JSON response through <see cref="BoundedHttpContent"/> so a hostile or
    /// malfunctioning endpoint cannot stream an unbounded body into <see cref="JsonDocument.Parse(string)"/>.
    /// The decoded body is parsed exactly as the previous unbounded read did; the only added behaviour
    /// is a <see cref="ResponseContentTooLargeException"/> when the body exceeds <paramref name="maxBytes"/>
    /// (including a cheap up-front rejection of an over-cap declared <c>Content-Length</c>).
    /// Exposed as an internal seam so the cap is unit-testable without the static <see cref="SharedClient"/>.
    /// </summary>
    internal static async Task<JsonElement> ReadBoundedJsonAsync(
        HttpResponseMessage response, long maxBytes, CancellationToken ct)
    {
        var json = await BoundedHttpContent.ReadStringWithLimitAsync(response.Content, maxBytes, ct);
        using var doc = JsonDocument.Parse(json);

        // Every OAuth caller indexes the result with GetProperty / TryGetProperty, which requires a
        // JSON object. A hostile or rewriting endpoint returning a JSON null, an array or a scalar
        // otherwise produced a raw System.Text.Json InvalidOperationException instead of a
        // controlled authentication failure. Validate once here so all three call sites are covered.
        // The diagnostic names the endpoint and the observed kind only - never any body text, which
        // can reflect the just-submitted credential back at us (see #1884). (#2894)
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            var endpoint = response.RequestMessage?.RequestUri?.ToString() ?? "the GitHub OAuth endpoint";
            throw new InvalidOperationException(
                $"GitHub returned an unexpected response from {endpoint}: expected a JSON object " +
                $"but the response root was {doc.RootElement.ValueKind}.");
        }

        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Reads a required string field out of a validated OAuth response object, failing by field
    /// name when it is absent or not a JSON string. Replaces the null-forgiving
    /// <c>GetProperty(...).GetString()!</c> reads so a well-formed but incomplete envelope produces
    /// an actionable authentication error rather than a NullReferenceException later in the flow.
    /// The message carries the field name and the endpoint only - never the value of any field,
    /// because siblings in the envelope can be credentials. (#2894)
    /// </summary>
    /// <param name="root">A JSON object element previously validated by <see cref="ReadBoundedJsonAsync"/>.</param>
    /// <param name="propertyName">The required property name.</param>
    /// <param name="endpoint">The endpoint URL to name in the failure diagnostic.</param>
    /// <returns>The property's string value.</returns>
    internal static string RequireStringProperty(JsonElement root, string propertyName, string endpoint)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException(
                $"GitHub returned an unexpected response from {endpoint}: " +
                $"required field '{propertyName}' was missing or was not a JSON string.");
        }

        return element.GetString()
            ?? throw new InvalidOperationException(
                $"GitHub returned an unexpected response from {endpoint}: " +
                $"required field '{propertyName}' was missing or was not a JSON string.");
    }

    /// <summary>
    /// Builds a safe exception message for a failed GitHub OAuth token exchange.
    /// Only the machine-readable <paramref name="error"/> code is included; the peer-supplied
    /// <c>error_description</c> is deliberately omitted because GitHub can reflect the just-submitted
    /// credential (refresh_token / device_code) back inside it, which would then leak into the
    /// exception text and any log/telemetry sink that captures it. (#1884)
    /// </summary>
    /// <param name="error">The machine-readable OAuth <c>error</c> code from the response, if any.</param>
    /// <returns>A message containing only the error code, never any peer-supplied description.</returns>
    internal static string BuildOAuthErrorMessage(string? error)
    {
        var code = string.IsNullOrWhiteSpace(error) ? "unknown_error" : error;
        return $"GitHub OAuth error: {code}";
    }
}
