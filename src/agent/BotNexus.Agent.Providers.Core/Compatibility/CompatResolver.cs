using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Compatibility;

/// <summary>
/// Resolves the effective <see cref="ChatCompletionsCompat"/> for a model the shared Chat Completions
/// transports are about to call: the endpoint defaults a provider package declares through
/// <see cref="IChatCompletionsCompatDefaults"/>, then the wire-format rules that follow from the model
/// id alone, then any explicit <see cref="LlmModel.Compat"/> settings.
/// </summary>
/// <remarks>
/// Built once per transport from the registered contributors, so resolving costs no DI lookup. The
/// OpenAI and Copilot Completions providers share one resolver shape, which keeps their request
/// bodies byte-identical (guarded by the Copilot/OpenAI parity tests).
/// </remarks>
public sealed class CompatResolver
{
    private readonly IChatCompletionsCompatDefaults[] _endpointDefaults;
    private readonly ChatCompletionsCompat _baseline = new();

    /// <summary>
    /// Creates a resolver over the endpoint defaults the host registered; an empty set resolves every
    /// model to the plain Chat Completions baseline plus its explicit settings.
    /// </summary>
    /// <param name="endpointDefaults">Every registered <see cref="IChatCompletionsCompatDefaults"/>.</param>
    public CompatResolver(IEnumerable<IChatCompletionsCompatDefaults> endpointDefaults)
    {
        ArgumentNullException.ThrowIfNull(endpointDefaults);
        _endpointDefaults = endpointDefaults.ToArray();
    }

    /// <summary>
    /// Resolves the effective compatibility settings for <paramref name="model"/>, layering
    /// any explicit <see cref="LlmModel.Compat"/> overrides on top of the detected endpoint
    /// profile (overrides win where set; otherwise the detected value is used).
    /// </summary>
    /// <param name="model">The model whose compatibility profile should be resolved.</param>
    /// <returns>The merged <see cref="ChatCompletionsCompat"/> to apply when building requests.</returns>
    /// <exception cref="InvalidOperationException">
    /// Two registered <see cref="IChatCompletionsCompatDefaults"/> both recognise the model's endpoint.
    /// </exception>
    public ChatCompletionsCompat Resolve(LlmModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var detected = Detect(model);
        var configured = model.Compat;
        if (configured is null)
            return detected;

        // MaxTokensField and ThinkingFormat are non-nullable, so an explicit Compat always carries
        // them (its own initialiser defaults when the config left them unset) and they replace the
        // detected values outright.
        return detected with
        {
            SupportsStoreParam = configured.SupportsStoreParam ?? detected.SupportsStoreParam,
            SupportsStore = configured.SupportsStore ?? detected.SupportsStore,
            SupportsDeveloperRole = configured.SupportsDeveloperRole ?? detected.SupportsDeveloperRole,
            SupportsTemperature = configured.SupportsTemperature ?? detected.SupportsTemperature,
            SupportsTools = configured.SupportsTools ?? detected.SupportsTools,
            SupportsMetadata = configured.SupportsMetadata ?? detected.SupportsMetadata,
            SupportsReasoningEffort = configured.SupportsReasoningEffort ?? detected.SupportsReasoningEffort,
            ReasoningEffortMap = configured.ReasoningEffortMap ?? detected.ReasoningEffortMap,
            SupportsUsageInStreaming = configured.SupportsUsageInStreaming ?? detected.SupportsUsageInStreaming,
            MaxTokensField = configured.MaxTokensField,
            RequiresToolResultName = configured.RequiresToolResultName ?? detected.RequiresToolResultName,
            RequiresAssistantAfterToolResult = configured.RequiresAssistantAfterToolResult ?? detected.RequiresAssistantAfterToolResult,
            RequiresThinkingAsText = configured.RequiresThinkingAsText ?? detected.RequiresThinkingAsText,
            ThinkingFormat = configured.ThinkingFormat,
            OpenRouterRouting = configured.OpenRouterRouting ?? detected.OpenRouterRouting,
            VercelGatewayRouting = configured.VercelGatewayRouting ?? detected.VercelGatewayRouting,
            ZaiToolStream = configured.ZaiToolStream ?? detected.ZaiToolStream,
            SupportsStrictMode = configured.SupportsStrictMode ?? detected.SupportsStrictMode
        };
    }

    private ChatCompletionsCompat Detect(LlmModel model)
    {
        ChatCompletionsCompat? endpoint = null;
        IChatCompletionsCompatDefaults? owner = null;
        foreach (var contributor in _endpointDefaults)
        {
            var defaults = contributor.DefaultsFor(model, _baseline);
            if (defaults is null)
                continue;

            // Registration order must never decide which package's quirks reach the wire.
            if (owner is not null)
            {
                throw new InvalidOperationException(
                    $"Model '{model.Id}' on provider '{model.Provider}' ({model.BaseUrl}) is claimed by both "
                    + $"{owner.GetType().FullName} and {contributor.GetType().FullName}; exactly one "
                    + $"{nameof(IChatCompletionsCompatDefaults)} may recognise an endpoint.");
            }

            owner = contributor;
            endpoint = defaults;
        }

        endpoint ??= _baseline;

        // Qwen chat-template models need their own thinking format whichever endpoint serves them.
        if (model.Id.Contains("qwen-chat-template", StringComparison.OrdinalIgnoreCase))
            return endpoint with { ThinkingFormat = "qwen-chat-template" };
        if (model.Id.StartsWith("qwen/", StringComparison.OrdinalIgnoreCase))
            return endpoint with { ThinkingFormat = "qwen" };

        return endpoint;
    }
}
