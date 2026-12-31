using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.RequestHeaders;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.Core.Utilities;
using BotNexus.Gateway.Abstractions.Security;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>
/// Anthropic Messages API provider. Port of pi-mono's providers/anthropic.ts.
/// Orchestrates SSE streaming, three auth modes, and thinking configuration.
/// Delegates request building to <see cref="AnthropicRequestBuilder"/>,
/// message conversion to <see cref="AnthropicMessageConverter"/>,
/// and stream parsing to <see cref="AnthropicStreamParser"/>.
/// </summary>
/// <param name="httpClient">The shared provider HTTP client.</param>
/// <param name="secretRedactor">
/// Optional secret redactor applied to a non-2xx error body before it is interpolated into an
/// exception message that the agent loop persists as the session-visible <c>ErrorMessage</c> (#2881).
/// Optional so no existing construction site breaks; the gateway wires the shared redactor.
/// </param>
/// <param name="headerContributors">
/// Provider-declared request headers for models another package owns but this wire format carries.
/// </param>
public sealed partial class AnthropicProvider(
    HttpClient httpClient,
    ISecretRedactor? secretRedactor = null,
    IEnumerable<IProviderRequestHeaderContributor>? headerContributors = null) : IApiProvider
{
    private readonly IProviderRequestHeaderContributor[] _headerContributors = headerContributors?.ToArray() ?? [];
    private const string ApiVersion = "2023-06-01";
    private const string ClaudeCodeVersion = "2.1.75";
    // Anthropic 1M context window selection: the beta header is emitted on the Anthropic
    // messages path only when the caller selects the 1M window. Copilot is fixed at 200K and
    // never sends this. Token verified against Anthropic's context-1m beta (2025-08-07).
    private const int OneMillionContextWindow = 1_000_000;
    private const string OneMillionContextBetaToken = "context-1m-2025-08-07";
    // Total / per-frame caps for the untrusted SSE success body. Mirrors the merged Copilot guard
    // (#1668) so all transports agree on a legitimate body size; bounds an unbounded body or a
    // single never-terminating data: line before it can exhaust memory (#1685). 16 MiB / 8 MiB.
    private const long MaxResponseBytes = BoundedHttpContent.DefaultMaxResponseBytes;
    private const long MaxFrameBytes = 8L * 1024 * 1024;
    // Error bodies are far smaller than success streams; cap them tighter so a hostile non-2xx body
    // cannot be buffered into a string before the throw.
    private const long ErrorBodyLimitBytes = 64L * 1024;
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public string Api => "anthropic-messages";

    /// <summary>
    /// Anthropic Messages declares its system prompt as a dedicated top-level <c>system</c> field
    /// (see <c>AnthropicRequestBuilder</c>, which writes <c>body["system"]</c>), and does NOT need
    /// leaked-tool-call recovery: the #1709 leak was observed on the Copilot transports, never on
    /// the Anthropic-direct API, which returns tool calls as real <c>tool_use</c> content blocks
    /// with a <c>tool_use</c> stop reason (#2432).
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        RecoversLeakedToolCallMarkup: false,
        SystemContextPlacement: SystemContextPlacement.DedicatedField);

    public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
    {
        var stream = new LlmStream();
        var ct = options?.CancellationToken ?? CancellationToken.None;

        _ = Task.Run(async () =>
        {
            var usage = Usage.Empty();
            string? responseId = null;
            var stopReason = StopReason.Stop;
            var contentBlocks = new List<ContentBlock>();
            using var activity = ProviderDiagnostics.Source.StartActivity("provider.anthropic.stream", ActivityKind.Client);
            activity?.SetTag("botnexus.provider.name", model.Provider);
            activity?.SetTag("botnexus.model", model.Id);
            activity?.SetTag("botnexus.model.api", model.Api);

            try
            {
                ct.ThrowIfCancellationRequested();
                await StreamCoreAsync(model, context, options, stream,
                    contentBlocks, usage,
                    updatedUsage => usage = updatedUsage,
                    id => responseId = id,
                    reason => stopReason = reason, ct);

                var final = BuildMessage(model, contentBlocks, usage, stopReason, null, responseId);
                stream.Push(new DoneEvent(stopReason, final));
                stream.End(final);
                activity?.SetStatus(ActivityStatusCode.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation is normalized as ErrorEvent(StopReason.Aborted) across every producer
                // (#3292), asserted by StreamingProviderConformanceTests. DoneEvent is the
                // normal-completion arm of the union and a cancelled turn did not complete, so this
                // shape - already correct here - is the one the shared engines converged onto.
                var msg = BuildMessage(model, contentBlocks, usage, StopReason.Aborted, null, responseId);
                stream.Push(new ErrorEvent(StopReason.Aborted, msg));
                stream.End(msg);
                activity?.SetStatus(ActivityStatusCode.Error, "Operation canceled");
            }
            catch (Exception ex)
            {
                var msg = BuildMessage(model, contentBlocks, usage, StopReason.Error, ex.Message, responseId);
                stream.Push(new ErrorEvent(StopReason.Error, msg));
                stream.End(msg);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            }
        }); // The producer must run even when cancelled so it can emit and complete the aborted stream.

        return stream;
    }

    public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
    {
        var credential = ProviderCredentialResolver.Resolve(model.Provider, options?.ApiKey, null);
        var apiKey = credential.Value;
        var baseOptions = SimpleOptionsHelper.BuildBaseOptions(model, options, apiKey);

        var anthropicOpts = new AnthropicOptions
        {
            Temperature = baseOptions.Temperature,
            ToolChoiceMode = baseOptions.ToolChoiceMode,
            MaxTokens = baseOptions.MaxTokens,
            CancellationToken = baseOptions.CancellationToken,
            ApiKey = baseOptions.ApiKey,
            Transport = baseOptions.Transport,
            CacheRetention = baseOptions.CacheRetention,
            SessionId = baseOptions.SessionId,
            OnPayload = baseOptions.OnPayload,
            Headers = baseOptions.Headers,
            MaxRetryDelayMs = baseOptions.MaxRetryDelayMs,
            Metadata = baseOptions.Metadata,
            StreamSetupTimeoutMs = baseOptions.StreamSetupTimeoutMs,
            StreamIdleTimeoutMs = baseOptions.StreamIdleTimeoutMs,
        };

        if (options?.Reasoning is { } reasoning)
        {
            var clamped = SimpleOptionsHelper.ClampReasoning(reasoning);

            if (IsAdaptiveThinkingModel(model.Id))
            {
                anthropicOpts.ThinkingEnabled = true;
                anthropicOpts.Effort = reasoning switch
                {
                    ThinkingLevel.Minimal => "low",
                    ThinkingLevel.Low => "low",
                    ThinkingLevel.Medium => "medium",
                    ThinkingLevel.High => "high",
                    ThinkingLevel.ExtraHigh => ModelRegistry.SupportsExtraHigh(model) ? "max" : "high",
                    ThinkingLevel.Max => ModelRegistry.SupportsExtraHigh(model) ? "max" : "high",
                    _ => "high"
                };
            }
            else if (model.Reasoning)
            {
                var budgetLevel = SimpleOptionsHelper.GetBudgetForLevel(
                    clamped ?? ThinkingLevel.Medium, options?.ThinkingBudgets);

                var maxTokens = anthropicOpts.MaxTokens;
                var budgetTokens = budgetLevel ?? SimpleOptionsHelper.GetDefaultThinkingBudget(clamped ?? ThinkingLevel.Medium);

                var (adjustedMax, adjustedBudget) = SimpleOptionsHelper.AdjustMaxTokensForThinking(
                    model, maxTokens, budgetTokens);

                anthropicOpts = anthropicOpts with
                {
                    ThinkingEnabled = true,
                    ThinkingBudgetTokens = adjustedBudget,
                    MaxTokens = adjustedMax
                };
            }
        }
        else if (model.Reasoning)
        {
            anthropicOpts.ThinkingEnabled = false;
        }

        return Stream(model, context, anthropicOpts);
    }

    private async Task StreamCoreAsync(
        LlmModel model, Context context, StreamOptions? options,
        LlmStream stream, List<ContentBlock> contentBlocks, Usage initialUsage,
        Action<Usage> setUsage,
        Action<string?> setResponseId, Action<StopReason> setStopReason,
        CancellationToken ct)
    {
        var anthropicOpts = options as AnthropicOptions;
        var credential = ProviderCredentialResolver.Resolve(model.Provider, options?.ApiKey, null);
        var apiKey = credential.Value;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"No API key for {model.Provider}. Set credentials before using model '{model.Id}'.");
        }

        var baseUrl = model.BaseUrl.TrimEnd('/');
        var authMode = DetectAuthMode(apiKey, model);
        var isOAuthToken = authMode == AuthMode.OAuth;

        var requestBody = AnthropicRequestBuilder.BuildRequestBody(
            model,
            context,
            options,
            anthropicOpts,
            isOAuthToken,
            IsAdaptiveThinkingModel);

        if (options?.OnPayload is { } onPayload)
        {
            var modified = await onPayload(requestBody, model);
            if (modified is JsonObject modifiedObject)
                requestBody = modifiedObject;
        }

        requestBody.EnforceToolFree(options?.ToolChoiceMode, messagesChoice: true);

        var json = requestBody.ToJsonString();

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/messages");
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
        ConfigureRequestHeaders(httpRequest, apiKey, authMode, anthropicOpts, model);

        foreach (var contributor in _headerContributors)
            contributor.Contribute(httpRequest, model, context.Messages);

        // Build a setup-phase CTS: if configured, abort if no first token arrives within the timeout.
        var setupTimeoutMs = options?.StreamSetupTimeoutMs ?? 0;
        using var setupTimeoutCts = setupTimeoutMs > 0
            ? new CancellationTokenSource(setupTimeoutMs)
            : null;
        using var linkedCts = setupTimeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, setupTimeoutCts.Token)
            : null;
        var effectiveCt = linkedCts?.Token ?? ct;

        stream.TrackRequest(httpRequest);
        using var response = await _httpClient.SendAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, effectiveCt);

        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await BoundedHttpContent.ReadStringWithLimitAsync(
                    response.Content, ErrorBodyLimitBytes, effectiveCt);
            }
            catch (ResponseContentTooLargeException)
            {
                errorBody = $"<error body exceeded {ErrorBodyLimitBytes} bytes and was discarded>";
            }
            ProviderHttpErrorHelper.ThrowForFailedResponse(response, errorBody, "Anthropic", secretRedactor);
        }

        using var responseStream = await response.Content.ReadAsStreamAsync(effectiveCt);
        // Bound the untrusted SSE body before a byte reaches the parser: every byte the StreamReader
        // consumes flows through the ByteCountingStream, so an unbounded body or a never-terminating
        // data: line trips the cap regardless of buffering (#1685). Caller owns the inner stream.
        using var boundedStream = new ByteCountingStream(
            responseStream,
            MaxResponseBytes,
            MaxFrameBytes,
            leaveOpen: true,
            idleTimeout: StreamIdleTimeout.Resolve(options));
        using var reader = new StreamReader(boundedStream, Encoding.UTF8);

        // Cancel the setup-phase timeout once the first token arrives.
        Action? onFirstToken = setupTimeoutCts is not null
            ? () =>
            {
                try { setupTimeoutCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            : null;

        var (usage, responseId, stopReason) = await AnthropicStreamParser.ProcessStreamAsync(
            reader,
            model,
            stream,
            contentBlocks,
            initialUsage,
            context.Tools,
            isOAuthToken,
            BuildMessage,
            MapStopReason,
            ct,
            onFirstToken);

        setUsage(usage);
        setResponseId(responseId);
        setStopReason(stopReason);
    }

    private enum AuthMode { ApiKey, OAuth, Copilot }

    private static AuthMode DetectAuthMode(string? apiKey, LlmModel model)
    {
        if (string.Equals(model.Provider, "github-copilot", StringComparison.OrdinalIgnoreCase))
            return AuthMode.Copilot;
        if (apiKey?.StartsWith("sk-ant-oat", StringComparison.Ordinal) == true)
            return AuthMode.OAuth;
        return AuthMode.ApiKey;
    }

    private static void ConfigureRequestHeaders(
        HttpRequestMessage request, string apiKey, AuthMode authMode,
        AnthropicOptions? opts, LlmModel model)
    {
        request.Headers.Add("anthropic-version", ApiVersion);
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        request.Headers.TryAddWithoutValidation("anthropic-dangerous-direct-browser-access", "true");

        if (model.Headers is not null)
        {
            foreach (var (key, value) in model.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }

        if (opts?.Headers is not null)
        {
            foreach (var (key, value) in opts.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }

        var betaFeatures = new List<string>();

        if (authMode != AuthMode.Copilot)
            betaFeatures.Add("fine-grained-tool-streaming-2025-05-14");

        if (opts?.InterleavedThinking == true && !IsAdaptiveThinkingModel(model.Id))
            betaFeatures.Add("interleaved-thinking-2025-05-14");

        // 1M context is an Anthropic-direct-only beta. Copilot caps Claude at 200K, so the
        // header is never emitted on the Copilot path. It is added only when the caller has
        // explicitly selected the 1M window (default/unset leaves the standard 200K window).
        if (authMode != AuthMode.Copilot && opts?.ContextWindow == OneMillionContextWindow)
            betaFeatures.Add(OneMillionContextBetaToken);

        switch (authMode)
        {
            case AuthMode.ApiKey:
                request.Headers.Add("x-api-key", apiKey);
                break;

            case AuthMode.OAuth:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                var oauthBetas = $"claude-code-20250219,oauth-2025-04-20,{string.Join(",", betaFeatures)}";
                request.Headers.TryAddWithoutValidation("anthropic-beta", oauthBetas);
                request.Headers.TryAddWithoutValidation("user-agent", $"claude-cli/{ClaudeCodeVersion}");
                request.Headers.TryAddWithoutValidation("x-app", "cli");
                break;

            case AuthMode.Copilot:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                break;
        }

        if (betaFeatures.Count > 0 && authMode != AuthMode.OAuth)
            request.Headers.TryAddWithoutValidation("anthropic-beta", string.Join(",", betaFeatures));
    }

    internal static AssistantMessage BuildMessage(
        LlmModel model, List<ContentBlock> content,
        Usage usage, StopReason stopReason, string? errorMessage, string? responseId)
    {
        var usageWithTotals = usage with
        {
            TotalTokens = usage.Input + usage.Output + usage.CacheRead + usage.CacheWrite
        };
        usageWithTotals = usageWithTotals with
        {
            Cost = ModelRegistry.CalculateCost(model, usageWithTotals)
        };

        return new AssistantMessage(
            Content: [.. content],
            Api: "anthropic-messages",
            Provider: model.Provider,
            ModelId: model.Id,
            Usage: usageWithTotals,
            StopReason: stopReason,
            ErrorMessage: errorMessage,
            ResponseId: responseId,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// Maps an Anthropic <c>stop_reason</c> to the core <see cref="StopReason"/>. Delegates to the
    /// shared total mapper (#3564) rather than carrying a private switch whose default arm threw:
    /// an unrecognised or absent stop reason now degrades the turn instead of destroying it.
    /// </summary>
    internal static StopReason MapStopReason(string? reason) =>
        MessagesStopReasonMap.MapStopReason(reason, "Anthropic");

    // #2374: delegates to the shared parsed family+version gate rather than carrying a private copy
    // of the literal substring list. A new Opus/Sonnet generation now needs no edit here at all.
    internal static bool IsAdaptiveThinkingModel(string modelId) =>
        ModelCapabilityHeuristics.IsAdaptiveThinkingModel(modelId);
}
