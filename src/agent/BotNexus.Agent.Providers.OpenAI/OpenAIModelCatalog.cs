using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// The direct OpenAI built-in model catalogue.
/// </summary>
public static class OpenAIModelCatalog
{
    /// <summary>The provider key the catalogue is registered under.</summary>
    public const string ProviderKey = "openai";

    private const string OpenAiBaseUrl = "https://api.openai.com/v1";
    private static readonly ModelCost FreeCost = new(0, 0, 0, 0);

    /// <summary>
    /// Registers the built-in OpenAI models under the <c>openai</c> provider key.
    /// </summary>
    /// <param name="modelRegistry">The registry to populate.</param>
    public static void Register(ModelRegistry modelRegistry)
    {
        ArgumentNullException.ThrowIfNull(modelRegistry);
        Register(modelRegistry, ProviderKey, "gpt-4.1", "GPT-4.1", "openai-completions", OpenAiBaseUrl, false, ["text", "image"], 1047576, 32768);
        Register(modelRegistry, ProviderKey, "gpt-4.1-mini", "GPT-4.1 Mini", "openai-completions", OpenAiBaseUrl, false, ["text", "image"], 1047576, 32768);
        Register(modelRegistry, ProviderKey, "gpt-4o", "GPT-4o", "openai-completions", OpenAiBaseUrl, false, ["text", "image"], 128000, 16384);
        Register(modelRegistry, ProviderKey, "o3", "o3", "openai-responses", OpenAiBaseUrl, true, ["text", "image"], 200000, 100000);
        Register(modelRegistry, ProviderKey, "o4-mini", "o4-mini", "openai-responses", OpenAiBaseUrl, true, ["text", "image"], 200000, 100000);
    }

    private static void Register(
        ModelRegistry modelRegistry,
        string provider,
        string id,
        string name,
        string api,
        string baseUrl,
        bool reasoning,
        IReadOnlyList<string> input,
        int contextWindow,
        int maxTokens,
        bool supportsExtraHighThinking = false,
        bool supportsExtendedContextWindow = false)
    {
        modelRegistry.Register(provider, new LlmModel(
            Id: id,
            Name: name,
            Api: api,
            Provider: provider,
            BaseUrl: baseUrl,
            Reasoning: reasoning,
            Input: input,
            Cost: FreeCost,
            ContextWindow: contextWindow,
            MaxTokens: maxTokens,
            SupportsExtraHighThinking: supportsExtraHighThinking,
            SupportsExtendedContextWindow: supportsExtendedContextWindow));
    }
}
