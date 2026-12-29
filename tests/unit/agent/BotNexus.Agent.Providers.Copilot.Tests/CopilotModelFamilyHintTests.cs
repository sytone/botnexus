namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// Pins the Copilot family fallback (#3104): Copilot model ids never contain "copilot", so the
/// canonical instance and its transport ids are the only evidence of a Copilot-served model.
/// </summary>
public sealed class CopilotModelFamilyHintTests
{
    [Theory]
    [InlineData("github-copilot")]
    [InlineData("GitHub-Copilot")]
    [InlineData("github-copilot-completions")]
    [InlineData("github-copilot-messages")]
    public void FamilyFor_CopilotInstanceAndTransportIds_IsCopilot(string providerId)
    {
        new CopilotModelFamilyHint().FamilyFor(providerId).ShouldBe("copilot");
    }

    [Theory]
    [InlineData("copilot-acme")]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public void FamilyFor_OtherInstances_IsNull(string providerId)
    {
        new CopilotModelFamilyHint().FamilyFor(providerId).ShouldBeNull();
    }
}