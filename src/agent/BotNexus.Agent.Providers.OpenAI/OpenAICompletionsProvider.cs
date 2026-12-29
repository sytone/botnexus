using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.RequestHeaders;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.Core.Utilities;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// OpenAI Chat Completions API provider.
/// Port of pi-mono's providers/openai-completions.ts.
/// <para>
/// Thin shell over the shared <see cref="CompletionsStreamEngine"/> (step 6/6 of #1377): this class
/// supplies only the OpenAI transport deltas via a <see cref="CompletionsTransportProfile"/> —
/// header decoration by every registered <see cref="IProviderRequestHeaderContributor"/> and a plain
/// <see cref="HttpRequestException"/> error projection. The request loop, usage parsing, stop-reason
/// mapping, tool conversion, and emit shapes are shared with the Copilot Completions provider.
/// </para>
/// </summary>
/// <param name="httpClient">The shared provider HTTP client.</param>
/// <param name="logger">Stream diagnostics logger.</param>
/// <param name="secretRedactor">
/// Optional secret redactor applied to a non-2xx error body before it is interpolated into an
/// exception message that the agent loop persists as the session-visible <c>ErrorMessage</c> (#2881).
/// </param>
/// <param name="headerContributors">
/// Provider-declared request headers for models another package owns but this wire format carries.
/// </param>
/// <param name="compatDefaults">
/// Provider-declared Chat Completions endpoint quirks; none leaves every endpoint on the plain
/// Chat Completions baseline.
/// </param>
/// <param name="toolCallIdLimits">
/// Provider-declared tool-call id length limits; none leaves carried-over ids at their length.
/// </param>
public sealed class OpenAICompletionsProvider(
    HttpClient httpClient,
    ILogger<OpenAICompletionsProvider> logger,
    ISecretRedactor? secretRedactor = null,
    IEnumerable<IProviderRequestHeaderContributor>? headerContributors = null,
    IEnumerable<IChatCompletionsCompatDefaults>? compatDefaults = null,
    IEnumerable<IToolCallIdLengthLimit>? toolCallIdLimits = null) : IApiProvider
{
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly CompletionsTransportProfile _profile = BuildProfile(
        secretRedactor,
        headerContributors?.ToArray() ?? [],
        new CompatResolver(compatDefaults ?? []),
        new CompletionsMessageConverter(toolCallIdLimits ?? []));

    public string Api => "openai-completions";

    /// <summary>
    /// OpenAI Completions places the system prompt as the first message (see
    /// <c>OpenAICompletionsRequestBuilder</c>). No leaked-tool-call recovery: the #1709 markup leak
    /// was never observed on the OpenAI-direct API, which returns tool calls in the structured
    /// <c>tool_calls</c> field (#2432).
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        RecoversLeakedToolCallMarkup: false,
        SystemContextPlacement: SystemContextPlacement.FirstMessage);

    public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
        => CompletionsStreamEngine.StreamAsync(_profile, _httpClient, logger, model, context, options);

    public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
    {
        var credential = ProviderCredentialResolver.Resolve(model.Provider, options?.ApiKey, logger);
        var apiKey = credential.Value;

        var completionsOptions = new OpenAICompletionsOptions
        {
            ApiKey = apiKey,
            Temperature = options?.Temperature,
            ToolChoiceMode = options?.ToolChoiceMode,
            MaxTokens = options?.MaxTokens,
            CancellationToken = options?.CancellationToken ?? CancellationToken.None,
            Transport = options?.Transport ?? Transport.Sse,
            CacheRetention = options?.CacheRetention ?? CacheRetention.Short,
            SessionId = options?.SessionId,
            OnPayload = options?.OnPayload,
            Headers = options?.Headers,
            MaxRetryDelayMs = options?.MaxRetryDelayMs ?? 60000,
            Metadata = options?.Metadata,
        };

        if (options?.Reasoning is not null && model.Reasoning)
            completionsOptions.ReasoningEffort = CompletionsStreamEngine.MapThinkingLevel(options.Reasoning.Value, _profile.Compat.Resolve(model));

        return Stream(model, context, completionsOptions);
    }

    private static CompletionsTransportProfile BuildProfile(
        ISecretRedactor? secretRedactor,
        IProviderRequestHeaderContributor[] headerContributors,
        CompatResolver compat,
        CompletionsMessageConverter messageConverter)
    {
        Func<string?, LlmModel, IReadOnlyList<Message>, ChatCompletionsCompat, JsonArray> convertMessages = messageConverter.Convert;
        return new(
            Api: "openai-completions",
            ActivityName: "provider.openai-completions.stream",
            BuildPayload: (model, systemContext, messages, tools, options, resolvedCompat) =>
                OpenAICompletionsRequestBuilder.Build(
                    model, systemContext, messages, tools, options, resolvedCompat,
                    convertMessages, CompletionsStreamEngine.ConvertTools),
            Compat: compat,
            DecorateHeaders: (request, model, messages, _) =>
            {
                foreach (var contributor in headerContributors)
                    contributor.Contribute(request, model, messages);
            },
            ThrowForError: static (response, providerError, redactor) =>
                ProviderHttpErrorHelper.ThrowForFailedResponse(response, providerError, "OpenAI", redactor),
            SecretRedactor: secretRedactor);
    }
}
