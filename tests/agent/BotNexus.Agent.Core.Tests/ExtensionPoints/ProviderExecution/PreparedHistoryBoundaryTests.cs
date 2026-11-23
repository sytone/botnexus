using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.Tests.ExtensionPoints.ProviderExecution;

[Collection(ApiProviderRegistryCollection.Name)]
public sealed class PreparedHistoryBoundaryTests
{
    private static AgentMessage[] History() => [new UserMessage("prior user"), new AssistantAgentMessage("prior assistant")];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationCannotDropOrRewritePriorPrefix(bool compact)
    {
        var selected = TestHelpers.CreateTestModel("prior-prefix-denial");
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("bad"); }));
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new PreparedProviderExecution(selected,
                compact ? request.Context : request.Context with { Messages = [new UserMessage("current")] }, request.Generation, request.Execution)),
            ContextCompactionService = compact ? _ => Task.FromResult<AgentContext?>(new AgentContext(null, [new UserMessage("compacted prefix")], [])) : null
        };
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new UserMessage("current")],
            new AgentContext(null, History(), []), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealAgent_PreparedCurrentTailAndPriorPrefixStayConsistent(bool prepared)
    {
        var selected = TestHelpers.CreateTestModel("real-agent-prepared-history");
        var snapshots = new List<string[]>();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, context, _) =>
        {
            snapshots.Add(context.Messages.Where(message => !message.IsRequestOnlyContext)
                .OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>().Select(message => message.Content.Text ?? string.Empty).ToArray());
            return TestStreamFactory.CreateTextResponse("answer");
        }));
        var options = TestHelpers.CreateTestOptions(new AgentInitialState(Messages: History()), selected) with
        {
            ProviderExecutionPreparer = prepared ? (request, _) => Task.FromResult(new PreparedProviderExecution(selected,
                request.Context with { Messages = [.. request.Context.Messages.Take(2), new UserMessage("prepared current")] }, request.Generation, request.Execution)) : null
        };
        var agent = new BotNexus.Agent.Core.Agent(options);
        var events = new List<AgentEvent>();
        using var subscription = agent.Subscribe((evt, _) => { events.Add(evt); return Task.CompletedTask; });
        var result = await agent.PromptAsync("current");
        var expected = prepared ? "prepared current" : "current";
        snapshots.ShouldHaveSingleItem().ShouldBe(["prior user", expected]);
        result.OfType<UserMessage>().ShouldHaveSingleItem().Content.ShouldBe(expected);
        result.OfType<AssistantAgentMessage>().ShouldHaveSingleItem().Content.ShouldBe("answer");
        events.OfType<AgentEndEvent>().ShouldHaveSingleItem().Messages.ShouldBe(result);
        agent.State.Messages.Count.ShouldBe(4);
        agent.State.Messages.Take(2).ShouldBe(History());
        agent.State.Messages.OfType<UserMessage>().Select(user => user.Content).ShouldBe(["prior user", expected]);
        agent.State.Messages.OfType<AssistantAgentMessage>().Last().Content.ShouldBe("answer");
        agent.State.Messages.OfType<UserMessage>().ShouldAllBe(message => !message.Content.Contains("[Tool capacity", StringComparison.Ordinal));
    }
    [Fact]
    public async Task NonemptyHistory_CompletionContinuationRetainsCurrentTailAndPendingOnce()
    {
        var selected = TestHelpers.CreateTestModel("history-completion");
        var histories = new List<string[]>();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, context, _) =>
        {
            histories.Add(context.Messages.Where(message => !message.IsRequestOnlyContext).OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>()
                .Select(user => user.Content.Text ?? string.Empty).ToArray());
            return TestStreamFactory.CreateTextResponse("answer");
        }));
        var polls = 0;
        var evaluations = 0;
        var prepared = 0;
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            SteeringMessageProvider = _ => Task.FromResult<IReadOnlyList<AgentMessage>>(++polls == 1 ? [new UserMessage("pending")] : []),
            ProviderExecutionPreparer = (request, _) =>
            {
                prepared++;
                return Task.FromResult(new PreparedProviderExecution(selected, request.Context, request.Generation, request.Execution));
            },
            RunCompletionPolicy = _ => Task.FromResult(++evaluations == 1
                ? BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Continue(["work"], "continue")
                : BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Completed)
        };
        var events = new List<AgentEvent>();
        var result = await AgentLoopRunner.RunAsync([new UserMessage("current")], new AgentContext(null, History(), []), config,
            evt => { events.Add(evt); return Task.CompletedTask; }, CancellationToken.None);
        histories.Count.ShouldBe(2);
        histories[0].ShouldBe(["prior user", "current", "pending"]);
        histories[1].Take(3).ShouldBe(histories[0]);
        prepared.ShouldBe(2);
        result.OfType<UserMessage>().Count(user => user.Content == "current").ShouldBe(1);
        result.OfType<UserMessage>().Count(user => user.Content == "pending").ShouldBe(1);
        result.OfType<AssistantAgentMessage>().Count().ShouldBe(2);
        result.ShouldNotContain(History()[0]);
        events.OfType<AgentEndEvent>().ShouldHaveSingleItem().Messages.ShouldBe(result);
    }

}
