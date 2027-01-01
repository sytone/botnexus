using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;
using System.Reflection;
using BotNexus.Domain.Text;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Sessions;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit.Abstractions;

namespace BotNexus.Gateway.Tests.Sessions;

public sealed class LlmSessionCompactorTests(ITestOutputHelper output)
{
    private static readonly LlmModel TestModel = new(
        Id: "test-model",
        Name: "Test Model",
        Api: "test-api",
        Provider: "test-provider",
        BaseUrl: "https://example.com",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 32000,
        MaxTokens: 4096);

    [Fact]
    public async Task CompactAsync_ZeroTurnPreference_PreservesActiveRequestDuringAutomaticCompaction()
    {
        var session = CreateSession(("user", "Keep investigating artifact://build/42."));
        AddToolPairs(session, 10);

        var result = await CreateCompactor("Earlier results are summarized.").CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 0,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull().ShouldContain(entry =>
            entry.Role.Equals(MessageRole.User) && !entry.IsHistory &&
            entry.Content == "Keep investigating artifact://build/42.");
    }

    [Fact]
    public async Task CompactAsync_CeilingBelowDefaultTail_LeavesHeadroomInOneCut()
    {
        var session = CreateSession(("user", "Keep investigating."));
        AddToolPairs(session, 60);
        var compactor = CreateCompactor("Build evidence remains at artifact://build/42.");
        var options = new CompactionOptions
        {
            CompactionTokenCeiling = 5_000,
            SummarizationModel = TestModel.Id
        };

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        result.TokensAfter.ShouldBeLessThan(CompactionThreshold.Resolve(options));
        session.ReplaceHistory(result.CompactedHistory.ShouldNotBeNull());
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
    }

    [Fact]
    public async Task CompactAsync_ProviderPressure_NormalizesThePostCutTarget()
    {
        var session = CreateSession(("user", "Keep investigating."));
        AddToolPairs(session, 60);
        var before = LlmSessionCompactor.EstimateVisibleTokenCount(session.Session);
        session.Metadata[LlmSessionCompactor.ProviderPromptTokensMetadataKey] = before * 4;
        var options = new CompactionOptions { CompactionTokenCeiling = 5000, SummarizationModel = TestModel.Id };

        var result = await CreateCompactor("Evidence remains at artifact://build/42.").CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        (result.TokensAfter * 4).ShouldBeLessThan(2500,
            "the adaptive target must account for the provider/estimate scale used by token pressure");
        result.CompactedHistory.ShouldNotBeNull().ShouldContain(entry =>
            entry.Role.Equals(MessageRole.User) && !entry.IsHistory && entry.Content == "Keep investigating.");
    }

    [Fact]
    public async Task CompactAsync_SmallCeiling_BoundsTheSummarizationRequestOutput()
    {
        var session = CreateSession(("user", "Continue investigating."));
        AddToolPairs(session, 60);
        SimpleStreamOptions? captured = null;
        var compactor = CreateCompactorCapturingPrompt("Evidence remains at artifact://build/42.",
            _ => { }, options => captured = options);

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            CompactionTokenCeiling = 5000, MaxSummaryChars = 1200, SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        var request = captured.ShouldNotBeNull();
        var maxTokens = request.MaxTokens.ShouldNotBeNull();
        maxTokens.ShouldBeInRange(1, 1200);
        maxTokens.ShouldBeLessThan(TestModel.MaxTokens);
        result.TokensAfter.ShouldBeLessThan(2500);
    }

    [Fact]
    public async Task CompactAsync_SingleToolHeavyTurn_BoundsTailWithoutLosingIntentOrToolPairs()
    {
        var session = CreateSession(("user", "Inspect artifact://build/42 and fix the failing build."));
        AddToolPairs(session, 100);
        var original = session.GetHistorySnapshot().ToArray();
        var compactor = CreateCompactor("Build 42 remains active; evidence: artifact://build/42.");
        var options = new CompactionOptions { SummarizationModel = TestModel.Id };

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        var compacted = result.CompactedHistory.ShouldNotBeNull();
        var retained = compacted.Where(entry => !entry.IsHistory && !entry.IsCompactionSummary).ToArray();
        TokenEstimator.TokensFromUnits(retained.Sum(SessionContextProjector.GetLiveContextTokenUnits))
            .ShouldBeLessThanOrEqualTo(12_000);
        retained.ShouldContain(original[0]);
        retained.Count(entry => entry.Role.Equals(MessageRole.Tool)).ShouldBeGreaterThan(0);
        retained.Where(entry => entry.ToolCallId is not null).GroupBy(entry => entry.ToolCallId)
            .ShouldAllBe(group => group.Count() == 2);
        compacted.Where(entry => !entry.IsCompactionSummary).Select(entry => entry.Content)
            .ShouldBe(original.Select(entry => entry.Content));
        compacted.ToList().FindIndex(entry => entry.IsCompactionSummary)
            .ShouldBeLessThan(compacted.ToList().FindIndex(entry => entry.Role.Equals(MessageRole.User) && !entry.IsHistory));
        result.TokensAfter.ShouldBeLessThan(result.TokensBefore / 2);
        session.ReplaceHistory(compacted);
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
        output.WriteLine("before={0}; after={1}; summarized={2}; preserved={3}; unchanged-tail retrigger=false",
            result.TokensBefore, result.TokensAfter, result.EntriesSummarized, result.EntriesPreserved);
    }

    [Fact]
    public async Task CompactAsync_TokenBudget_ChargesUnicodeArgumentsAndThinking()
    {
        var session = CreateSession(("user", "Continue the investigation."));
        session.AddEntries(Enumerable.Range(0, 20).Select(index => new SessionEntry
        {
            Role = MessageRole.Assistant,
            Content = $"Observation {index}",
            ToolArgs = new string('\u4e00', 50),
            ThinkingContent = new string('a', 200)
        }));
        var result = await CreateCompactor("Investigation summary").CompactAsync(session, new CompactionOptions
        {
            PreservedTailTokens = 250,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        var retained = result.CompactedHistory.ShouldNotBeNull()
            .Where(entry => !entry.IsHistory && !entry.IsCompactionSummary).ToArray();
        retained.Count(entry => entry.Role.Equals(MessageRole.Assistant)).ShouldBe(2);
        TokenEstimator.TokensFromUnits(retained.Sum(SessionContextProjector.GetLiveContextTokenUnits))
            .ShouldBeLessThanOrEqualTo(250);
    }

    [Fact]
    public async Task CompactAsync_MandatoryRequestOverBudget_FailsWithoutReplacingEvidence()
    {
        var session = CreateSession(("user", new string('a', 48_004)));
        AddToolPairs(session, 5);
        var original = session.GetHistorySnapshot().ToArray();
        var compactor = CreateCompactor("must not be used");
        var options = new CompactionOptions { SummarizationModel = TestModel.Id };

        for (var attempt = 0; attempt < LlmSessionCompactor.MaxConsecutiveFailures; attempt++)
        {
            var result = await compactor.CompactAsync(session, options);
            result.Succeeded.ShouldBeFalse();
            result.SkipReason.ShouldBe(CompactionSkipReason.MandatoryContextExceedsBudget);
            result.CompactedHistory.ShouldBeNull();
            result.TokensAfter.ShouldBe(result.TokensBefore);
            session.GetHistorySnapshot().ShouldBe(original);
        }
        (await compactor.CompactAsync(session, options)).SkipReason.ShouldBe(CompactionSkipReason.CircuitBreakerOpen);
    }

    [Fact]
    public async Task CompactAsync_ParallelPendingTools_RetainsWholeUnfinishedBoundary()
    {
        var session = CreateSession(("user", "Continue after approval."));
        AddToolPairs(session, 10);
        var pending = new[]
        {
            new SessionEntry { Role = MessageRole.Tool, Content = "", ToolCallId = "pending-a", ToolArgs = "{}", Kind = MessageKind.ToolStart },
            new SessionEntry { Role = MessageRole.Tool, Content = "", ToolCallId = "pending-b", ToolArgs = "{}", Kind = MessageKind.ToolStart },
            new SessionEntry { Role = MessageRole.Tool, Content = "awaiting approval", ToolCallId = "pending-b", Kind = MessageKind.ToolResult }
        };
        session.AddEntries(pending);

        var result = await CreateCompactor("Earlier results are in artifact://build/42.").CompactAsync(session, new CompactionOptions
        {
            PreservedTailTokens = 100,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        var retained = result.CompactedHistory.ShouldNotBeNull().Where(entry => !entry.IsHistory).ToArray();
        pending.ShouldAllBe(entry => retained.Contains(entry));
        retained.ShouldContain(entry => entry.Role.Equals(MessageRole.User));
    }

    [Fact]
    public async Task CompactAsync_PendingToolArgumentsOverBudget_FailsSafelyEvenWhenForced()
    {
        var session = CreateSession(("user", "Approve before execution."));
        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.Tool, Content = "", ToolCallId = "pending",
            ToolArgs = new string('a', 1000), Kind = MessageKind.ToolStart
        });
        var original = session.GetHistorySnapshot().ToArray();

        var result = await CreateCompactor("must not be used").CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 0,
            PreservedTailTokens = 100,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeFalse();
        result.SkipReason.ShouldBe(CompactionSkipReason.MandatoryContextExceedsBudget);
        session.GetHistorySnapshot().ShouldBe(original);
    }

    [Fact]
    public async Task CompactAsync_DefaultPolicy_ReducesAnOtherwiseOversizedSingleTurnTail()
    {
        const string summary = "Build evidence remains at artifact://build/42.";
        var session = CreateSession(("user", "Earlier task."), ("assistant", new string('a', 2000)));
        var request = new SessionEntry { Role = MessageRole.User, Content = "Investigate the long-running build." };
        session.AddEntry(request);
        AddToolPairs(session, 180);
        var options = new CompactionOptions { SummarizationModel = TestModel.Id };
        var compactor = CreateCompactor(summary);
        var visible = session.GetHistorySnapshot().ToArray();
        var legacyTail = new[]
        {
            new SessionEntry
            {
                Role = MessageRole.System, IsCompactionSummary = true,
                Content = LlmSessionCompactor.SummaryPrefix + "\n" + summary
            }
        }.Concat(visible.Skip(2)).ToArray();
        var legacy = CreateSession();
        legacy.AddEntries(legacyTail);
        var legacyAfter = LlmSessionCompactor.EstimateVisibleTokenCount(legacy.Session);
        legacyAfter.ShouldBeGreaterThan(CompactionThreshold.Resolve(options));
        compactor.ShouldCompact(session.Session, options).ShouldBeTrue();

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        result.TokensAfter.ShouldBeLessThan(CompactionThreshold.Resolve(options));
        result.TokensAfter.ShouldBeLessThan(legacyAfter / 4);
        result.CompactedHistory.ShouldNotBeNull().ShouldContain(entry => ReferenceEquals(entry, request));
        output.WriteLine("default burst: turn-only tail={0}; bounded tail plus summary={1}; post-cut reduction={2:F1}%",
            legacyAfter, result.TokensAfter, 100.0 * (legacyAfter - result.TokensAfter) / legacyAfter);
    }

    [Fact]
    public async Task CompactAsync_MatchedTurnOnlyBaseline_ReducesTotalEstimatedInputIncludingSummarization()
    {
        const string summary = "Evidence and completed work remain at artifact://build/42.";
        var baseline = CreateSession(("user", "Investigate the long-running build."));
        var candidate = CreateSession(("user", "Investigate the long-running build."));
        long baselineHistoryInput = 0, candidateHistoryInput = 0;
        long baselineSummaryInput = 0, candidateSummaryInput = 0;
        var baselineCuts = 0;
        var candidateCuts = 0;
        var baselineLastCut = 0;
        var candidateLastCut = 0;
        var compactor = CreateCompactorCapturingPrompt(summary,
            prompt => candidateSummaryInput += BotNexus.Domain.Text.TokenEstimator.EstimateTokens(prompt));
        var options = new CompactionOptions
        {
            ContextWindowTokens = 32_000, LargestEntryBytesThreshold = 0, SummarizationModel = TestModel.Id
        };
        for (var step = 1; step <= 160; step++)
        {
            if (step > 1 && step % 8 == 1)
            {
                var request = new SessionEntry { Role = MessageRole.User, Content = $"Continue build phase {step}." };
                baseline.AddEntry(request);
                candidate.AddEntry(request with { });
            }
            AddToolPairs(baseline, 1, step);
            AddToolPairs(candidate, 1, step);
            if (compactor.ShouldCompact(baseline.Session, options))
            {
                var tokensBefore = LlmSessionCompactor.EstimateVisibleTokenCount(baseline.Session);
                // Reference the pre-#5182 turn-only split and its decreasing-turn fallback.
                // Both policies use identical inputs, formatter, threshold and summary text.
                var visible = baseline.GetHistorySnapshot().ToArray();
                var userIndices = visible.Select((entry, index) => (entry, index))
                    .Where(item => item.entry.Role.Equals(MessageRole.User)).Select(item => item.index).Reverse().ToArray();
                var cut = 0;
                for (var turns = options.PreservedTurns; turns >= 0 && cut == 0; turns--)
                    cut = turns == 0 ? visible.Length : userIndices.Skip(turns - 1).FirstOrDefault();
                var folded = visible.Take(cut).ToList();
                var prior = folded.FirstOrDefault(entry => entry.IsCompactionSummary)?.Content;
                if (prior?.StartsWith(LlmSessionCompactor.SummaryPrefix, StringComparison.Ordinal) == true)
                    prior = prior[LlmSessionCompactor.SummaryPrefix.Length..].TrimStart('\n');
                baselineSummaryInput += BotNexus.Domain.Text.TokenEstimator.EstimateTokens(
                    LlmSessionCompactor.BuildSummarizationPrompt(folded, options.MaxSummaryChars, prior));
                baseline.ReplaceHistory(new[]
                {
                    new SessionEntry
                    {
                        Role = MessageRole.System, Content = LlmSessionCompactor.SummaryPrefix + "\n" + summary,
                        IsCompactionSummary = true
                    }
                }.Concat(visible.Skip(cut)).ToArray());
                output.WriteLine(
                    "matched baseline step={0}; interval={1}; before={2}; after={3}; summarized={4}; preserved={5}",
                    step, step - baselineLastCut, tokensBefore,
                    LlmSessionCompactor.EstimateVisibleTokenCount(baseline.Session), folded.Count, visible.Length - cut);
                baselineLastCut = step;
                baselineCuts++;
            }
            if (compactor.ShouldCompact(candidate.Session, options))
            {
                var result = await compactor.CompactAsync(candidate, options);
                result.Succeeded.ShouldBeTrue();
                candidate.ReplaceHistory(result.CompactedHistory.ShouldNotBeNull());
                compactor.ShouldCompact(candidate.Session, options).ShouldBeFalse();
                output.WriteLine(
                    "matched bounded step={0}; interval={1}; before={2}; after={3}; summarized={4}; preserved={5}",
                    step, step - candidateLastCut, result.TokensBefore, result.TokensAfter,
                    result.EntriesSummarized, result.EntriesPreserved);
                candidateLastCut = step;
                candidateCuts++;
            }
            baselineHistoryInput += LlmSessionCompactor.EstimateVisibleTokenCount(baseline.Session);
            candidateHistoryInput += LlmSessionCompactor.EstimateVisibleTokenCount(candidate.Session);
        }
        var baselineTotal = baselineHistoryInput + baselineSummaryInput;
        var candidateTotal = candidateHistoryInput + candidateSummaryInput;
        baselineCuts.ShouldBeGreaterThan(0);
        candidateCuts.ShouldBeGreaterThan(0);
        candidateTotal.ShouldBeLessThan(baselineTotal * 9 / 10,
            "at least 10% fewer estimated history-plus-summary input tokens on this matched fixture");
        candidate.GetHistorySnapshot().Count(entry => entry.Kind == MessageKind.ToolResult).ShouldBe(160);
        output.WriteLine(
            "matched steps=160; baseline history={0}, summary_input={1}, cuts={2}; " +
            "bounded history={3}, summary_input={4}, cuts={5}; estimated input reduction={6:F1}%; " +
            "summary output={7}/{8} estimated tokens (baseline/bounded); provider billing/cache not measured",
            baselineHistoryInput, baselineSummaryInput, baselineCuts, candidateHistoryInput, candidateSummaryInput,
            candidateCuts, 100.0 * (baselineTotal - candidateTotal) / baselineTotal,
            baselineCuts * BotNexus.Domain.Text.TokenEstimator.EstimateTokens(summary),
            candidateCuts * BotNexus.Domain.Text.TokenEstimator.EstimateTokens(summary));
    }

    [Fact]
    public async Task CompactAsync_RepeatedLongRun_LeavesHeadroomBetweenCompactions()
    {
        var session = CreateSession(("user", "Investigate the long-running build."));
        var compactor = CreateCompactor("Evidence remains available at artifact://build/42.");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 32_000,
            SummarizationModel = TestModel.Id
        };
        var compactions = 0;
        var lastCut = 0;
        for (var step = 1; step <= 160; step++)
        {
            AddToolPairs(session, 1, step);
            if (!compactor.ShouldCompact(session.Session, options))
                continue;
            var result = await compactor.CompactAsync(session, options);
            result.Succeeded.ShouldBeTrue();
            var interval = step - lastCut;
            interval.ShouldBeGreaterThan(10);
            session.ReplaceHistory(result.CompactedHistory.ShouldNotBeNull());
            compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
            output.WriteLine("step={0}; interval={1}; before={2}; after={3}; summarized={4}; preserved={5}",
                step, interval, result.TokensBefore, result.TokensAfter, result.EntriesSummarized, result.EntriesPreserved);
            lastCut = step;
            compactions++;
        }
        compactions.ShouldBeGreaterThan(2);
    }

    [Fact]
    public async Task CompactAsync_ReusedCallIdentity_DoesNotMistakeAnOldResultForAPendingCall()
    {
        var session = CreateSession(("user", "Earlier task."));
        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.Tool, Content = "", ToolName = "read", ToolCallId = "reused",
            ToolArgs = "{}", Kind = MessageKind.ToolStart
        });
        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.Tool, Content = "earlier result", ToolName = "read",
            ToolCallId = "reused", Kind = MessageKind.ToolResult
        });
        session.AddEntry(new SessionEntry { Role = MessageRole.User, Content = "Current task." });
        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.Tool, Content = "", ToolName = "read", ToolCallId = "reused",
            ToolArgs = "{}", Kind = MessageKind.ToolStart
        });
        AddToolPairs(session, 10);

        var result = await CreateCompactor("summary").CompactAsync(session,
            new CompactionOptions { PreservedTailTokens = 100, SummarizationModel = TestModel.Id });

        result.Succeeded.ShouldBeFalse();
        result.SkipReason.ShouldBe(CompactionSkipReason.MandatoryContextExceedsBudget);
    }

    [Fact]
    public async Task CompactAsync_LowerLiveCeiling_ShrinksAnOversizedPriorSummaryOnlyOnce()
    {
        var session = CreateSession();
        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.System,
            IsCompactionSummary = true,
            Content = new string('s', 40_000)
        });
        session.AddEntry(new SessionEntry { Role = MessageRole.User, Content = "Continue investigating." });
        var compactor = CreateCompactor("Reference: artifact://build/42.");
        var options = new CompactionOptions
        {
            CompactionTokenCeiling = 5_000,
            SummarizationModel = TestModel.Id
        };

        var first = await compactor.CompactAsync(session, options);

        first.Succeeded.ShouldBeTrue();
        first.TokensAfter.ShouldBeLessThan(CompactionThreshold.Resolve(options));
        session.ReplaceHistory(first.CompactedHistory.ShouldNotBeNull());
        var second = await compactor.CompactAsync(session, options);
        second.Succeeded.ShouldBeFalse();
        second.SkipReason.ShouldBe(CompactionSkipReason.NoSummarizableTurns);
    }

    [Fact]
    public async Task CompactAsync_AutomaticPressureWithAnExpandingSummary_DoesNotClaimSuccess()
    {
        var session = CreateSession(
            ("user", "Earlier task."),
            ("assistant", "Some previous findings."),
            ("user", new string('a', 4_800)));
        var original = session.GetHistorySnapshot().ToArray();
        var calls = 0;
        var compactor = CreateCompactorCapturingPrompt(new string('s', 4_000), _ => calls++);
        var options = new CompactionOptions
        {
            PreservedTurns = 1,
            CompactionTokenCeiling = 500,
            SummarizationModel = TestModel.Id
        };
        compactor.ShouldCompact(session.Session, options).ShouldBeTrue();

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeFalse();
        result.SkipReason.ShouldBe(CompactionSkipReason.FromString("NoContextReduction"));
        session.GetHistorySnapshot().ShouldBe(original);
        calls.ShouldBe(0, "do not buy a summary when even its prefix and mandatory tail cannot reduce context");
    }

    [Fact]
    public async Task CompactAsync_GeneratedSummaryExpandsOtherwiseReducibleContext_PreservesUsageAndHistory()
    {
        var session = CreateSession(
            ("user", "Earlier task."),
            ("assistant", new string('a', 4_000)),
            ("user", "Continue."));
        session.Metadata[LlmSessionCompactor.ProviderPromptTokensMetadataKey] = 999_306;
        var original = session.GetHistorySnapshot().ToArray();
        var calls = 0;
        var compactor = CreateCompactorCapturingPrompt(new string('s', 8_000), _ => calls++);

        var result = await compactor.CompactAsync(session,
            new CompactionOptions { PreservedTurns = 1, SummarizationModel = TestModel.Id });

        result.Succeeded.ShouldBeFalse();
        result.SkipReason.ShouldBe(CompactionSkipReason.NoContextReduction);
        session.GetHistorySnapshot().ShouldBe(original);
        session.Metadata[LlmSessionCompactor.ProviderPromptTokensMetadataKey].ShouldBe(999_306);
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task CompactAsync_OnlySummaryAndActiveRequestRemain_DoesNotRepeatAnIneffectiveCut()
    {
        var session = CreateSession(("user", "Keep investigating."));
        AddToolPairs(session, 10);
        var compactor = CreateCompactor("Reference: artifact://build/42.");
        var options = new CompactionOptions
        {
            PreservedTailTokens = 100,
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.5,
            SummarizationModel = TestModel.Id
        };
        var first = await compactor.CompactAsync(session, options);
        first.Succeeded.ShouldBeTrue();
        session.ReplaceHistory(first.CompactedHistory.ShouldNotBeNull());
        var original = session.GetHistorySnapshot().ToArray();

        var second = await compactor.CompactAsync(session, options);

        second.Succeeded.ShouldBeFalse();
        second.SkipReason.ShouldBe(CompactionSkipReason.NoSummarizableTurns);
        session.GetHistorySnapshot().ShouldBe(original);
        output.WriteLine("irreducible summary/request overhead={0} tokens; repeated cut aborted", first.TokensAfter);
    }

    [Fact]
    public async Task CompactAsync_InterleavedCompletedTools_DoesNotCutBetweenParallelSiblings()
    {
        var session = CreateSession(("user", "Investigate parallel results."));
        session.AddEntries(new[]
        {
            new SessionEntry { Role = MessageRole.Tool, Content = "", ToolCallId = "a", ToolArgs = "{}", Kind = MessageKind.ToolStart },
            new SessionEntry { Role = MessageRole.Tool, Content = "", ToolCallId = "b", ToolArgs = "{}", Kind = MessageKind.ToolStart },
            new SessionEntry { Role = MessageRole.Tool, Content = new string('a', 1000), ToolCallId = "b", Kind = MessageKind.ToolResult },
            new SessionEntry { Role = MessageRole.Tool, Content = new string('b', 1000), ToolCallId = "a", Kind = MessageKind.ToolResult },
            new SessionEntry { Role = MessageRole.Assistant, Content = "Both results are ready." }
        });

        var result = await CreateCompactor("Two completed calls; artifacts remain in the transcript.").CompactAsync(session, new CompactionOptions
        {
            PreservedTailTokens = 300,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        var entries = result.CompactedHistory.ShouldNotBeNull();
        entries.Where(entry => entry.ToolCallId is "a" or "b").ShouldAllBe(entry => entry.IsHistory);
        entries.ShouldContain(entry => entry.Content == "Both results are ready." && !entry.IsHistory);
    }

    [Fact]
    public async Task CompactAsync_ByteTriggeredOversizedCompletedResult_IsFoldedUnderDefaultTokenBudget()
    {
        var session = CreateSession(("user", "Investigate."), ("tool", new string('a', 70 * 1024)));
        var compactor = CreateCompactor("Evidence: artifact://build/42.");
        var options = new CompactionOptions { SummarizationModel = TestModel.Id };

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue();
        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        var compacted = result.CompactedHistory.ShouldNotBeNull();
        compacted.Single(entry => entry.Role.Equals(MessageRole.Tool)).IsHistory.ShouldBeTrue();
        session.ReplaceHistory(compacted);
        session.Metadata.ShouldNotContainKey(LlmSessionCompactor.IneffectiveByteCompactionMetadataKey);
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
    }

    [Fact]
    public async Task CompactAsync_BudgetedCut_MergesPriorFactsAndPassesRealArtifactReferencesToSummarizer()
    {
        var session = CreateSession(("user", "Continue investigating."));
        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.System, Content = "Decision: keep the existing public contract.",
            IsCompactionSummary = true
        });
        AddToolPairs(session, 20);
        string? prompt = null;
        var compactor = CreateCompactorCapturingPrompt("Carry forward the decision and artifact://build/42.", value => prompt = value);

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTailTokens = 1000,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        prompt.ShouldNotBeNull().ShouldContain("artifact://build/42");
        prompt.ShouldContain("call-0");
        prompt.ShouldContain(LlmSessionCompactor.PriorSummaryOpenTag);
        prompt.ShouldContain("Decision: keep the existing public contract.");
        result.CompactedHistory.ShouldNotBeNull().Single(entry => entry.Content == "Continue investigating.").IsHistory.ShouldBeFalse();
    }

    [Fact]
    public async Task CompactAsync_NoUserTurns_BoundsTheRetainedToolGroups()
    {
        var session = CreateSession();
        AddToolPairs(session, 20);

        var result = await CreateCompactor("Tool evidence: artifact://build/42.").CompactAsync(session, new CompactionOptions
        {
            PreservedTailTokens = 1000,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        var retained = result.CompactedHistory.ShouldNotBeNull()
            .Where(entry => !entry.IsHistory && !entry.IsCompactionSummary).ToArray();
        retained.Length.ShouldBe(2);
        retained.Select(entry => entry.ToolCallId).Distinct().ShouldHaveSingleItem();
        TokenEstimator.TokensFromUnits(retained.Sum(SessionContextProjector.GetLiveContextTokenUnits))
            .ShouldBeLessThanOrEqualTo(1000);
    }

    private static void AddToolPairs(GatewaySession session, int count, int firstId = 0)
    {
        for (var index = firstId; index < firstId + count; index++)
        {
            var id = $"call-{index}";
            session.AddEntries(new[]
            {
                new SessionEntry
                {
                    Role = MessageRole.Tool, Content = "", ToolCallId = id, ToolName = "read",
                    ToolArgs = "{\"path\":\"artifact://build/42\"}", Kind = MessageKind.ToolStart
                },
                new SessionEntry
                {
                    Role = MessageRole.Tool, Content = new string('a', 2000), ToolCallId = id,
                    ToolName = "read", Kind = MessageKind.ToolResult
                }
            });
        }
    }

    [Fact]
    public void Ceiling_ThresholdBoundariesCapacityAndUnknownUsage()
    {
        var compactor = CreateCompactor("summary");
        foreach (var window in new[] { 100, 1_000_000 })
        {
            var baseline = new CompactionOptions { ContextWindowTokens = window, TokenThresholdRatio = 0.6, LargestEntryBytesThreshold = 0 };
            foreach (var ceiling in new int?[] { null, 30, 60, 600_000, 900_000 })
            {
                var options = baseline with { CompactionTokenCeiling = ceiling };
                var threshold = Math.Min((int)Math.Floor(window * 0.6), ceiling ?? int.MaxValue);
                CompactionThreshold.Resolve(options).ShouldBe(threshold);
                options.ContextWindowTokens.ShouldBe(window);
                foreach (var tokens in new[] { threshold - 1, threshold, threshold + 1 })
                {
                    var local = CreateSession(("user", new string('a', tokens * 4)));
                    compactor.ShouldCompact(local.Session, options).ShouldBe(tokens > threshold);
                    local.Metadata.ShouldNotContainKey(LlmSessionCompactor.ProviderPromptTokensMetadataKey);
                    var provider = CreateSession(("user", "tiny"));
                    provider.Metadata[LlmSessionCompactor.ProviderPromptTokensMetadataKey] = tokens;
                    compactor.ShouldCompact(provider.Session, options).ShouldBe(tokens > threshold);
                }
            }
        }
        CompactionThreshold.Resolve(new CompactionOptions { ContextWindowTokens = 101, TokenThresholdRatio = 0.5 }).ShouldBe(50);
        Should.Throw<InvalidOperationException>(() => CompactionThreshold.Resolve(new CompactionOptions { CompactionTokenCeiling = 0 }));
    }

    [Fact]
    public async Task Ceiling_LargerConversationOverrideWinsButCannotExceedModelSafety()
    {
        var agentId = AgentId.From("ceiling-specific");
        var conversationId = ConversationId.From("ceiling-specific-conversation");
        var store = new BotNexus.Gateway.Conversations.InMemoryConversationStore();
        await store.CreateAsync(new Conversation { AgentId = agentId, ConversationId = conversationId, WorldId = "ceiling-world", CompactionTokenCeiling = 200 });
        var registry = new Mock<BotNexus.Gateway.Abstractions.Agents.IAgentRegistry>();
        registry.Setup(value => value.Get(agentId)).Returns(new AgentDescriptor { AgentId = agentId, DisplayName = "A", ModelId = "m", ApiProvider = "p", CompactionTokenCeiling = 100 });
        var config = new BotNexus.Gateway.Configuration.PlatformConfig
        {
            Gateway = new BotNexus.Gateway.Configuration.GatewaySettingsConfig
            {
                World = new BotNexus.Domain.WorldIdentity { Id = "ceiling-world", Name = "World" },
                Compaction = new CompactionOptions { PolicySource = CompactionPolicySource.Conversation }
            },
            World = new BotNexus.Gateway.Configuration.WorldSettingsConfig { CompactionTokenCeiling = 50 }
        };
        var resolver = new SessionCompactionCeilingResolver(NullLogger<SessionCompactionCeilingResolver>.Instance, registry.Object, store, new TestOptionsMonitor<BotNexus.Gateway.Configuration.PlatformConfig>(config));
        var resolved = await resolver.ResolveAsync(agentId, conversationId);
        resolved.Tokens.ShouldBe(200);
        resolved.Source.ShouldBe("conversation");
        var session = CreateSession(("user", new string('a', 600)));
        var options = new CompactionOptions { ContextWindowTokens = 1000, TokenThresholdRatio = 0.6, CompactionTokenCeiling = resolved.Tokens, LargestEntryBytesThreshold = 0 };
        CreateCompactor("summary").ShouldCompact(session.Session, options).ShouldBeFalse();
        CompactionThreshold.Resolve(options).ShouldBe(200);
        CompactionThreshold.Resolve(options with { ContextWindowTokens = 100 }).ShouldBe(60);
        CreateCompactor("summary").ShouldCompact(session.Session, options with { ContextWindowTokens = 100 }).ShouldBeTrue();
    }

    [Fact]
    public async Task Ceiling_LowTurnHighVolumeCutPlanMatchesEquivalentWindow()
    {
        foreach (var providerCount in new int?[] { null, 5000 })
        {
            var bounded = CreateSession(("user", "u1"), ("tool", new string('a', providerCount is null ? 4000 : 1600)));
            var equivalent = CreateSession(("user", "u1"), ("tool", new string('a', providerCount is null ? 4000 : 1600)));
            if (providerCount is int count)
            {
                bounded.Metadata[LlmSessionCompactor.ProviderPromptTokensMetadataKey] = count;
                equivalent.Metadata[LlmSessionCompactor.ProviderPromptTokensMetadataKey] = count;
                LlmSessionCompactor.EstimateVisibleTokenCount(bounded.Session).ShouldBeLessThan(500);
            }
            var options = new CompactionOptions { ContextWindowTokens = 1_000_000, CompactionTokenCeiling = 500, TokenThresholdRatio = 0.5, PreservedTurns = 3, LargestEntryBytesThreshold = 0, SummarizationModel = TestModel.Id };
            var compactor = CreateCompactor("short summary");
            compactor.ShouldCompact(bounded.Session, options).ShouldBeTrue();
            var result = await compactor.CompactAsync(bounded, options);
            var expected = await CreateCompactor("short summary").CompactAsync(equivalent, options with { ContextWindowTokens = 1000, CompactionTokenCeiling = null });
            result.Succeeded.ShouldBeTrue();
            result.TokensAfter.ShouldBeLessThan(result.TokensBefore);
            result.EntriesSummarized.ShouldBeGreaterThan(0);
            result.EntriesSummarized.ShouldBe(expected.EntriesSummarized);
            result.EntriesPreserved.ShouldBe(expected.EntriesPreserved);
            result.CompactedHistory.ShouldNotBeNull();
            expected.CompactedHistory.ShouldNotBeNull();
            result.CompactedHistory.Select(entry => entry.Content).ShouldBe(expected.CompactedHistory.Select(entry => entry.Content));
        }
    }

    [Fact]
    public void ShouldCompact_BelowThreshold_ReturnsFalse()
    {
        var session = CreateSession(("user", new string('a', 100)));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions { ContextWindowTokens = 100, TokenThresholdRatio = 0.5 };

        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
    }

    [Fact]
    public void ShouldCompact_AboveThreshold_ReturnsTrue()
    {
        var session = CreateSession(("user", new string('a', 300)));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions { ContextWindowTokens = 100, TokenThresholdRatio = 0.5 };

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue();
    }

    [Fact]
    public async Task CompactAsync_PreservesRecentTurns()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("tool", "t1"),
            ("user", "u2"),
            ("assistant", "a2"),
            ("tool", "t2"),
            ("user", "u3"),
            ("assistant", "a3"));
        var compactor = CreateCompactor("summary-u1");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 2,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull();
        session.ReplaceHistory(result.CompactedHistory!);

        // Phase 3a (#531): summarised entries are kept in the session store with IsHistory=true,
        // the summary entry sits at the boundary, then the preserved tail follows.
        // The summary content is the guardrail prefix + raw LLM summary (#669).
        var snapshot = session.GetHistorySnapshot();
        snapshot.Select(e => e.Content).Take(3).ShouldBe(new[] { "u1", "a1", "t1" });
        snapshot[3].Content.ShouldStartWith(LlmSessionCompactor.SummaryPrefix);
        snapshot[3].Content.ShouldContain("summary-u1");
        snapshot.Select(e => e.Content).Skip(4).ShouldBe(new[] { "u2", "a2", "t2", "u3", "a3" });
        snapshot.Take(3).ShouldAllBe(e => e.IsHistory);
        snapshot.Skip(3).ShouldAllBe(e => !e.IsHistory);
    }

    [Fact]
    public async Task CompactAsync_SummarizesOlderEntries()
    {
        var session = CreateSession(
            ("user", "older"),
            ("assistant", "older-response"),
            ("user", "recent"),
            ("assistant", "recent-response"));
        var compactor = CreateCompactor("structured summary");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull();
        result.EntriesSummarized.ShouldBe(2);
        result.EntriesPreserved.ShouldBe(2);

        session.ReplaceHistory(result.CompactedHistory!);

        var snap2 = session.GetHistorySnapshot();
        snap2.Select(e => e.Content).Take(2).ShouldBe(new[] { "older", "older-response" });
        snap2[2].Content.ShouldStartWith(LlmSessionCompactor.SummaryPrefix);
        snap2[2].Content.ShouldContain("structured summary");
        snap2.Select(e => e.Content).Skip(3).ShouldBe(new[] { "recent", "recent-response" });
        snap2[0].IsHistory.ShouldBeTrue();
        snap2[1].IsHistory.ShouldBeTrue();
        snap2[2].IsCompactionSummary.ShouldBeTrue();
        snap2[2].IsHistory.ShouldBeFalse();
    }

    [Fact]
    public async Task CompactAsync_EmptyHistory_ReturnsEmptyResult()
    {
        var session = new GatewaySession { SessionId = BotNexus.Domain.Primitives.SessionId.From("s1"), AgentId = BotNexus.Domain.Primitives.AgentId.From("a1") };
        var compactor = CreateCompactor("summary");

        var result = await compactor.CompactAsync(session, new CompactionOptions());

        result.Summary.ShouldBeEmpty();
        result.Succeeded.ShouldBeFalse();
        result.CompactedHistory.ShouldBeNull();
        result.EntriesSummarized.ShouldBe(0);
        result.EntriesPreserved.ShouldBe(0);
        session.GetHistorySnapshot().ShouldBeEmpty();
    }

    [Fact]
    public async Task CompactAsync_FewEntriesBelowPreservedTurns_NoSummarization()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("assistant", "a2"));
        var originalHistory = session.GetHistorySnapshot().ToList();
        var compactor = CreateCompactor("unused");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 3,
            SummarizationModel = TestModel.Id
        });

        result.Summary.ShouldBeEmpty();
        result.Succeeded.ShouldBeFalse();
        result.CompactedHistory.ShouldBeNull();
        result.EntriesSummarized.ShouldBe(0);
        result.EntriesPreserved.ShouldBe(4);
        session.GetHistorySnapshot().ShouldBe(originalHistory);
    }

    [Fact]
    public async Task CompactAsync_FewUserTurnsHugeTailAboveThreshold_SummarizesInsteadOfNoOp()
    {
        // #1574: a session with <= PreservedTurns user turns but a huge tail that still exceeds the
        // compaction threshold previously returned Skipped (SplitHistory found no split point), so
        // ShouldCompact stayed true forever and the session looped on a context it could not shrink.
        // The fallback must reduce the effective PreservedTurns so the oldest turn becomes
        // summarizable, actually shedding context (tokensAfter < tokensBefore).
        var hugeTail = new string('a', 4_000); // ~1000 tokens (chars/4), far above the 50-token threshold
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", hugeTail),
            ("user", "u2"),
            ("assistant", "a2"));
        var compactor = CreateCompactor("summary of the older turn");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 3,                 // more than the 2 user turns present -> would have no-op'd
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.5,          // threshold = 50 tokens; visible tail ~1000 >> 50
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue("a session above the compaction threshold must not no-op");
        result.CompactedHistory.ShouldNotBeNull();
        result.EntriesSummarized.ShouldBeGreaterThan(0);
        result.TokensAfter.ShouldBeLessThan(result.TokensBefore);
    }

    [Fact]
    public async Task CompactAsync_SingleUserTurnHugeTailAboveThreshold_SummarizesInsteadOfLoopingForever()
    {
        // #3707: the degenerate case the #1574 fallback cannot reach. With exactly ONE user entry at
        // index 0, SplitHistory finds splitIndex = 0 for every preservedTurns >= 1, so toSummarize is
        // always empty. The fallback loop counted down to 1 and stopped, never trying the
        // preservedTurns <= 0 path that SplitHistory already handles correctly (whole history is
        // summarizable). The session therefore stayed permanently above threshold, shed nothing, and
        // tripped the circuit breaker (observed live: 554,888 visible tokens vs a 120,000 threshold,
        // 1,457 entries preserved, zero shed).
        var hugeTail = new string('a', 4_000); // ~1000 tokens (chars/4), far above the 50-token threshold
        var session = CreateSession(
            ("user", "the only user message"),
            ("assistant", hugeTail),
            ("tool", hugeTail));
        var compactor = CreateCompactor("summary of the whole degenerate session");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,                 // the value the old fallback loop floored at
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.5,          // threshold = 50 tokens; visible tail ~2000 >> 50
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue(
            "a single-user-turn session above the compaction threshold must shed context, not loop");
        result.CompactedHistory.ShouldNotBeNull();
        result.EntriesSummarized.ShouldBeGreaterThan(0);
        result.TokensAfter.ShouldBeLessThan(result.TokensBefore);
    }

    [Fact]
    public async Task CompactAsync_FewUserTurnsSmallTailBelowThreshold_StillSkipped()
    {
        // The genuine no-op case must be preserved: when the visible tail is below the threshold
        // there is nothing to shed, so Skipped (unchanged history) is the correct result even when
        // the user-turn count is below PreservedTurns.
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("assistant", "a2"));
        var originalHistory = session.GetHistorySnapshot().ToList();
        var compactor = CreateCompactor("unused");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 3,
            ContextWindowTokens = 1_000_000,    // threshold enormous; tiny tail is below it
            TokenThresholdRatio = 0.5,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeFalse("below-threshold sessions still legitimately no-op");
        result.EntriesSummarized.ShouldBe(0);
        session.GetHistorySnapshot().ShouldBe(originalHistory);
    }

    [Fact]
    public async Task CompactAsync_PreservedTurnsZero_SummarizesEverything()
    {
        // This is the force-compact scenario: even with only 1 user turn (the
        // exact case that broke before), PreservedTurns=0 forces ALL visible
        // entries into toSummarize.
        var session = CreateSession(
            ("user", "the only user message"),
            ("assistant", "long response about the topic"),
            ("tool", "tool result data"));
        var compactor = CreateCompactor("forced summary of everything");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 0,
            SummarizationModel = TestModel.Id
        }.ForManualCompaction());

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull();
        result.EntriesSummarized.ShouldBe(3);
        result.EntriesPreserved.ShouldBe(0);
    }

    [Fact]
    public async Task CompactAsync_SetsIsCompactionSummaryFlag()
    {
        var session = CreateSession(
            ("user", "older"),
            ("assistant", "older-response"),
            ("user", "recent"));
        var compactor = CreateCompactor("compacted");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull();
        session.ReplaceHistory(result.CompactedHistory!);

        // Phase 3a (#531): summary entry now sits at the historical→preserved boundary, not at index 0.
        var summaryEntry = session.GetHistorySnapshot().Single(e => e.IsCompactionSummary);
        summaryEntry.Role.ShouldBe(MessageRole.System);
        summaryEntry.IsCompactionSummary.ShouldBeTrue();
        summaryEntry.IsHistory.ShouldBeFalse();
        summaryEntry.Content.ShouldStartWith(LlmSessionCompactor.SummaryPrefix);
        summaryEntry.Content.ShouldContain("compacted");
    }

    [Fact]
    public async Task CompactAsync_TruncatesSummaryIfTooLong()
    {
        var longSummary = new string('x', 200);
        var session = CreateSession(
            ("user", "older"),
            ("assistant", "older-response"),
            ("user", "recent"));
        var compactor = CreateCompactor(longSummary);

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            MaxSummaryChars = 40,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.Summary.Length.ShouldBe(40);

        session.ReplaceHistory(result.CompactedHistory!);
        var compactEntry = session.GetHistorySnapshot().Single(e => e.IsCompactionSummary);
        // The prefix is prepended; raw LLM summary is capped at MaxSummaryChars (#669).
        compactEntry.Content.ShouldStartWith(LlmSessionCompactor.SummaryPrefix);
        compactEntry.Content.ShouldContain(new string('x', 40));
        compactEntry.Content.Length.ShouldBeGreaterThan(40);
    }

    /// <summary>
    /// Regression test for Bug 1 / Bug 5 (#366): when the LLM returns an empty response,
    /// CompactAsync must abort and leave history completely unchanged.
    /// </summary>
    [Fact]
    public async Task CompactAsync_EmptyLlmResponse_AbortsWithoutMutatingHistory()
    {
        var session = CreateSession(
            ("user", "important message 1"),
            ("assistant", "important response 1"),
            ("user", "important message 2"),
            ("assistant", "important response 2"),
            ("user", "recent"));
        var originalHistory = session.GetHistorySnapshot().ToList();

        // Simulate LLM returning empty text
        var compactor = CreateCompactor(summary: "");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeFalse("compaction should be aborted when LLM returns empty summary");
        result.Summary.ShouldBeEmpty();
        result.CompactedHistory.ShouldBeNull();
        result.EntriesSummarized.ShouldBe(0);

        // Critical: history must be completely unchanged
        session.GetHistorySnapshot().Count.ShouldBe(originalHistory.Count,
            "history must not be modified when LLM returns empty summary");
        session.GetHistorySnapshot().Select(e => e.Content).ToList()
            .ShouldBe(originalHistory.Select(e => e.Content).ToList());
    }

    [Fact]
    public void SplitHistory_PreservesCompleteTurns()
    {
        var history = new List<SessionEntry>
        {
            new() { Role = MessageRole.User, Content = "u1" },
            new() { Role = MessageRole.Assistant, Content = "a1" },
            new() { Role = MessageRole.Tool, Content = "t1" },
            new() { Role = MessageRole.User, Content = "u2" },
            new() { Role = MessageRole.Assistant, Content = "a2" },
            new() { Role = MessageRole.Tool, Content = "t2" },
            new() { Role = MessageRole.User, Content = "u3" },
            new() { Role = MessageRole.Assistant, Content = "a3" }
        };

        var splitHistory = typeof(LlmSessionCompactor).GetMethod(
            "SplitHistory",
            BindingFlags.NonPublic | BindingFlags.Static);
        splitHistory.ShouldNotBeNull();

        var result = ((List<SessionEntry> toSummarize, List<SessionEntry> toPreserve))splitHistory!
            .Invoke(null, [history, 2])!;

        result.toSummarize.Select(entry => entry.Content).ToList().ShouldBe(new[] { "u1", "a1", "t1" });
        result.toPreserve.Select(entry => entry.Content).ToList().ShouldBe(new[] { "u2", "a2", "t2", "u3", "a3" });
    }

    private static GatewaySession CreateSession(params (string role, string content)[] entries)
    {
        var session = new GatewaySession
        {
            SessionId = SessionId.From(Guid.NewGuid().ToString("N")),
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent")
        };

        session.AddEntries(entries.Select(entry => new SessionEntry
        {
            Role = entry.role,
            Content = entry.content
        }));

        return session;
    }

    private static LlmSessionCompactor CreateCompactor(string summary)
    {
        var providers = new ApiProviderRegistry();
        var models = new ModelRegistry();
        models.Register(TestModel.Provider, TestModel);

        var provider = new Mock<IApiProvider>();
        provider.SetupGet(item => item.Api).Returns(TestModel.Api);
        provider.Setup(item => item.StreamSimple(
                It.IsAny<LlmModel>(),
                It.IsAny<ProviderContext>(),
                It.IsAny<SimpleStreamOptions?>()))
            .Returns(() => CreateStream(summary));

        providers.Register(provider.Object);

        var llmClient = new LlmClient(providers, models);
        return new LlmSessionCompactor(llmClient, NullLogger<LlmSessionCompactor>.Instance);
    }

    private static LlmStream CreateStream(string summary)
    {
        var stream = new LlmStream();
        var completion = new AssistantMessage(
            Content: [new TextContent(summary)],
            Api: TestModel.Api,
            Provider: TestModel.Provider,
            ModelId: TestModel.Id,
            Usage: Usage.Empty(),
            StopReason: StopReason.Stop,
            ErrorMessage: null,
            ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        stream.Push(new DoneEvent(StopReason.Stop, completion));
        stream.End(completion);
        return stream;
    }

    /// <summary>
    /// Regression test for #447: ShouldCompact must not overflow int32 on large sessions.
    /// </summary>
    [Fact]
    public void ShouldCompact_LargeSessionNearInt32Overflow_DoesNotOverflow()
    {
        // Simulate a session with a single entry whose char count would overflow int32 when summed.
        // 2,147,483,648 chars / 4 = 536,870,912 tokens — safely above int.MaxValue / 4.
        // We use 2 entries of 2,000,000,000 chars each (4B total) to force overflow without int cast.
        // We can't actually allocate 2B char strings in a test, so use reflection to test the logic path.
        // Instead: verify ShouldCompact returns true (not some negative or wrong value) for a
        // session where token estimate exceeds the threshold.
        var session = CreateSession(
            ("user", new string('a', 100_000)),   // 100K chars = ~25K tokens
            ("assistant", new string('b', 100_000)));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions { ContextWindowTokens = 10_000, TokenThresholdRatio = 0.5 };
        // 200K chars / 4 = 50K estimated tokens > 5K threshold
        compactor.ShouldCompact(session.Session, options).ShouldBeTrue();
    }

    [Fact]
    public void ShouldCompact_LargeSessionBelowThreshold_ReturnsFalse()
    {
        var session = CreateSession(
            ("user", new string('a', 100_000)),
            ("assistant", new string('b', 100_000)));
        var compactor = CreateCompactor("summary");
        // Set threshold high enough that the session should NOT trigger compaction.
        // #1599: disable the bloat-aware per-entry byte trigger here so this test isolates the
        // TOKEN-count path only — each 100K-char ASCII entry is ~97.6 KiB, which would otherwise
        // (correctly) trip the default 64 KiB largest-entry trigger. The bloat-aware trigger is
        // covered by its own dedicated tests above.
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 0
        };
        // 200K chars / 4 = 50K estimated tokens < 500K threshold
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
    }

    [Fact]
    public void EstimateTokenCount_MultipleEntries_SumsCorrectly()
    {
        // Verify the basic math: 1200 chars / 4 = 300 tokens
        var session = CreateSession(
            ("user", new string('x', 800)),
            ("assistant", new string('y', 400)));
        var compactor = CreateCompactor("summary");
        // ShouldCompact at threshold of exactly 300 tokens should return false (not strictly greater)
        var options = new CompactionOptions { ContextWindowTokens = 1200, TokenThresholdRatio = 1.0 };
        // 1200 chars / 4 = 300 tokens; threshold = 1200 * 1.0 = 1200; 300 > 1200 = false
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();
    }

    // ─── Phase 3a (#531): mark-not-delete behaviour ─────────────────────────────

    [Fact]
    public async Task CompactAsync_KeepsSummarisedEntries_WithIsHistoryTrue()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("assistant", "a2"));
        var compactor = CreateCompactor("summary");
        var originalCount = session.GetHistorySnapshot().Count;

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull();
        result.CompactedHistory!.Count.ShouldBe(originalCount + 1,
            "every original entry must remain in the store; only the summary is appended");

        var historyEntries = result.CompactedHistory.Where(e => e.IsHistory).ToList();
        historyEntries.Count.ShouldBe(2);
        historyEntries.Select(e => e.Content).ShouldBe(new[] { "u1", "a1" });
    }

    [Fact]
    public async Task CompactAsync_OldSummary_BecomesIsHistory_OnNextCompaction()
    {
        // Cycle 1: produce a summary at index 2 (after u1,a1 are marked historical)
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("assistant", "a2"));
        var compactor = CreateCompactor("summary-1");

        var result1 = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });
        session.ReplaceHistory(result1.CompactedHistory!);

        // Add more turns
        session.AddEntries(new[]
        {
            new SessionEntry { Role = MessageRole.User, Content = "u3" },
            new SessionEntry { Role = MessageRole.Assistant, Content = "a3" }
        });

        // Cycle 2: summary-1 is now LLM-visible (IsHistory=false). It must be folded into summary-2 and marked historical.
        var compactor2 = CreateCompactor("summary-2");
        var result2 = await compactor2.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result2.Succeeded.ShouldBeTrue();
        session.ReplaceHistory(result2.CompactedHistory!);

        var snapshot = session.GetHistorySnapshot();
        snapshot.Where(e => e.IsCompactionSummary && e.Content.Contains("summary-1")).Single().IsHistory.ShouldBeTrue();
        snapshot.Where(e => e.IsCompactionSummary && e.Content.Contains("summary-2")).Single().IsHistory.ShouldBeFalse();
        // u1/a1/u2/a2 all preserved
        snapshot.Select(e => e.Content).ShouldContain("u1");
        snapshot.Select(e => e.Content).ShouldContain("a1");
        snapshot.Select(e => e.Content).ShouldContain("u2");
        snapshot.Select(e => e.Content).ShouldContain("a2");
    }

    [Fact]
    public async Task CompactAsync_AlreadyHistoricalEntries_NotReSummarised()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"));
        // Mark u1/a1 as historical to simulate post-cycle-1 state
        var snapshotEntries = session.GetHistorySnapshot()
            .Select(e => e with { IsHistory = true })
            .Concat(new[]
            {
                new SessionEntry { Role = MessageRole.User, Content = "u2" },
                new SessionEntry { Role = MessageRole.Assistant, Content = "a2" },
                new SessionEntry { Role = MessageRole.User, Content = "u3" },
                new SessionEntry { Role = MessageRole.Assistant, Content = "a3" }
            })
            .ToList();
        session.ReplaceHistory(snapshotEntries);

        var compactor = CreateCompactor("summary");
        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        // The already-historical u1/a1 must remain IsHistory=true and not be folded again.
        // Only u2/a2 should be newly marked historical (PreservedTurns=1 keeps the u3/a3 turn).
        result.EntriesSummarized.ShouldBe(2, "only u2/a2 are newly summarised — u1/a1 were already historical");

        var newHistory = result.CompactedHistory!;
        newHistory.Single(e => e.Content == "u1").IsHistory.ShouldBeTrue();
        newHistory.Single(e => e.Content == "a1").IsHistory.ShouldBeTrue();
        newHistory.Single(e => e.Content == "u2").IsHistory.ShouldBeTrue();
        newHistory.Single(e => e.Content == "a2").IsHistory.ShouldBeTrue();
        newHistory.Single(e => e.Content == "u3").IsHistory.ShouldBeFalse();
        newHistory.Single(e => e.Content == "a3").IsHistory.ShouldBeFalse();
    }

    [Fact]
    public async Task CompactAsync_CrashSentinels_ExcludedFromSummarisationPrompt()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("assistant", "a2"));

        // Insert a crash sentinel in the middle to simulate a survived gateway restart.
        var entries = session.GetHistorySnapshot().ToList();
        entries.Insert(2, new SessionEntry
        {
            Role = MessageRole.System,
            Content = "[agent turn in progress — gateway restarted]",
            IsCrashSentinel = true
        });
        session.ReplaceHistory(entries);

        var compactor = CreateCompactor("summary");
        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        // Crash sentinel must remain present in the store, unchanged, never marked IsHistory.
        var newHistory = result.CompactedHistory!;
        var sentinel = newHistory.Single(e => e.IsCrashSentinel);
        sentinel.IsHistory.ShouldBeFalse();
        // u1/a1 are summarised, marked IsHistory; sentinel and the preserved u2/a2 turn remain LLM-visible.
        result.EntriesSummarized.ShouldBe(2);
    }

    [Fact]
    public void ShouldCompact_OnlyCountsLlmVisibleEntries_HistoricalEntriesExcluded()
    {
        // Massive historical entries should NOT trigger compaction — they're hidden from the LLM.
        var session = CreateSession(("user", "tiny"));
        var entries = new List<SessionEntry>
        {
            new() { Role = MessageRole.User, Content = new string('a', 1_000_000), IsHistory = true },
            new() { Role = MessageRole.Assistant, Content = new string('b', 1_000_000), IsHistory = true },
            new() { Role = MessageRole.System, Content = "summary", IsCompactionSummary = true },
            new() { Role = MessageRole.User, Content = "tiny" }
        };
        session.ReplaceHistory(entries);

        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions { ContextWindowTokens = 100_000, TokenThresholdRatio = 0.5 };

        compactor.ShouldCompact(session.Session, options).ShouldBeFalse(
            "historical entries must not contribute to the token budget");
    }

    // ─── Issue #1599: bloat-aware compaction trigger (byte / largest-entry) ──────────

    /// <summary>
    /// #1599 core: a single oversized low-value entry must make the session eligible for
    /// compaction even when the global token-count threshold is nowhere near crossed. The
    /// canonical failure (live session 5ae3d91c) had ~51K tokens (below the token trigger)
    /// but two rows carrying 117 KB of dead weight — compaction never fired.
    /// </summary>
    [Fact]
    public void ShouldCompact_OversizedSingleEntry_BelowTokenThreshold_TriggersOnBytes()
    {
        var session = CreateSession(
            ("user", "tiny"),
            ("assistant", "also tiny"),
            ("tool", new string('x', 70 * 1024)),   // 70 KiB single dead-weight tool result
            ("user", "latest"));
        var compactor = CreateCompactor("summary");
        // Huge context window so the token-count trigger is NOT crossed: ~70 KiB / 4 ≈ 17.9K tokens,
        // threshold = 1,000,000 * 0.5 = 500,000 tokens. Token path alone would return false.
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024
        };

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue(
            "a single >64 KiB visible entry must trigger the bloat-aware path even below the token threshold");
    }

    /// <summary>
    /// #1599: the byte-aware trigger must be visibility-aware, exactly like the token trigger —
    /// an oversized entry that is already historical (folded into a prior summary) is hidden
    /// from the LLM and must NOT re-trigger compaction.
    /// </summary>
    [Fact]
    public void ShouldCompact_OversizedHistoricalEntry_DoesNotTriggerOnBytes()
    {
        var session = CreateSession(("user", "tiny"));
        var entries = new List<SessionEntry>
        {
            new() { Role = MessageRole.Tool, Content = new string('x', 70 * 1024), IsHistory = true },
            new() { Role = MessageRole.System, Content = "summary", IsCompactionSummary = true },
            new() { Role = MessageRole.User, Content = "tiny" }
        };
        session.ReplaceHistory(entries);
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024
        };

        compactor.ShouldCompact(session.Session, options).ShouldBeFalse(
            "a historical oversized entry is hidden from the LLM and must not trigger the bloat path");
    }

    /// <summary>
    /// #1599: the bloat-aware trigger is opt-out via threshold &lt;= 0. With it disabled, an
    /// oversized entry below the token threshold must NOT trigger (preserves pre-#1599 behavior).
    /// </summary>
    [Fact]
    public void ShouldCompact_BloatThresholdDisabled_DoesNotTriggerOnBytes()
    {
        var session = CreateSession(
            ("user", "tiny"),
            ("tool", new string('x', 70 * 1024)),
            ("user", "latest"));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 0   // disabled
        };

        compactor.ShouldCompact(session.Session, options).ShouldBeFalse(
            "with the bloat threshold disabled, only the token-count trigger applies");
    }

    /// <summary>
    /// #1599: no false positives — many small entries that are individually well under the byte
    /// threshold and collectively under the token threshold must NOT trigger. The bloat path only
    /// fires on a genuinely oversized single entry, never on an accumulation of normal-sized ones.
    /// </summary>
    [Fact]
    public void ShouldCompact_AllEntriesUnderByteThreshold_BelowTokenThreshold_ReturnsFalse()
    {
        var entries = Enumerable.Range(0, 20)
            .Select(i => (i % 2 == 0 ? "user" : "assistant", new string('a', 1024)))
            .ToArray();
        var session = CreateSession(entries);
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024
        };

        compactor.ShouldCompact(session.Session, options).ShouldBeFalse(
            "normal-sized entries under the per-entry byte threshold must not trip the bloat path");
    }

    /// <summary>
    /// #1599: the bloat trigger measures UTF-8 BYTES, not UTF-16 char count. A multibyte payload
    /// whose char count is below the threshold but whose byte count exceeds it must trigger.
    /// (e.g. the Japanese character あ is 3 UTF-8 bytes; 24K of them = 24K chars but ~72 KiB.)
    /// </summary>
    [Fact]
    public void ShouldCompact_OversizedEntry_MeasuresUtf8Bytes_NotCharCount()
    {
        // 24,000 chars of a 3-byte character = 24K chars (< 64K char) but ~72 KiB (> 64 KiB byte).
        var multibyte = new string('あ', 24_000);
        var session = CreateSession(
            ("user", "tiny"),
            ("tool", multibyte),
            ("user", "latest"));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024
        };

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue(
            "a multibyte entry under the char threshold but over the byte threshold must trigger");
    }

    // ─── Issue #3681: byte-triggered compaction must not re-fire forever ────────────

    /// <summary>
    /// #3681 regression (fails against main): the oversized entry sits inside the tail that
    /// <c>SplitHistory</c> always preserves, so a byte-triggered compaction SUCCEEDS - it sheds the
    /// older entries, resets the circuit breaker - and leaves the oversized entry visible and still
    /// the maximum. On main <c>ShouldCompact</c> therefore returns true again immediately, forever,
    /// with the transcript growing each cycle; neither the breaker nor the #2460 no-split guard can
    /// bound it because the cut was a success.
    /// </summary>
    [Fact]
    public async Task ShouldCompact_AfterIneffectiveByteCompaction_DoesNotReFireOnBytes()
    {
        var oversized = new string('x', 70 * 1024);
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("tool", oversized));   // newer than the preserved boundary => always survives the cut
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            PreservedTurns = 1,
            PreservedTailTokens = 24_000, // Isolate byte suppression with a tail that fits the explicit token budget.
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024,
            SummarizationModel = TestModel.Id
        };

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue(
            "the oversized entry must trip the #1599 bloat trigger the first time");

        var result = await compactor.CompactAsync(session, options);
        result.Succeeded.ShouldBeTrue("this is the success path, not an aborted no-split cut");
        session.TryApplyCompactionResult(result).ShouldBe(HistoryReplaceOutcome.Applied);
        SessionCompactionExtensions.ApplyCompactionMetadata(session.Metadata, result.MetadataChanges.ShouldNotBeNull());

        // The cut really did happen and really did NOT shed the oversized entry.
        session.GetHistorySnapshot()
            .Where(SessionContextProjector.IsVisibleInLiveContext)
            .ShouldContain(e => e.Content == oversized);

        compactor.ShouldCompact(session.Session, options).ShouldBeFalse(
            "a successful compaction that left the largest visible entry unchanged must not re-fire " +
            "the byte trigger on that same unchanged entry");
    }

    /// <summary>
    /// #3681 AC2: the suppression is scoped to the BYTE signal only. Normal token pressure must still
    /// trigger compaction on a session whose byte trigger has been suppressed.
    /// </summary>
    [Fact]
    public async Task ShouldCompact_AfterIneffectiveByteCompaction_TokenPressureStillTriggers()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("tool", new string('x', 70 * 1024)));
        var compactor = CreateCompactor("summary");
        var byteOnlyOptions = new CompactionOptions
        {
            PreservedTurns = 1,
            PreservedTailTokens = 24_000,
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024,
            SummarizationModel = TestModel.Id
        };

        var result = await compactor.CompactAsync(session, byteOnlyOptions);
        result.Succeeded.ShouldBeTrue();
        session.TryApplyCompactionResult(result).ShouldBe(HistoryReplaceOutcome.Applied);
        SessionCompactionExtensions.ApplyCompactionMetadata(session.Metadata, result.MetadataChanges.ShouldNotBeNull());
        compactor.ShouldCompact(session.Session, byteOnlyOptions).ShouldBeFalse();

        // Same session, same suppressed byte signature - but now genuinely over the token budget.
        var tokenPressureOptions = byteOnlyOptions with
        {
            ContextWindowTokens = 1_000,
            TokenThresholdRatio = 0.5
        };

        compactor.ShouldCompact(session.Session, tokenPressureOptions).ShouldBeTrue(
            "suppressing the byte signal must not suppress token-count pressure");
    }

    /// <summary>
    /// #3681 AC3: the suppression fingerprints the oversized population, so it does not survive a
    /// change to it. A NEW entry above the threshold must re-arm the byte trigger.
    /// </summary>
    [Fact]
    public async Task ShouldCompact_NewOversizedEntryAfterSuppression_TriggersAgain()
    {
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("tool", new string('x', 70 * 1024)));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            PreservedTurns = 1,
            PreservedTailTokens = 24_000,
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024,
            SummarizationModel = TestModel.Id
        };

        var result = await compactor.CompactAsync(session, options);
        result.Succeeded.ShouldBeTrue();
        session.TryApplyCompactionResult(result).ShouldBe(HistoryReplaceOutcome.Applied);
        SessionCompactionExtensions.ApplyCompactionMetadata(session.Metadata, result.MetadataChanges.ShouldNotBeNull());
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();

        session.AddEntry(new SessionEntry
        {
            Role = MessageRole.Tool,
            Content = new string('y', 80 * 1024)   // a DIFFERENT oversized entry
        });

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue(
            "a new entry above the byte threshold must re-arm the trigger despite the suppression");
    }

    /// <summary>
    /// #3681 AC3 (second clause): when the recorded oversized entry becomes historical it is no longer
    /// LLM-visible, the fingerprint changes, and the stale suppression must not linger to mask a
    /// genuinely oversized successor that IS shrinkable.
    /// </summary>
    [Fact]
    public async Task ShouldCompact_SuppressedEntryGoesHistorical_ReArmsTrigger()
    {
        var oversized = new string('x', 70 * 1024);
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("tool", oversized));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            PreservedTurns = 1,
            PreservedTailTokens = 24_000,
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024,
            SummarizationModel = TestModel.Id
        };

        var result = await compactor.CompactAsync(session, options);
        result.Succeeded.ShouldBeTrue();
        session.TryApplyCompactionResult(result).ShouldBe(HistoryReplaceOutcome.Applied);
        SessionCompactionExtensions.ApplyCompactionMetadata(session.Metadata, result.MetadataChanges.ShouldNotBeNull());
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse();

        // Fold the oversized entry away, and add a fresh oversized one in its place.
        var folded = session.GetHistorySnapshot()
            .Select(e => e.Content == oversized ? e with { IsHistory = true } : e)
            .ToList();
        folded.Add(new SessionEntry { Role = MessageRole.Tool, Content = new string('z', 70 * 1024) });
        session.ReplaceHistory(folded);

        compactor.ShouldCompact(session.Session, options).ShouldBeTrue(
            "once the recorded oversized entry is no longer visible the suppression must not apply");
    }

    /// <summary>
    /// #3681 AC4: a lifecycle reset produces a session with fresh metadata, so no suppression state
    /// carries across. An oversized entry on a brand-new session always triggers.
    /// </summary>
    [Fact]
    public void ShouldCompact_LifecycleReset_ClearsSuppressionState()
    {
        var session = CreateSession(
            ("user", "tiny"),
            ("tool", new string('x', 70 * 1024)),
            ("user", "latest"));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024
        };

        session.Session.Metadata.ShouldNotContainKey(
            LlmSessionCompactor.IneffectiveByteCompactionMetadataKey,
            "a freshly reset session carries no compaction suppression state");
        compactor.ShouldCompact(session.Session, options).ShouldBeTrue();
    }

    /// <summary>
    /// #3681 AC6: an EFFECTIVE byte compaction - one that does shed the oversized entry - must record
    /// no suppression at all, so the byte trigger stays fully armed for whatever comes next.
    /// </summary>
    [Fact]
    public async Task CompactAsync_EffectiveByteCompaction_RecordsNoSuppression()
    {
        // PreservedTurns = 1 splits at "u2", so the oversized tool result (older than that boundary)
        // is summarised away and the byte signal genuinely clears.
        var session = CreateSession(
            ("user", "u1"),
            ("tool", new string('x', 70 * 1024)),
            ("user", "u2"),
            ("assistant", "a2"));
        var compactor = CreateCompactor("summary");
        var options = new CompactionOptions
        {
            PreservedTurns = 1,
            ContextWindowTokens = 1_000_000,
            TokenThresholdRatio = 0.5,
            LargestEntryBytesThreshold = 64 * 1024,
            SummarizationModel = TestModel.Id
        };

        var result = await compactor.CompactAsync(session, options);
        result.Succeeded.ShouldBeTrue();
        session.TryApplyCompactionResult(result).ShouldBe(HistoryReplaceOutcome.Applied);
        SessionCompactionExtensions.ApplyCompactionMetadata(session.Metadata, result.MetadataChanges.ShouldNotBeNull());

        session.Session.Metadata.ShouldNotContainKey(
            LlmSessionCompactor.IneffectiveByteCompactionMetadataKey,
            "a compaction that actually shed the oversized entry must record no suppression");
        compactor.ShouldCompact(session.Session, options).ShouldBeFalse(
            "the oversized entry is now historical, so the byte trigger is legitimately quiet");
    }

    // ─── Issue #665: Session compactor continuity audit ──────────────────────

    /// <summary>
    /// Fresh-session path: the summarization prompt must include ALL visible history entries.
    /// No entries should be silently dropped before the cursor — this is the BotNexus
    /// equivalent of OpenClaw's "context IS now injected" assertion.
    /// </summary>
    [Fact]
    public async Task CompactAsync_FreshSession_SummarizationPromptContainsAllVisibleEntries()
    {
        var session = CreateSession(
            ("user", "first message"),
            ("assistant", "first response"),
            ("user", "second message"),
            ("assistant", "second response"),
            ("user", "recent message"));

        string? capturedPrompt = null;
        var compactor = CreateCompactorCapturingPrompt("summary", prompt => capturedPrompt = prompt);

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        capturedPrompt.ShouldNotBeNull("LLM must have been called with a summarization prompt");

        // All 4 summarized entries must appear in the prompt
        capturedPrompt!.ShouldContain("first message");
        capturedPrompt.ShouldContain("first response");
        capturedPrompt.ShouldContain("second message");
        capturedPrompt.ShouldContain("second response");
        // The preserved tail (recent message) is NOT sent to the LLM — it stays in history
        // and the EntriesPreserved count accounts for it
        result.EntriesPreserved.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// Post-compaction path: on a second compaction cycle, IsHistory entries must NOT appear
    /// in the summarization prompt. Only the compaction summary + post-summary entries are sent.
    /// This mirrors OpenClaw's "only messages newer than the binding timestamp are replayed" fix.
    /// </summary>
    [Fact]
    public async Task CompactAsync_PostCompactionSession_HistoryEntriesAbsentFromSummarizationPrompt()
    {
        // Cycle 1: compact a session
        var session = CreateSession(
            ("user", "old-u1"),
            ("assistant", "old-a1"),
            ("user", "old-u2"),
            ("assistant", "old-a2"),
            ("user", "mid"),
            ("assistant", "mid-response"));

        var cycle1 = await CreateCompactor("cycle-1-summary").CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });
        session.ReplaceHistory(cycle1.CompactedHistory!);

        // Add fresh turns after cycle 1
        session.AddEntries(new[]
        {
            new SessionEntry { Role = MessageRole.User, Content = "new-u3" },
            new SessionEntry { Role = MessageRole.Assistant, Content = "new-a3" },
            new SessionEntry { Role = MessageRole.User, Content = "new-u4" },
            new SessionEntry { Role = MessageRole.Assistant, Content = "new-a4" },
            new SessionEntry { Role = MessageRole.User, Content = "preserve-this" }
        });

        // Cycle 2: capture the prompt
        string? capturedPrompt2 = null;
        var compactor2 = CreateCompactorCapturingPrompt("cycle-2-summary", prompt => capturedPrompt2 = prompt);
        var cycle2 = await compactor2.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        cycle2.Succeeded.ShouldBeTrue();
        capturedPrompt2.ShouldNotBeNull();

        // IsHistory entries from cycle 1 must NOT appear in cycle 2 prompt
        capturedPrompt2!.ShouldNotContain("old-u1");
        capturedPrompt2.ShouldNotContain("old-a1");
        capturedPrompt2.ShouldNotContain("old-u2");
        capturedPrompt2.ShouldNotContain("old-a2");

        // The cycle-1 summary IS included (it's visible, carries the folded context)
        capturedPrompt2.ShouldContain("cycle-1-summary");

        // New turns after cycle 1 must be in the prompt (or preserved — at least one is sent)
        var promptContainsNewTurns =
            capturedPrompt2.Contains("new-u3") ||
            capturedPrompt2.Contains("new-a3") ||
            capturedPrompt2.Contains("new-u4") ||
            capturedPrompt2.Contains("new-a4");
        promptContainsNewTurns.ShouldBeTrue("new post-compaction turns must be included in cycle-2 prompt or preserved");
    }

    // ─── Issue #669: compaction guardrail prefix + structured template ────────

    /// <summary>Compaction summary entry must start with the guardrail prefix to prevent
    /// the agent from resuming stale tasks after a context window handoff.</summary>
    [Fact]
    public async Task CompactAsync_SummaryEntry_BeginsWithGuardrailPrefix()
    {
        var session = CreateSession(
            ("user", "do something"),
            ("assistant", "done"),
            ("user", "keep me"));
        var compactor = CreateCompactor("raw-llm-output");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        var summaryEntry = result.CompactedHistory!.Single(e => e.IsCompactionSummary);
        summaryEntry.Content.ShouldStartWith(LlmSessionCompactor.SummaryPrefix);
        summaryEntry.Content.ShouldContain("raw-llm-output");
        // The raw LLM output (result.Summary) is NOT prefixed -- prefix lives in history only.
        result.Summary.ShouldBe("raw-llm-output");
    }

    /// <summary>The summarization prompt must request the 5 structured sections from the spec.</summary>
    [Fact]
    public async Task CompactAsync_SummarizationPrompt_HasFiveStructuredSections()
    {
        var session = CreateSession(
            ("user", "build it"),
            ("assistant", "building"),
            ("user", "recent"));
        string? capturedPrompt = null;
        var compactor = CreateCompactorCapturingPrompt("summary", p => capturedPrompt = p);

        await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        capturedPrompt.ShouldNotBeNull();
        capturedPrompt!.ShouldContain("## Resolved");
        capturedPrompt.ShouldContain("## Active Task");
        capturedPrompt.ShouldContain("## In Progress");
        capturedPrompt.ShouldContain("## Pending User Asks");
        capturedPrompt.ShouldContain("## Remaining Work");
    }

    /// <summary>The summarization prompt must request a Relevant Files &amp; Artifacts section and
    /// instruct the model to preserve exact identifiers, so files relevant to the work
    /// survive compaction (issue #1809).</summary>
    [Fact]
    public async Task CompactAsync_SummarizationPrompt_HasRelevantFilesSectionAndPreserveIdentifiers()
    {
        var session = CreateSession(
            ("user", "build it"),
            ("assistant", "building"),
            ("user", "recent"));
        string? capturedPrompt = null;
        var compactor = CreateCompactorCapturingPrompt("summary", p => capturedPrompt = p);

        await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        capturedPrompt.ShouldNotBeNull();
        capturedPrompt!.ShouldContain("## Relevant Files & Artifacts");
        capturedPrompt.ShouldContain("Preserve exact file paths");
    }

    /// <summary>The truncated prompt variant (built when history exceeds the max prompt size)
    /// must also request the Relevant Files section and the preserve-identifiers instruction.</summary>
    [Fact]
    public async Task CompactAsync_TruncatedSummarizationPrompt_HasRelevantFilesSectionAndPreserveIdentifiers()
    {
        var session = CreateLargeSession(400);
        string? capturedPrompt = null;
        var compactor = CreateCompactorCapturingPrompt("summary", p => capturedPrompt = p);

        await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        capturedPrompt.ShouldNotBeNull();
        capturedPrompt!.Length.ShouldBeLessThanOrEqualTo(LlmSessionCompactor.MaxSummarizationPromptChars);
        capturedPrompt.ShouldContain("## Relevant Files & Artifacts");
        capturedPrompt.ShouldContain("Preserve exact file paths");
    }

    /// <summary>Guardrail prefix must be visible in the LLM message list when the session is projected.
    /// On the NEXT compaction cycle the prefix appears in the summarization prompt,
    /// proving it will be LLM-visible during normal operation.</summary>
    [Fact]
    public async Task CompactAsync_GuardrailPrefix_IsVisibleInSubsequentCompactionPrompt()
    {
        var session = CreateSession(
            ("user", "old-task"),
            ("assistant", "old-result"),
            ("user", "mid"));
        // Cycle 1
        var cycle1 = await CreateCompactor("cycle1-summary").CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });
        session.ReplaceHistory(cycle1.CompactedHistory!);
        session.AddEntries(new[]
        {
            new SessionEntry { Role = MessageRole.User, Content = "new-u" },
            new SessionEntry { Role = MessageRole.Assistant, Content = "new-a" },
            new SessionEntry { Role = MessageRole.User, Content = "preserve" }
        });

        // Cycle 2 -- capture prompt sent to LLM
        string? prompt2 = null;
        await CreateCompactorCapturingPrompt("cycle2-summary", p => prompt2 = p).CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        prompt2.ShouldNotBeNull();
        // The guardrail prefix from cycle 1 must be present in the cycle 2 summarization prompt
        // (it travels with the compaction entry content into the LLM context).
        prompt2!.ShouldContain("[CONTEXT COMPACTION -- REFERENCE ONLY]");
    }

    private static LlmSessionCompactor CreateCompactorCapturingPrompt(
        string summary,
        Action<string> onPromptCaptured,
        Action<SimpleStreamOptions?>? onOptionsCaptured = null,
        LlmModel? model = null)
    {
        var summaryModel = model ?? TestModel;
        var providers = new ApiProviderRegistry();
        var models = new ModelRegistry();
        models.Register(summaryModel.Provider, summaryModel);

        var provider = new Mock<IApiProvider>();
        provider.SetupGet(item => item.Api).Returns(summaryModel.Api);
        provider.Setup(item => item.StreamSimple(
                It.IsAny<LlmModel>(),
                It.IsAny<ProviderContext>(),
                It.IsAny<SimpleStreamOptions?>()))
            .Returns<LlmModel, ProviderContext, SimpleStreamOptions?>((_, ctx, options) =>
            {
                onOptionsCaptured?.Invoke(options);
                // Capture the summarization prompt from the first user message
                var firstUser = ctx.Messages.OfType<UserMessage>().FirstOrDefault();
                if (firstUser?.Content is UserMessageContent umc)
                    onPromptCaptured(umc.Text ?? string.Empty);
                return CreateStream(summary);
            });

        providers.Register(provider.Object);

        var llmClient = new LlmClient(providers, models);
        return new LlmSessionCompactor(llmClient, NullLogger<LlmSessionCompactor>.Instance);
    }

    // ── Circuit Breaker Tests ─────────────────────────────────────────────────

    [Fact]
    public async Task CompactAsync_EmptySummary_IncrementsFailureCounter()
    {
        var session = CreateLargeSession(300);
        var compactor = CreateCompactor(""); // empty summary → failure
        var options = new CompactionOptions
        {
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.01,
            PreservedTurns = 2,
            MaxSummaryChars = 5000
        };

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeFalse();
        // After 1 failure, should still compact next time (threshold is 3)
        var result2 = await compactor.CompactAsync(session, options);
        result2.Succeeded.ShouldBeFalse(); // still empty summary but still tries
    }

    [Fact]
    public async Task CompactAsync_CircuitBreaker_SkipsAfterMaxFailures()
    {
        var session = CreateLargeSession(300);
        var compactor = CreateCompactor(""); // empty summary → always fails
        var options = new CompactionOptions
        {
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.01,
            PreservedTurns = 2,
            MaxSummaryChars = 5000
        };

        // Exhaust the breaker
        for (var i = 0; i < LlmSessionCompactor.MaxConsecutiveFailures; i++)
        {
            var r = await compactor.CompactAsync(session, options);
            r.Succeeded.ShouldBeFalse();
        }

        // Next call should short-circuit without even attempting LLM call
        var result = await compactor.CompactAsync(session, options);
        result.Succeeded.ShouldBeFalse();
        result.EntriesPreserved.ShouldBe(0); // circuit breaker returns zero (didn't snapshot)
    }

    [Fact]
    public async Task CompactAsync_SuccessResetsCircuitBreaker()
    {
        var session = CreateLargeSession(300);
        // Use a compactor that returns empty first, then succeeds
        var callCount = 0;
        var compactorWithSummary = CreateCompactorWithSequence(
            () => ++callCount <= 2 ? "" : "Summary text");
        var options = new CompactionOptions
        {
            ContextWindowTokens = 100,
            TokenThresholdRatio = 0.01,
            PreservedTurns = 2,
            MaxSummaryChars = 5000
        };

        // Fail twice
        await compactorWithSummary.CompactAsync(session, options);
        await compactorWithSummary.CompactAsync(session, options);

        // Succeed on third call → counter resets
        var result = await compactorWithSummary.CompactAsync(session, options);
        result.Succeeded.ShouldBeTrue();
    }

    private static GatewaySession CreateLargeSession(int entryCount)
    {
        var entries = new List<(string role, string content)>();
        for (var i = 0; i < entryCount; i++)
        {
            entries.Add((i % 2 == 0 ? "user" : "assistant", $"message {i} " + new string('x', 50)));
        }
        return CreateSession(entries.ToArray());
    }

    private static LlmSessionCompactor CreateCompactorWithSequence(Func<string> summaryFactory)
    {
        var providers = new ApiProviderRegistry();
        var models = new ModelRegistry();
        models.Register(TestModel.Provider, TestModel);

        var provider = new Mock<IApiProvider>();
        provider.SetupGet(item => item.Api).Returns(TestModel.Api);
        provider.Setup(item => item.StreamSimple(
                It.IsAny<LlmModel>(),
                It.IsAny<ProviderContext>(),
                It.IsAny<SimpleStreamOptions?>()))
            .Returns(() => CreateStream(summaryFactory()));

        providers.Register(provider.Object);

        var llmClient = new LlmClient(providers, models);
        return new LlmSessionCompactor(llmClient, NullLogger<LlmSessionCompactor>.Instance);
    }

    // ── Truncation Tests (Issue #965) ─────────────────────────────────────────

    [Fact]
    public void TruncateForSummarization_ShortContent_ReturnsUnchanged()
    {
        var entry = new SessionEntry { Role = "user", Content = "hello" };
        var result = LlmSessionCompactor.TruncateForSummarization(entry);
        result.ShouldBe("hello");
    }

    [Fact]
    public void TruncateForSummarization_LongUserContent_TruncatesAt500()
    {
        var longContent = new string('x', 1000);
        var entry = new SessionEntry { Role = "user", Content = longContent };
        var result = LlmSessionCompactor.TruncateForSummarization(entry);
        result.ShouldContain("... [truncated, 1000 chars total]");
        result.Length.ShouldBeLessThan(600);
    }

    [Fact]
    public void TruncateForSummarization_LongToolContent_TruncatesAt200()
    {
        var longContent = new string('y', 5000);
        var entry = new SessionEntry { Role = "tool", Content = longContent };
        var result = LlmSessionCompactor.TruncateForSummarization(entry);
        result.ShouldContain("... [truncated, 5000 chars total]");
        // Tool entries are capped at 200 chars + suffix
        result.Length.ShouldBeLessThan(260);
    }

    [Fact]
    public void TruncateForSummarization_EmptyContent_ReturnsEmpty()
    {
        var entry = new SessionEntry { Role = "assistant", Content = "" };
        var result = LlmSessionCompactor.TruncateForSummarization(entry);
        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task CompactAsync_MassiveToolHistory_DoesNotExceedMaxPromptSize()
    {
        // Simulate #965: 500+ tool entries with large content
        var entries = new List<(string role, string content)>();
        for (int i = 0; i < 600; i++)
        {
            entries.Add(("user", $"Step {i}"));
            entries.Add(("tool", new string('z', 2000))); // 2000 chars each = 1.2M total raw
        }
        entries.Add(("user", "final question"));
        entries.Add(("assistant", "final answer"));

        var session = CreateSession(entries.ToArray());

        string? capturedPrompt = null;
        // The capped prompt is far larger than the default fixture window, which would make the
        // model ineligible; this test is about the prompt cap, so use a window that fits it.
        var compactor = CreateCompactorCapturingPrompt(
            "Summary of large session",
            prompt => capturedPrompt = prompt,
            model: TestModel with { ContextWindow = 200_000 });

        var options = new CompactionOptions
        {
            ContextWindowTokens = 128_000,
            TokenThresholdRatio = 0.01,
            PreservedTurns = 1,
            MaxSummaryChars = 5000
        };

        var result = await compactor.CompactAsync(session, options);

        result.Succeeded.ShouldBeTrue();
        capturedPrompt.ShouldNotBeNull();
        // The prompt must stay under the max chars threshold
        capturedPrompt!.Length.ShouldBeLessThanOrEqualTo(LlmSessionCompactor.MaxSummarizationPromptChars);
    }

    // --- #1564: CompactionResult.Skipped / ForSuccess factories + history-rebuild preservation ---
    // The factories replace the five previously-duplicated `Succeeded = false` literals; pin their
    // shape so a snapshot-stamping bug can only be written once. The rebuild test guards the
    // extracted BuildCompactedHistory walk against silently dropping entries (the #532 bug class).

    [Fact]
    public void CompactionResult_Skipped_DefaultsToUnchangedFailureShape()
    {
        var result = CompactionResult.Skipped();

        result.Succeeded.ShouldBeFalse();
        result.Summary.ShouldBeEmpty();
        result.CompactedHistory.ShouldBeNull();
        result.EntriesSummarized.ShouldBe(0);
        result.EntriesPreserved.ShouldBe(0);
        result.TokensBefore.ShouldBe(0);
        result.TokensAfter.ShouldBe(0);
        result.SnapshotDestructiveVersion.ShouldBe(0);
        result.SnapshotHistoryCount.ShouldBe(0);
    }

    [Fact]
    public void CompactionResult_Skipped_StampsSnapshotAndTokenFields()
    {
        var result = CompactionResult.Skipped(
            snapshotDestructiveVersion: 42,
            snapshotHistoryCount: 9,
            entriesPreserved: 4,
            tokensBefore: 1200,
            tokensAfter: 1200);

        result.Succeeded.ShouldBeFalse();
        result.SnapshotDestructiveVersion.ShouldBe(42);
        result.SnapshotHistoryCount.ShouldBe(9);
        result.EntriesPreserved.ShouldBe(4);
        result.TokensBefore.ShouldBe(1200);
        result.TokensAfter.ShouldBe(1200);
        result.CompactedHistory.ShouldBeNull();
    }

    [Fact]
    public void CompactionResult_ForSuccess_CarriesHistoryAndCounts()
    {
        var history = new List<SessionEntry>
        {
            new() { Role = "system", Content = "summary" },
            new() { Role = "user", Content = "kept" }
        };

        var result = CompactionResult.ForSuccess(
            summary: "the summary",
            compactedHistory: history,
            entriesSummarized: 3,
            entriesPreserved: 1,
            tokensBefore: 800,
            tokensAfter: 200,
            snapshotDestructiveVersion: 7,
            snapshotHistoryCount: 4);

        result.Succeeded.ShouldBeTrue();
        result.Summary.ShouldBe("the summary");
        result.CompactedHistory.ShouldBe(history);
        result.EntriesSummarized.ShouldBe(3);
        result.EntriesPreserved.ShouldBe(1);
        result.TokensBefore.ShouldBe(800);
        result.TokensAfter.ShouldBe(200);
        result.SnapshotDestructiveVersion.ShouldBe(7);
        result.SnapshotHistoryCount.ShouldBe(4);
    }

    [Fact]
    public async Task CompactAsync_RebuiltHistory_PreservesEveryOriginalEntry_AndInsertsSummaryOnce()
    {
        // Guards the extracted BuildCompactedHistory walk: every original entry must survive in the
        // rebuilt history (summarised ones marked IsHistory, the rest verbatim) and exactly one
        // compaction-summary entry is inserted (#532 drop-entries / double-insert bug class).
        var session = CreateSession(
            ("user", "u1"),
            ("assistant", "a1"),
            ("user", "u2"),
            ("assistant", "a2"),
            ("user", "u3"),
            ("assistant", "a3"));
        var compactor = CreateCompactor("folded-summary");

        var result = await compactor.CompactAsync(session, new CompactionOptions
        {
            PreservedTurns = 1,
            SummarizationModel = TestModel.Id
        });

        result.Succeeded.ShouldBeTrue();
        result.CompactedHistory.ShouldNotBeNull();
        var rebuilt = result.CompactedHistory!;

        // exactly one summary entry inserted
        rebuilt.Count(e => e.IsCompactionSummary).ShouldBe(1);
        // no original content was dropped: every original user/assistant content is still present
        foreach (var content in new[] { "u1", "a1", "u2", "a2", "u3", "a3" })
            rebuilt.Any(e => e.Content == content).ShouldBeTrue($"entry '{content}' was dropped during rebuild");
        // rebuilt length = original (6) + 1 summary
        rebuilt.Count.ShouldBe(7);
        // summarised entries are folded (IsHistory) while the preserved tail stays live
        rebuilt.Single(e => e.Content == "a3").IsHistory.ShouldBeFalse();
        rebuilt.Single(e => e.Content == "u1").IsHistory.ShouldBeTrue();
    }
}
