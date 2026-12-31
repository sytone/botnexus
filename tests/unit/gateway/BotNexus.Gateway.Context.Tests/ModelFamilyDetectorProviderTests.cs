using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

/// <summary>
/// Pins the provider-family fallback added for #3104. A model served under a vanity id by a
/// family-specific provider must still resolve its family; the model id must keep winning when
/// both resolve; and an unknown id from a provider that declares no family must still resolve
/// <c>Unknown</c>. Which provider ids declare which family is owned by the provider packages and
/// pinned in their own test projects.
/// </summary>
public sealed class ModelFamilyDetectorProviderTests
{
    // AC2 -- the vanity-id case the issue names: ids that contain no family substring at all,
    // served by a provider whose declared family is the only evidence.
    [Theory]
    [InlineData("some-vanity-id", ModelFamilyDetector.Claude, ModelFamilyDetector.Claude)]
    [InlineData("internal-preview-01", ModelFamilyDetector.Gpt, ModelFamilyDetector.Gpt)]
    [InlineData("flash-preview", ModelFamilyDetector.Gemini, ModelFamilyDetector.Gemini)]
    [InlineData("coder-v3", ModelFamilyDetector.DeepSeek, ModelFamilyDetector.DeepSeek)]
    [InlineData("some-vendor-preview", ModelFamilyDetector.Copilot, ModelFamilyDetector.Copilot)]
    public void GetModelFamily_ResolvesFromProviderFamily_WhenModelIdDoesNot(
        string modelId,
        string providerFamily,
        string expected)
    {
        ModelFamilyDetector.GetModelFamily(modelId, providerFamily).ShouldBe(expected);
    }

    [Fact]
    public void GetModelFamily_TrimsTheProviderFamily()
    {
        ModelFamilyDetector.GetModelFamily("some-vanity-id", " claude ")
            .ShouldBe(ModelFamilyDetector.Claude);
    }

    // AC3 -- the model id wins when both resolve. A claude-* model served through Copilot must
    // still get Claude guidance, not Copilot.
    [Theory]
    [InlineData("claude-sonnet-4-20250514", ModelFamilyDetector.Copilot, ModelFamilyDetector.Claude)]
    [InlineData("gpt-4o", ModelFamilyDetector.Copilot, ModelFamilyDetector.Gpt)]
    [InlineData("gemini-2.5-pro", ModelFamilyDetector.Gpt, ModelFamilyDetector.Gemini)]
    public void GetModelFamily_ModelIdWinsOverProviderFamily(string modelId, string providerFamily, string expected)
    {
        ModelFamilyDetector.GetModelFamily(modelId, providerFamily).ShouldBe(expected);
    }

    // AC5 (non-vacuity) -- a provider that declares no family resolves nothing.
    [Theory]
    [InlineData("phi-4")]
    [InlineData("some-custom-model")]
    [InlineData("mistral-small")]
    [InlineData("k2-turbo")]
    public void GetModelFamily_UnknownIdWithoutProviderFamily_StaysUnknown(string modelId)
    {
        ModelFamilyDetector.GetModelFamily(modelId, providerFamily: null).ShouldBe(ModelFamilyDetector.Unknown);
    }

    // A known provider family cannot rescue a blank model id: with nothing to identify the model,
    // the detector must not invent a family. Guards the "provider resolves everything" failure mode
    // from the other direction.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetModelFamily_BlankModelId_StaysUnknownEvenWithProviderFamily(string? modelId)
    {
        ModelFamilyDetector.GetModelFamily(modelId, ModelFamilyDetector.Claude).ShouldBe(ModelFamilyDetector.Unknown);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetModelFamily_BlankProviderFamily_BehavesLikeIdOnly(string? providerFamily)
    {
        ModelFamilyDetector.GetModelFamily("some-custom-model", providerFamily)
            .ShouldBe(ModelFamilyDetector.Unknown);
        ModelFamilyDetector.GetModelFamily("claude-opus-4", providerFamily)
            .ShouldBe(ModelFamilyDetector.Claude);
    }

    // AC3 (behaviour parity) -- every existing id-only mapping is unchanged when the optional
    // argument is omitted. Pinned here so the parity claim is a test, not an assertion in prose.
    [Theory]
    [InlineData("claude-3-opus-20240229", ModelFamilyDetector.Claude)]
    [InlineData("gpt-4o", ModelFamilyDetector.Gpt)]
    [InlineData("o3-mini", ModelFamilyDetector.Gpt)]
    [InlineData("gemini-1.5-flash", ModelFamilyDetector.Gemini)]
    [InlineData("copilot-chat", ModelFamilyDetector.Copilot)]
    [InlineData("deepseek-coder", ModelFamilyDetector.DeepSeek)]
    [InlineData("qwen2.5-coder", ModelFamilyDetector.Qwen)]
    [InlineData("llama-3-70b", ModelFamilyDetector.Llama)]
    [InlineData("phi-4", ModelFamilyDetector.Unknown)]
    public void GetModelFamily_IdOnlyOverload_IsUnchanged(string modelId, string expected)
    {
        ModelFamilyDetector.GetModelFamily(modelId).ShouldBe(expected);
    }
}