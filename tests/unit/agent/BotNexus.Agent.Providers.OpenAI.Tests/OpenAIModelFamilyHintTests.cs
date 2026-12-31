namespace BotNexus.Agent.Providers.OpenAI.Tests;

/// <summary>Pins the GPT family fallback the OpenAI instances declare for vanity model ids (#3104).</summary>
public sealed class OpenAIModelFamilyHintTests
{
    [Theory]
    [InlineData("openai")]
    [InlineData("OpenAI")]
    [InlineData("azure-openai-responses")]
    public void FamilyFor_OpenAIInstances_IsGpt(string providerId)
    {
        new OpenAIModelFamilyHint().FamilyFor(providerId).ShouldBe("gpt");
    }

    [Theory]
    [InlineData("openrouter")]
    [InlineData("anthropic")]
    [InlineData("github-copilot")]
    public void FamilyFor_OtherInstances_IsNull(string providerId)
    {
        new OpenAIModelFamilyHint().FamilyFor(providerId).ShouldBeNull();
    }
}