using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Built-in model definitions ported from pi-mono's models.generated.ts.
/// Registered at startup by calling RegisterAll().
/// </summary>
public sealed class BuiltInModels
{
    private static readonly IReadOnlyDictionary<string, string> CopilotHeaders = new Dictionary<string, string>
    {
        ["User-Agent"] = "GitHubCopilotChat/0.35.0",
        ["Editor-Version"] = "vscode/1.107.0",
        ["Copilot-Integration-Id"] = "vscode-chat"
    };

    private static readonly OpenAICompletionsCompat CopilotCompletionsCompat = new()
    {
        SupportsStore = false,
        SupportsDeveloperRole = false,
        SupportsReasoningEffort = false
    };

    /// <summary>
    /// The individual GitHub Copilot host, used as the default when no enterprise endpoint is
    /// resolved for the account (#1639).
    /// </summary>
    private const string CopilotBaseUrl = "https://api.individual.githubcopilot.com";
    private const string AnthropicBaseUrl = "https://api.anthropic.com";
    private const string OpenAiBaseUrl = "https://api.openai.com/v1";
    private static readonly ModelCost FreeCost = new(0, 0, 0, 0);

    /// <summary>
    /// Register all built-in models with the global ModelRegistry.
    /// </summary>
    /// <param name="modelRegistry">The registry to populate.</param>
    /// <param name="endpointResolver">
    /// #1639: resolves the per-provider API endpoint (e.g. enterprise vs individual GitHub
    /// Copilot host from <c>auth.json</c>) so the Copilot models are born with the CORRECT
    /// <see cref="LlmModel.BaseUrl"/> and no consumer has to patch it afterwards. When null, or when
    /// it yields no endpoint for <c>github-copilot</c>, the individual host is used as before.
    /// </param>
    /// <param name="registerCopilot">
    /// Whether to register the canonical <c>github-copilot</c> catalogue. A GHE.com-bound canonical
    /// instance passes <c>false</c>: the public catalogue is not evidence of what that tenant serves.
    /// </param>
    public void RegisterAll(ModelRegistry modelRegistry, Func<string, string?>? endpointResolver = null, bool registerCopilot = true)
    {
        if (registerCopilot)
            RegisterCopilotInstance(modelRegistry, "github-copilot", endpointResolver);
        RegisterAnthropicModels(modelRegistry);
        RegisterOpenAIModels(modelRegistry);
    }

    /// <summary>
    /// Registers the complete GitHub Copilot built-in catalogue under a provider-instance key while
    /// retaining each model's wire API contract. The endpoint resolver receives that same instance
    /// key so credentials and endpoints are never canonicalized back to the default account.
    /// </summary>
    /// <param name="modelRegistry">The registry to populate.</param>
    /// <param name="providerInstance">Operator-owned provider-instance key.</param>
    /// <param name="endpointResolver">Optional instance-aware endpoint resolver.</param>
    public void RegisterCopilotInstance(
        ModelRegistry modelRegistry,
        string providerInstance,
        Func<string, string?>? endpointResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerInstance);
        // #1639: resolve the Copilot host once, at registration, so every model below is correct by
        // construction (enterprise vs individual). Falls back to the individual host when no
        // resolver is supplied or it declares no override for the provider.
        var copilotBaseUrl = ResolveCopilotBaseUrl(providerInstance, endpointResolver);
        Register(modelRegistry, providerInstance, "claude-haiku-4.5", "Claude Haiku 4.5", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 144000, 32000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-opus-4.5", "Claude Opus 4.5", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 160000, 32000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-opus-4.6", "Claude Opus 4.6", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 200000, 64000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-opus-4.8", "Claude Opus 4.8", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 200000, 64000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-opus-5", "Claude Opus 5", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 200000, 64000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-sonnet-4", "Claude Sonnet 4", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 216000, 16000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-sonnet-4.5", "Claude Sonnet 4.5", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 144000, 32000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "claude-sonnet-4.6", "Claude Sonnet 4.6", "github-copilot-messages", copilotBaseUrl, true, ["text", "image"], 200000, 32000, headers: CopilotHeaders);

        Register(modelRegistry, providerInstance, "gemini-2.5-pro", "Gemini 2.5 Pro", "github-copilot-completions", copilotBaseUrl, false, ["text", "image"], 128000, 64000, headers: CopilotHeaders, compat: CopilotCompletionsCompat);
        Register(modelRegistry, providerInstance, "gemini-3-flash-preview", "Gemini 3 Flash", "github-copilot-completions", copilotBaseUrl, true, ["text", "image"], 128000, 64000, headers: CopilotHeaders, compat: CopilotCompletionsCompat);
        Register(modelRegistry, providerInstance, "gemini-3-pro-preview", "Gemini 3 Pro Preview", "github-copilot-completions", copilotBaseUrl, true, ["text", "image"], 128000, 64000, headers: CopilotHeaders, compat: CopilotCompletionsCompat);
        Register(modelRegistry, providerInstance, "gemini-3.1-pro-preview", "Gemini 3.1 Pro Preview", "github-copilot-completions", copilotBaseUrl, true, ["text", "image"], 128000, 64000, headers: CopilotHeaders, compat: CopilotCompletionsCompat);

        Register(modelRegistry, providerInstance, "gpt-4.1", "GPT-4.1", "github-copilot-completions", copilotBaseUrl, false, ["text", "image"], 128000, 16384, headers: CopilotHeaders, compat: CopilotCompletionsCompat);
        Register(modelRegistry, providerInstance, "gpt-4o", "GPT-4o", "github-copilot-completions", copilotBaseUrl, false, ["text", "image"], 128000, 4096, headers: CopilotHeaders, compat: CopilotCompletionsCompat);

        Register(modelRegistry, providerInstance, "gpt-5", "GPT-5", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 128000, 128000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5-mini", "GPT-5-mini", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 264000, 64000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.1", "GPT-5.1", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 264000, 64000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.1-codex", "GPT-5.1-Codex", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.1-codex-max", "GPT-5.1-Codex-max", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.1-codex-mini", "GPT-5.1-Codex-mini", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.2", "GPT-5.2", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 264000, 64000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.2-codex", "GPT-5.2-Codex", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.3-codex", "GPT-5.3-Codex", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.4", "GPT-5.4", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.4-mini", "GPT-5.4 mini", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 400000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);

        // #3229: the 5.5/5.6 generation. `gateway.auxiliary.titling.model` ships as `gpt-5.6-luna`,
        // so that id MUST exist in the built-in table: Copilot dynamic discovery is best-effort and
        // falls back to these built-ins, and a default that only resolves when a network call
        // succeeds silently degrades auto-titling to the reasoning flagship (the #1994 failure).
        // Context window (922000) and the full thinking ladder (minimal..max, i.e.
        // supportsExtraHighThinking) are the values the live discovery overlay reports for this
        // generation, so a discovered and a built-in registration of the same id agree.
        Register(modelRegistry, providerInstance, "gpt-5.5", "GPT-5.5", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.6", "GPT-5.6", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.6-luna", "GPT-5.6 Luna", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.6-sol", "GPT-5.6 Sol", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-5.6-terra", "GPT-5.6 Terra", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);

        // GPT-6 fallback metadata is sourced from the provider discovery contract and the official
        // model pages: 1,050,000 total context consists of at most 922,000 input tokens plus
        // 128,000 output tokens. LlmModel.ContextWindow represents the input budget, not their sum.
        Register(modelRegistry, providerInstance, "gpt-6-astra", "GPT-6 Astra", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-6-luna", "GPT-6 Luna", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);
        Register(modelRegistry, providerInstance, "gpt-6-sol", "GPT-6 Sol", "github-copilot-responses", copilotBaseUrl, true, ["text", "image"], 922000, 128000, supportsExtraHighThinking: true, headers: CopilotHeaders);

        Register(modelRegistry, providerInstance, "grok-code-fast-1", "Grok Code Fast 1", "github-copilot-completions", copilotBaseUrl, true, ["text"], 128000, 64000, headers: CopilotHeaders, compat: CopilotCompletionsCompat);
    }

    /// <summary>
    /// Resolves the Copilot host to stamp onto every registered Copilot model (#1639). Prefers the
    /// per-provider endpoint from <paramref name="endpointResolver"/> (enterprise account), falling
    /// back to the individual host when none is declared. Pure and null-safe.
    /// </summary>
    private static string ResolveCopilotBaseUrl(
        string providerInstance,
        Func<string, string?>? endpointResolver)
    {
        var resolved = endpointResolver?.Invoke(providerInstance);
        return string.IsNullOrWhiteSpace(resolved) ? CopilotBaseUrl : resolved;
    }

    private static void RegisterAnthropicModels(ModelRegistry modelRegistry)
    {
        // Verified against GET /v1/models. Three ids here previously did not resolve at all:
        // claude-3-5-haiku-20241022 and claude-sonnet-4-20250514 returned 404 not_found_error, and
        // claude-opus-4-5-20250929 carried the wrong date (the release is -20251101). Discovery
        // overlays this table but only ADDS and UPDATES, so a retired id stayed selectable in the
        // portal and a user picking it got a 404 on send.
        //
        // ContextWindow is the DEFAULT tier, not the advertised maximum: the 1M window on the
        // long-context models is opt-in per request and costs a beta header, so it is expressed
        // through SupportsExtendedContextWindow instead. See AnthropicModelDiscoveryProvider.
        Register(modelRegistry, "anthropic", "claude-opus-5", "Claude Opus 5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 128000, supportsExtraHighThinking: true, supportsExtendedContextWindow: true);
        Register(modelRegistry, "anthropic", "claude-sonnet-5", "Claude Sonnet 5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 128000, supportsExtraHighThinking: true, supportsExtendedContextWindow: true);
        Register(modelRegistry, "anthropic", "claude-haiku-4-5-20251001", "Claude Haiku 4.5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 64000);
        Register(modelRegistry, "anthropic", "claude-sonnet-4-5-20250929", "Claude Sonnet 4.5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 64000, supportsExtendedContextWindow: true);
        Register(modelRegistry, "anthropic", "claude-opus-4-5-20251101", "Claude Opus 4.5", "anthropic-messages", AnthropicBaseUrl, true, ["text", "image"], 200000, 64000);
    }

    private static void RegisterOpenAIModels(ModelRegistry modelRegistry)
    {
        Register(modelRegistry, "openai", "gpt-4.1", "GPT-4.1", "openai-completions", OpenAiBaseUrl, false, ["text", "image"], 1047576, 32768);
        Register(modelRegistry, "openai", "gpt-4.1-mini", "GPT-4.1 Mini", "openai-completions", OpenAiBaseUrl, false, ["text", "image"], 1047576, 32768);
        Register(modelRegistry, "openai", "gpt-4o", "GPT-4o", "openai-completions", OpenAiBaseUrl, false, ["text", "image"], 128000, 16384);
        Register(modelRegistry, "openai", "o3", "o3", "openai-responses", OpenAiBaseUrl, true, ["text", "image"], 200000, 100000);
        Register(modelRegistry, "openai", "o4-mini", "o4-mini", "openai-responses", OpenAiBaseUrl, true, ["text", "image"], 200000, 100000);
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
        bool supportsExtendedContextWindow = false,
        IReadOnlyDictionary<string, string>? headers = null,
        OpenAICompletionsCompat? compat = null)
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
            SupportsExtendedContextWindow: supportsExtendedContextWindow,
            Headers: headers,
            Compat: compat));
    }
}
