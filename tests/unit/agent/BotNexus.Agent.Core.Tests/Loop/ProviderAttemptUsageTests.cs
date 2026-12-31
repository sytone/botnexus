using System.Text.Json;
using BotNexus.Accounting;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using AgentUserMessage = BotNexus.Agent.Core.Types.UserMessage;

namespace BotNexus.Agent.Core.Tests.Loop;

public sealed class ProviderAttemptUsageTests
{
    private readonly LlmModel _model = TestHelpers.CreateTestModel();
    private readonly List<ProviderAttemptUsage> _attempts = [];
    private readonly Context _context = new("private-prompt", []);
    private readonly SimpleStreamOptions _options = new()
    {
        SessionId = "session-a",
        ApiKey = "private-key",
        Headers = new() { ["Test"] = "private-header" },
        Metadata = new() { ["payload"] = "private-metadata" }
    };

    private LlmClient Client(Func<LlmStream> start)
    {
        var providers = new ApiProviderRegistry();
        providers.Register(new TestApiProvider(_model.Api, (_, _, _) => start(), (_, _, _) => start()));
        return new LlmClient(providers, new ModelRegistry(), _attempts.Add);
    }

    private AssistantMessage Message(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new AssistantMessage([new TextContent("private-answer")], _model.Api, _model.Provider,
            _model.Id, doc.RootElement.ParseUsage(_model), StopReason.Stop, null, "private-response-id", 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invoke_DuplicateTerminalAndRepeatedRead_RecordsOnlyFinalProviderCounts(bool blocking)
    {
        var source = new LlmStream();
        var client = Client(() => source);
        var final = Message("""
            {"input_tokens":50,"output_tokens":9,"total_tokens":59,
             "input_tokens_details":{"cached_tokens":20},"output_tokens_details":{"reasoning_tokens":4}}
            """);
        var partial = Message("""{"input_tokens":50,"output_tokens":1}""");
        var stream = blocking ? null : client.StreamSimple(_model, _context, _options);
        var result = stream?.GetResultAsync() ?? client.CompleteAsync(_model, _context, _options);
        source.Push(new StartEvent(partial));
        source.Push(new TextDeltaEvent(0, "private-delta", partial));
        _attempts.ShouldBeEmpty();
        source.Push(new DoneEvent(StopReason.Stop, final));
        source.Push(new DoneEvent(StopReason.Stop, partial));
        source.End(partial);
        (await result.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(final);
        if (stream is not null)
        {
            var events = new List<AssistantMessageEvent>();
            await foreach (var item in stream)
                events.Add(item);
            events.OfType<DoneEvent>().ShouldHaveSingleItem().Message.ShouldBe(final);
            (await stream.GetResultAsync()).ShouldBe(final);
        }

        var attempt = _attempts.ShouldHaveSingleItem();
        attempt.SessionId.ShouldBe("session-a");
        attempt.Provider.ShouldBe(_model.Provider);
        attempt.ModelId.ShouldBe(_model.Id);
        attempt.Outcome.ShouldBe(ProviderAttemptOutcome.Succeeded);
        var counts = attempt.Reported.ShouldNotBeNull();
        counts.Input.ShouldBe(50);
        counts.PromptTokens.ShouldBe(50);
        counts.CacheRead.ShouldBe(20);
        counts.CacheWrite.ShouldBeNull();
        counts.Output.ShouldBe(9);
        counts.Reasoning.ShouldBe(4);
        counts.TotalTokens.ShouldBe(59);
        JsonSerializer.Serialize(attempt).ShouldNotContain("private-");
        attempt.ToString().ShouldNotContain("private-");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteSimpleAsync_InterruptedAfterPartial_DoesNotInventFinalCounts(bool cancelled)
    {
        using var cts = new CancellationTokenSource();
        var source = new LlmStream();
        var result = Client(() => source).CompleteSimpleAsync(_model, _context,
            _options with { CancellationToken = cts.Token });
        source.Push(new TextDeltaEvent(0, "private-delta", Message("""{"input_tokens":12}""")));
        if (cancelled)
            cts.Cancel();
        source.EndWithoutResult("private-incomplete", cts.Token);
        if (cancelled)
            await Should.ThrowAsync<OperationCanceledException>(() => result.WaitAsync(TimeSpan.FromSeconds(5)));
        else
            await Should.ThrowAsync<LlmStreamIncompleteException>(() => result.WaitAsync(TimeSpan.FromSeconds(5)));

        var attempt = _attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(cancelled ? ProviderAttemptOutcome.Cancelled : ProviderAttemptOutcome.Incomplete);
        var partial = attempt.Reported.ShouldNotBeNull();
        partial.Input.ShouldBe(12);
        partial.Output.ShouldBeNull();
        partial.TotalTokens.ShouldBeNull();
        JsonSerializer.Serialize(attempt).ShouldNotContain("private-");
    }

    [Fact]
    public async Task CompleteSimpleAsync_ErrorWithMeasuredZero_PreservesUsageWithoutErrorBody()
    {
        var source = new LlmStream();
        var error = Message("""{"input_tokens":12,"output_tokens":0}""") with
        {
            StopReason = StopReason.Error, ErrorMessage = "private-body"
        };
        source.Push(new ErrorEvent(StopReason.Error, error));
        source.End(error);
        (await Client(() => source).CompleteSimpleAsync(_model, _context, _options)).ShouldBe(error);
        var attempt = _attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(ProviderAttemptOutcome.Failed);
        var reported = attempt.Reported.ShouldNotBeNull();
        reported.Input.ShouldBe(12);
        reported.Output.ShouldBe(0);
        reported.TotalTokens.ShouldBeNull();
        JsonSerializer.Serialize(attempt).ShouldNotContain("private-");
    }

    [Fact]
    public void Stream_SetupThrows_RecordsOneFailureButNotLookupFailures()
    {
        var client = Client(() => throw new IOException("private-setup"));
        Should.Throw<InvalidOperationException>(() => client.Stream(_model with { Api = "missing" }, _context, _options));
        _attempts.ShouldBeEmpty();
        Should.Throw<IOException>(() => client.Stream(_model, _context, _options));
        var attempt = _attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(ProviderAttemptOutcome.Failed);
        attempt.Reported.ShouldBeNull();
        JsonSerializer.Serialize(attempt).ShouldNotContain("private-");
    }

    [Fact]
    public async Task RunAsync_DelegatedRetry_RecordsDistinctChildAttemptsWithoutParentCharge()
    {
        var calls = 0;
        var client = Client(() =>
        {
            if (++calls > 1)
                return TestStreamFactory.CreateTextResponse("recovered");
            var failed = new LlmStream();
            failed.EndFaulted(new ProviderTransientFinishReasonException("network_error"));
            return failed;
        });
        var config = TestHelpers.CreateTestConfig(_model) with
        {
            LlmClient = client,
            MaxRetryDelayMs = 1,
            GenerationSettings = new GenerationOptions
            {
                SessionId = "child-session", UsagePurpose = ProviderUsagePurpose.Delegated
            }
        };
        var messages = await AgentLoopRunner.RunAsync([new AgentUserMessage("private-task")],
            new AgentContext(null, [], []), config, _ => Task.CompletedTask, CancellationToken.None);
        messages.OfType<AssistantAgentMessage>().ShouldContain(m => m.Content == "recovered");
        calls.ShouldBe(2);
        _attempts.Select(a => a.Outcome).ShouldBe(new[] { ProviderAttemptOutcome.Failed, ProviderAttemptOutcome.Succeeded });
        _attempts.Select(a => a.AttemptId).ShouldBeUnique();
        _attempts.ShouldAllBe(a => a.SessionId == "child-session" && a.Purpose == ProviderUsagePurpose.Delegated);
        _attempts[0].Reported.ShouldBeNull();
    }
}
