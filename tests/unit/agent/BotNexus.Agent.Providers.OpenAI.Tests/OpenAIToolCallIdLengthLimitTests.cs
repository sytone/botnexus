using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Streaming;

namespace BotNexus.Agent.Providers.OpenAI.Tests;

/// <summary>
/// The OpenAI API rejects tool-call ids longer than 40 characters. Pins that a foreign id is shortened
/// for the OpenAI provider id only (case-insensitively), with the call and its result still paired.
/// This rule lived in Providers.Core's converter; the expectations are unchanged by the move.
/// </summary>
public sealed class OpenAIToolCallIdLengthLimitTests
{
    private const long Ts = 1_700_000_000_000L;
    private static readonly string LongId = new('a', 50);
    private static readonly CompletionsMessageConverter Converter = new([new OpenAIToolCallIdLengthLimit()]);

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

    private static (string Call, string Result) WireIds(string provider, string callId)
    {
        var result = Converter.Convert(null, Target(provider), Transcript(callId), new ChatCompletionsCompat());
        var assistant = result.Single(n => Role(n) == "assistant").ShouldNotBeNull();
        var tool = result.Single(n => Role(n) == "tool").ShouldNotBeNull();
        var call = assistant["tool_calls"].ShouldNotBeNull()[0].ShouldNotBeNull()["id"].ShouldNotBeNull().GetValue<string>();
        return (call, tool["tool_call_id"].ShouldNotBeNull().GetValue<string>());
    }

    private static string Role(JsonNode? node) => node.ShouldNotBeNull()["role"].ShouldNotBeNull().GetValue<string>();

    [Theory]
    [InlineData("openai")]
    [InlineData("OpenAI")]
    public void ForeignIdLongerThan40_IsTruncatedForOpenAI(string provider)
    {
        var (call, result) = WireIds(provider, LongId);

        call.ShouldBe(LongId[..40]);
        result.ShouldBe(call);
    }

    [Theory]
    [InlineData("custom")]
    [InlineData("github-copilot")]
    public void ForeignLongId_IsKept_ForOtherProviders(string provider)
    {
        var (call, result) = WireIds(provider, LongId);

        call.ShouldBe(LongId);
        result.ShouldBe(LongId);
    }

    [Fact]
    public void ForeignIdOf40_IsKept()
    {
        var id = new string('b', 40);

        WireIds("openai", id).Call.ShouldBe(id);
    }
}