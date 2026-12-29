using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Discovers available models from the GitHub Copilot API at startup.
/// Maps <see cref="CopilotModelInfo"/> responses into <see cref="LlmModel"/>
/// entries using vendor/family heuristics to determine the correct API format.
/// </summary>
public sealed class CopilotModelDiscoveryProvider : IModelDiscoveryProvider
{
    /// <inheritdoc/>
    public string ProviderKey { get; }

    private static readonly IReadOnlyDictionary<string, string> CopilotHeaders =
        CopilotClientPolicy.CreateHeaders(CopilotClientPolicy.InferenceVersion);

    private static readonly OpenAICompletionsCompat CopilotCompletionsCompat = new()
    {
        SupportsStore = false,
        SupportsDeveloperRole = false,
        SupportsReasoningEffort = false
    };

    private static readonly ModelCost FreeCost = new(0, 0, 0, 0);

    /// <summary>
    /// The individual GitHub Copilot host, used when no resolved endpoint is supplied (#1639).
    /// </summary>
    private const string DefaultCopilotBaseUrl = "https://api.individual.githubcopilot.com";

    private readonly CopilotDiscoveryClient _discoveryClient;
    private readonly Func<CancellationToken, Task<(string? SessionToken, string? Endpoint)>> _credentialResolver;
    private readonly ILogger<CopilotModelDiscoveryProvider> _logger;
    private readonly CopilotAuthority _authority;

    /// <summary>
    /// Creates a new <see cref="CopilotModelDiscoveryProvider"/>.
    /// </summary>
    /// <param name="discoveryClient">The Copilot discovery HTTP client.</param>
    /// <param name="credentialResolver">
    /// Resolves a valid Copilot session token and API endpoint.
    /// Returns (null, null) if credentials are unavailable.
    /// </param>
    /// <param name="logger">Logger.</param>
    /// <param name="providerKey">Provider-instance key used for discovery and model registration.</param>
    /// <param name="authority">
    /// The instance's authentication authority; <c>null</c> means github.com. A GHE.com authority
    /// only accepts model endpoints inside its own tenant and never substitutes the public host.
    /// </param>
    public CopilotModelDiscoveryProvider(
        CopilotDiscoveryClient discoveryClient,
        Func<CancellationToken, Task<(string? SessionToken, string? Endpoint)>> credentialResolver,
        ILogger<CopilotModelDiscoveryProvider> logger,
        string providerKey = "github-copilot",
        CopilotAuthority? authority = null)
    {
        _authority = authority ?? CopilotAuthority.GitHub;
        _discoveryClient = discoveryClient ?? throw new ArgumentNullException(nameof(discoveryClient));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ProviderKey = providerKey;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<LlmModel>?> DiscoverModelsAsync(CancellationToken cancellationToken = default)
    {
        var (sessionToken, endpoint) = await _credentialResolver(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(sessionToken) || string.IsNullOrWhiteSpace(endpoint))
        {
            // #4789: for a GHE.com instance a missing endpoint after credential resolution is an
            // authentication or endpoint-validation failure, not "nothing configured"; surface it.
            if (!_authority.IsGitHubDotCom && !string.IsNullOrWhiteSpace(sessionToken))
                throw new CopilotEndpointValidationException(_authority);
            _logger.LogDebug("Copilot model discovery skipped: no valid credentials available.");
            return null;
        }

        // Metadata is account/endpoint-bound. Never substitute another host or a legacy catalogue.
        if (!CopilotAuthorityEndpoints.IsTrustedApiEndpoint(_authority, endpoint))
        {
            if (!_authority.IsGitHubDotCom)
                throw new CopilotEndpointValidationException(_authority);
            throw new InvalidOperationException("Copilot metadata endpoint is unsupported.");
        }

        var metadata = await _discoveryClient.GetMetadataAsync(endpoint, sessionToken, _authority, cancellationToken).ConfigureAwait(false);
        var response = metadata.Models;

        if (response.Data is null || response.Data.Count == 0)
        {
            _logger.LogDebug("Copilot model discovery returned no models.");
            return null;
        }

        return ProjectModels(metadata, endpoint, ProviderKey, _authority);
    }

    /// <summary>
    /// Projects a metadata observation: the ordinary models plus, when the account's Standard auto
    /// tier is enabled and at least one concrete model is invokable, the synthetic Fusion Standard
    /// selection. Fusion is only offered alongside concrete models it can resolve to.
    /// </summary>
    public static IReadOnlyList<LlmModel> ProjectModels(
        CopilotMetadataResponse metadata,
        string? baseUrl,
        string providerKey = "github-copilot")
        => ProjectModels(metadata, baseUrl, providerKey, CopilotAuthority.GitHub);

    /// <summary>
    /// Projects a metadata observation for an instance bound to <paramref name="authority"/>. A
    /// GHE.com authority stamps only its own validated tenant endpoint onto every model and throws
    /// <see cref="CopilotEndpointValidationException"/> rather than falling back to the public host.
    /// </summary>
    /// <param name="metadata">The metadata observation.</param>
    /// <param name="baseUrl">The instance's resolved model API base.</param>
    /// <param name="providerKey">The provider-instance key the models are registered under.</param>
    /// <param name="authority">The instance's authority.</param>
    public static IReadOnlyList<LlmModel> ProjectModels(
        CopilotMetadataResponse metadata,
        string? baseUrl,
        string providerKey,
        CopilotAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var models = ProjectModels(metadata.Models, baseUrl, providerKey, authority);
        // Fusion Standard is stamped with the same validated endpoint as the concrete models, so a
        // GHE.com instance routes on its own tenant (CopilotFusionProvider re-checks the authority).
        if (!metadata.StandardTierEligible || models.Count == 0)
            return models;
        return [.. models, Fusion.CopilotFusionProvider.CreateStandardModel(providerKey, models[0].BaseUrl, models)];
    }

    /// <summary>
    /// Projects one Copilot discovery response into the effective BotNexus model descriptors used
    /// by both gateway registration and diagnostics. Keeping this conversion in one place prevents
    /// the listing and invocation paths from disagreeing about endpoint routing or capabilities.
    /// </summary>
    public static IReadOnlyList<LlmModel> ProjectModels(
        CopilotModelsResponse response,
        string? baseUrl,
        string providerKey = "github-copilot")
        => ProjectModels(response, baseUrl, providerKey, CopilotAuthority.GitHub);

    /// <summary>
    /// Projects one discovery response for an instance bound to <paramref name="authority"/>; see
    /// <see cref="MapToLlmModel(CopilotModelInfo, string?, string, CopilotAuthority)"/> for the
    /// endpoint rule.
    /// </summary>
    /// <param name="response">The discovery response.</param>
    /// <param name="baseUrl">The instance's resolved model API base.</param>
    /// <param name="providerKey">The provider-instance key the models are registered under.</param>
    /// <param name="authority">The instance's authority.</param>
    public static IReadOnlyList<LlmModel> ProjectModels(
        CopilotModelsResponse response,
        string? baseUrl,
        string providerKey,
        CopilotAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);

        var entries = response.Data ?? [];
        var models = new List<LlmModel>(entries.Count);
        foreach (var info in entries)
        {
            var model = MapToLlmModel(info, baseUrl, providerKey, authority);
            if (model is not null)
                models.Add(model);
        }

        return models;
    }

    /// <summary>
    /// Maps a <see cref="CopilotModelInfo"/> to an <see cref="LlmModel"/>.
    /// Uses vendor + family heuristics to determine API format, reasoning support,
    /// and input modalities.
    /// </summary>
    public static LlmModel? MapToLlmModel(CopilotModelInfo info)
        => MapToLlmModel(info, DefaultCopilotBaseUrl);

    /// <summary>
    /// Maps a <see cref="CopilotModelInfo"/> to an <see cref="LlmModel"/>, stamping the supplied
    /// resolved host onto <see cref="LlmModel.BaseUrl"/>. #1639: the discovered model is born with
    /// the CORRECT host (enterprise vs individual GitHub Copilot) so no consumer patches BaseUrl.
    /// A null/whitespace <paramref name="baseUrl"/> falls back to the individual host.
    /// </summary>
    /// <param name="info">The Copilot model info.</param>
    /// <param name="baseUrl">The resolved API host to stamp onto the model.</param>
    public static LlmModel? MapToLlmModel(CopilotModelInfo info, string? baseUrl)
        => MapToLlmModel(info, baseUrl, "github-copilot");

    /// <summary>
    /// Maps a discovered Copilot model beneath the selected provider-instance identity while
    /// preserving the wire API selected from the advertised model capabilities.
    /// </summary>
    public static LlmModel? MapToLlmModel(CopilotModelInfo info, string? baseUrl, string providerKey)
        => MapToLlmModel(info, baseUrl, providerKey, CopilotAuthority.GitHub);

    /// <summary>
    /// Maps a discovered Copilot model for an instance bound to <paramref name="authority"/>. For
    /// github.com an untrusted <paramref name="baseUrl"/> falls back to the public individual host
    /// (#2006). For a GHE.com authority the base URL must be inside the tenant; otherwise
    /// <see cref="CopilotEndpointValidationException"/> is thrown so the bearer token is never
    /// stamped onto, or sent to, a host outside the tenant.
    /// </summary>
    /// <param name="info">The Copilot model info.</param>
    /// <param name="baseUrl">The resolved API host to stamp onto the model.</param>
    /// <param name="providerKey">The provider-instance key the model is registered under.</param>
    /// <param name="authority">The instance's authority.</param>
    public static LlmModel? MapToLlmModel(CopilotModelInfo info, string? baseUrl, string providerKey, CopilotAuthority authority)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        if (string.IsNullOrWhiteSpace(info.Id))
            return null;

        // #2006: defense-in-depth - even though the discovery path validates the endpoint, the
        // baseUrl parameter is peer-derived, so gate it here too. An endpoint that fails the
        // https-only host allowlist falls back to the default individual host rather than being
        // stamped onto LlmModel.BaseUrl where it would carry the bearer token. #4789: a GHE.com
        // instance has no public fallback; an untrusted endpoint is a hard failure.
        string resolvedBaseUrl;
        if (authority.IsGitHubDotCom)
            resolvedBaseUrl = CopilotEndpointAllowlist.SanitiseApiEndpoint(baseUrl) ?? DefaultCopilotBaseUrl;
        else if (baseUrl is not null && CopilotAuthorityEndpoints.IsTrustedApiEndpoint(authority, baseUrl))
            resolvedBaseUrl = baseUrl.TrimEnd('/');
        else
            throw new CopilotEndpointValidationException(authority);

        var id = info.Id;
        var name = info.Name ?? info.Id;
        var family = info.Capabilities?.Family ?? string.Empty;
        var vendor = info.Vendor ?? string.Empty;

        var api = ResolveAdvertisedApiFormat(info.SupportedEndpoints)
            ?? (info.SupportedEndpoints is not null
                ? null
                : ResolveApiFormatFromName(id, family, vendor));
        if (api is null)
            return null;

        var advertisedEffort = info.Capabilities?.Supports?.ReasoningEffort;
        var reasoning = advertisedEffort is null
            ? IsReasoningModel(id, family)
            : advertisedEffort.Any(static effort => effort is "low" or "medium" or "high" or "xhigh" or "max");
        var supportsExtraHigh = advertisedEffort is null
            ? SupportsExtraHighThinking(id, family)
            : advertisedEffort.Any(static effort => effort is "xhigh" or "max");
        var input = ResolveInputModalities(info);
        var (contextWindow, maxTokens) = ResolveLimits(info);
        var extendedContext = ResolveExtendedContext(info, id);
        var compat = api == "github-copilot-completions" ? CopilotCompletionsCompat : null;

        var model = new LlmModel(
            Id: id,
            Name: name,
            Api: api,
            Provider: providerKey,
            BaseUrl: resolvedBaseUrl,
            Reasoning: reasoning,
            Input: input,
            Cost: FreeCost,
            ContextWindow: contextWindow,
            MaxTokens: maxTokens,
            SupportsExtraHighThinking: supportsExtraHigh,
            SupportsExtendedContextWindow: extendedContext,
            Headers: CopilotHeaders,
            Compat: compat);
        CopilotResolvedModelDescriptors.Set(model, info.SupportedEndpoints, info.Capabilities?.Supports);
        return model;
    }

    /// <summary>
    /// Resolves the API format for a discovered model. #1762: when Copilot advertises the
    /// endpoints it serves this model on (<paramref name="supportedEndpoints"/>), that list is
    /// authoritative and is honored directly; the model-name heuristic is only a fallback for
    /// older / edge responses that omit the list. This stops mis-routing any model whose actual
    /// endpoint diverges from what its name implies (e.g. a future gpt-5.x served only on
    /// <c>/chat/completions</c>, or a non-gpt-5/o3/o4 reasoning model served on <c>/responses</c>).
    /// </summary>
    /// <param name="id">The model id.</param>
    /// <param name="family">The model family (from capabilities).</param>
    /// <param name="vendor">The model vendor.</param>
    /// <param name="supportedEndpoints">
    /// The endpoints Copilot advertises for this model, when present. Preferred over the name heuristic.
    /// </param>
    public static string? ResolveApiFormat(string id, string family, string vendor, IReadOnlyList<string>? supportedEndpoints)
    {
        // An advertised endpoint list is authoritative in both directions. If Copilot names only
        // contracts BotNexus cannot invoke, the model is not projected as invokable; guessing from
        // its name would make diagnostics promise a route the provider did not advertise.
        if (supportedEndpoints is not null)
            return ResolveAdvertisedApiFormat(supportedEndpoints);

        return ResolveApiFormatFromName(id, family, vendor);
    }

    /// <summary>
    /// Resolves the API format for a discovered model using only the name heuristic. Retained as an
    /// overload for the discovery-mapping call path and callers that have no advertised endpoint list.
    /// </summary>
    /// <param name="id">The model id.</param>
    /// <param name="family">The model family (from capabilities).</param>
    /// <param name="vendor">The model vendor.</param>
    public static string ResolveApiFormat(string id, string family, string vendor)
        => ResolveApiFormatFromName(id, family, vendor);

    /// <summary>
    /// The legacy model-name heuristic. Used only when Copilot does not advertise a supported
    /// endpoint list for the model (#1762 fallback).
    /// </summary>
    private static string? ResolveAdvertisedApiFormat(IReadOnlyList<string>? supportedEndpoints)
    {
        if (supportedEndpoints is not { Count: > 0 })
            return null;
        if (ContainsEndpoint(supportedEndpoints, "/v1/messages"))
            return "github-copilot-messages";
        if (ContainsEndpoint(supportedEndpoints, "/responses"))
            return "github-copilot-responses";
        if (ContainsEndpoint(supportedEndpoints, "/chat/completions"))
            return "github-copilot-completions";
        return null;
    }

    private static string ResolveApiFormatFromName(string id, string family, string vendor)
    {
        // Claude models use the messages API
        if (family.StartsWith("claude", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("claude", StringComparison.OrdinalIgnoreCase))
            return "github-copilot-messages";

        // GPT-5+ and o-series use the responses API
        if (id.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("gpt-6", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("o4", StringComparison.OrdinalIgnoreCase))
            return "github-copilot-responses";

        // Everything else (GPT-4, Gemini, Grok, etc.) uses completions
        return "github-copilot-completions";
    }

    // Matches an advertised endpoint by suffix so full paths (e.g. "/v1/chat/completions") and
    // bare forms (e.g. "/chat/completions") both resolve. Case-insensitive for robustness.
    private static bool ContainsEndpoint(IReadOnlyList<string> endpoints, string suffix)
    {
        foreach (var endpoint in endpoints)
        {
            if (!string.IsNullOrWhiteSpace(endpoint) &&
                endpoint.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Determines if a model supports reasoning/thinking based on family and id.
    /// </summary>
    /// <param name="id">The discovered model id.</param>
    /// <param name="family">The advertised family (unused; the id carries the version).</param>
    /// <returns>True when the model supports reasoning.</returns>
    public static bool IsReasoningModel(string id, string family) =>
        // #2374: one shared parsed family+version gate, so a discovered model and a config-declared
        // model of the same generation can never disagree.
        ModelCapabilityHeuristics.IsReasoningModel(id);

    /// <summary>
    /// Determines if a model supports extra-high thinking budget.
    /// </summary>
    /// <param name="id">The discovered model id.</param>
    /// <param name="family">The advertised family (unused; the id carries the version).</param>
    /// <returns>True when the model supports the ExtraHigh / Max thinking tiers.</returns>
    public static bool SupportsExtraHighThinking(string id, string family) =>
        // #2374: the old character-wise prefix parse could not see "claude-opus-5" at all and
        // mis-ordered "claude-opus-4.50". The shared parser compares numerically.
        ModelCapabilityHeuristics.SupportsExtraHighThinking(id);

    private static IReadOnlyList<string> ResolveInputModalities(CopilotModelInfo info)
    {
        var supportsVision = info.Capabilities?.Supports?.Vision ?? false;
        return supportsVision ? ["text", "image"] : ["text"];
    }

    /// <summary>
    /// The context-window size above which a discovered model is treated as extended-context capable
    /// when Copilot states no <c>long_context</c> capability. Mirrors
    /// <c>ModelRegistry.StandardContextWindow</c>: a model whose advertised prompt budget already
    /// exceeds the standard 200K ceiling is by definition serving more than one tier.
    /// </summary>
    private const int StandardContextWindow = 200_000;

    /// <summary>
    /// Resolves <see cref="LlmModel.SupportsExtendedContextWindow"/> for a discovered model (#3364).
    /// Before this existed the flag was never set at all on the discovery path, so it took the record
    /// default of <see langword="false"/> and <c>ModelRegistry.GetSupportedContextSizes</c> returned a
    /// single-element list for EVERY Copilot model - which is what rendered the portal's context-window
    /// picker unselectable.
    /// <para>
    /// Precedence is deliberate and is what keeps acceptance criterion 4 ("must not offer a 1M tier on
    /// a model that would reject it") true:
    /// </para>
    /// <list type="number">
    /// <item>An explicit <c>capabilities.supports.long_context</c> wins in BOTH directions - a stated
    /// <see langword="false"/> pins the model to one tier even for a family the heuristic would widen.</item>
    /// <item>Otherwise an advertised <c>max_prompt_tokens</c> above the standard 200K ceiling is itself
    /// proof of an extended window.</item>
    /// <item>Otherwise the shared family heuristic decides, so a discovered model and a config-declared
    /// model of the same generation can never disagree.</item>
    /// </list>
    /// </summary>
    /// <param name="info">The discovered model info.</param>
    /// <param name="id">The resolved model id.</param>
    /// <returns>True when the model should expose the selectable extended context tier.</returns>
    public static bool ResolveExtendedContext(CopilotModelInfo info, string id)
    {
        ArgumentNullException.ThrowIfNull(info);

        // 1. An explicit provider statement is authoritative in both directions.
        var declared = info.Capabilities?.Supports?.LongContext;

        // 2. Payload silent: an advertised prompt budget beyond the standard ceiling proves it.
        if (declared is null &&
            info.Capabilities?.Limits is { } declaredLimits &&
            declaredLimits.TryGetValue("max_prompt_tokens", out var declaredPromptEl) &&
            declaredPromptEl.TryGetInt32(out var declaredPromptTokens) &&
            declaredPromptTokens > StandardContextWindow)
        {
            declared = true;
        }

        // 3. Fall back to the shared family heuristic when the payload says nothing either way.
        return DynamicModelCapabilities.Infer(id, declaredExtendedContext: declared).SupportsExtendedContextWindow;
    }

    private static (int ContextWindow, int MaxTokens) ResolveLimits(CopilotModelInfo info)
    {
        var limits = info.Capabilities?.Limits;
        int contextWindow = 128000; // default
        int maxTokens = 32000; // default

        if (limits is null)
            return (contextWindow, maxTokens);

        if (limits.TryGetValue("max_prompt_tokens", out var promptEl) && promptEl.TryGetInt32(out var promptTokens))
            contextWindow = promptTokens;

        if (limits.TryGetValue("max_output_tokens", out var outputEl) && outputEl.TryGetInt32(out var outputTokens))
            maxTokens = outputTokens;

        return (contextWindow, maxTokens);
    }
}
