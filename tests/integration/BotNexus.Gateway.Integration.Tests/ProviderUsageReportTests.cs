using System.Text.Json;
using BotNexus.Accounting;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Sessions;
using Xunit.Abstractions;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>Match local dispatch evidence to counters from reopened session ledgers.</summary>
public sealed class ProviderUsageReportTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReadProviderUsageAsync_MatchedRounds_ReportsOnlyAttributedMeasurements()
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var baseline = await ReplayAsync(fixture, "private-before", retryRead: 20);
        var candidate = await ReplayAsync(fixture, "private-after", retryRead: 80);
        Compare(baseline, candidate).ShouldBeNull();
        var before = baseline.Diagnostics();
        var after = candidate.Diagnostics();

        foreach (var side in new[] { before, after })
        {
            side.Incomplete.ShouldBeFalse();
            side.Lost.ShouldBe(0L);
            side.Evicted.ShouldBe(0L);
            side.All.ShouldBe(new Counts(8, 600, 40));
            side.FailedForeground.ShouldBe(new Counts(2, 200, 0));
            side.Retry.ShouldBe(new Counts(2, 200, 20));
            side.Compaction.ShouldBe(new Counts(2, 120, 10));
            side.Delegated.ShouldBe(new Counts(2, 80, 10));
            side.CacheKnownAttempts.ShouldBe(6);
            side.CacheKnownPrompt.ShouldBe(480L);
            side.CacheWrite.ShouldBeNull();
            side.ProviderTotal.ShouldBeNull();
        }
        before.CacheRead.ShouldBe(120L);
        before.CacheReadRatio.ShouldBe(0.25m);
        after.CacheRead.ShouldBe(240L);
        after.CacheReadRatio.ShouldBe(0.5m);

        var json = JsonSerializer.Serialize(new { Synthetic = true, Partial = true, Workload, Before = before, After = after });
        foreach (var marker in new[] { "private-", "run-", "SessionId", "AttemptId", "RecordedAt", "Cost", "ApiKey" })
            json.ShouldNotContain(marker);
        output.WriteLine(json);
    }

    [Theory]
    [InlineData(Endpoint.Completions, 300)]
    [InlineData(Endpoint.Responses, 400)]
    [InlineData(Endpoint.Messages, 400)]
    public async Task Compare_MatchedDispatches_UsesAdapterReadsAndCountsEachAttemptOnce(Endpoint endpoint, int reads)
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var baseline = await ReplayAsync(fixture, "private-base", 400, endpoint);
        var candidate = await ReplayAsync(fixture, "private-next", 500, endpoint);
        var pair = Compare(baseline, candidate).ShouldNotBeNull();
        foreach (var row in baseline.Pages.SelectMany(p => p.Items))
        {
            var raw = row.Reported.ShouldNotBeNull();
            raw.InputIncludesCache.ShouldBe(endpoint != Endpoint.Messages);
            raw.Input.ShouldBe(endpoint == Endpoint.Messages ? 500 : 1000);
            raw.CacheRead.ShouldBe(400);
            raw.CacheWrite.ShouldBe(100);
            raw.PromptTokens.ShouldBe(1000);
        }
        pair.Before.CacheReadRatio.ShouldBe(reads / 1000m);
        pair.Before.CacheRead.ShouldBe(12L * reads);
        pair.After.CacheRead.ShouldBe(12L * reads + 200);
        pair.After.CacheReadRatio.ShouldBe((12m * reads + 200) / 12000);
        foreach (var side in new[] { pair.Before, pair.After })
        {
            side.All.ShouldBe(new Counts(12, 12000, 60));
            side.CacheKnownAttempts.ShouldBe(12);
            side.CacheKnownPrompt.ShouldBe(12000L);
            side.CacheWrite.ShouldBe(1200L);
            side.FailedForeground.ShouldBe(new Counts(4, 4000, 0));
            side.Retry.ShouldBe(new Counts(2, 2000, 20));
            side.IndependentSuccess.ShouldBe(new Counts(2, 2000, 20));
            side.Compaction.ShouldBe(new Counts(2, 2000, 10));
            side.Delegated.ShouldBe(new Counts(2, 2000, 10));
        }
        var json = JsonSerializer.Serialize(new { Synthetic = true, Workload, Route = endpoint.ToString(), pair.Before, pair.After });
        foreach (var marker in new[] { "private-", "run-", "SessionId", "AttemptId", "RecordedAt", "Cost", "ApiKey", "InvocationId", "https:" })
            json.ShouldNotContain(marker);
        output.WriteLine(json);
    }

    [Fact]
    public async Task Compare_InvalidPairOrCoverage_RejectsBothDirections()
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var left = await ReplayAsync(fixture, "private-left", 400, Endpoint.Completions);
        var right = await ReplayAsync(fixture, "private-right", 400, Endpoint.Responses);
        Compare(left, right).ShouldBeNull();
        var valid = await ReplayAsync(fixture, "private-valid", 400, Endpoint.Completions);
        Compare(left, valid).ShouldNotBeNull();
        Compare(left, left).ShouldBeNull();
        var reordered = left with
        {
            Pages = left.Pages.Reverse().Select(p => p with { Items = p.Items.Reverse().ToArray() }).ToArray(),
            Dispatches = left.Dispatches.Reverse().ToArray()
        };
        Compare(reordered, valid).ShouldNotBeNull().Before.ShouldBe(left.Diagnostics());
        var page = left.Pages[0];
        var dispatch = left.Dispatches[0];
        var retry = left.Dispatches[1];
        retry.InvocationId.ShouldBe(dispatch.InvocationId);
        Reject(left with { Dispatches = [dispatch, retry with { InvocationId = Guid.NewGuid() }, .. left.Dispatches.Skip(2)] });
        Reject(left with { Dispatches = left.Dispatches.Select(d => d.Invocation == Call.Success
            ? d with { InvocationId = dispatch.InvocationId } : d).ToArray() });
        void Reject(Evidence bad)
        {
            Compare(bad, valid).ShouldBeNull();
            Compare(valid, bad).ShouldBeNull();
        }
        foreach (var bad in new[]
        {
            page with { IsIncomplete = true }, page with { LostCount = 1 }, page with { EvictedCount = 1 },
            page with { NextCursor = 1 }, page with { Items = page.Items.Skip(1).ToArray() },
            page with { Items = [.. page.Items, page.Items[0]] }
        }) Reject(left with { Pages = [bad, .. left.Pages.Skip(1)] });
        foreach (var bad in new[]
        {
            dispatch with { Route = Endpoint.Unknown }, dispatch with { Route = Endpoint.Responses },
            dispatch with { Round = 0 }, dispatch with { Round = 2 }, dispatch with { Invocation = Call.Success },
            dispatch with { Index = 1 }, dispatch with { AttemptId = Guid.NewGuid() }
        }) Reject(left with { Dispatches = [bad, .. left.Dispatches.Skip(1)] });
        Reject(left with { Dispatches = left.Dispatches.Skip(1).ToArray() });
        Reject(left with { Dispatches = left.Dispatches.Select(d => d with { Route = Endpoint.Unknown }).ToArray() });
        Reject(left with { Pages = left.Pages.Skip(2).ToArray(), Dispatches = left.Dispatches.Where(d => d.Round != 1).ToArray() });
        var row = page.Items[0];
        var raw = row.Reported.ShouldNotBeNull();
        foreach (var bad in new ReportedUsage?[]
        {
            null, raw with { InputIncludesCache = false }, raw with { Input = 0 }, raw with { Input = null },
            raw with { Output = null }, raw with { Output = -1 }, raw with { CacheRead = null },
            raw with { CacheWrite = null }, raw with { CacheWrite = -1 }, raw with { CacheRead = -1 },
            raw with { CacheRead = 1001 }, raw with { CacheWrite = 401 }
        })
        {
            var changed = new ProviderAttemptUsage(row.AttemptId, row.RecordedAt, row.SessionId, row.ParentSessionId,
                row.RunId, row.Provider, row.ModelId, row.Purpose, row.Outcome, bad);
            Reject(left with { Pages = [page with { Items = [changed, .. page.Items.Skip(1)] }, .. left.Pages.Skip(1)] });
        }
        ReadTokens(Endpoint.Responses, raw with { CacheWrite = 601 }).ShouldBeNull();
        ReadTokens(Endpoint.Messages, new ReportedUsage(false, 500, 10, 400)).ShouldBeNull();
        ReadTokens(Endpoint.Messages, new ReportedUsage(false, int.MaxValue, 10, 400, 100)).ShouldBeNull();
    }

    [Theory]
    [InlineData("heartbeat:agent-a:20260501121530:0123abcd")]
    [InlineData("memory:agent_b:20260501121530:deadbeef")]
    [InlineData("cron:job-a:20260501121530:0123456789abcdef0123456789abcdef")]
    [InlineData("heartbeat:_agent:20260501121530:0123abcd")]
    [InlineData("memory:東京-٢:20260501121530:deadbeef")]
    [InlineData("cron:٣_équipe:20260501121530:0123456789abcdef0123456789abcdef")]
    [InlineData("heartbeat::20260501121530:0123abcd")]
    [InlineData("memory::20260501121530:deadbeef")]
    public async Task ReadProviderUsageAsync_TriggerSessions_PreservesOwnerAndDelegatedParent(string root)
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From(root);
        var child = SessionId.ForSubAgent(owner, "worker");
        foreach (var id in new[] { owner, child })
            await store.SaveAsync(await store.GetOrCreateAsync(id, AgentId.From("fixture")));

        var direct = ProviderAttemptUsage.Create(Settings with { SessionId = root },
            Provider, Model, ProviderAttemptOutcome.Succeeded, null);
        var delegated = ProviderAttemptUsage.Create(Settings with
        {
            SessionId = child.Value, UsageParentSessionId = root, UsagePurpose = ProviderUsagePurpose.Delegated
        }, Provider, Model, ProviderAttemptOutcome.Succeeded, null);
        (await store.AppendProviderUsageAsync(direct)).ShouldBe(ProviderUsageWriteResult.Stored);
        (await store.AppendProviderUsageAsync(delegated)).ShouldBe(ProviderUsageWriteResult.Stored);

        var reopened = fixture.CreateStore();
        var saved = (await reopened.ReadProviderUsageAsync(owner, 10)).Items.ShouldHaveSingleItem();
        saved.AttemptId.ShouldBe(direct.AttemptId);
        saved.SessionId.ShouldBe(root);
        saved.ParentSessionId.ShouldBeNull();
        var worker = (await reopened.ReadProviderUsageAsync(child, 10)).Items.ShouldHaveSingleItem();
        worker.AttemptId.ShouldBe(delegated.AttemptId);
        worker.SessionId.ShouldBe(child.Value);
        worker.ParentSessionId.ShouldBe(root);
        worker.Purpose.ShouldBe(ProviderUsagePurpose.Delegated);
    }

    [Theory]
    [InlineData("heartbeat:agent:20260501121530:0123456789abcdef0123456789abcdef")]
    [InlineData("cron:job:20260501121530:0123abcd")]
    [InlineData("memory:agent:20260501121530:0123abcg")]
    [InlineData("heartbeat:agent:20260230121530:0123abcd")]
    [InlineData("memory:agent:20260501121530:0123abcd:extra")]
    [InlineData("heartbeat:sk-private:20260501121530:0123abcd")]
    [InlineData("memory:agent.name:20260501121530:0123abcd")]
    [InlineData("memory:agent:20260501121530:0123abcd::subagent::ghp_private")]
    [InlineData("other:agent:20260501121530:0123abcd")]
    [InlineData("cron::20260501121530:0123456789abcdef0123456789abcdef")]
    [InlineData("heartbeat:-agent:20260501121530:0123abcd")]
    [InlineData("memory:agent-:20260501121530:0123abcd")]
    [InlineData("memory:ghp_東京:20260501121530:0123abcd")]
    [InlineData("heartbeat:_agent:20260501121530:0123abcd::subagent::_worker")]
    [InlineData("memory:東京:20260501121530:0123abcd::subagent::東京")]
    [InlineData("_agent")]
    [InlineData("東京")]
    public async Task AppendProviderUsageAsync_InvalidTriggerSession_OmitsOwnerAndParent(string invalid)
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var store = fixture.CreateStore();
        var attempt = ProviderAttemptUsage.Create(Settings with
        {
            SessionId = invalid, UsageParentSessionId = invalid
        }, Provider, Model, ProviderAttemptOutcome.Failed, null);
        attempt.SessionId.ShouldBeNull();
        attempt.ParentSessionId.ShouldBeNull();
        (await store.AppendProviderUsageAsync(attempt)).ShouldBe(ProviderUsageWriteResult.SessionUnavailable);
    }

    [Fact]
    public async Task ReadProviderUsageAsync_MissingUsageAndLoss_DoesNotPublishFalseZeroOrFullCoverage()
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("partial");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("fixture")));
        var attempt = ProviderAttemptUsage.Create(Settings with { SessionId = owner.Value },
            Provider, Model, ProviderAttemptOutcome.Cancelled, null);
        (await store.AppendProviderUsageAsync(attempt)).ShouldBe(ProviderUsageWriteResult.Stored);
        (await store.RecordProviderUsageLossAsync(owner, 1)).ShouldBeTrue();
        var report = Summarize([await fixture.CreateStore().ReadProviderUsageAsync(owner, 10)]);
        report.Incomplete.ShouldBeTrue();
        report.Lost.ShouldBe(1L);
        report.All.ShouldBe(new Counts(1, null, null));
        report.CacheKnownAttempts.ShouldBe(0);
        report.CacheRead.ShouldBeNull();
        report.CacheReadRatio.ShouldBeNull();
    }

    [Theory]
    [InlineData(false, false, 0, ProviderAttemptOutcome.Incomplete)]
    [InlineData(true, false, 3, ProviderAttemptOutcome.Incomplete)]
    [InlineData(true, true, 3, ProviderAttemptOutcome.Succeeded)]
    public async Task ReadProviderUsageAsync_CopilotMessages_RequiresMessageStopForCompleteCoverage(
        bool includeDelta, bool includeStop, int expectedOutput, ProviderAttemptOutcome expectedOutcome)
    {
        const string text = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_fixture","usage":{"input_tokens":7,"output_tokens":0}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"}}
            """;
        const string delta = """
            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}
            """;
        var body = text + "\n\n" + (includeDelta ? delta + "\n\n" : "")
            + (includeStop ? "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n" : "");
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("copilot-messages");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("fixture")));
        using var http = new HttpClient(new MessagesHandler(body));
        var providers = new ApiProviderRegistry();
        providers.Register(new CopilotMessagesProvider(http));
        var attempts = new List<ProviderAttemptUsage>();
        var client = new LlmClient(providers, new ModelRegistry(), attempts.Add);
        var model = new LlmModel("claude-terminal-test", "Fixture", CopilotMessagesProvider.ApiId,
            "github-copilot", "https://example.test", false, ["text"], new ModelCost(0, 0, 0, 0), 4096, 1024);
        var context = new ProviderContext("system", [new UserMessage(new UserMessageContent("hello"), 1)], []);
        var stream = client.Stream(model, context, new CopilotMessagesOptions
        {
            ApiKey = "synthetic-key", SessionId = owner.Value, UsageRunId = "run-messages"
        });
        var events = new List<AssistantMessageEvent>();
        await foreach (var evt in stream) events.Add(evt);
        var result = await stream.GetResultAsync();
        result.Content.OfType<TextContent>().ShouldHaveSingleItem().Text.ShouldBe("hello");
        result.ResponseId.ShouldBe("msg_fixture");
        result.Usage.Input.ShouldBe(7);
        result.Usage.Output.ShouldBe(expectedOutput);
        if (includeStop)
        {
            events.OfType<DoneEvent>().ShouldHaveSingleItem().Message.ShouldBeSameAs(result);
            result.StopReason.ShouldBe(StopReason.Stop);
        }
        else
        {
            events.OfType<ErrorEvent>().ShouldHaveSingleItem().Error.ShouldBeSameAs(result);
            result.StopReason.ShouldBe(StopReason.Error);
            result.ErrorMessage.ShouldBe("Copilot streaming error: stream ended before message_stop.");
        }

        var attempt = attempts.ShouldHaveSingleItem();
        (await store.AppendProviderUsageAsync(attempt)).ShouldBe(ProviderUsageWriteResult.Stored);
        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 10);
        page.Items.ShouldHaveSingleItem().Outcome.ShouldBe(expectedOutcome);
        var report = Summarize([page]);
        report.All.ShouldBe(new Counts(1, 7, expectedOutput));
        report.Incomplete.ShouldBe(!includeStop);
        report.FailedForeground.Attempts.ShouldBe(0);
    }

    [Theory]
    [InlineData(256, true, 0)]
    [InlineData(256, false, 40)]
    [InlineData(32, true, 0)]
    [InlineData(0, false, 40)]
    public async Task Stream_RetriesAroundAttachment_BoundsOnlyEarlyRetriesAndPreservesTerminalUsage(
        int early, bool finishBeforeReturn, int live)
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("retry-burst");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("fixture")));
        var providers = new ApiProviderRegistry();
        var provider = new BurstProvider(early, finishBeforeReturn);
        providers.Register(provider);
        var attempts = new List<ProviderAttemptUsage>();
        var client = new LlmClient(providers, new ModelRegistry(), attempts.Add);
        var model = new LlmModel(Model, "Fixture", provider.Api, Provider, "https://example.test",
            false, ["text"], new ModelCost(0, 0, 0, 0), 4096, 1024);
        var stream = client.Stream(model, new ProviderContext("system", []),
            Settings with { SessionId = owner.Value, UsageRunId = "run-burst" });
        var retained = Math.Min(early, 32);
        attempts.Count.ShouldBe(retained + (finishBeforeReturn ? 1 : 0));
        if (!finishBeforeReturn)
        {
            BurstProvider.Retry(stream, early, live);
            provider.Finish(stream, model);
        }
        (await stream.GetResultAsync()).StopReason.ShouldBe(StopReason.Stop);
        attempts.Count.ShouldBe(retained + live + 1);
        for (var i = 0; i < retained + live; i++)
        {
            attempts[i].Reported.ShouldBe(new ReportedUsage(true, i < retained ? i + 1 : early + i - retained + 1, 0));
            attempts[i].Outcome.ShouldBe(early > retained && i == retained - 1
                ? ProviderAttemptOutcome.Incomplete : ProviderAttemptOutcome.Failed);
        }
        foreach (var attempt in attempts)
            (await store.AppendProviderUsageAsync(attempt)).ShouldBe(ProviderUsageWriteResult.Stored);

        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 100);
        page.IsIncomplete.ShouldBe(early > retained);
        page.Items.Select(a => a.AttemptId).ShouldBe(attempts.AsEnumerable().Reverse().Select(a => a.AttemptId));
        page.Items.Count(a => a.Outcome == ProviderAttemptOutcome.Incomplete).ShouldBe(early > retained ? 1 : 0);
        var terminal = page.Items.First();
        terminal.Outcome.ShouldBe(ProviderAttemptOutcome.Succeeded);
        terminal.Reported.ShouldNotBeNull().Input.ShouldBe(901);
        terminal.Reported.ShouldNotBeNull().Output.ShouldBe(17);
    }

    private sealed class BurstProvider(int early, bool finishBeforeReturn) : IApiProvider
    {
        public string Api => "burst";

        public LlmStream StreamSimple(LlmModel model, ProviderContext context, SimpleStreamOptions? options = null) =>
            Stream(model, context, options);

        public LlmStream Stream(LlmModel model, ProviderContext context, StreamOptions? options = null)
        {
            var stream = new LlmStream();
            Retry(stream, 0, early);
            if (finishBeforeReturn) Finish(stream, model);
            return stream;
        }

        public static void Retry(LlmStream stream, int offset, int count)
        {
            for (var i = 1; i <= count; i++)
            {
                stream.CaptureUsage(new ReportedUsage(true, offset + i, 0));
                stream.BeginRetry();
            }
        }

        public void Finish(LlmStream stream, LlmModel model)
        {
            var usage = JsonSerializer.SerializeToElement(new { input_tokens = 901, output_tokens = 17 }).ParseUsage(model);
            stream.End(new AssistantMessage([new TextContent("done")], Api, model.Provider,
                model.Id, usage, StopReason.Stop, null, "response", 1));
        }
    }

    private sealed class MessagesHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "text/event-stream")
            });
    }

    private const string Provider = "fixture";
    private const string Model = "fixture-model";
    private static readonly SimpleStreamOptions Settings = new()
    {
        Temperature = 0, MaxTokens = 128, ToolChoiceMode = ToolChoice.None,
        ApiKey = "private-key", Headers = new() { ["X-Fixture"] = "private-header" }
    };
    private const int WarmupRounds = 1;
    private const int MeasuredRounds = 2;
    private static readonly object Workload = new
    {
        Provider, Model, Settings.Temperature, Settings.MaxTokens, Tools = Settings.ToolChoiceMode.ToString(),
        WarmupRounds, MeasuredRounds
    };

    public enum Endpoint { Unknown, Completions, Responses, Messages }
    private enum Call { Retried, Failure, Success, Compaction, Delegated }
    private sealed record Dispatch(Guid AttemptId, Guid InvocationId, Endpoint Route, int Round, Call Invocation, int Index,
        string? Owner, string? Parent, string? Run);
    private sealed record Evidence(IReadOnlyList<ProviderUsagePage> Pages, IReadOnlyList<Dispatch> Dispatches)
    {
        public Report Diagnostics() => Summarize(Pages, Dispatches);
    }

    private static async Task<Evidence> ReplayAsync(SqliteSessionStoreTests.StoreFixture fixture, string prefix,
        int retryRead, Endpoint? completeRoute = null)
    {
        var store = fixture.CreateStore();
        var route = completeRoute ?? Endpoint.Responses;
        var dispatches = new List<Dispatch>();
        var model = new LlmModel(Model, "Fixture", "replay", Provider, "https://private-host.invalid",
            false, ["text"], new ModelCost(0, 0, 0, 0), 4096, 1024);
        var pages = new List<ProviderUsagePage>();
        for (var round = 0; round < WarmupRounds + MeasuredRounds; round++)
        {
            var owner = SessionId.From($"{prefix}-{round}");
            var child = SessionId.From($"{owner.Value}::subagent::worker");
            foreach (var id in new[] { owner, child })
                await store.SaveAsync(await store.GetOrCreateAsync(id, AgentId.From("fixture")));

            var root = Settings with { SessionId = owner.Value, UsageRunId = $"run-{round * 2 + 1}" };
            var delegated = Settings with
            {
                SessionId = child.Value, UsageParentSessionId = owner.Value, UsageRunId = $"run-{round * 2 + 2}",
                UsagePurpose = ProviderUsagePurpose.Delegated
            };
            var attempts = new List<ProviderAttemptUsage>();
            var calls = new List<Dispatch>();
            async Task InvokeAsync(Call invocation, SimpleStreamOptions options)
            {
                var providers = new ApiProviderRegistry();
                providers.Register(new ReplayProvider(retryRead, route, invocation, completeRoute.HasValue));
                var invocationId = Guid.NewGuid();
                var index = 0;
                var client = new LlmClient(providers, new ModelRegistry(), attempt =>
                {
                    calls.Add(new Dispatch(attempt.AttemptId, invocationId, route, round, invocation, index++,
                        options.SessionId, options.UsageParentSessionId, options.UsageRunId));
                    attempts.Add(attempt);
                });
                var result = await client.CompleteSimpleAsync(model, new ProviderContext("private-prompt", []), options);
                if (completeRoute.HasValue)
                {
                    var cached = invocation == Call.Retried ? retryRead : 400;
                    result.Usage.CacheRead.ShouldBe(route == Endpoint.Completions ? cached - 100 : cached);
                }
            }
            await InvokeAsync(Call.Retried, root);
            if (completeRoute.HasValue)
            {
                // Same session, run and purpose, but two distinct client calls, not another retry.
                await InvokeAsync(Call.Failure, root);
                await InvokeAsync(Call.Success, root);
            }
            await InvokeAsync(Call.Compaction, root with { UsagePurpose = ProviderUsagePurpose.Compaction });
            await InvokeAsync(Call.Delegated, delegated);
            attempts.Count.ShouldBe(completeRoute.HasValue ? 6 : 4);
            foreach (var attempt in attempts)
                (await store.AppendProviderUsageAsync(attempt)).ShouldBe(ProviderUsageWriteResult.Stored);

            var reopened = fixture.CreateStore();
            var parentPage = await reopened.ReadProviderUsageAsync(owner, 10);
            var childPage = await reopened.ReadProviderUsageAsync(child, 10);
            parentPage.Items.Count.ShouldBe(completeRoute.HasValue ? 5 : 3);
            var expected = new List<(ProviderUsagePurpose, ProviderAttemptOutcome)>
            {
                (ProviderUsagePurpose.Compaction, ProviderAttemptOutcome.Succeeded),
                (ProviderUsagePurpose.Foreground, ProviderAttemptOutcome.Succeeded),
                (ProviderUsagePurpose.Foreground, ProviderAttemptOutcome.Failed)
            };
            if (completeRoute.HasValue) expected.AddRange(expected.Skip(1).ToArray());
            parentPage.Items.Select(a => (a.Purpose, a.Outcome)).ShouldBe(expected);
            parentPage.Items.ShouldAllBe(a => a.SessionId == owner.Value && a.RunId == root.UsageRunId && a.ParentSessionId == null);
            var worker = childPage.Items.ShouldHaveSingleItem();
            worker.SessionId.ShouldBe(child.Value);
            worker.ParentSessionId.ShouldBe(owner.Value);
            worker.RunId.ShouldBe(delegated.UsageRunId);
            worker.Purpose.ShouldBe(ProviderUsagePurpose.Delegated);
            worker.Outcome.ShouldBe(ProviderAttemptOutcome.Succeeded);
            var saved = parentPage.Items.Concat(childPage.Items).ToArray();
            saved.ShouldAllBe(a => a.Provider == Provider && a.ModelId == Model);
            saved.Select(a => a.AttemptId).ShouldBe(attempts.Select(a => a.AttemptId), ignoreOrder: true);
            var stored = JsonSerializer.Serialize(saved);
            foreach (var marker in new[] { "private-prompt", "private-key", "private-header", "private-host", "private-answer", "private-response" })
                stored.ShouldNotContain(marker);
            if (round >= WarmupRounds)
            {
                pages.AddRange([parentPage, childPage]);
                dispatches.AddRange(calls);
            }
        }
        return new Evidence(pages, dispatches);
    }

    private sealed class ReplayProvider(int retryRead, Endpoint route, Call invocation, bool complete) : IApiProvider
    {
        public string Api => "replay";

        public LlmStream StreamSimple(LlmModel model, ProviderContext context, SimpleStreamOptions? options = null) =>
            Stream(model, context, options);

        public LlmStream Stream(LlmModel model, ProviderContext context, StreamOptions? options = null)
        {
            var stream = new LlmStream();
            var purpose = options.ShouldNotBeNull().UsagePurpose;
            if (invocation == Call.Retried)
            {
                stream.CaptureUsage(complete ? ParseComplete(model, 0, 400).Reported : Parse(model, 100, 0, 40).Reported);
                stream.BeginRetry();
            }
            var failed = invocation == Call.Failure;
            var usage = complete ? ParseComplete(model, failed ? 0 : purpose == ProviderUsagePurpose.Foreground ? 10 : 5,
                invocation == Call.Retried ? retryRead : 400) : purpose switch
            {
                ProviderUsagePurpose.Foreground => Parse(model, 100, 10, retryRead),
                ProviderUsagePurpose.Compaction => Parse(model, 60, 5, null),
                ProviderUsagePurpose.Delegated => Parse(model, 40, 5, 0),
                _ => throw new InvalidOperationException()
            };
            stream.End(new AssistantMessage([new TextContent("private-answer")], Api, model.Provider,
                model.Id, usage, failed ? StopReason.Error : StopReason.Stop, null, "private-response", 1));
            return stream;
        }

        private Usage ParseComplete(LlmModel model, int tokens, int cached) => route switch
        {
            Endpoint.Completions => JsonSerializer.SerializeToElement(new
            {
                prompt_tokens = 1000, completion_tokens = tokens,
                prompt_tokens_details = new { cached_tokens = cached, cache_write_tokens = 100 }
            }).ParseUsage(Usage.Empty(), model),
            Endpoint.Responses => JsonSerializer.SerializeToElement(new
            {
                input_tokens = 1000, output_tokens = tokens,
                input_tokens_details = new { cached_tokens = cached, cache_write_tokens = 100 }
            }).ParseUsage(model),
            Endpoint.Messages => JsonSerializer.SerializeToElement(new
            {
                input_tokens = 900 - cached, output_tokens = tokens,
                cache_read_input_tokens = cached, cache_creation_input_tokens = 100
            }).Messages(Usage.Empty()),
            _ => throw new InvalidOperationException()
        };

        private static Usage Parse(LlmModel model, int input, int outputTokens, int? read)
        {
            var element = JsonSerializer.SerializeToElement(new
            {
                input_tokens = input, output_tokens = outputTokens, input_tokens_details = new { cached_tokens = read }
            });
            return element.ParseUsage(model);
        }
    }

    private sealed record Pair(Report Before, Report After);

    private static Pair? Compare(Evidence before, Evidence after)
    {
        if (before.Dispatches.Count == 0 || before.Dispatches.Select(d => d.AttemptId)
            .Intersect(after.Dispatches.Select(d => d.AttemptId)).Any()) return null;
        var route = before.Dispatches[0].Route;
        if (!Complete(before, route) || !Complete(after, route)) return null;
        return new Pair(before.Diagnostics(), after.Diagnostics());
    }

    // Both sides must match the same fixed workload, not just have equal row counts.
    private static bool Complete(Evidence evidence, Endpoint route)
    {
        if (evidence.Pages.Count != MeasuredRounds * 2 || evidence.Pages.Any(p => p.IsIncomplete ||
            p.NextCursor != null || p.LostCount != 0 || p.EvictedCount != 0 || p.Items.Count == 0)) return false;
        var rows = new Dictionary<Guid, ProviderAttemptUsage>();
        foreach (var row in evidence.Pages.SelectMany(p => p.Items))
        {
            if (!rows.TryAdd(row.AttemptId, row) || row.Provider != Provider || row.ModelId != Model ||
                row.Reported is not { CacheWrite: >= 0 } usage || ReadTokens(route, usage) is null) return false;
        }
        var expected = new HashSet<(int Round, Call Invocation, int Index)>();
        for (var round = WarmupRounds; round < WarmupRounds + MeasuredRounds; round++)
        {
            foreach (var call in Enum.GetValues<Call>()) expected.Add((round, call, 0));
            expected.Add((round, Call.Retried, 1));
        }
        var invocations = evidence.Dispatches.GroupBy(d => d.InvocationId).ToArray();
        if (invocations.Length != MeasuredRounds * Enum.GetValues<Call>().Length || invocations.Any(group =>
            group.Key == Guid.Empty || group.Select(d => (d.Round, d.Invocation)).Distinct().Count() != 1)) return false;
        foreach (var d in evidence.Dispatches)
        {
            if (d.Route != route || !expected.Remove((d.Round, d.Invocation, d.Index)) ||
                !rows.Remove(d.AttemptId, out var row) || row.SessionId != d.Owner || row.ParentSessionId != d.Parent ||
                row.RunId != d.Run || d.Run != $"run-{d.Round * 2 + (d.Invocation == Call.Delegated ? 2 : 1)}") return false;
            var purpose = d.Invocation switch
            {
                Call.Compaction => ProviderUsagePurpose.Compaction,
                Call.Delegated => ProviderUsagePurpose.Delegated,
                _ => ProviderUsagePurpose.Foreground
            };
            var failed = d.Invocation == Call.Failure || (d.Invocation == Call.Retried && d.Index == 0);
            if (row.Purpose != purpose || row.Outcome != (failed ? ProviderAttemptOutcome.Failed : ProviderAttemptOutcome.Succeeded))
                return false;
        }
        return rows.Count == 0 && expected.Count == 0;
    }

    private static int? ReadTokens(Endpoint route, ReportedUsage? usage)
    {
        if (usage is not { PromptTokens: > 0, Output: >= 0, CacheRead: int cached } || cached < 0 ||
            usage.CacheWrite < 0 || usage.Reasoning < 0 || usage.TotalTokens < 0) return null;
        return route switch
        {
            Endpoint.Completions when usage.InputIncludesCache && usage.CacheWrite is int writes &&
                writes <= cached && cached <= usage.Input => cached - writes,
            Endpoint.Responses when usage.InputIncludesCache && (long)cached + (usage.CacheWrite ?? 0) <= usage.Input => cached,
            Endpoint.Messages when !usage.InputIncludesCache && usage.CacheWrite.HasValue => cached,
            _ => null
        };
    }

    private sealed record Counts(int Attempts, long? Prompt, long? Output);
    private sealed record Report(Counts All, Counts FailedForeground, Counts Retry, Counts IndependentSuccess,
        Counts Compaction, Counts Delegated,
        int CacheKnownAttempts, long CacheKnownPrompt, long? CacheRead, decimal? CacheReadRatio,
        long? CacheWrite, long? ProviderTotal, bool Incomplete, long Lost, long Evicted);

    private static Report Summarize(IReadOnlyList<ProviderUsagePage> pages, IReadOnlyList<Dispatch>? dispatches = null)
    {
        pages.ShouldAllBe(p => p.NextCursor == null);
        var rows = pages.SelectMany(p => p.Items).ToArray();
        rows.Select(a => a.AttemptId).ShouldBeUnique();
        var byAttempt = (dispatches ?? []).ToDictionary(d => d.AttemptId);
        var known = rows.Select(a => (Row: a, Reads: ReadTokens(byAttempt.GetValueOrDefault(a.AttemptId)?.Route
            ?? Endpoint.Unknown, a.Reported))).Where(x => x.Reads.HasValue).ToArray();
        var denominator = Sum(known.Select(x => x.Row).ToArray(), u => u.PromptTokens) ?? 0;
        long? read = known.Length == 0 ? null : known.Sum(x => (long)x.Reads.GetValueOrDefault());
        // The observer index restarts for each client invocation, regardless of ledger order.
        var retries = byAttempt.Values.GroupBy(d => d.InvocationId)
            .Where(group => group.Any(d => d.Index == 0))
            .SelectMany(group => group.Where(d => d.Index > 0)).Select(d => d.AttemptId).ToHashSet();
        var foreground = rows.Where(a => a.Purpose == ProviderUsagePurpose.Foreground).ToArray();
        return new Report(Count(rows),
            Count(foreground.Where(a => a.Outcome == ProviderAttemptOutcome.Failed)),
            Count(foreground.Where(a => a.Outcome == ProviderAttemptOutcome.Succeeded && retries.Contains(a.AttemptId))),
            Count(foreground.Where(a => a.Outcome == ProviderAttemptOutcome.Succeeded &&
                byAttempt.TryGetValue(a.AttemptId, out var dispatch) && dispatch.Index == 0)),
            Count(rows.Where(a => a.Purpose == ProviderUsagePurpose.Compaction)),
            Count(rows.Where(a => a.Purpose == ProviderUsagePurpose.Delegated)),
            known.Length, denominator, read, denominator > 0 ? (decimal?)read / denominator : null,
            Sum(rows, u => u.CacheWrite), Sum(rows, u => u.TotalTokens),
            pages.Any(p => p.IsIncomplete), pages.Sum(p => p.LostCount), pages.Sum(p => p.EvictedCount));
    }

    private static Counts Count(IEnumerable<ProviderAttemptUsage> attempts)
    {
        var rows = attempts.ToArray();
        return new Counts(rows.Length, Sum(rows, u => u.PromptTokens), Sum(rows, u => u.Output));
    }

    private static long? Sum(ProviderAttemptUsage[] rows, Func<ReportedUsage, int?> counter)
    {
        if (rows.Length == 0) return null;
        long total = 0;
        foreach (var row in rows)
        {
            if (row.Reported is not { } usage || counter(usage) is not int value) return null;
            total += value;
        }
        return total;
    }
}
