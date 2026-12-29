using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Tests.Compatibility;

/// <summary>
/// Tests for <see cref="CompatResolver"/>, the shared Chat Completions compatibility resolver: the
/// plain baseline, the endpoint defaults a provider package declares, the model-id rules that apply
/// on every endpoint, the explicit-settings merge, and the refusal to let two packages both claim an
/// endpoint. Vendor rows are pinned by their owning package's tests.
/// </summary>
public class CompatResolverTests
{
    private static readonly CompatResolver Neutral = new([]);

    private static LlmModel Model(
        string provider = "custom",
        string baseUrl = "https://example.com",
        string id = "some-model",
        ChatCompletionsCompat? compat = null)
        => new(
            Id: id,
            Name: id,
            Api: "openai-completions",
            Provider: provider,
            BaseUrl: baseUrl,
            Reasoning: false,
            Input: ["text"],
            Cost: new ModelCost(0, 0, 0, 0),
            ContextWindow: 4096,
            MaxTokens: 1024,
            Compat: compat);

    [Fact]
    public void Resolve_NoEndpointDefaults_ReturnsTheChatCompletionsBaseline()
    {
        var compat = Neutral.Resolve(Model());

        compat.ShouldBe(new ChatCompletionsCompat());
        compat.MaxTokensField.ShouldBe("max_completion_tokens");
        compat.ReasoningEffortMap.ShouldBeNull();
    }

    [Fact]
    public void Resolve_DeclaredEndpointDefaults_AreApplied_AndStartFromTheBaseline()
    {
        var declared = new FakeCompatDefaults("acme", baseline => baseline with { SupportsStore = false });

        var compat = new CompatResolver([declared]).Resolve(Model(provider: "acme"));

        compat.SupportsStore.ShouldBe(false);
        compat.SupportsDeveloperRole.ShouldBe(true);
        declared.LastBaseline.ShouldBe(new ChatCompletionsCompat());
    }

    [Fact]
    public void Resolve_EndpointNoContributorRecognises_KeepsTheBaseline()
    {
        var declared = new FakeCompatDefaults("acme", baseline => baseline with { SupportsStore = false });

        new CompatResolver([declared]).Resolve(Model(provider: "other")).SupportsStore.ShouldBe(true);
    }

    [Fact]
    public void Resolve_TwoContributorsClaimTheSameEndpoint_Throws_RatherThanLettingOrderDecide()
    {
        var first = new FakeCompatDefaults("acme", baseline => baseline with { SupportsStore = false });
        var second = new FakeCompatDefaults("acme", baseline => baseline with { SupportsMetadata = false });

        var ex = Should.Throw<InvalidOperationException>(() => new CompatResolver([first, second]).Resolve(Model(provider: "acme")));

        ex.Message.ShouldContain(nameof(IChatCompletionsCompatDefaults));
    }

    [Theory]
    [InlineData("qwen/qwen2.5-7b", "qwen")]
    [InlineData("QWEN/qwen2.5-7b", "qwen")]
    [InlineData("my-qwen-chat-template-model", "qwen-chat-template")]
    [InlineData("qwen/qwen-chat-template", "qwen-chat-template")]
    public void Resolve_QwenModelIds_SetTheirThinkingFormatOnAnyEndpoint(string id, string expected)
        => Neutral.Resolve(Model(id: id)).ThinkingFormat.ShouldBe(expected);

    [Fact]
    public void Resolve_QwenModelId_OverridesTheEndpointThinkingFormat()
    {
        var declared = new FakeCompatDefaults("acme", baseline => baseline with { ThinkingFormat = "acme-format" });

        new CompatResolver([declared]).Resolve(Model(provider: "acme", id: "qwen/x")).ThinkingFormat.ShouldBe("qwen");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public void Resolve_ModelSupportsToolsOverride_PreservesExplicitValueOrDetectedDefault(bool? configured, bool expected)
    {
        var compat = Neutral.Resolve(Model(compat: new ChatCompletionsCompat { SupportsTools = configured }));

        compat.SupportsTools.ShouldBe(expected);
    }

    [Fact]
    public void Resolve_ModelCompatOverride_TakesPrecedenceOverTheEndpointDefaults()
    {
        var declared = new FakeCompatDefaults("acme", baseline => baseline with
        {
            SupportsStore = false,
            SupportsDeveloperRole = false,
            MaxTokensField = "max_tokens",
        });
        var configured = new ChatCompletionsCompat
        {
            SupportsStore = true,
            ThinkingFormat = "custom-format",
            MaxTokensField = "custom_tokens",
        };

        var compat = new CompatResolver([declared]).Resolve(Model(provider: "acme", compat: configured));

        compat.SupportsStore.ShouldBe(true);
        compat.SupportsDeveloperRole.ShouldBe(true);
        compat.ThinkingFormat.ShouldBe("custom-format");
        compat.MaxTokensField.ShouldBe("custom_tokens");
    }

    [Fact]
    public void Resolve_ModelCompatOverride_NullFieldsFallBackToTheEndpointDefaults()
    {
        var declared = new FakeCompatDefaults("acme", baseline => baseline with { SupportsStore = false, SupportsDeveloperRole = false });
        var configured = new ChatCompletionsCompat { SupportsStore = null, SupportsDeveloperRole = null, ThinkingFormat = "only-format" };

        var compat = new CompatResolver([declared]).Resolve(Model(provider: "acme", compat: configured));

        compat.SupportsStore.ShouldBe(false);
        compat.SupportsDeveloperRole.ShouldBe(false);
        compat.ThinkingFormat.ShouldBe("only-format");
    }

    private sealed class FakeCompatDefaults(string providerId, Func<ChatCompletionsCompat, ChatCompletionsCompat> apply)
        : IChatCompletionsCompatDefaults
    {
        public ChatCompletionsCompat? LastBaseline { get; private set; }

        public ChatCompletionsCompat? DefaultsFor(LlmModel model, ChatCompletionsCompat baseline)
        {
            if (!string.Equals(model.Provider, providerId, StringComparison.Ordinal))
                return null;

            LastBaseline = baseline;
            return apply(baseline);
        }
    }
}