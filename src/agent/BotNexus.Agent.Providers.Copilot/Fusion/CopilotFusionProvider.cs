using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.Core.Utilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Fusion;

/// <summary>
/// Copilot Fusion: synthetic models whose concrete model is chosen per run by Copilot, as the Copilot
/// app does. Standard uses the <c>POST /auto</c> router ("balance" tier); High and Max use the
/// <c>POST /model/fusion</c> planner (the "hydrafusion" and "hydrafusion-max" tiers). The provider
/// never infers itself; it resolves the selection to a registered concrete Copilot model and hands
/// back a lease carrying the routing session (and, for plans, the step role), which the concrete
/// adapters attach to each inference request.
/// </summary>
public sealed class CopilotFusionProvider : IApiProvider, IProviderModelResolver
{
    /// <summary>The wire API identifier for the synthetic Fusion selections.</summary>
    public const string FusionApi = "github-copilot-fusion";

    /// <summary>The model id under which Fusion Standard is offered for each eligible Copilot instance.</summary>
    public const string StandardModelId = "copilot-fusion-standard";

    /// <summary>The model id under which Fusion High (hydrafusion) is offered for each eligible Copilot instance.</summary>
    public const string HighModelId = "copilot-fusion-high";

    /// <summary>The model id under which Fusion Max (hydrafusion-max) is offered for each eligible Copilot instance.</summary>
    public const string MaxModelId = "copilot-fusion-max";

    internal static bool SupportsTier(CopilotAuthority authority, string id) =>
        id == StandardModelId || (authority.IsGitHubDotCom && id is HighModelId or MaxModelId);


    /// <summary>The Copilot metadata tier id and <c>fusion_mode</c> for Fusion High.</summary>
    public const string HighTier = "hydrafusion";

    /// <summary>The Copilot metadata tier id and <c>fusion_mode</c> for Fusion Max.</summary>
    public const string MaxTier = "hydrafusion-max";

    private const string StandardTier = "balance";
    private const string PlanVersion = "2";
    private const string GenerationRole = "generation";
    private const long MaxRouteBytes = 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly Func<string, string, LlmModel?> _concreteLookup;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<string, CopilotAuthority?> _authorityLookup;

    /// <summary>Creates the Fusion resolver.</summary>
    /// <param name="httpClient">Client used for routing and planning calls.</param>
    /// <param name="concreteLookup">
    /// Looks up a registered model by provider instance and id. Fusion only ever resolves to a model
    /// this gateway already registered from discovery, so the router cannot introduce an unvetted model.
    /// </param>
    /// <param name="logger">Optional logger; never receives the routing token.</param>
    /// <param name="time">Clock used for lease expiry; defaults to the system clock.</param>
    /// <param name="authorityLookup">
    /// Returns the authority a provider instance is bound to, or <c>null</c> when its binding is
    /// invalid (which denies routing). The routing endpoint is validated against this registered
    /// binding rather than against an authority guessed from the URL, so a GHE.com instance can only
    /// route on its own tenant. When omitted every instance is treated as github.com.
    /// </param>
    public CopilotFusionProvider(
        HttpClient httpClient,
        Func<string, string, LlmModel?> concreteLookup,
        ILogger<CopilotFusionProvider>? logger = null,
        TimeProvider? time = null,
        Func<string, CopilotAuthority?>? authorityLookup = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _concreteLookup = concreteLookup ?? throw new ArgumentNullException(nameof(concreteLookup));
        _logger = logger ?? NullLogger<CopilotFusionProvider>.Instance;
        _time = time ?? TimeProvider.System;
        _authorityLookup = authorityLookup ?? (static _ => CopilotAuthority.GitHub);
    }

    /// <inheritdoc />
    public string Api => FusionApi;

    /// <summary>
    /// Builds a synthetic Fusion descriptor for one Copilot instance. Its limits and modalities
    /// are the envelope of the concrete models the router may pick; the host bounds each run to the
    /// concrete model actually selected.
    /// </summary>
    /// <param name="modelId">One of <see cref="StandardModelId"/>, <see cref="HighModelId"/> or <see cref="MaxModelId"/>.</param>
    /// <param name="providerKey">The Copilot provider-instance key.</param>
    /// <param name="baseUrl">The instance's resolved Copilot API host.</param>
    /// <param name="concrete">The concrete models projected from the same discovery response.</param>
    public static LlmModel CreateModel(string modelId, string providerKey, string baseUrl, IReadOnlyList<LlmModel> concrete)
    {
        var name = modelId switch
        {
            StandardModelId => "Copilot Fusion (Standard)",
            HighModelId => "Copilot Fusion (High)",
            MaxModelId => "Copilot Fusion (Max)",
            _ => throw new ArgumentException("Unknown Copilot Fusion model.", nameof(modelId))
        };
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentNullException.ThrowIfNull(concrete);
        if (concrete.Count == 0)
            throw new ArgumentException("Fusion requires at least one concrete model.", nameof(concrete));

        return new LlmModel(
            Id: modelId,
            Name: name,
            Api: FusionApi,
            Provider: providerKey,
            BaseUrl: baseUrl,
            Reasoning: concrete.Any(static model => model.Reasoning),
            Input: concrete.SelectMany(static model => model.Input).Distinct(StringComparer.Ordinal).ToList(),
            Cost: new ModelCost(0, 0, 0, 0),
            ContextWindow: concrete.Max(static model => model.ContextWindow),
            MaxTokens: concrete.Max(static model => model.MaxTokens),
            Headers: CopilotClientPolicy.CreateHeaders(CopilotClientPolicy.InferenceVersion));
    }

    /// <inheritdoc />
    public async Task<ProviderModelResolution> ResolveAsync(ProviderModelResolutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var selected = request.SelectedModel;
        if (selected.Api != FusionApi
            || _authorityLookup(selected.Provider) is not { } authority
            || !SupportsTier(authority, selected.Id)
            || !CopilotAuthorityEndpoints.IsTrustedApiEndpoint(authority, selected.BaseUrl)
            // The token's own issuing authority must also accept the endpoint, in case configuration
            // moved the instance after the execution credential was resolved.
            || !CopilotExecutionAuthority.Permits(selected.BaseUrl, request.Execution?.Metadata, out _))
            throw new ProviderPreparationException();
        var (prompt, hasImage) = LatestUserInput(request.Context) ?? throw new ProviderPreparationException();
        // A tenant instance only ever presents the credential the host resolved for it; the ambient
        // github.com token fallback is never consulted for an enterprise authority.
        var apiKey = authority.IsGitHubDotCom
            ? ProviderCredentialResolver.Resolve(selected.Provider, request.Execution?.ApiKey, _logger).Value
            : request.Execution?.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ProviderPreparationException();

        var (modelId, lease) = selected.Id switch
        {
            StandardModelId => await RouteAutoAsync(selected, apiKey, prompt, hasImage, cancellationToken).ConfigureAwait(false),
            HighModelId => await RoutePlanAsync(selected, apiKey, prompt, HighTier, cancellationToken).ConfigureAwait(false),
            MaxModelId => await RoutePlanAsync(selected, apiKey, prompt, MaxTier, cancellationToken).ConfigureAwait(false),
            _ => throw new ProviderPreparationException()
        };

        var concrete = _concreteLookup(selected.Provider, modelId);
        if (concrete is null || concrete.Api == FusionApi || concrete.Provider != selected.Provider
            || !string.Equals(concrete.BaseUrl.TrimEnd('/'), selected.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            lease.Dispose();
            _logger.LogWarning("Copilot Fusion selected a model that is not registered for {Provider}.", selected.Provider);
            throw new ProviderPreparationException();
        }
        if (CopilotHeaders.HasVisionInput(request.Context.Messages) && !ImageModalityGuard.SupportsImages(concrete))
        {
            lease.Dispose();
            _logger.LogWarning("Copilot Fusion selected a model without image input for {Provider}.", selected.Provider);
            throw new ProviderPreparationException();
        }

        _logger.LogInformation("Copilot Fusion {Selection} routed {Provider} to {Model}.", selected.Id, selected.Provider, concrete.Id);
        return new ProviderModelResolution(concrete, lease);
    }

    private async Task<(string ModelId, CopilotFusionLease Lease)> RouteAutoAsync(
        LlmModel selected, string apiKey, string prompt, bool hasImage, CancellationToken cancellationToken)
    {
        var body = await SendRouteAsync(selected, apiKey, "/auto", new JsonObject
        {
            ["prompt"] = prompt,
            ["has_image"] = hasImage,
            ["multi_turn"] = new JsonObject { ["routing_intent"] = "anchor", ["turns_since_anchor"] = 0 },
            ["tier"] = StandardTier,
            ["hydra_rl_multi_turn"] = new JsonObject(),
            ["fusion"] = true
        }, requestId: null, cancellationToken).ConfigureAwait(false);
        var (token, modelId, expiresAt) = ParseRoute(body);
        if (expiresAt <= _time.GetUtcNow())
            throw new ProviderPreparationException();
        return (modelId, new CopilotFusionLease(token, expiresAt, _time));
    }

    // Hydrafusion returns an execution plan. Only single-step generation plans are executed today;
    // a multi-step plan fails closed rather than silently running one step outside its plan.
    private async Task<(string ModelId, CopilotFusionLease Lease)> RoutePlanAsync(
        LlmModel selected, string apiKey, string prompt, string fusionMode, CancellationToken cancellationToken)
    {
        var body = await SendRouteAsync(selected, apiKey, "/model/fusion", new JsonObject
        {
            ["prompt"] = prompt,
            ["fusion_mode"] = fusionMode,
            ["plan_version"] = PlanVersion
        }, requestId: $"fusion-{Guid.NewGuid()}:route", cancellationToken).ConfigureAwait(false);
        var plan = ParsePlan(body, fusionMode);
        if (plan.Steps.Count != 1 || plan.Steps[0].Role != GenerationRole)
        {
            _logger.LogWarning(
                "Copilot Fusion {Mode} returned a {StepCount}-step {Pattern} plan for {Provider}; only single-step generation plans are supported.",
                fusionMode, plan.Steps.Count, MapPlanPattern(plan.Pattern), selected.Provider);
            throw new ProviderPreparationException();
        }
        if (plan.ExpiresAt <= _time.GetUtcNow())
            throw new ProviderPreparationException();
        return (plan.Steps[0].ModelId, new CopilotFusionLease(plan.Token, plan.ExpiresAt, _time, plan.Steps[0].Role));
    }

    private async Task<string> SendRouteAsync(
        LlmModel selected, string apiKey, string path, JsonObject payload, string? requestId, CancellationToken cancellationToken)
    {
        using var http = new HttpRequestMessage(HttpMethod.Post, selected.BaseUrl.TrimEnd('/') + path)
        {
            Content = JsonContent.Create(payload)
        };
        http.Options.Set(BotNexus.Agent.Providers.Core.Logging.ProviderLoggingHandler.SuppressResponseBody, true);
        http.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        http.Headers.TryAddWithoutValidation("Accept", "application/json");
        http.Headers.TryAddWithoutValidation("Openai-Intent", CopilotClientPolicy.ConversationIntent);
        http.Headers.TryAddWithoutValidation("X-Initiator", "user");
        if (requestId is not null)
        {
            http.Headers.TryAddWithoutValidation("X-Request-Id", requestId);
            http.Headers.TryAddWithoutValidation("X-Interaction-Type", CopilotClientPolicy.ConversationIntent);
        }
        CopilotClientPolicy.Apply(http, CopilotClientPolicy.InferenceVersion);

        using var response = await _httpClient.SendAsync(http, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Copilot Fusion routing ({Path}) was refused with HTTP {StatusCode} for {Provider}.",
                path, (int)response.StatusCode, selected.Provider);
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                throw new ProviderTransientPreparationException("Copilot Fusion routing is temporarily unavailable.");
            throw new ProviderPreparationException();
        }

        try
        {
            return await BoundedHttpContent.ReadStringWithLimitAsync(response.Content, MaxRouteBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new ProviderPreparationException();
        }
    }

    /// <inheritdoc />
    /// <remarks>Fusion routes only to the instance's own Copilot wire APIs, never back to itself.</remarks>
    public bool AdmitsConcrete(LlmModel concrete)
    {
        ArgumentNullException.ThrowIfNull(concrete);
        return concrete.Api is "github-copilot-responses" or CopilotMessagesProvider.ApiId or "github-copilot-completions";
    }

    /// <summary>Fusion is a selection, not a model; inference always runs on the resolved concrete model.</summary>
    public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
        => throw new ProviderPreparationException();

    /// <summary>Fusion is a selection, not a model; inference always runs on the resolved concrete model.</summary>
    public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
        => throw new ProviderPreparationException();

    // Routing keys off the newest conversational input, as the app does; host request-only context
    // (capacity sections and similar) is not the user's prompt.
    private static (string Prompt, bool HasImage)? LatestUserInput(Context context)
    {
        for (var i = context.Messages.Count - 1; i >= 0; i--)
        {
            if (context.Messages[i] is not UserMessage user || user.IsRequestOnlyContext)
                continue;
            var blocks = user.Content.Blocks ?? [];
            var text = user.Content.Text ?? string.Concat(blocks.OfType<TextContent>().Select(static block => block.Text));
            if (string.IsNullOrWhiteSpace(text))
                return null;
            return (text, blocks.OfType<ImageContent>().Any());
        }
        return null;
    }

    // The route body is untrusted: any shape problem denies without echoing provider content.
    private static (string Token, string ModelId, DateTimeOffset ExpiresAt) ParseRoute(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("session_token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                && tokenElement.GetString() is { } token && !string.IsNullOrWhiteSpace(token)
                && root.TryGetProperty("selected_model", out var selected) && selected.ValueKind == JsonValueKind.Object
                && selected.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                && idElement.GetString() is { } modelId && !string.IsNullOrWhiteSpace(modelId)
                && root.TryGetProperty("expires_at", out var expiresElement) && expiresElement.ValueKind == JsonValueKind.Number
                && expiresElement.TryGetInt64(out var expiresAt))
                return (token, modelId, DateTimeOffset.FromUnixTimeSeconds(expiresAt));
        }
        catch (Exception error) when (error is JsonException or ArgumentOutOfRangeException)
        {
            throw new ProviderPreparationException();
        }
        throw new ProviderPreparationException();
    }

    internal sealed record FusionPlan([property: System.Text.Json.Serialization.JsonIgnore] string Token,
        DateTimeOffset ExpiresAt, string Pattern, IReadOnlyList<(string Role, string ModelId)> Steps)
    {
        public override string ToString() => "FusionPlan [REDACTED]";
    }

    private static FusionPlan ParsePlan(string body, string fusionMode)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || (root.TryGetProperty("plan_version", out _) && ReadString(root, "plan_version") != PlanVersion)
                || ReadString(root, "fusion_mode") != fusionMode
                || !root.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.Object
                || ReadString(session, "token") is not { } token
                || !session.TryGetProperty("expires_at", out var expiresElement) || expiresElement.ValueKind != JsonValueKind.Number
                || !expiresElement.TryGetInt64(out var expiresAt)
                || !root.TryGetProperty("steps", out var stepsElement) || stepsElement.ValueKind != JsonValueKind.Array)
                throw new ProviderPreparationException();

            var steps = new List<(string Role, string ModelId)>();
            foreach (var step in stepsElement.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object
                    || ReadString(step, "role") is not { } role
                    || ReadString(step, "model_id") is not { } modelId)
                    throw new ProviderPreparationException();
                steps.Add((role, modelId));
            }
            return new FusionPlan(token, DateTimeOffset.FromUnixTimeSeconds(expiresAt), ReadString(root, "fusion_pattern") ?? "unknown", steps);
        }
        catch (Exception error) when (error is JsonException or ArgumentOutOfRangeException)
        {
            throw new ProviderPreparationException();
        }
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static string MapPlanPattern(string pattern)
        => pattern switch
        {
            "solo" => "solo",
            "cascade" => "cascade",
            _ => "unknown"
        };
}
