using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.Tests.ExtensionPoints.ProviderExecution;

[Collection(ApiProviderRegistryCollection.Name)]
public sealed class PreparedTimelineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Normal_HostReplacementIsLiveAndPendingIsNotAppendedTwice(bool compact)
    {
        var selected = TestHelpers.CreateTestModel("prepared-timeline");
        var replacement = new BotNexus.Agent.Core.Types.UserMessage("host replacement");
        var steering = new BotNexus.Agent.Core.Types.UserMessage("pending steering");
        var seen = new List<string>();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, context, _) =>
        {
            seen.AddRange(context.Messages.Where(message => !message.IsRequestOnlyContext).OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>()
                .Select(user => user.Content.Text ?? string.Empty));
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var polled = false;
        var contexts = new List<IReadOnlyList<AgentMessage>>();
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            SteeringMessageProvider = _ =>
            {
                if (polled) return Task.FromResult<IReadOnlyList<AgentMessage>>([]);
                polled = true;
                return Task.FromResult<IReadOnlyList<AgentMessage>>([steering]);
            },
            ProviderExecutionPreparer = (request, _) =>
            {
                contexts.Add(request.Context.Messages);
                return Task.FromResult(new PreparedProviderExecution(selected, request.Context with { Messages = [replacement, steering] }, request.Generation, request.Execution));
            },
            ContextCompactionService = compact ? _ => Task.FromResult<AgentContext?>(new AgentContext("compacted", [replacement, steering], [])) : null
        };
        var events = new List<AgentEvent>();
        var result = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("original")], TestHelpers.CreateEmptyContext(), config,
            evt => { events.Add(evt); return Task.CompletedTask; }, CancellationToken.None);
        seen.ShouldBe(["host replacement", "pending steering"]);
        contexts[0].OfType<BotNexus.Agent.Core.Types.UserMessage>().Select(user => user.Content).ShouldBe(["original", "pending steering"]);
        events.OfType<AgentEndEvent>().ShouldHaveSingleItem().Messages.OfType<BotNexus.Agent.Core.Types.UserMessage>()
            .Select(user => user.Content).ShouldBe(["host replacement", "pending steering"]);
        result.OfType<BotNexus.Agent.Core.Types.UserMessage>().Count(user => user.Content == "pending steering").ShouldBe(1);
    }

    [Theory]
    [InlineData(null, 1500, 1500)]
    [InlineData(3000, 1500, 1500)]
    [InlineData(1000, 1500, 1000)]
    [InlineData(9000, 8000, 4096)]
    public async Task Preparation_ContextWindowIsMinimumOfCallerConcreteAndHost(int? requested, int host, int expected)
    {
        var selected = TestHelpers.CreateTestModel("prepared-context-min");
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, options) =>
        {
            options.ShouldNotBeNull().ContextWindow.ShouldBe(expected);
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            GenerationSettings = new GenerationOptions { ContextWindow = requested },
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new PreparedProviderExecution(selected, request.Context,
                request.Generation with { ContextWindow = host }, request.Execution))
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("context")]
    [InlineData("generation")]
    public async Task NullPreparedComponent_DeniesBeforeInference(string field)
    {
        var sends = 0;
        var selected = TestHelpers.CreateTestModel("prepared-null");
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("bad"); }));
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            ProviderExecutionPreparer = (request, _) =>
            {
                var constructor = typeof(PreparedProviderExecution).GetConstructors().Single();
                var result = constructor.Invoke([field == "model" ? null : selected, field == "context" ? null : request.Context,
                    field == "generation" ? null : request.Generation, request.Execution, null]).ShouldBeOfType<PreparedProviderExecution>();
                return Task.FromResult(result);
            }
        };
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(0);
    }
}
