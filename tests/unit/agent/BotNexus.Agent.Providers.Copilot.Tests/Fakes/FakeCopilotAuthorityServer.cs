using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace BotNexus.Agent.Providers.Copilot.Tests.Fakes;

/// <summary>
/// One synthetic Copilot tenant: an authentication authority with its own OAuth token, Copilot
/// session token and model endpoint. Every value is unique per tenant so a request carrying another
/// tenant's credential, or reaching another tenant's host, is detectable.
/// </summary>
/// <param name="Host">The authority host, for example <c>github.com</c> or <c>acme.ghe.com</c>.</param>
/// <param name="GitHubToken">The OAuth token the authority issues at device-flow completion.</param>
/// <param name="CopilotToken">The Copilot session token the authority's API host exchanges.</param>
/// <param name="ApiEndpoint">The model endpoint advertised by the token exchange, or <c>null</c> to advertise none.</param>
/// <param name="Login">The account login returned by the user-info endpoint.</param>
public sealed record FakeCopilotTenant(string Host, string GitHubToken, string CopilotToken, string? ApiEndpoint, string Login)
{
    /// <summary>The model host requests for this tenant are expected to reach.</summary>
    public string ModelHost => new Uri(ApiEndpoint ?? (Host == "github.com"
        ? "https://api.individual.githubcopilot.com"
        : $"https://copilot-api.{Host}")).Host;

    /// <summary>Every host owned by this tenant.</summary>
    public IReadOnlySet<string> OwnedHosts => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Host, "api." + Host, ModelHost };
}

/// <summary>One request observed by <see cref="FakeCopilotAuthorityServer"/>.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Uri">The full request URI.</param>
/// <param name="Bearer">The bearer credential carried, if any.</param>
/// <param name="FormBody">The form body for OAuth posts, if any.</param>
public sealed record FakeCopilotRequest(HttpMethod Method, Uri Uri, string? Bearer, string? FormBody);

/// <summary>
/// An in-memory stand-in for github.com and any number of GHE.com tenants that serves the device
/// flow, token exchange, user info, metadata and the three Copilot inference wire APIs. It records
/// every request so tests can prove no request crossed hosts or carried another tenant's credential.
/// Requests that match no tenant route are recorded and answered with 404.
/// </summary>
public sealed class FakeCopilotAuthorityServer : HttpMessageHandler
{
    private readonly IReadOnlyList<FakeCopilotTenant> _tenants;
    private readonly ConcurrentQueue<FakeCopilotRequest> _requests = new();

    /// <summary>Creates the server for the supplied tenants.</summary>
    public FakeCopilotAuthorityServer(params FakeCopilotTenant[] tenants)
    {
        _tenants = tenants;
    }

    /// <summary>All requests in arrival order.</summary>
    public IReadOnlyList<FakeCopilotRequest> Requests => [.. _requests];

    /// <summary>The verification URI each tenant returns; overridable to simulate a hostile issuer.</summary>
    public Func<FakeCopilotTenant, string> VerificationUri { get; set; } = tenant => $"https://{tenant.Host}/login/device";

    /// <summary>
    /// Whether every tenant's metadata enables the Standard auto tier, which makes discovery offer
    /// Fusion Standard. Off by default so model listings contain only the concrete models.
    /// </summary>
    public bool StandardTierEnabled { get; set; }

    /// <summary>The concrete model id the <c>/auto</c> router selects.</summary>
    public string RoutedModelId { get; set; } = "gpt-4.1";

    /// <summary>Optional status forced onto the token exchange, for failure-path tests.</summary>
    public HttpStatusCode? TokenExchangeStatus { get; set; }

    /// <summary>
    /// Asserts each request reached a host owned by exactly one tenant and carried only that
    /// tenant's credentials, and that no request went unrouted.
    /// </summary>
    public void ShouldNotCrossTenants()
    {
        foreach (var request in Requests)
        {
            var owner = _tenants.SingleOrDefault(t => t.OwnedHosts.Contains(request.Uri.Host));
            owner.ShouldNotBeNull($"Request to unowned host {request.Uri.Host} ({request.Uri.AbsolutePath}).");
            if (request.Bearer is not null)
                request.Bearer.ShouldBeOneOf(owner.GitHubToken, owner.CopilotToken);
            foreach (var other in _tenants.Where(t => !ReferenceEquals(t, owner)))
            {
                (request.Bearer ?? string.Empty).ShouldNotBe(other.GitHubToken);
                (request.Bearer ?? string.Empty).ShouldNotBe(other.CopilotToken);
                (request.FormBody ?? string.Empty).ShouldNotContain(other.Host);
            }
        }
    }

    /// <summary>Requests that reached hosts owned by <paramref name="tenant"/>.</summary>
    public IReadOnlyList<FakeCopilotRequest> RequestsFor(FakeCopilotTenant tenant)
        => [.. Requests.Where(r => tenant.OwnedHosts.Contains(r.Uri.Host))];

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required.");
        var bearer = request.Headers.Authorization?.Parameter;
        var form = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue(new FakeCopilotRequest(request.Method, uri, bearer, form));

        var tenant = _tenants.FirstOrDefault(t => t.OwnedHosts.Contains(uri.Host));
        if (tenant is null || uri.Scheme != Uri.UriSchemeHttps)
            return new HttpResponseMessage(HttpStatusCode.NotFound);

        var path = uri.AbsolutePath;
        if (uri.Host == tenant.Host && path == "/login/device/code")
        {
            return Json(new
            {
                device_code = "dc-" + tenant.Host,
                user_code = "UC-" + tenant.Host,
                verification_uri = VerificationUri(tenant),
                interval = 1,
                expires_in = 900,
            });
        }

        if (uri.Host == tenant.Host && path == "/login/oauth/access_token")
            return Json(new { access_token = tenant.GitHubToken, token_type = "bearer", scope = "read:user" });

        if (uri.Host == "api." + tenant.Host && path == "/copilot_internal/v2/token")
        {
            if (bearer != tenant.GitHubToken)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (TokenExchangeStatus is { } forced)
                return new HttpResponseMessage(forced);
            return tenant.ApiEndpoint is null
                ? Json(new { token = tenant.CopilotToken, expires_at = 4_102_444_800L, refresh_in = 1500 })
                : Json(new { token = tenant.CopilotToken, expires_at = 4_102_444_800L, refresh_in = 1500, endpoints = new { api = tenant.ApiEndpoint } });
        }

        if (uri.Host == "api." + tenant.Host && path == "/copilot_internal/user")
        {
            if (bearer != tenant.GitHubToken)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return JsonText(
                "{\"login\":\"" + tenant.Login + "\",\"copilot_plan\":\"enterprise\",\"chat_enabled\":true," +
                "\"endpoints\":{\"api\":\"https://" + tenant.ModelHost + "\"}," +
                "\"quota_reset_date\":\"2099-01-01\",\"quota_snapshots\":{\"chat\":{\"entitlement\":10,\"quota_remaining\":7,\"percent_remaining\":70,\"unlimited\":false}}}");
        }

        if (uri.Host == tenant.ModelHost)
        {
            if (bearer != tenant.CopilotToken)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return path switch
            {
                "/meta" => JsonText(StandardTierEnabled ? MetaJson.Replace("\"enabled\":false,\"tier_picker_enabled\":false", "\"enabled\":true,\"tier_picker_enabled\":true", StringComparison.Ordinal) : MetaJson),
                "/auto" when request.Method == HttpMethod.Post => JsonText(
                    "{\"session_token\":\"route-" + tenant.Host + "\",\"tier\":\"balance\",\"expires_at\":4102444800," +
                    "\"selected_model\":{\"id\":\"" + RoutedModelId + "\"}}"),
                "/models" => JsonText(ModelsJson),
                "/v1/messages" => Sse("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"),
                "/responses" => Sse("data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1,\"total_tokens\":2}}}\n\ndata: [DONE]\n\n"),
                "/chat/completions" => Sse("data: {\"id\":\"cmpl_1\",\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: {\"choices\":[{\"finish_reason\":\"stop\",\"delta\":{}}]}\n\ndata: [DONE]\n\n"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    /// <summary>The three entitled models every tenant advertises, one per Copilot wire API.</summary>
    public const string ModelsJson = """
        {"object":"list","data":[
        {"id":"claude-sonnet-4.5","name":"Claude Sonnet 4.5","vendor":"Anthropic","capabilities":{"type":"chat","family":"claude-sonnet-4.5","limits":{"max_context_window_tokens":200000,"max_prompt_tokens":144000,"max_output_tokens":32000}},"supported_endpoints":["/v1/messages"]},
        {"id":"gpt-5.4","name":"GPT-5.4","vendor":"OpenAI","capabilities":{"type":"chat","family":"gpt-5.4","limits":{"max_context_window_tokens":400000,"max_prompt_tokens":272000,"max_output_tokens":128000}},"supported_endpoints":["/responses"]},
        {"id":"gpt-4.1","name":"GPT-4.1","vendor":"OpenAI","capabilities":{"type":"chat","family":"gpt-4.1","limits":{"max_context_window_tokens":128000,"max_prompt_tokens":128000,"max_output_tokens":16384}},"supported_endpoints":["/chat/completions"]}
        ]}
        """;

    private static readonly string MetaJson =
        "{\"models\":" + ModelsJson + ",\"auto\":{\"default_tier\":\"balance\",\"tiers\":[{\"id\":\"balance\",\"type\":\"auto\",\"tier_level\":\"standard\",\"status\":{\"enabled\":false,\"tier_picker_enabled\":false}}]}}";

    private static HttpResponseMessage Json(object body) => JsonText(JsonSerializer.Serialize(body));

    private static HttpResponseMessage JsonText(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
}
