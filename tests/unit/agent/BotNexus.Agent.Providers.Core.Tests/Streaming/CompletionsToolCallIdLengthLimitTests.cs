using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Streaming;

namespace BotNexus.Agent.Providers.Core.Tests.Streaming;

/// <summary>
/// Pins how the Chat Completions converter applies the tool-call id limits provider packages declare
/// through <see cref="IToolCallIdLengthLimit"/> to an id carried over from another model: the call and
/// its result stay paired, no limit leaves the id alone, and the shortest of several limits wins
/// whatever the registration order.
/// </summary>
public sealed class CompletionsToolCallIdLengthLimitTests
{
    private const long Ts = 1_700_000_000_000L;
    private static readonly string LongId = new('a', 50);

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
        var assistant = result.Single(n => n.ShouldNotBeNull()["role"].ShouldNotBeNull().GetValue<string>() == "assistant").ShouldNotBeNull();
        var tool = result.Single(n => n.ShouldNotBeNull()["role"].ShouldNotBeNull().GetValue<string>() == "tool").ShouldNotBeNull();
        var call = assistant["tool_calls"].ShouldNotBeNull()[0].ShouldNotBeNull()["id"].ShouldNotBeNull().GetValue<string>();
        return (call, tool["tool_call_id"].ShouldNotBeNull().GetValue<string>());
    }

    private static (string Call, string Result) Convert(string provider, string callId, params IToolCallIdLengthLimit[] limits)
        => WireIds(new CompletionsMessageConverter(limits).Convert(null, Target(provider), Transcript(callId), new ChatCompletionsCompat()));

    [Fact]
    public void NoDeclaredLimit_KeepsTheForeignId()
    {
        var (call, result) = Convert("acme", LongId);

        call.ShouldBe(LongId);
        result.ShouldBe(LongId);
    }

    [Fact]
    public void DeclaredLimit_TruncatesTheForeignId_AndKeepsTheCallAndResultPaired()
    {
        var (call, result) = Convert("acme", LongId, new FakeLimit("acme", 12));

        call.ShouldBe(LongId[..12]);
        result.ShouldBe(call);
    }

    [Fact]
    public void DeclaredLimit_AppliesOnlyToItsProvider()
        => Convert("other", LongId, new FakeLimit("acme", 12)).Call.ShouldBe(LongId);

    [Fact]
    public void IdAtTheLimit_IsKept()
        => Convert("acme", new string('b', 12), new FakeLimit("acme", 12)).Call.ShouldBe(new string('b', 12));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SeveralLimits_TheShortestWins_WhateverTheOrder(bool shortestFirst)
    {
        IToolCallIdLengthLimit[] limits = shortestFirst
            ? [new FakeLimit("acme", 10), new FakeLimit("acme", 30)]
            : [new FakeLimit("acme", 30), new FakeLimit("acme", 10)];

        Convert("acme", LongId, limits).Call.ShouldBe(LongId[..10]);
    }

    private sealed class FakeLimit(string providerId, int maxLength) : IToolCallIdLengthLimit
    {
        public int? MaxLengthFor(string targetProviderId)
            => string.Equals(targetProviderId, providerId, StringComparison.Ordinal) ? maxLength : null;
    }
}