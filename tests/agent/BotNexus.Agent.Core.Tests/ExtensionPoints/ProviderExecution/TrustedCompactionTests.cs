using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Core.Tests.ExtensionPoints.ProviderExecution;

[Collection(ApiProviderRegistryCollection.Name)]
public sealed class TrustedCompactionTests
{
    private static AgentMessage[] History() => [new UserMessage("old user"), new AssistantAgentMessage("old answer"), new UserMessage("retained"), new AssistantAgentMessage("retained answer")];

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TrustedReplacement_RetainsCurrentTailOnceAndReturnsExactRunMessages(bool realAgent, bool usePreparer)
    {
        var model = TestHelpers.CreateTestModel("trusted-compact-success");
        var calls = 0;
        var tool = new RetainedTool();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(model.Api, simpleStreamFactory: (_, context, _) =>
        {
            calls++;
            context.SystemContext.ShouldBe("new summary");
            context.Tools.ShouldHaveSingleItem().Name.ShouldBe(tool.Name);
            context.Messages.Where(message => !message.IsRequestOnlyContext).OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>()
                .Select(user => user.Content.Text).ShouldBe(["retained", "current", "pending"]);
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var polls = 0;
        TrustedContextCompactionService compact = (request, _) =>
        {
            request.PriorHistoryCount.ShouldBe(4);
            request.Context.Messages.OfType<UserMessage>().Select(user => user.Content).ShouldBe(["old user", "retained", "current", "pending"]);
            return Task.FromResult<TrustedContextTransition?>(request.Stage(new AgentContext("new summary", History().Skip(2).ToArray(), request.Context.Tools)));
        };
        var events = new List<AgentEvent>();
        Task Emit(AgentEvent evt) { events.Add(evt); return Task.CompletedTask; }
        ProviderExecutionPreparer? prepare = usePreparer
            ? (request, _) => Task.FromResult(new PreparedProviderExecution(model, request.Context, request.Generation, request.Execution))
            : null;
        IReadOnlyList<AgentMessage> result;
        if (realAgent)
        {
            var options = TestHelpers.CreateTestOptions(new AgentInitialState(SystemContext: "old prompt", Messages: History(), Tools: [tool]), model) with
            {
                ProviderExecutionPreparer = prepare,
                TrustedContextCompactionService = compact,
                SteeringMessageProvider = _ => Task.FromResult<IReadOnlyList<AgentMessage>>(++polls == 1 ? [new UserMessage("pending")] : [])
            };
            var agent = new BotNexus.Agent.Core.Agent(options);
            using var subscription = agent.Subscribe((evt, _) => Emit(evt));
            result = await agent.PromptAsync("current");
            agent.State.SystemContext.ShouldBe("new summary");
            agent.State.Messages.Count.ShouldBe(5);
            agent.State.Messages.Take(2).ShouldBe(History().Skip(2));
            agent.State.RunStartIndex.ShouldBe(2);
        }
        else
        {
            var config = TestHelpers.CreateTestConfig(model) with
            {
                ProviderExecutionPreparer = prepare,
                TrustedContextCompactionService = compact,
                SteeringMessageProvider = _ => Task.FromResult<IReadOnlyList<AgentMessage>>(++polls == 1 ? [new UserMessage("pending")] : [])
            };
            result = await AgentLoopRunner.RunAsync([new UserMessage("current")], new AgentContext("old prompt", History(), [tool]), config, Emit, CancellationToken.None);
        }
        calls.ShouldBe(1);
        result.OfType<UserMessage>().Select(user => user.Content).ShouldBe(["current", "pending"]);
        result.OfType<AssistantAgentMessage>().ShouldHaveSingleItem().Content.ShouldBe("done");
        events.OfType<AgentEndEvent>().ShouldHaveSingleItem().Messages.ShouldBe(result);
    }

    [Theory]
    [InlineData("rewrite")]
    [InlineData("drop")]
    [InlineData("publication")]
    [InlineData("cancel-at-accept")]
    [InlineData("invalidate-at-accept")]
    public async Task RejectedTrustedPreparation_DoesNotCommitStateOrInfer_AndNextRunRecovers(string failure)
    {
        var model = TestHelpers.CreateTestModel("trusted-compact-rejection");
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(model.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("done"); }));
        var reject = true;
        ProviderInvocationRun? capturedRun = null;
        using var cancellation = new CancellationTokenSource();
        var publication = new ControlledPublication(
            () =>
            {
                if (failure == "cancel-at-accept") cancellation.Cancel();
                if (failure == "invalidate-at-accept") capturedRun?.Dispose();
            });
        var agent = new BotNexus.Agent.Core.Agent(TestHelpers.CreateTestOptions(new AgentInitialState(SystemContext: "old prompt", Messages: History()), model) with
        {
            TrustedContextCompactionService = (request, _) => Task.FromResult<TrustedContextTransition?>(reject
                ? request.Stage(new AgentContext("new summary", [new UserMessage("trusted prefix")], request.Context.Tools)) : null),
            ProviderExecutionPreparer = (request, _) =>
            {
                capturedRun = request.Run;
                var context = request.Context.SystemContext == "new summary" && failure is not ("publication" or "cancel-at-accept" or "invalidate-at-accept")
                    ? request.Context with { Messages = failure == "drop" ? request.Context.Messages.Skip(1).ToArray() : [new UserMessage("forged"), .. request.Context.Messages.Skip(1)] }
                    : request.Context;
                return Task.FromResult(new PreparedProviderExecution(model, context, request.Generation, request.Execution)
                {
                    Publication = reject && request.Context.SystemContext == "new summary" && failure is not ("rewrite" or "drop")
                        ? failure == "publication" ? new DeniedPublication() : publication
                        : null
                });
            }
        });
        var first = await agent.PromptAsync("first", cancellation.Token);
        if (failure == "cancel-at-accept")
            first.ShouldHaveSingleItem().ShouldBeOfType<AssistantAgentMessage>().FinishReason.ShouldBe(BotNexus.Agent.Providers.Core.Models.StopReason.Aborted);
        else if (failure == "invalidate-at-accept")
            first.ShouldHaveSingleItem().ShouldBeOfType<AssistantAgentMessage>().FinishReason.ShouldBe(BotNexus.Agent.Providers.Core.Models.StopReason.Error);
        sends.ShouldBe(0);
        agent.State.SystemContext.ShouldBe("old prompt");
        agent.State.Messages.Take(4).ShouldBe(History());
        agent.State.Messages.OfType<UserMessage>().ShouldNotContain(user => user.Content == "trusted prefix" || user.Content == "forged");
        reject = false;
        if (failure is "cancel-at-accept" or "invalidate-at-accept") return;
        _ = await agent.PromptAsync("second");
        sends.ShouldBe(1);
        agent.State.SystemContext.ShouldBe("old prompt");
    }

    [Fact]
    public async Task CancelledTransition_CannotBeReusedByLaterRun()
    {
        var model = TestHelpers.CreateTestModel("trusted-compact-stale");
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(model.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("bad"); }));
        using var cancellation = new CancellationTokenSource();
        TrustedContextTransition? retained = null;
        var first = true;
        var config = TestHelpers.CreateTestConfig(model) with
        {
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new PreparedProviderExecution(model, request.Context, request.Generation, request.Execution)),
            TrustedContextCompactionService = (request, _) =>
            {
                if (first)
                {
                    retained = request.Stage(new AgentContext("new summary", [new UserMessage("trusted prefix")], []));
                    cancellation.Cancel();
                }
                return Task.FromResult(retained);
            }
        };
        await Should.ThrowAsync<OperationCanceledException>(() => AgentLoopRunner.RunAsync([new UserMessage("first")], new AgentContext("old", History(), []), config, _ => Task.CompletedTask, cancellation.Token));
        retained.ShouldNotBeNull();
        first = false;
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new UserMessage("second")], new AgentContext("old", History(), []), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(0);
    }

    [Fact]
    public async Task ConsumedTransition_CannotBeReusedAtAnotherBoundary()
    {
        var model = TestHelpers.CreateTestModel("trusted-compact-reuse");
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(model.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("done"); }));
        TrustedContextTransition? retained = null;
        var config = TestHelpers.CreateTestConfig(model) with
        {
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new PreparedProviderExecution(model, request.Context, request.Generation, request.Execution)),
            TrustedContextCompactionService = (request, _) => Task.FromResult<TrustedContextTransition?>(retained ??= request.Stage(new AgentContext("new summary", [], [])))
        };
        _ = await AgentLoopRunner.RunAsync([new UserMessage("first")], new AgentContext("old", History(), []), config, _ => Task.CompletedTask, CancellationToken.None);
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new UserMessage("second")], new AgentContext("old", History(), []), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(1);
    }

    private sealed class RetainedTool : BotNexus.Agent.Core.Tools.IAgentTool
    {
        public string Name => "retained_tool";
        public string Label => Name;
        public BotNexus.Agent.Providers.Core.Models.Tool Definition => new(Name, "retained", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }));
        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default) => Task.FromResult(arguments);
        public Task<AgentToolResult> ExecuteAsync(string toolCallId, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default, AgentToolUpdateCallback? onUpdate = null) => Task.FromResult(new AgentToolResult([]));
    }

    private sealed class DeniedPublication : IPreparedExecutionPublication
    {
        public void Accept(CancellationToken cancellationToken) => throw new ProviderPreparationException();
        public void Reject() { }
    }

    private sealed class ControlledPublication(Action onAccept) : IPreparedExecutionPublication
    {
        public int RejectCount { get; private set; }
        public void Accept(CancellationToken cancellationToken) => onAccept();
        public void Reject() => RejectCount++;
    }
}
