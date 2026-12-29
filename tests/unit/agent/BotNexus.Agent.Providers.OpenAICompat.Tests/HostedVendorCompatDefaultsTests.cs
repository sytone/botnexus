using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.OpenAICompat.Tests;

/// <summary>
/// Pins the complete compatibility profile the shared Chat Completions transports resolve for every
/// hosted OpenAI-compatible vendor row, matched by provider id and by base URL, plus the cross-row and
/// qwen special cases. These rows lived in Providers.Core's <see cref="CompatResolver"/>; the
/// expectations are unchanged by the move into this package.
/// </summary>
public sealed class HostedVendorCompatDefaultsTests
{
    private const string Mct = "max_completion_tokens";

    private static readonly CompatResolver Resolver = new([new HostedVendorCompatDefaults()]);

    private static ChatCompletionsCompat Resolve(LlmModel model) => Resolver.Resolve(model);

    private static LlmModel Model(string provider, string baseUrl, string id = "some-model", ChatCompletionsCompat? compat = null)
        => new(
            Id: id,
            Name: id,
            Api: "openai-completions",
            Provider: provider,
            BaseUrl: baseUrl,
            Reasoning: true,
            Input: ["text"],
            Cost: new ModelCost(0, 0, 0, 0),
            ContextWindow: 4096,
            MaxTokens: 1024,
            Compat: compat);

    [Theory]
    [InlineData("cerebras", "https://example.com", false, false, false, false, true, Mct, "openai")]
    [InlineData("custom", "https://api.cerebras.ai/v1", false, false, false, false, true, Mct, "openai")]
    [InlineData("xai", "https://example.com", false, false, false, false, false, Mct, "openai")]
    [InlineData("custom", "https://api.x.ai/v1", false, false, false, false, false, Mct, "openai")]
    [InlineData("zai", "https://example.com", false, false, false, false, false, Mct, "zai")]
    [InlineData("custom", "https://api.z.ai/api/paas/v4", false, false, false, false, false, Mct, "zai")]
    [InlineData("deepseek", "https://example.com", false, false, false, false, true, Mct, "openai")]
    [InlineData("custom", "https://api.deepseek.com/v1", false, false, false, false, true, Mct, "openai")]
    [InlineData("chutes", "https://example.com", true, true, true, true, true, Mct, "openai")]
    [InlineData("custom", "https://llm.chutes.ai/v1", false, false, false, false, true, "max_tokens", "openai")]
    [InlineData("groq", "https://example.com", false, false, false, false, true, Mct, "openai")]
    [InlineData("Groq", "https://example.com", false, false, false, false, true, Mct, "openai")]
    [InlineData("custom", "https://API.GROQ.COM/openai/v1", false, false, false, false, true, Mct, "openai")]
    [InlineData("openrouter", "https://example.com", true, true, true, true, true, Mct, "openrouter")]
    [InlineData("custom", "https://openrouter.ai/api/v1", true, true, true, true, true, Mct, "openrouter")]
    [InlineData("custom", "https://example.com", true, true, true, true, true, Mct, "openai")]
    [InlineData("zai", "https://openrouter.ai/api/v1", false, false, false, false, false, Mct, "openrouter")]
    [InlineData("groq", "https://llm.chutes.ai/v1", false, false, false, false, true, "max_tokens", "openai")]
    public void VendorRow_ResolvesTheCompleteProfile(
        string provider,
        string baseUrl,
        bool storeParam,
        bool store,
        bool developerRole,
        bool metadata,
        bool reasoningEffort,
        string maxTokensField,
        string thinkingFormat)
    {
        var compat = Resolve(Model(provider, baseUrl));

        compat.SupportsStoreParam.ShouldBe(storeParam);
        compat.SupportsStore.ShouldBe(store);
        compat.SupportsDeveloperRole.ShouldBe(developerRole);
        compat.SupportsMetadata.ShouldBe(metadata);
        compat.SupportsReasoningEffort.ShouldBe(reasoningEffort);
        compat.MaxTokensField.ShouldBe(maxTokensField);
        compat.ThinkingFormat.ShouldBe(thinkingFormat);
        compat.SupportsTemperature.ShouldBe(true);
        compat.SupportsTools.ShouldBe(true);
        compat.SupportsUsageInStreaming.ShouldBe(true);
        compat.SupportsStrictMode.ShouldBe(true);
        compat.RequiresAssistantAfterToolResult.ShouldBe(false);
        compat.RequiresToolResultName.ShouldBe(false);
        compat.RequiresThinkingAsText.ShouldBe(false);
        compat.ZaiToolStream.ShouldBe(false);
        compat.ReasoningEffortMap.ShouldBeNull();
    }

    [Fact]
    public void UnrecognisedEndpoint_DeclaresNoDefaults()
        => new HostedVendorCompatDefaults()
            .DefaultsFor(Model("custom", "https://example.com"), new ChatCompletionsCompat())
            .ShouldBeNull();

    [Theory]
    [InlineData("groq", "https://example.com", "qwen/qwen3-32b", true)]
    [InlineData("custom", "https://api.groq.com/openai/v1", "qwen/qwen3-32b", true)]
    [InlineData("custom", "https://example.com", "qwen/qwen3-32b", false)]
    [InlineData("groq", "https://example.com", "QWEN/qwen3-32b", false)]
    [InlineData("groq", "https://example.com", "qwen/qwen3-14b", false)]
    public void GroqQwen3_32b_MapsEveryThinkingLevelToDefault_OnlyForTheExactGroqModel(
        string provider, string baseUrl, string id, bool mapped)
    {
        var compat = Resolve(Model(provider, baseUrl, id));

        compat.ThinkingFormat.ShouldBe("qwen");
        if (!mapped)
        {
            compat.ReasoningEffortMap.ShouldBeNull();
            return;
        }

        var map = compat.ReasoningEffortMap.ShouldNotBeNull();
        map.Count.ShouldBe(Enum.GetValues<ThinkingLevel>().Length);
        foreach (var level in Enum.GetValues<ThinkingLevel>())
            map[level].ShouldBe("default");
    }

    [Theory]
    [InlineData("zai", "https://example.com", "qwen/glm", "qwen")]
    [InlineData("openrouter", "https://example.com", "x-qwen-chat-template", "qwen-chat-template")]
    [InlineData("openrouter", "https://example.com", "qwen/qwen-chat-template", "qwen-chat-template")]
    public void QwenModelIds_OverrideTheVendorThinkingFormat(string provider, string baseUrl, string id, string expected)
        => Resolve(Model(provider, baseUrl, id)).ThinkingFormat.ShouldBe(expected);

    [Fact]
    public void ConfiguredCompat_ReplacesTheVendorProfile_WithItsOwnInitialisedDefaults()
    {
        var compat = Resolve(Model("zai", "https://llm.chutes.ai/v1", compat: new ChatCompletionsCompat { SupportsStore = true }));

        compat.SupportsStore.ShouldBe(true);
        compat.SupportsDeveloperRole.ShouldBe(true);
        compat.SupportsReasoningEffort.ShouldBe(true);
        compat.MaxTokensField.ShouldBe(Mct);
        compat.ThinkingFormat.ShouldBe("openai");
    }

    [Fact]
    public void ConfiguredCompat_NullFieldsFallBackToTheVendorProfile()
    {
        var configured = new ChatCompletionsCompat
        {
            SupportsStore = null,
            SupportsDeveloperRole = null,
            ThinkingFormat = "only-format",
        };

        var compat = Resolve(Model("cerebras", "https://example.com", compat: configured));

        compat.SupportsStore.ShouldBe(false);
        compat.SupportsDeveloperRole.ShouldBe(false);
        compat.ThinkingFormat.ShouldBe("only-format");
    }

    [Fact]
    public void ConfiguredCompat_ExplicitValuesOverrideTheVendorProfile()
    {
        var configured = new ChatCompletionsCompat
        {
            SupportsStore = true,
            SupportsDeveloperRole = true,
            ThinkingFormat = "custom-format",
            MaxTokensField = "custom_tokens",
        };

        var compat = Resolve(Model("cerebras", "https://example.com", compat: configured));

        compat.SupportsStore.ShouldBe(true);
        compat.SupportsDeveloperRole.ShouldBe(true);
        compat.ThinkingFormat.ShouldBe("custom-format");
        compat.MaxTokensField.ShouldBe("custom_tokens");
    }
}
