namespace BotNexus.Agent.Providers.OpenAICompat.Tests;

/// <summary>
/// Pins the family fallback (#3104) for OpenAI-compatible instances named after a single-vendor
/// endpoint, and that multi-vendor brokers declare nothing.
/// </summary>
public sealed class OpenAICompatModelFamilyHintTests
{
    [Theory]
    [InlineData("google", "gemini")]
    [InlineData("Google", "gemini")]
    [InlineData("deepseek", "deepseek")]
    public void FamilyFor_SingleVendorInstances_IsThatVendorsFamily(string providerId, string expected)
    {
        new OpenAICompatModelFamilyHint().FamilyFor(providerId).ShouldBe(expected);
    }

    [Theory]
    [InlineData("huggingface")]
    [InlineData("my-local-gateway")]
    [InlineData("mistral")]
    [InlineData("kimi-coding")]
    [InlineData("openrouter")]
    public void FamilyFor_MultiVendorOrUnknownInstances_IsNull(string providerId)
    {
        new OpenAICompatModelFamilyHint().FamilyFor(providerId).ShouldBeNull();
    }
}