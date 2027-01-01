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

/// <summary>Matched synthetic workload; the report is derived only from reopened session ledgers.</summary>
public sealed class ProviderUsageReportTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReadProviderUsageAsync_MatchedRounds_ReportsOnlyAttributedMeasurements()
    {
        using var fixture = new SqliteSessionStoreTests.StoreFixture();
        var before = await ReplayAsync(fixture, "private-before", retryRead: 20);
        var after = await ReplayAsync(fixture, "private-after", retryRead: 80);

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

        var json = JsonSerializer.Serialize(new { Synthetic = true, Workload, Before = before, After = after });
        foreach (var marker in new[] { "private-", "run-", "SessionId", "AttemptId", "RecordedAt", "Cost", "ApiKey" })
            json.ShouldNotContain(marker);
        output.WriteLine(json);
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

    private static async Task<Report> ReplayAsync(SqliteSessionStoreTests.StoreFixture fixture, string prefix, int retryRead)
    {
        var store = fixture.CreateStore();
        var attempts = new List<ProviderAttemptUsage>();
        var providers = new ApiProviderRegistry();
        providers.Register(new ReplayProvider(retryRead));
        var client = new LlmClient(providers, new ModelRegistry(), attempts.Add);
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
            attempts.Clear();
            foreach (var options in new[] { root, root with { UsagePurpose = ProviderUsagePurpose.Compaction }, delegated })
                await client.CompleteSimpleAsync(model, new ProviderContext("private-prompt", []), options);
            attempts.Count.ShouldBe(4);
            foreach (var attempt in attempts)
                (await store.AppendProviderUsageAsync(attempt)).ShouldBe(ProviderUsageWriteResult.Stored);

            var reopened = fixture.CreateStore();
            var parentPage = await reopened.ReadProviderUsageAsync(owner, 10);
            var childPage = await reopened.ReadProviderUsageAsync(child, 10);
            parentPage.Items.Count.ShouldBe(3);
            parentPage.Items.Select(a => (a.Purpose, a.Outcome)).ShouldBe(new[]
            {
                (ProviderUsagePurpose.Compaction, ProviderAttemptOutcome.Succeeded),
                (ProviderUsagePurpose.Foreground, ProviderAttemptOutcome.Succeeded),
                (ProviderUsagePurpose.Foreground, ProviderAttemptOutcome.Failed)
            });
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
            if (round >= WarmupRounds) pages.AddRange([parentPage, childPage]);
        }
        return Summarize(pages);
    }

    private sealed class ReplayProvider(int retryRead) : IApiProvider
    {
        public string Api => "replay";

        public LlmStream StreamSimple(LlmModel model, ProviderContext context, SimpleStreamOptions? options = null) =>
            Stream(model, context, options);

        public LlmStream Stream(LlmModel model, ProviderContext context, StreamOptions? options = null)
        {
            var stream = new LlmStream();
            var purpose = options.ShouldNotBeNull().UsagePurpose;
            if (purpose == ProviderUsagePurpose.Foreground)
            {
                stream.CaptureUsage(Parse(model, 100, 0, 40).Reported);
                stream.BeginRetry();
            }
            var usage = purpose switch
            {
                ProviderUsagePurpose.Foreground => Parse(model, 100, 10, retryRead),
                ProviderUsagePurpose.Compaction => Parse(model, 60, 5, null),
                ProviderUsagePurpose.Delegated => Parse(model, 40, 5, 0),
                _ => throw new InvalidOperationException()
            };
            stream.End(new AssistantMessage([new TextContent("private-answer")], Api, model.Provider,
                model.Id, usage, StopReason.Stop, null, "private-response", 1));
            return stream;
        }

        private static Usage Parse(LlmModel model, int input, int outputTokens, int? read)
        {
            var element = JsonSerializer.SerializeToElement(new
            {
                input_tokens = input, output_tokens = outputTokens, input_tokens_details = new { cached_tokens = read }
            });
            return element.ParseUsage(model);
        }
    }

    private sealed record Counts(int Attempts, long? Prompt, long? Output);
    private sealed record Report(Counts All, Counts FailedForeground, Counts Retry, Counts Compaction, Counts Delegated,
        int CacheKnownAttempts, long CacheKnownPrompt, long? CacheRead, decimal? CacheReadRatio,
        long? CacheWrite, long? ProviderTotal, bool Incomplete, long Lost, long Evicted);

    private static Report Summarize(IReadOnlyList<ProviderUsagePage> pages)
    {
        pages.ShouldAllBe(p => p.NextCursor == null);
        var rows = pages.SelectMany(p => p.Items).ToArray();
        rows.Select(a => a.AttemptId).ShouldBeUnique();
        var known = rows.Where(a => a.Reported is { PromptTokens: > 0, CacheRead: >= 0 }).ToArray();
        var denominator = Sum(known, u => u.PromptTokens) ?? 0;
        var read = Sum(known, u => u.CacheRead);
        // This script dispatches exactly one replacement for each failed foreground call.
        var foreground = rows.Where(a => a.Purpose == ProviderUsagePurpose.Foreground).ToArray();
        return new Report(Count(rows),
            Count(foreground.Where(a => a.Outcome == ProviderAttemptOutcome.Failed)),
            Count(foreground.Where(a => a.Outcome == ProviderAttemptOutcome.Succeeded)),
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
