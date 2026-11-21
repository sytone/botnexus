using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Core.Tests.ExtensionPoints.ProviderExecution;

[Collection(ApiProviderRegistryCollection.Name)]
public sealed class ProviderPreparationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loop_PreparesConcreteBeforeTransformsAndInference(bool single)
    {
        var configured = TestHelpers.CreateTestModel("preparation-test") with { Id = "configured", MaxTokens = 8000 };
        var concrete = configured with { Id = "concrete", MaxTokens = 1024, ContextWindow = 2048 };
        var calls = new List<string>();
        var provider = new TestApiProvider("preparation-test", simpleStreamFactory: (model, context, options) =>
        {
            calls.Add("inference");
            model.Id.ShouldBe("concrete");
            context.SystemPrompt.ShouldBe("concrete host prompt");
            options.ShouldNotBeNull().MaxTokens.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(1024);
            return TestStreamFactory.CreateTextResponse("done");
        });
        using var registration = TestHelpers.RegisterProvider(provider);
        var config = TestHelpers.CreateTestConfig(configured) with
        {
            GenerationSettings = new GenerationOptions { MaxTokens = 4000 },
            ProviderExecutionPreparer = (request, _) =>
            {
                calls.Add("prepare");
                request.ConfiguredModel.Id.ShouldBe("configured");
                request.RoutingPrompt.ShouldBe("real user");
                return Task.FromResult(new PreparedProviderExecution(concrete,
                    request.Context with { SystemPrompt = "concrete host prompt" }, request.Generation, request.Execution));
            },
            AgentContextTransformer = (messages, _) =>
            {
                calls.Add("transform");
                calls[0].ShouldBe("prepare");
                return Task.FromResult(messages);
            }
        };
        if (single)
            _ = await AgentLoopRunner.RunSingleProviderTurnAsync(new BotNexus.Agent.Core.Types.UserMessage("real user"),
                new AgentContext("configured prompt", [], []), config, _ => Task.CompletedTask, CancellationToken.None);
        else
            _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")],
                new AgentContext("configured prompt", [], []), config, _ => Task.CompletedTask, CancellationToken.None);
        calls.ShouldBe(["prepare", "transform", "inference"]);
        config.Model.Id.ShouldBe("configured");
    }

    [Fact]
    public async Task Preparation_Throw_DeniesBeforeCompactionOrInference()
    {
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("preparation-denial", simpleStreamFactory: (_, _, _) =>
        { sends++; return TestStreamFactory.CreateTextResponse("must not run"); }));
        var config = TestHelpers.CreateTestConfig(TestHelpers.CreateTestModel("preparation-denial")) with
        {
            ProviderExecutionPreparer = (_, _) => throw new ProviderPreparationException(),
            ContextCompactionService = _ => throw new Exception("compaction must not run")
        };
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync(
            [new BotNexus.Agent.Core.Types.UserMessage("user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(0);
    }

    [Fact]
    public async Task PendingSteering_IsRoutingInputBeforeCompaction()
    {
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("preparation-steer", simpleStreamFactory: (_, _, _) => TestStreamFactory.CreateTextResponse("done")));
        string? routing = null;
        var config = TestHelpers.CreateTestConfig(TestHelpers.CreateTestModel("preparation-steer")) with
        {
            SteeringMessageProvider = _ => Task.FromResult<IReadOnlyList<AgentMessage>>([new BotNexus.Agent.Core.Types.UserMessage("latest admitted steering")]),
            ProviderExecutionPreparer = (request, _) =>
            {
                routing = request.RoutingPrompt;
                return Task.FromResult(new PreparedProviderExecution(request.ConfiguredModel, request.Context, request.Generation, request.Execution));
            },
            ContextCompactionService = _ =>
            {
                routing.ShouldBe("latest admitted steering");
                return Task.FromResult<AgentContext?>(null);
            }
        };
        // Only first queue drain returns input, so no follow-up cycle is generated.
        var drained = false;
        config = config with { SteeringMessageProvider = _ =>
        {
            if (drained) return Task.FromResult<IReadOnlyList<AgentMessage>>([]);
            drained = true;
            return Task.FromResult<IReadOnlyList<AgentMessage>>([new BotNexus.Agent.Core.Types.UserMessage("latest admitted steering")]);
        } };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("initial")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
        routing.ShouldBe("latest admitted steering");
    }

    [Fact]
    public async Task TrustedBinding_IsOpaqueAndResolutionAloneCannotStream()
    {
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("preparation-bind", simpleStreamFactory: (_, _, _) =>
        { sends++; return TestStreamFactory.CreateTextResponse("done"); }));
        var client = TestHelpers.CreateLlmClient();
        var model = TestHelpers.CreateTestModel("preparation-bind");
        using var lease = new Lease();
        var resolution = new ProviderModelResolution(model, lease);
        var context = new Context("prompt", [], []);
        Should.Throw<ProviderPreparationException>(() => client.StreamSimple(resolution.Model, context, new SimpleStreamOptions()));
        sends.ShouldBe(0);
        using var run = ProviderInvocationRun.Create();
        using var invocation = client.BindPreparedInvocation(resolution, run, (_, _) => ValueTask.CompletedTask);
        var generation = new GenerationOptions { MaxTokens = 1024 };
        var request = invocation.CreateRequest(context, generation);
        await invocation.ValidateAsync(resolution.Model, context, generation, null, request, CancellationToken.None);
        run.Dispose();
        await Should.ThrowAsync<ProviderPreparationException>(async () => await invocation.ValidateAsync(resolution.Model, context, generation, null, request, CancellationToken.None));
        typeof(PreparedProviderInvocation).GetConstructors().ShouldBeEmpty();
    }

    private sealed class Lease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
