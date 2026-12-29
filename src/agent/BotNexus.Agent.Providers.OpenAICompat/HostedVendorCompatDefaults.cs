using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.OpenAICompat;

/// <summary>
/// The Chat Completions quirks of the hosted OpenAI-compatible vendors (Cerebras, xAI, Z.ai,
/// DeepSeek, Chutes, Groq and OpenRouter) when a model reaches them through the shared Chat
/// Completions transports. A vendor is recognised by its provider id or by its API host in the
/// model's base URL.
/// </summary>
/// <remarks>
/// A model can match more than one row, for example a <c>zai</c> provider id pointed at an
/// OpenRouter base URL. Every matching row is applied in table order, so a later row's values win
/// where two rows set the same flag; that precedence lives here, in the one package that knows
/// these vendors, rather than in registration order.
/// </remarks>
public sealed class HostedVendorCompatDefaults : IChatCompletionsCompatDefaults
{
    private const string GroqProviderId = "groq";
    private const string GroqQwen3ModelId = "qwen/qwen3-32b";

    private static readonly VendorRow[] Vendors =
    [
        new("cerebras", "cerebras.ai", WithoutOpenAIExtensions),
        new("xai", "api.x.ai", static compat => WithoutOpenAIExtensions(compat) with { SupportsReasoningEffort = false }),
        new("zai", "api.z.ai", static compat => WithoutOpenAIExtensions(compat) with
        {
            SupportsReasoningEffort = false,
            ThinkingFormat = "zai",
        }),
        new("deepseek", "deepseek.com", WithoutOpenAIExtensions),
        // Chutes hosts many vendors' models under their own ids, so only its API host identifies it.
        new(null, "chutes.ai", static compat => WithoutOpenAIExtensions(compat) with { MaxTokensField = "max_tokens" }),
        new(GroqProviderId, "groq.com", WithoutOpenAIExtensions),
        new("openrouter", "openrouter.ai", static compat => compat with { ThinkingFormat = "openrouter" }),
    ];

    /// <inheritdoc />
    public ChatCompletionsCompat? DefaultsFor(LlmModel model, ChatCompletionsCompat baseline)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(baseline);

        ChatCompletionsCompat? compat = null;
        var isGroq = false;
        foreach (var vendor in Vendors)
        {
            if (!vendor.Matches(model))
                continue;

            compat = vendor.Apply(compat ?? baseline);
            isGroq |= string.Equals(vendor.ProviderId, GroqProviderId, StringComparison.Ordinal);
        }

        // Groq's qwen3-32b accepts only "default" as its reasoning effort.
        if (isGroq && compat is not null && string.Equals(model.Id, GroqQwen3ModelId, StringComparison.Ordinal))
        {
            compat = compat with
            {
                ReasoningEffortMap = new Dictionary<ThinkingLevel, string>
                {
                    [ThinkingLevel.Minimal] = "default",
                    [ThinkingLevel.Low] = "default",
                    [ThinkingLevel.Medium] = "default",
                    [ThinkingLevel.High] = "default",
                    [ThinkingLevel.ExtraHigh] = "default",
                    [ThinkingLevel.Max] = "default",
                },
            };
        }

        return compat;
    }

    // These vendors reject the OpenAI-only request extensions: stored completions, the developer
    // role and request metadata.
    private static ChatCompletionsCompat WithoutOpenAIExtensions(ChatCompletionsCompat compat) => compat with
    {
        SupportsStore = false,
        SupportsStoreParam = false,
        SupportsDeveloperRole = false,
        SupportsMetadata = false,
    };

    private sealed record VendorRow(
        string? ProviderId,
        string HostFragment,
        Func<ChatCompletionsCompat, ChatCompletionsCompat> Apply)
    {
        public bool Matches(LlmModel model)
            => (ProviderId is not null && string.Equals(model.Provider, ProviderId, StringComparison.OrdinalIgnoreCase))
                || model.BaseUrl.Contains(HostFragment, StringComparison.OrdinalIgnoreCase);
    }
}
