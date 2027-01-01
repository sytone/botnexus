using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Security;
using BotNexus.Gateway.Sessions;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Streaming;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BotNexus.Gateway.Tests.Sessions;

/// <summary>
/// Tests for the compaction resilience changes (PR 2): summary-model fallback and the time-based
/// circuit breaker that auto-resets after a cooldown instead of staying open until gateway restart.
/// </summary>
public sealed class LlmSessionCompactorResilienceTests
{
    // Primary model (e.g. the session's opus) that 421s on the compaction call.
    private static readonly LlmModel PrimaryModel = new(
        Id: "primary-model", Name: "Primary", Api: "primary-api", Provider: "primary-provider",
        BaseUrl: "https://primary.example.com", Reasoning: false, Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0), ContextWindow: 32000, MaxTokens: 4096);

    // A second registered model used as a fallback candidate after the primary fails.
    private static readonly LlmModel FallbackModel = new(
        Id: "claude-haiku-4.5", Name: "Haiku", Api: "fallback-api", Provider: "fallback-provider",
        BaseUrl: "https://fallback.example.com", Reasoning: false, Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0), ContextWindow: 32000, MaxTokens: 4096);

    // ── Model fallback ────────────────────────────────────────────────────────

    [Fact]
    public async Task CompactAsync_PrimaryModel421_FallsBackToSecondModel_AndSucceeds()
    {
        var session = CreateLargeSession(300);

        // Primary returns an error (simulating HTTP 421 surfaced as StopReason.Error).
        // Fallback (claude-haiku-4.5) returns a real summary.
        var compactor = CreateCompactorWithModels(
            (PrimaryModel, ErrorStream),
            (FallbackModel, () => SuccessStream("fallback summary")));

        var options = new CompactionOptions
        {
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.01,
            PreservedTurns = 2,
            MaxSummaryChars = 5000,
            SummarizationModel = PrimaryModel.Id,
            SummarizationProvider = PrimaryModel.Provider
        };

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        result.Summary.ShouldContain("fallback summary");
    }

    [Fact]
    public async Task CompactAsync_AllModelsFail_AbortsWithoutMutatingHistory()
    {
        var session = CreateLargeSession(300);
        var before = session.GetHistorySnapshot().Count;

        // Both primary and fallback error out.
        var compactor = CreateCompactorWithModels(
            (PrimaryModel, ErrorStream),
            (FallbackModel, ErrorStream));

        var options = new CompactionOptions
        {
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.01,
            PreservedTurns = 2,
            MaxSummaryChars = 5000,
            SummarizationModel = PrimaryModel.Id,
            SummarizationProvider = PrimaryModel.Provider
        };

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeFalse();
        // History must be untouched when every candidate fails.
        session.GetHistorySnapshot().Count.ShouldBe(before);
    }

    [Fact]
    public void BuildCandidateModels_PutsPrimaryFirst_ThenDedupedFallbacks()
    {
        var compactor = CreateCompactorWithModels(
            (PrimaryModel, ErrorStream),
            (FallbackModel, () => SuccessStream("x")));

        var candidates = compactor.BuildCandidateModels(PrimaryModel.Id, PrimaryModel.Provider);

        candidates.Count.ShouldBe(2);
        candidates[0].Id.ShouldBe(PrimaryModel.Id);       // requested model first
        candidates[1].Id.ShouldBe(FallbackModel.Id);      // default-waterfall fallback next
    }

    [Fact]
    public void BuildCandidateModels_PrimaryAlsoInDefaults_IsNotDuplicated()
    {
        // When the primary IS a default model, it must appear exactly once.
        var compactor = CreateCompactorWithModels(
            (FallbackModel, () => SuccessStream("x")));

        var candidates = compactor.BuildCandidateModels(FallbackModel.Id, FallbackModel.Provider);

        candidates.Count.ShouldBe(1);
        candidates[0].Id.ShouldBe(FallbackModel.Id);
    }

    // ── #5314: non-transient failures and ineligible candidates ─────────────────

    private static LlmModel Model(string id, string provider, string api, int contextWindow = 32000) => new(
        Id: id, Name: id, Api: api, Provider: provider,
        BaseUrl: "https://" + provider + ".example.com", Reasoning: false, Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0), ContextWindow: contextWindow, MaxTokens: 4096);

    private static CompactionOptions FallbackOptions(LlmModel primary) => new()
    {
        ContextWindowTokens = 100,
        TokenThresholdRatio = 0.01,
        PreservedTurns = 2,
        MaxSummaryChars = 5000,
        SummarizationModel = primary.Id,
        SummarizationProvider = primary.Provider
    };

    [Theory]
    [InlineData("HTTP 402: quota_exceeded: You have exceeded your monthly quota")]
    [InlineData("Authentication failed for provider 'a-provider' (HTTP 401): the provider rejected your credentials")]
    public async Task CompactAsync_QuotaExceeded_StopsTryingTheSameProviderInstance(string error)
    {
        var calls = new List<string>();
        var quota = Model("quota-model", "a-provider", "a-api");
        var sameQuota = Model("same-quota-model", "a-provider", "a-api");
        var other = Model("other-model", "b-provider", "b-api");
        var compactor = CreateCompactorWithModels(
            (quota, Tracked(calls, quota, () => ErrorStream(error))),
            (sameQuota, Tracked(calls, sameQuota, () => SuccessStream("must not run"))),
            (other, Tracked(calls, other, () => SuccessStream("other summary"))));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(quota));

        result.Succeeded.ShouldBeTrue();
        result.Summary.ShouldContain("other summary");
        calls.ShouldBe([quota.Id, other.Id]);
    }

    [Theory]
    [InlineData("HTTP 400: model_not_supported")]
    [InlineData("HTTP 400: model_deprecated")]
    [InlineData("HTTP 400: model_not_available_for_integrator")]
    public async Task CompactAsync_UnavailableModel_SkipsOnlyThatCandidate(string error)
    {
        var calls = new List<string>();
        var unavailable = Model("unavailable-model", "a-provider", "a-api");
        var sibling = Model("sibling-model", "a-provider", "a-api");
        var compactor = CreateCompactorWithModels(
            (unavailable, Tracked(calls, unavailable, () => ErrorStream(error))),
            (sibling, Tracked(calls, sibling, () => SuccessStream("sibling summary"))));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(unavailable));

        result.Succeeded.ShouldBeTrue();
        calls.ShouldBe([unavailable.Id, sibling.Id]);
    }

    [Fact]
    public async Task CompactAsync_ContextWindowTooSmallForPrompt_IsNeverTried()
    {
        var calls = new List<string>();
        var tiny = Model("tiny-model", "a-provider", "a-api", contextWindow: 100);
        var large = Model("large-model", "a-provider", "a-api");
        var compactor = CreateCompactorWithModels(
            (tiny, Tracked(calls, tiny, () => SuccessStream("must not run"))),
            (large, Tracked(calls, large, () => SuccessStream("large summary"))));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(tiny));

        result.Succeeded.ShouldBeTrue();
        calls.ShouldBe([large.Id]);
    }

    [Fact]
    public async Task CompactAsync_PromptFitsButOutputBudgetDoesNot_IsNeverTried()
    {
        var calls = new List<string>();
        // The prompt fits 32k on its own (the default candidate below takes it), but not with a 32k output budget.
        var budget = Model("budget-model", "a-provider", "a-api") with { MaxTokens = 32000 };
        var other = Model("other-model", "b-provider", "b-api");
        var compactor = CreateCompactorWithModels(
            (budget, Tracked(calls, budget, () => SuccessStream("must not run"))),
            (other, Tracked(calls, other, () => SuccessStream("other summary"))));
        var options = FallbackOptions(budget) with { MaxSummaryChars = 32000 };

        var result = await compactor.CompactAsync(CreateLargeSession(300), options);

        result.Succeeded.ShouldBeTrue();
        calls.ShouldBe([other.Id]);
    }

    [Fact]
    public async Task CompactAsync_ProviderPreparationException_FallsThroughToNextCandidate()
    {
        var calls = new List<string>();
        var unprepared = Model("unprepared-model", "a-provider", "a-api");
        var next = Model("next-model", "b-provider", "b-api");
        var compactor = CreateCompactorWithModels(
            (unprepared, Tracked(calls, unprepared, () => throw new ProviderPreparationException())),
            (next, Tracked(calls, next, () => SuccessStream("next summary"))));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(unprepared));

        result.Succeeded.ShouldBeTrue();
        result.Summary.ShouldContain("next summary");
        calls.ShouldBe([unprepared.Id, next.Id]);
    }

    [Fact]
    public void BuildCandidateModels_ExcludesModelsThatRequirePreparedInvocation()
    {
        var fusion = Model("fusion-model", "a-provider", "fusion-api");
        var plain = Model("plain-model", "b-provider", "b-api");
        var providers = new ApiProviderRegistry();
        var models = new ModelRegistry();
        models.Register(fusion.Provider, fusion);
        models.Register(plain.Provider, plain);
        var selecting = new Mock<IApiProvider>();
        selecting.SetupGet(p => p.Api).Returns(fusion.Api);
        selecting.As<IProviderModelResolver>();
        providers.Register(selecting.Object);
        var direct = new Mock<IApiProvider>();
        direct.SetupGet(p => p.Api).Returns(plain.Api);
        providers.Register(direct.Object);
        var compactor = new LlmSessionCompactor(new LlmClient(providers, models), NullLogger<LlmSessionCompactor>.Instance);

        var candidates = compactor.BuildCandidateModels(null, fusion.Provider);

        candidates.Select(model => model.Id).ShouldBe([plain.Id]);
    }

    [Theory]
    [InlineData(StopReason.Error)]
    [InlineData(StopReason.Aborted)]
    [InlineData(StopReason.Refusal)]
    [InlineData(StopReason.Sensitive)]
    public async Task CompactAsync_FailedStreamWithPartialText_FallsThroughToNextCandidate(StopReason stopReason)
    {
        var calls = new List<string>();
        var partial = Model("partial-model", "a-provider", "a-api");
        var next = Model("next-model", "b-provider", "b-api");
        var compactor = CreateCompactorWithModels(
            (partial, Tracked(calls, partial, () => ErrorStream("stream reset", "truncated summ", stopReason))),
            (next, Tracked(calls, next, () => SuccessStream("next summary"))));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(partial));

        result.Succeeded.ShouldBeTrue();
        result.Summary.ShouldContain("next summary");
        result.Summary.ShouldNotContain("truncated summ");
        calls.ShouldBe([partial.Id, next.Id]);
    }

    [Fact]
    public async Task CompactAsync_AllCandidatesFail_ReportsEachCandidatesReason()
    {
        var quota = Model("quota-model", "a-provider", "a-api");
        var unsupported = Model("unsupported-model", "b-provider", "b-api");
        var logger = new ListLogger();
        var compactor = CreateCompactorWithModels(
            logger,
            (quota, () => ErrorStream("HTTP 402: quota_exceeded")),
            (unsupported, () => ErrorStream("HTTP 400: model_not_supported")));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(quota));

        result.SkipReason.ShouldBe(CompactionSkipReason.SummarizationFailed);
        var failure = logger.Messages
            .Where(message => message.Contains("summarization failed", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        failure.ShouldContain("quota-model");
        failure.ShouldContain("quota_exceeded");
        failure.ShouldContain("unsupported-model");
        failure.ShouldContain("model_not_supported");
    }

    [Fact]
    public async Task CompactAsync_OnlyProviderIdleStalls_KeepsTheEmptySummaryOutcome()
    {
        var stalled = Model("stalled-model", "a-provider", "a-api");
        var compactor = CreateCompactorWithModels(
            (stalled, () => ErrorStream("HTTP response body stalled for 30000ms with no further bytes (received 12 bytes).")));

        var result = await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(stalled));

        result.SkipReason.ShouldBe(CompactionSkipReason.EmptySummary);
    }

    [Fact]
    public async Task CompactAsync_AllCandidatesFail_SanitisesModelIdentifiersInTheFailure()
    {
        var hostile = Model("evil\n\u001b[31mmodel", "a-provider", "a-api");
        var logger = new ListLogger();
        var compactor = CreateCompactorWithModels(logger, (hostile, () => ErrorStream("HTTP 400: model_not_supported")));

        await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(hostile));

        var failure = logger.Messages
            .Where(message => message.Contains("summarization failed", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        failure.ShouldNotContain("\u001b");
        failure.ShouldNotContain("\n");
    }

    [Fact]
    public async Task CompactAsync_AllCandidatesFail_RedactsACredentialSplitByAFormatCharacter()
    {
        const string token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        var model = Model("leaky-model", "a-provider", "a-api");
        var logger = new ListLogger();
        var compactor = CreateCompactorWithModels(
            logger, new SecretRedactor(),
            (model, () => ErrorStream("HTTP 400: model_not_supported for ghp_\u200B" + token[4..])));

        await compactor.CompactAsync(CreateLargeSession(300), FallbackOptions(model));

        logger.Messages.ShouldNotBeEmpty();
        logger.Messages.ShouldAllBe(message => !message.Contains(token));
    }

    private static Func<LlmStream> Tracked(List<string> calls, LlmModel model, Func<LlmStream> factory) => () =>
    {
        calls.Add(model.Id);
        return factory();
    };

    // ── Time-based circuit breaker ──────────────────────────────────────────────

    [Fact]
    public async Task CircuitBreaker_OpensAfterMaxFailures_WithinCooldown()
    {
        var session = CreateLargeSession(300);
        var compactor = CreateCompactorWithModels((PrimaryModel, ErrorStream));
        var options = BreakerOptions(cooldownSeconds: 600);

        for (var i = 0; i < LlmSessionCompactor.MaxConsecutiveFailures; i++)
            (await compactor.CompactAsync(session, options)).Succeeded.ShouldBeFalse();

        // Breaker open: short-circuits without snapshotting (EntriesPreserved == 0).
        var blocked = await compactor.CompactAsync(session, options);
        blocked.Succeeded.ShouldBeFalse();
        blocked.EntriesPreserved.ShouldBe(0);
    }

    [Fact]
    public async Task CircuitBreaker_AutoResets_AfterCooldownElapses()
    {
        var session = CreateLargeSession(300);
        var compactor = CreateCompactorWithModels((PrimaryModel, ErrorStream));

        // 1-second cooldown so the test can deterministically cross it with a short real delay.
        var options = BreakerOptions(cooldownSeconds: 1);

        // Trip the breaker.
        for (var i = 0; i < LlmSessionCompactor.MaxConsecutiveFailures; i++)
            await compactor.CompactAsync(session, options);

        // Immediately after tripping, the breaker is open → short-circuit (EntriesPreserved == 0).
        var whileOpen = await compactor.CompactAsync(session, options);
        whileOpen.EntriesPreserved.ShouldBe(0);

        // Wait out the cooldown, then it should attempt again (no longer short-circuits): the LLM
        // call runs, fails (empty), and the result snapshots the history → EntriesPreserved > 0.
        await Task.Delay(TimeSpan.FromMilliseconds(1200));

        var afterCooldown = await compactor.CompactAsync(session, options);
        afterCooldown.Succeeded.ShouldBeFalse();        // still failing (model still errors)
        afterCooldown.EntriesPreserved.ShouldBeGreaterThan(0); // but it DID attempt (didn't short-circuit)
    }

    [Fact]
    public async Task CircuitBreaker_CooldownZeroOrNegative_FallsBackToDefault_StaysOpen()
    {
        var session = CreateLargeSession(300);
        var compactor = CreateCompactorWithModels((PrimaryModel, ErrorStream));
        // Invalid cooldown (0) must fall back to the 600s default → breaker stays open in-test.
        var options = BreakerOptions(cooldownSeconds: 0);

        for (var i = 0; i < LlmSessionCompactor.MaxConsecutiveFailures; i++)
            await compactor.CompactAsync(session, options);

        var blocked = await compactor.CompactAsync(session, options);
        blocked.EntriesPreserved.ShouldBe(0); // short-circuited → default cooldown applied, not 0
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private static CompactionOptions BreakerOptions(int cooldownSeconds) => new()
    {
        ContextWindowTokens = 100,
        TokenThresholdRatio = 0.01,
        PreservedTurns = 2,
        MaxSummaryChars = 5000,
        SummarizationModel = PrimaryModel.Id,
        SummarizationProvider = PrimaryModel.Provider,
        CircuitBreakerCooldownSeconds = cooldownSeconds
    };

    private static LlmStream SuccessStream(string summary)
    {
        var stream = new LlmStream();
        var completion = new AssistantMessage(
            Content: [new TextContent(summary)],
            Api: "any", Provider: "any", ModelId: "any",
            Usage: Usage.Empty(), StopReason: StopReason.Stop,
            ErrorMessage: null, ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        stream.Push(new DoneEvent(StopReason.Stop, completion));
        stream.End(completion);
        return stream;
    }

    // Simulates the HTTP 421 path: empty content + StopReason.Error + an error message, exactly as
    // the provider surfaces a failed response into the stream result.
    private static LlmStream ErrorStream() => ErrorStream("HTTP 421: Misdirected Request");

    private static LlmStream ErrorStream(string errorMessage, string? partialText = null, StopReason stopReason = StopReason.Error)
    {
        var stream = new LlmStream();
        var completion = new AssistantMessage(
            Content: partialText is null ? [] : [new TextContent(partialText)],
            Api: "any", Provider: "any", ModelId: "any",
            Usage: Usage.Empty(), StopReason: stopReason,
            ErrorMessage: errorMessage, ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        stream.Push(new ErrorEvent(stopReason, completion));
        stream.End(completion);
        return stream;
    }

    /// <summary>
    /// Builds a compactor whose LLM client routes each registered model to its own scripted stream
    /// factory, so per-model success/failure can be controlled for fallback tests.
    /// </summary>
    private static LlmSessionCompactor CreateCompactorWithModels(
        params (LlmModel model, Func<LlmStream> streamFactory)[] modelStreams)
        => CreateCompactorWithModels(NullLogger<LlmSessionCompactor>.Instance, modelStreams);

    private static LlmSessionCompactor CreateCompactorWithModels(
        ILogger<LlmSessionCompactor> logger,
        params (LlmModel model, Func<LlmStream> streamFactory)[] modelStreams)
        => CreateCompactorWithModels(logger, null, modelStreams);

    private static LlmSessionCompactor CreateCompactorWithModels(
        ILogger<LlmSessionCompactor> logger,
        ISecretRedactor? redactor,
        params (LlmModel model, Func<LlmStream> streamFactory)[] modelStreams)
    {
        var providers = new ApiProviderRegistry();
        var models = new ModelRegistry();

        // Group by Api so each provider mock answers for all models sharing its Api id.
        foreach (var group in modelStreams.GroupBy(m => m.model.Api))
        {
            var byModelId = group.ToDictionary(
                m => m.model.Id, m => m.streamFactory, StringComparer.OrdinalIgnoreCase);

            foreach (var (model, _) in group)
                models.Register(model.Provider, model);

            var provider = new Mock<IApiProvider>();
            provider.SetupGet(p => p.Api).Returns(group.Key);
            provider.Setup(p => p.StreamSimple(
                    It.IsAny<LlmModel>(), It.IsAny<ProviderContext>(), It.IsAny<SimpleStreamOptions?>()))
                .Returns((LlmModel m, ProviderContext _, SimpleStreamOptions? _) =>
                    byModelId.TryGetValue(m.Id, out var factory)
                        ? factory()
                        : SuccessStream("unexpected-model"));
            providers.Register(provider.Object);
        }

        var llmClient = new LlmClient(providers, models);
        return new LlmSessionCompactor(llmClient, logger, redactor);
    }

    private sealed class ListLogger : ILogger<LlmSessionCompactor>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private static GatewaySession CreateLargeSession(int entryCount)
    {
        var session = new GatewaySession
        {
            SessionId = SessionId.From(Guid.NewGuid().ToString("N")),
            AgentId = AgentId.From("agent")
        };
        var entries = new List<SessionEntry>();
        for (var i = 0; i < entryCount; i++)
        {
            entries.Add(new SessionEntry
            {
                Role = i % 2 == 0 ? "user" : "assistant",
                Content = $"message {i} " + new string('x', 50)
            });
        }
        session.AddEntries(entries);
        return session;
    }
}
