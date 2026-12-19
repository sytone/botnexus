using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.Tests.ExtensionPoints.ProviderExecution;

[Collection(ApiProviderRegistryCollection.Name)]
public sealed class ProviderPhaseCoordinatorTests
{
    private const string Accept = """{"verdict":"accept"}""";
    private const string Repair = """{"verdict":"repair","issues":["missing step"]}""";

    [Fact]
    public async Task Accept_EndsRunWithDraftAndPublishesVerdict()
    {
        var run = await RunAsync("phase-accept", Accept, phaseCount: 2);

        run.Sends.ShouldBe(["draft-model", "review-model"]);
        run.Requested.ShouldBe([null, ProviderPhaseKind.Review]);
        var review = run.Contexts[1];
        review.SystemContext.ShouldBe(ProviderPhaseCoordinator.ReviewSystemPrompt);
        review.Tools.ShouldBeEmpty();
        review.Messages.OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>().ShouldHaveSingleItem()
            .Content.Text.ShouldNotBeNull().ShouldContain("<draft-response>\ndraft answer\n</draft-response>");
        var phase = run.Events.OfType<ProviderPhaseEvent>().ShouldHaveSingleItem();
        phase.Disposition.ShouldBe(ProviderPhaseDisposition.Accepted);
        phase.ModelId.ShouldBe("review-model");
        run.Result.OfType<AssistantAgentMessage>().Last().Content.ShouldBe("draft answer");
        run.Result.OfType<AssistantAgentMessage>().ShouldNotContain(message => message.Content.Contains("verdict"));
    }

    [Fact]
    public async Task Repair_RunsRepairModelOnceWithToolsAndVisibleContinuation()
    {
        var run = await RunAsync("phase-repair", Repair, phaseCount: 2, tool: new NamedTool());

        run.Sends.ShouldBe(["draft-model", "review-model", "repair-model"]);
        run.Requested.ShouldBe([null, ProviderPhaseKind.Review, ProviderPhaseKind.Repair]);
        run.Contexts[2].Tools.ShouldHaveSingleItem().Name.ShouldBe("named");
        run.Contexts[2].Messages.Where(message => !message.IsRequestOnlyContext)
            .OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>().Last()
            .Content.Text.ShouldNotBeNull().ShouldContain("<review-notes>\n- missing step\n");
        var phase = run.Events.OfType<ProviderPhaseEvent>().ShouldHaveSingleItem();
        phase.Disposition.ShouldBe(ProviderPhaseDisposition.RepairRequested);
        phase.Issues.ShouldBe(["missing step"]);
        run.Result.OfType<BotNexus.Agent.Core.Types.UserMessage>().ShouldContain(user => user.Content.Contains("<review-notes>"));
        run.Result.OfType<AssistantAgentMessage>().Select(message => message.Content).ShouldBe(["draft answer", "repaired answer"]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"verdict":"repair","issues":[]}""")]
    [InlineData("""{"verdict":"maybe"}""")]
    public async Task UnusableReview_KeepsDraftAsUnreviewed(string reply)
    {
        var run = await RunAsync("phase-malformed", reply, phaseCount: 2);

        run.Sends.ShouldBe(["draft-model", "review-model"]);
        run.Events.OfType<ProviderPhaseEvent>().ShouldHaveSingleItem().Disposition.ShouldBe(ProviderPhaseDisposition.Unreviewed);
        run.Result.OfType<AssistantAgentMessage>().Last().Content.ShouldBe("draft answer");
    }

    [Fact]
    public async Task RepairVerdict_WithoutRepairPhase_KeepsDraft()
    {
        var run = await RunAsync("phase-review-only", Repair, phaseCount: 1);

        run.Sends.ShouldBe(["draft-model", "review-model"]);
        run.Events.OfType<ProviderPhaseEvent>().ShouldHaveSingleItem().Disposition.ShouldBe(ProviderPhaseDisposition.RepairRequested);
        run.Result.OfType<AssistantAgentMessage>().Last().Content.ShouldBe("draft answer");
    }

    [Fact]
    public async Task SingleModelResolution_NeverReviews()
    {
        var run = await RunAsync("phase-none", Accept, phaseCount: 0);

        run.Sends.ShouldBe(["draft-model"]);
        run.Requested.ShouldBe([null]);
        run.Events.OfType<ProviderPhaseEvent>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("primary")]
    public async Task ReviewPreparationDeniedOrNotAPhase_DoesNotSendAndKeepsDraft(string failure)
    {
        var run = await RunAsync("phase-denied-" + failure, Accept, phaseCount: 2, reviewOverride: failure);

        run.Sends.ShouldBe(["draft-model"]);
        run.Events.OfType<ProviderPhaseEvent>().ShouldHaveSingleItem().Disposition.ShouldBe(ProviderPhaseDisposition.Unreviewed);
        run.Result.OfType<AssistantAgentMessage>().Last().Content.ShouldBe("draft answer");
    }

    [Fact]
    public async Task ExhaustedCompletionContinuations_SkipReview()
    {
        var run = await RunAsync("phase-working", Accept, phaseCount: 2, alwaysWorking: true);

        run.Sends.ShouldNotContain("review-model");
        run.Events.OfType<ProviderPhaseEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Review_JudgesRunPromptNotHostContinuation()
    {
        var run = await RunAsync("phase-continued", Accept, phaseCount: 2, continueOnce: true);

        run.Sends.ShouldBe(["draft-model", "draft-model", "review-model"]);
        var review = run.Contexts[2].Messages.OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>().ShouldHaveSingleItem()
            .Content.Text.ShouldNotBeNull();
        review.ShouldContain("<user-request>\nreal user\n</user-request>");
        review.ShouldNotContain("Runtime completion gate");
    }

    private sealed record PhaseRun(List<string> Sends, List<Context> Contexts, List<ProviderPhaseKind?> Requested,
        List<AgentEvent> Events, IReadOnlyList<AgentMessage> Result);

    private static async Task<PhaseRun> RunAsync(string api, string reviewReply, int phaseCount, IAgentTool? tool = null,
        string? reviewOverride = null, bool alwaysWorking = false, bool continueOnce = false)
    {
        var completionCalls = 0;
        var draft = TestHelpers.CreateTestModel(api) with { Id = "draft-model", BaseUrl = "https://api.individual.githubcopilot.com" };
        var reviewModel = draft with { Id = "review-model" };
        var repairModel = draft with { Id = "repair-model" };
        var sends = new List<string>();
        var contexts = new List<Context>();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(draft.Api, simpleStreamFactory: (model, context, _) =>
        {
            sends.Add(model.Id);
            contexts.Add(context);
            return TestStreamFactory.CreateTextResponse(model.Id switch
            {
                "review-model" => reviewReply,
                "repair-model" => "repaired answer",
                _ => "draft answer"
            });
        }));
        var client = TestHelpers.CreateLlmClient();
        var execution = new ProviderExecutionOptions { AccountIdentity = new(draft.Provider, new object(), "g", draft.BaseUrl, "mode") };
        PreparedInvocationValidator validator = (_, _) => ValueTask.CompletedTask;
        var phases = new List<ProviderModelPhase>();
        if (phaseCount > 0) phases.Add(new(ProviderPhaseKind.Review, reviewModel, new NoopLease()));
        if (phaseCount > 1) phases.Add(new(ProviderPhaseKind.Repair, repairModel, new NoopLease()));
        var resolution = phaseCount == 0
            ? new ProviderModelResolution(draft, new NoopLease())
            : new ProviderModelResolution(draft, new NoopLease(), phases);
        var requested = new List<ProviderPhaseKind?>();
        var config = TestHelpers.CreateTestConfig(draft) with
        {
            GenerationSettings = new GenerationOptions { MaxTokens = 512 },
            ProviderExecutionPreparer = (request, _) =>
            {
                requested.Add(request.Phase);
                var context = new Context(request.Context.SystemContext, [], request.Context.Tools.Select(t => t.Definition).ToArray());
                var previous = request.Previous?.Invocation;
                if (request.Phase is { } phase && reviewOverride is null)
                {
                    var primary = previous.ShouldNotBeNull();
                    primary.TryGetNextPhase(out var next, out var model).ShouldBeTrue();
                    next.ShouldBe(phase);
                    var bound = primary.BindPhase(request.Run, phase, context, request.Generation, execution, validator);
                    return Task.FromResult(new PreparedProviderExecution(model, request.Context, request.Generation, execution, bound));
                }
                if (request.Phase is not null && reviewOverride == "deny")
                    throw new ProviderPreparationException();
                var binding = previous is null
                    ? client.BindPreparedInvocation(resolution, request.Run, context, request.Generation, execution, validator)
                    : previous.BindSuccessor(request.Run, context, request.Generation, execution, validator);
                return Task.FromResult(new PreparedProviderExecution(request.Previous?.Model ?? resolution.Model,
                    request.Context, request.Generation, execution, binding));
            },
            RunCompletionPolicy = alwaysWorking || continueOnce
                ? _ => Task.FromResult(alwaysWorking || completionCalls++ == 0
                    ? BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Continue(["work"], "continue")
                    : BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Completed)
                : null
        };
        var events = new List<AgentEvent>();
        var context = new AgentContext(null, [], tool is null ? [] : [tool]);
        var result = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], context, config,
            evt => { events.Add(evt); return Task.CompletedTask; }, CancellationToken.None);
        return new(sends, contexts, requested, events, result);
    }

    private sealed class NamedTool : IAgentTool
    {
        public string Name => "named";
        public string Label => Name;
        public Tool Definition => new(Name, "Synthetic", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }));
        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default) => Task.FromResult(arguments);
        public Task<AgentToolResult> ExecuteAsync(string toolCallId, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default, AgentToolUpdateCallback? onUpdate = null)
            => Task.FromResult(new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "ok")]));
    }

    private sealed class NoopLease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
