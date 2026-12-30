using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// The Copilot request-header contributor (#5290) adds the dynamic Copilot headers only to
/// canonical <c>github-copilot</c> models carried by a shared wire transport.
/// </summary>
public sealed class CopilotRequestHeaderContributorTests
{
    private static readonly long Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Theory]
    [InlineData("github-copilot")]
    [InlineData("GitHub-Copilot")]
    public void Contribute_CopilotModel_AddsInitiatorAndIntent(string provider)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test");
        IReadOnlyList<Message> messages = [new UserMessage(new UserMessageContent("hi"), Ts)];

        new CopilotRequestHeaderContributor().Contribute(request, Model(provider), messages);

        request.Headers.GetValues("X-Initiator").ShouldBe(["user"]);
        request.Headers.GetValues("Openai-Intent").ShouldBe(["conversation-edits"]);
        request.Headers.Contains("Copilot-Vision-Request").ShouldBeFalse();
    }

    [Fact]
    public void Contribute_ImageInput_AddsVisionHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test");
        IReadOnlyList<Message> messages =
            [new UserMessage(new UserMessageContent([new ImageContent("aGk=", "image/png")]), Ts)];

        new CopilotRequestHeaderContributor().Contribute(request, Model("github-copilot"), messages);

        request.Headers.GetValues("Copilot-Vision-Request").ShouldBe(["true"]);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    [InlineData("acme")]
    public void Contribute_OtherProvider_AddsNothing(string provider)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test");

        new CopilotRequestHeaderContributor().Contribute(
            request, Model(provider), [new UserMessage(new UserMessageContent("hi"), Ts)]);

        request.Headers.ShouldBeEmpty();
    }

    private static LlmModel Model(string provider) => new(
        Id: "m",
        Name: "m",
        Api: "openai-completions",
        Provider: provider,
        BaseUrl: "https://example.test",
        Reasoning: false,
        Input: ["text", "image"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 1000,
        MaxTokens: 100);
}