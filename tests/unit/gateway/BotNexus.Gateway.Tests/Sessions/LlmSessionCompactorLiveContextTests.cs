using System.Text.Json;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;

namespace BotNexus.Gateway.Tests.Sessions;

/// <summary>
/// #5318: by default compaction summarizes inside the session's live provider context so the
/// provider prompt cache is reused; the flattened transcript remains the fallback.
/// </summary>
public sealed class LlmSessionCompactorLiveContextTests
{
    private const string SessionIdValue = "sess-live-context";
    private static readonly string LongToolResult = "tool-output-start " + new string('r', 4_000) + " tool-output-end";

    [Fact]
    public async Task CompactAsync_WithLiveContext_ReusesSessionPrefixAndAppendsInstruction()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var live = LiveContext();
        var compactor = CreateCompactor(model, calls);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(CreateClient(model, calls), null, NullLogger.Instance),
            model, live, new GenerationOptions { SessionId = SessionIdValue });

        var result = await compactor.CompactAsync(CreateSession(), BaseOptions().WithLiveContext(source), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        var call = calls.ShouldHaveSingleItem();
        call.Model.Id.ShouldBe(model.Id);
        call.Options.ShouldNotBeNull().SessionId.ShouldBe(SessionIdValue);
        call.Context.SystemContext.ShouldBe(live.SystemContext);
        call.Context.Tools.ShouldBe(live.Tools);
        call.Context.Messages.Take(live.Messages.Count).ShouldBe(live.Messages);
        call.Context.Messages.Count.ShouldBe(live.Messages.Count + 1);
        var instruction = call.Context.Messages[^1].ShouldBeOfType<UserMessage>().Content.Text.ShouldNotBeNull();
        instruction.ShouldContain("conversation above");
        instruction.ShouldContain("## Active Task");
    }

    [Fact]
    public async Task CompactAsync_WithLiveContext_ExcludesPreservedTailFromSummaryInstruction()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(CreateClient(model, calls), null, NullLogger.Instance),
            model, LiveContext(), new GenerationOptions { SessionId = SessionIdValue });

        await CreateCompactor(model, calls).CompactAsync(
            CreateSession(), BaseOptions().WithLiveContext(source), CancellationToken.None);

        var instruction = calls.ShouldHaveSingleItem().Context.Messages[^1]
            .ShouldBeOfType<UserMessage>().Content.Text.ShouldNotBeNull();
        instruction.ShouldContain("<retained-from>");
        instruction.ShouldContain("message 28 ");
        instruction.ShouldNotContain("message 27 ");
    }

    [Fact]
    public async Task CompactAsync_WithLiveContext_SendsToolResultsUntruncated()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var compactor = CreateCompactor(model, calls);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(CreateClient(model, calls), null, NullLogger.Instance),
            model, LiveContext(), new GenerationOptions());

        await compactor.CompactAsync(CreateSession(), BaseOptions().WithLiveContext(source), CancellationToken.None);

        var toolResult = calls.ShouldHaveSingleItem().Context.Messages.OfType<ToolResultMessage>().ShouldHaveSingleItem();
        toolResult.Content.OfType<TextContent>().ShouldHaveSingleItem().Text.ShouldBe(LongToolResult);
    }

    [Fact]
    public async Task CompactAsync_WithExplicitSummarizationModel_UsesFlattenedTranscript()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var compactor = CreateCompactor(model, calls);
        var source = new Mock<ILiveContextSummarySource>(MockBehavior.Strict);
        var options = (BaseOptions() with { SummarizationModel = model.Id, SummarizationProvider = model.Provider })
            .WithLiveContext(source.Object);

        var result = await compactor.CompactAsync(CreateSession(), options, CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        AssertFlattened(calls.ShouldHaveSingleItem().Context);
        source.Verify(
            s => s.SummarizeAsync(It.IsAny<string>(), It.IsAny<CompactionOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CompactAsync_WhenLiveContextExceedsModelWindow_FallsBackToFlattenedTranscript()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 1_000);
        var compactor = CreateCompactor(model, calls);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(CreateClient(model, calls), null, NullLogger.Instance),
            model, LiveContext(), new GenerationOptions());

        var result = await compactor.CompactAsync(CreateSession(), BaseOptions().WithLiveContext(source), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        AssertFlattened(calls.ShouldHaveSingleItem().Context);
    }

    [Fact]
    public async Task CompactAsync_WhenLiveContextFails_FallsBackToFlattenedTranscript()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var compactor = CreateCompactor(model, calls);
        var source = new Mock<ILiveContextSummarySource>();
        source.Setup(s => s.SummarizeAsync(It.IsAny<string>(), It.IsAny<CompactionOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider rejected the live context"));

        var result = await compactor.CompactAsync(CreateSession(), BaseOptions().WithLiveContext(source.Object), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        AssertFlattened(calls.ShouldHaveSingleItem().Context);
    }

    private static void AssertFlattened(ProviderContext context)
    {
        context.SystemContext.ShouldBeNull();
        context.Messages.ShouldHaveSingleItem().ShouldBeOfType<UserMessage>()
            .Content.Text.ShouldNotBeNull().ShouldContain("Conversation:");
    }

    private static LlmModel SessionModel(int contextWindow) => new(
        Id: "session-model", Name: "session-model", Api: "fake-api", Provider: "fake",
        BaseUrl: "https://fake.example.com", Reasoning: false, Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0), ContextWindow: contextWindow, MaxTokens: 4096);

    private static CompactionOptions BaseOptions() => new()
    {
        ContextWindowTokens = 100,
        TokenThresholdRatio = 0.01,
        PreservedTurns = 2,
        MaxSummaryChars = 5000
    };

    private static ProviderContext LiveContext()
    {
        var call = new ToolCallContent("call-1", "read_file", new Dictionary<string, object?> { ["path"] = "notes.md" });
        return new ProviderContext(
            "LIVE SYSTEM PROMPT",
            [
                new UserMessage(new UserMessageContent("Please read notes.md"), 1),
                new AssistantMessage([call], "fake-api", "fake", "session-model", Usage.Empty(), StopReason.ToolUse, null, null, 2),
                new ToolResultMessage("call-1", "read_file", [new TextContent(LongToolResult)], false, 3),
                new AssistantMessage([new TextContent("Read it.")], "fake-api", "fake", "session-model", Usage.Empty(), StopReason.Stop, null, null, 4)
            ],
            [new Tool("read_file", "Reads a file.", JsonDocument.Parse("""{"type":"object"}""").RootElement)]);
    }

    private static LlmSessionCompactor CreateCompactor(
        LlmModel model, List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)> calls)
        => new(CreateClient(model, calls), NullLogger<LlmSessionCompactor>.Instance);

    private static LlmClient CreateClient(
        LlmModel model, List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)> calls)
    {
        var models = new ModelRegistry();
        models.Register(model.Provider, model);
        var provider = new Mock<IApiProvider>();
        provider.SetupGet(p => p.Api).Returns(model.Api);
        provider.Setup(p => p.StreamSimple(It.IsAny<LlmModel>(), It.IsAny<ProviderContext>(), It.IsAny<SimpleStreamOptions?>()))
            .Returns((LlmModel m, ProviderContext c, SimpleStreamOptions? o) =>
            {
                calls.Add((m, c, o));
                return SuccessStream();
            });
        var providers = new ApiProviderRegistry();
        providers.Register(provider.Object);
        return new LlmClient(providers, models);
    }

    private static LlmStream SuccessStream()
    {
        var stream = new LlmStream();
        var completion = new AssistantMessage(
            Content: [new TextContent("## Resolved\nRead notes.md.")],
            Api: "any", Provider: "any", ModelId: "any",
            Usage: new Usage { Input = 100, CacheRead = 900, Output = 50 }, StopReason: StopReason.Stop,
            ErrorMessage: null, ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        stream.Push(new DoneEvent(StopReason.Stop, completion));
        stream.End(completion);
        return stream;
    }

    private static GatewaySession CreateSession()
    {
        var session = new GatewaySession
        {
            SessionId = Domain.Primitives.SessionId.From(SessionIdValue),
            AgentId = Domain.Primitives.AgentId.From("agent-live")
        };
        session.AddEntries(Enumerable.Range(0, 30)
            .Select(i => new SessionEntry
            {
                Role = i % 2 == 0 ? "user" : "assistant",
                Content = $"message {i} " + new string('x', 50)
            })
            .ToList());
        return session;
    }
}
