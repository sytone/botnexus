namespace BotNexus.Agent.Providers.Anthropic.Tests;

/// <summary>Pins the Claude family fallback the Anthropic instance declares for vanity model ids (#3104).</summary>
public sealed class AnthropicModelFamilyHintTests
{
    [Theory]
    [InlineData("anthropic")]
    [InlineData("ANTHROPIC")]
    public void FamilyFor_AnthropicInstance_IsClaude(string providerId)
    {
        new AnthropicModelFamilyHint().FamilyFor(providerId).ShouldBe("claude");
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("github-copilot")]
    [InlineData("anthropic-proxy")]
    public void FamilyFor_OtherInstances_IsNull(string providerId)
    {
        new AnthropicModelFamilyHint().FamilyFor(providerId).ShouldBeNull();
    }
}