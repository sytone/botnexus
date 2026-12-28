using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>
/// The direct Anthropic built-in model catalogue. Live discovery
/// (<see cref="AnthropicModelDiscoveryProvider"/>) overlays it with the account's real models.
/// </summary>
public static class AnthropicModelCatalog
{
    /// <summary>The provider key the catalogue is registered under.</summary>
    public const string ProviderKey = "anthropic";

    private const string AnthropicBaseUrl = "https://api.anthropic.com";
    private static readonly ModelCost FreeCost = new(0, 0, 0, 0);

    /// <summary>
    /// Registers the built-in Anthropic models under the <c>anthropic</c> provider key.
    /// </summary>
    /// <param name="modelRegistry">The registry to populate.</param>
    public static void Register(ModelRegistry modelRegistry)
    {
        ArgumentNullException.ThrowIfNull(modelRegistry);
        // Verified against GET /v1/models. Three ids here previously did not resolve at all:
        // claude-3-5-haiku-20241022 and claude-sonnet-4-20250514 returned 404 not_found_error, and
        // claude-opus-4-5-20250929 carried the wrong date (the release is -20251101). Discovery
        // overlays this table but only ADDS and UPDATES, so a retired id stayed selectable in the
        // portal and a user picking it got a 404 on send.
        //
        // ContextWindow is the DEFAULT tier, not the advertised maximum: the 1M window on the
        // long-context models is opt-in per request and costs a beta header, so it is expressed
        // through SupportsExtendedContextWindow instead. See AnthropicModelDiscoveryProvider.
        Register(modelRegistry, ProviderKey, "claude-opus-5", "Claude Opus 5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 128000, supportsExtraHighThinking: true, supportsExtendedContextWindow: true);
        Register(modelRegistry, ProviderKey, "claude-sonnet-5", "Claude Sonnet 5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 128000, supportsExtraHighThinking: true, supportsExtendedContextWindow: true);
        Register(modelRegistry, ProviderKey, "claude-haiku-4-5-20251001", "Claude Haiku 4.5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 64000);
        Register(modelRegistry, ProviderKey, "claude-sonnet-4-5-20250929", "Claude Sonnet 4.5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 64000, supportsExtendedContextWindow: true);
        Register(modelRegistry, ProviderKey, "claude-opus-4-5-20251101", "Claude Opus 4.5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 64000);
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
