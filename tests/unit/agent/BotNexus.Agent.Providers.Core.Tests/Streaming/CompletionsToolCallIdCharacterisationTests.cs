using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Streaming;

namespace BotNexus.Agent.Providers.Core.Tests.Streaming;

/// <summary>
/// Pins how the Chat Completions converter rewrites a tool-call id carried over from another model:
/// the provider-specific length limit applies only to the provider that enforces it, and the call
/// and its result stay paired.
/// </summary>
public sealed class CompletionsToolCallIdCharacterisationTests
{
    private const long Ts = 1_700_000_000_000L;
    private static readonly string LongId = new('a', 50);

    private static JsonArray Convert(LlmModel target, IReadOnlyList<Message> messages)
        => CompletionsMessageConverter.Convert(null, target, messages, new ChatCompletionsCompat());

    private static LlmModel Target(string provider) => new(
        Id: "target-model",
        Name: "target-model",
        Api: "openai-completions",
        Provider: provider,
        BaseUrl: "https://example.com",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 128000,
        MaxTokens: 16384);

    private static Message[] Transcript(string callId) =>
    [
        new UserMessage(new UserMessageContent("hi"), Ts),
        new AssistantMessage(
            Content: [new ToolCallContent(callId, "do_thing", new Dictionary<string, object?>())],
            Api: "other-api",
            Provider: "other-provider",
            ModelId: "other-model",
            Usage: Usage.Empty(),
            StopReason: StopReason.ToolUse,
            ErrorMessage: null,
            ResponseId: null,
            Timestamp: Ts),
        new ToolResultMessage(callId, "do_thing", [new TextContent("done")], false, Ts),
    ];

    private static (string Call, string Result) WireIds(JsonArray result)
    {
        var call = result.Single(n => n!["role"]!.GetValue<string>() == "assistant")!["tool_calls"]![0]!["id"]!.GetValue<string>();
        var toolResult = result.Single(n => n!["role"]!.GetValue<string>() == "tool")!["tool_call_id"]!.GetValue<string>();
        return (call, toolResult);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("OpenAI")]
    public void ForeignIdLongerThanTheLimit_IsTruncatedForTheProviderThatEnforcesIt(string provider)
    {
        var (call, result) = WireIds(Convert(Target(provider), Transcript(LongId)));

        call.ShouldBe(LongId[..40]);
        result.ShouldBe(call);
    }

    [Theory]
    [InlineData("custom")]
    [InlineData("github-copilot")]
    public void ForeignLongId_IsKept_ForProvidersWithoutALimit(string provider)
    {
        var (call, result) = WireIds(Convert(Target(provider), Transcript(LongId)));

        call.ShouldBe(LongId);
        result.ShouldBe(LongId);
    }

    [Fact]
    public void ForeignIdAtTheLimit_IsKept()
    {
        var id = new string('b', 40);

        WireIds(Convert(Target("openai"), Transcript(id))).Call.ShouldBe(id);
    }
}
