using System.Text.Json;
using BotNexus.Accounting;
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
    public async Task CompactAsync_WithLiveContext_MarksRetainedRequestInSummaryInstruction()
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
        instruction.ShouldContain("<retained-request>");
        instruction.ShouldContain("message 28 ");
        instruction.ShouldNotContain("message 27 ");
    }

    [Fact]
    public void BuildLiveContextInstruction_WithContiguousTail_MarksTailStartAsRetained()
    {
        SessionEntry Entry(string role, string content) => new() { Role = role, Content = content };
        var visible = new List<SessionEntry> { Entry("user", "old ask"), Entry("assistant", "old answer"), Entry("user", "new ask"), Entry("assistant", "working") };

        var boundary = LlmSessionCompactor.ResolveRetainedBoundary(visible, visible.Skip(2).ToList()).ShouldNotBeNull();
        var instruction = LlmSessionCompactor.BuildLiveContextInstruction(5000, null, boundary);

        boundary.Request.ShouldBeNull();
        instruction.ShouldContain("<retained-from>\n[user]: new ask".ReplaceLineEndings());
        instruction.ShouldNotContain("<retained-request>");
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

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompactAsync_WithExplicitSummarizationRoute_UsesFlattenedTranscript(bool explicitModel, bool explicitProvider)
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var compactor = CreateCompactor(model, calls);
        var source = new Mock<ILiveContextSummarySource>(MockBehavior.Strict);
        var options = (BaseOptions() with
            {
                SummarizationModel = explicitModel ? model.Id : null,
                SummarizationProvider = explicitProvider ? model.Provider : null
            })
            .WithLiveContext(source.Object);

        await compactor.CompactAsync(CreateSession(), options, CancellationToken.None);

        AssertFlattened(calls.ShouldHaveSingleItem().Context);
        source.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CompactAsync_WhenLiveSummaryCallsATool_FallsBackToFlattenedTranscript()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var attempts = new List<ProviderAttemptUsage>();
        var client = CreateClient(model, calls, ToolCallStream, attempts.Add);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(client, null, NullLogger.Instance),
            model, LiveContext(), new GenerationOptions
            {
                SessionId = SessionIdValue,
                UsagePurpose = ProviderUsagePurpose.Delegated,
                UsageRunId = "stale-run",
                UsageParentSessionId = "stale-parent"
            });
        var options = BaseOptions() with
        {
            UsageRunId = Domain.Primitives.AgentRunId.From("active-run"),
            UsageParentSessionId = Domain.Primitives.SessionId.From("parent-session")
        };
        var compactor = new LlmSessionCompactor(client, NullLogger<LlmSessionCompactor>.Instance);

        var result = await compactor.CompactAsync(
            CreateSession(), options.WithLiveContext(source), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        calls.Count.ShouldBe(2);
        attempts.Count.ShouldBe(2);
        attempts.Select(a => a.AttemptId).ShouldBeUnique();
        attempts.ShouldAllBe(a => a.Purpose == ProviderUsagePurpose.Compaction
            && a.SessionId == SessionIdValue && a.RunId == "active-run"
            && a.ParentSessionId == "parent-session");
        calls[0].Context.SystemContext.ShouldBe(LiveContext().SystemContext);
        AssertFlattened(calls[1].Context);
    }

    [Theory]
    [InlineData("call-resumed-only")]
    [InlineData(null)]
    public async Task CompactAsync_WhenFoldedToolResultIsMissingFromLiveContext_FallsBackToFlattenedTranscript(string? toolCallId)
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 200_000);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(CreateClient(model, calls), null, NullLogger.Instance),
            model, LiveContext(), new GenerationOptions());
        var session = CreateSession(new SessionEntry
        {
            Role = "tool", ToolName = "read_file", ToolCallId = toolCallId, Content = "stored result"
        });

        await CreateCompactor(model, calls).CompactAsync(session, BaseOptions().WithLiveContext(source), CancellationToken.None);

        AssertFlattened(calls.ShouldHaveSingleItem().Context);
    }

    [Fact]
    public async Task CompactAsync_WithResolvedExtendedWindow_UsesLiveContextBeyondModelDefault()
    {
        var calls = new List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)>();
        var model = SessionModel(contextWindow: 1_000);
        var source = new LiveContextSummarySource(
            new CompactionSummaryInvoker(CreateClient(model, calls), null, NullLogger.Instance),
            model, LiveContext(), new GenerationOptions { ContextWindow = 200_000 });

        await CreateCompactor(model, calls).CompactAsync(CreateSession(), BaseOptions().WithLiveContext(source), CancellationToken.None);

        calls.ShouldHaveSingleItem().Context.SystemContext.ShouldBe(LiveContext().SystemContext);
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
        source.Setup(s => s.ContainsToolResults(It.IsAny<IReadOnlyCollection<string>>())).Returns(true);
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
        LlmModel model,
        List<(LlmModel Model, ProviderContext Context, SimpleStreamOptions? Options)> calls,
        Func<LlmStream>? firstStream = null,
        Action<ProviderAttemptUsage>? observe = null)
    {
        var models = new ModelRegistry();
        models.Register(model.Provider, model);
        var provider = new Mock<IApiProvider>();
        provider.SetupGet(p => p.Api).Returns(model.Api);
        provider.Setup(p => p.StreamSimple(It.IsAny<LlmModel>(), It.IsAny<ProviderContext>(), It.IsAny<SimpleStreamOptions?>()))
            .Returns((LlmModel m, ProviderContext c, SimpleStreamOptions? o) =>
            {
                calls.Add((m, c, o));
                return calls.Count == 1 && firstStream is not null ? firstStream() : SuccessStream();
            });
        var providers = new ApiProviderRegistry();
        providers.Register(provider.Object);
        return new LlmClient(providers, models, observe);
    }

    private static LlmStream SuccessStream()
        => CompletedStream([new TextContent("## Resolved\nRead notes.md.")], StopReason.Stop);

    private static LlmStream ToolCallStream()
        => CompletedStream(
            [new TextContent("Let me check one more file first."), new ToolCallContent("call-2", "read_file", new Dictionary<string, object?>())],
            StopReason.ToolUse);

    private static LlmStream CompletedStream(List<ContentBlock> content, StopReason stopReason)
    {
        var stream = new LlmStream();
        var completion = new AssistantMessage(
            Content: content,
            Api: "any", Provider: "any", ModelId: "any",
            Usage: new Usage { Input = 100, CacheRead = 900, Output = 50 }, StopReason: stopReason,
            ErrorMessage: null, ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        stream.Push(new DoneEvent(stopReason, completion));
        stream.End(completion);
        return stream;
    }

    private static GatewaySession CreateSession(SessionEntry? earlyEntry = null)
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
            .SelectMany((entry, i) => i == 1 && earlyEntry is not null ? [entry, earlyEntry] : new[] { entry })
            .ToList());
        return session;
    }
}
