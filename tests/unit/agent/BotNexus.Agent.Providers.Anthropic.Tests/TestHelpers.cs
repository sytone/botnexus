using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Anthropic.Tests;

internal static class TestHelpers
{
    private static readonly long Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static LlmModel MakeModel(
        string id = "claude-sonnet-4",
        string api = "anthropic-messages",
        string provider = "anthropic",
        bool reasoning = true,
        int maxTokens = 16384,
        bool supportsExtraHigh = false) => new(
        Id: id,
        Name: id,
        Api: api,
        Provider: provider,
        BaseUrl: "https://api.anthropic.com",
        Reasoning: reasoning,
        Input: ["text", "image"],
        Cost: new ModelCost(3.0m, 15.0m, 0.3m, 3.75m),
        ContextWindow: 200000,
        MaxTokens: maxTokens,
        SupportsExtraHighThinking: supportsExtraHigh);

    public static Context MakeContext(string? systemContext = "You are helpful") => new(
        SystemContext: systemContext,
        Messages: [new UserMessage(new UserMessageContent("hello"), Ts)]);
}
