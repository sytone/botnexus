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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignOrDeadRunBinding_DeniesBeforeInference(bool dead)
    {
        var selected = TestHelpers.CreateTestModel("foreign-binding") with { BaseUrl = "https://api.individual.githubcopilot.com" };
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("bad"); }));
        using var foreignRun = ProviderInvocationRun.Create();
        var execution = new ProviderExecutionOptions { AccountIdentity = new(selected.Provider, new object(), "g", selected.BaseUrl, "mode") };
        var generation = new GenerationOptions { MaxTokens = 512 };
        var client = TestHelpers.CreateLlmClient();
        var resolution = new ProviderModelResolution(selected, new CountingLease());
        using var binding = client.BindPreparedInvocation(resolution, foreignRun, new Context(null, [], []), generation, execution, (_, _) => ValueTask.CompletedTask);
        if (dead) foreignRun.Dispose();
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new PreparedProviderExecution(resolution.Model, request.Context, generation, execution, binding))
        };
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(0);
    }

    [Fact]
    public async Task ReplacedBinding_DisposesPriorLeaseOnceAndKeepsSameRun()
    {
        var selected = TestHelpers.CreateTestModel("replace-binding") with { BaseUrl = "https://api.individual.githubcopilot.com" };
        var leases = new List<CountingLease>();
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("done"); }));
        var client = TestHelpers.CreateLlmClient();
        var evaluations = 0;
        var execution = new ProviderExecutionOptions { AccountIdentity = new(selected.Provider, new object(), "g", selected.BaseUrl, "mode") };
        ProviderInvocationRun? run = null;
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            GenerationSettings = new GenerationOptions { MaxTokens = 512, ToolChoiceMode = ToolChoice.None },
            ProviderExecutionPreparer = (request, _) =>
            {
                if (run is not null) request.Run.ShouldBeSameAs(run);
                run = request.Run;
                var lease = new CountingLease(); leases.Add(lease);
                var resolution = new ProviderModelResolution(selected, lease);
                var binding = client.BindPreparedInvocation(resolution, request.Run, new Context(request.Context.SystemContext, [], []), request.Generation, execution, (_, _) => ValueTask.CompletedTask);
                return Task.FromResult(new PreparedProviderExecution(resolution.Model, request.Context, request.Generation, execution, binding));
            },
            RunCompletionPolicy = _ => Task.FromResult(++evaluations == 1
                ? BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Continue(["work"], "continue")
                : BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Completed)
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
        sends.ShouldBe(2);
        leases.Count.ShouldBe(2);
        leases.ShouldAllBe(lease => lease.Disposals == 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_AuthoritativePreparationOrValidatorDenial_StopsNextInference(bool validator)
    {
        var selected = TestHelpers.CreateTestModel("retry-prepared-denial") with { BaseUrl = "https://api.individual.githubcopilot.com" };
        var sends = 0;
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, _) =>
        { sends++; throw new InvalidOperationException("context length exceeded"); }));
        var preparationCalls = 0;
        var validationCalls = 0;
        var execution = new ProviderExecutionOptions { AccountIdentity = new(selected.Provider, new object(), "g", selected.BaseUrl, "mode") };
        var client = TestHelpers.CreateLlmClient();
        var resolution = new ProviderModelResolution(selected, new CountingLease());
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            GenerationSettings = new GenerationOptions { MaxTokens = 512, ToolChoiceMode = ToolChoice.None },
            ProviderExecutionPreparer = (request, _) =>
            {
                if (++preparationCalls > 1 && !validator) throw new ProviderPreparationException();
                var binding = request.Previous?.Invocation ?? client.BindPreparedInvocation(resolution, request.Run,
                    new Context(request.Context.SystemContext, [], []), request.Generation, execution, (_, _) =>
                    { if (++validationCalls > 1) throw new ProviderPreparationException(); return ValueTask.CompletedTask; });
                return Task.FromResult(new PreparedProviderExecution(resolution.Model, request.Context, request.Generation, execution, binding));
            }
        };
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(1);
        preparationCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostResponseRecovery_UsesConcreteProviderCapabilities(bool concreteRecovers)
    {
        var configured = TestHelpers.CreateTestModel("configured-capability");
        var concrete = configured with { Api = "concrete-capability", Id = "concrete" };
        using var configuredProvider = TestHelpers.RegisterProvider(new TestApiProvider(configured.Api,
            simpleStreamFactory: (_, _, _) => throw new InvalidOperationException("configured provider must not run"),
            capabilities: new BotNexus.Agent.Providers.Core.Registry.ProviderCapabilities(RecoversLeakedToolCallMarkup: !concreteRecovers)));
        var calls = 0;
        using var concreteProvider = TestHelpers.RegisterProvider(new TestApiProvider(concrete.Api, simpleStreamFactory: (_, _, _) =>
            ++calls == 1 ? TestStreamFactory.CreateTextResponse("<invoke name=\"record\"><parameter name=\"value\">synthetic</parameter></invoke>")
                : TestStreamFactory.CreateTextResponse("done"),
            capabilities: new BotNexus.Agent.Providers.Core.Registry.ProviderCapabilities(RecoversLeakedToolCallMarkup: concreteRecovers)));
        var tool = new RecordingTool();
        var config = TestHelpers.CreateTestConfig(configured) with
        {
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new PreparedProviderExecution(concrete, request.Context, request.Generation, request.Execution))
        };
        var result = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], new AgentContext(null, [], [tool]), config, _ => Task.CompletedTask, CancellationToken.None);
        tool.Calls.ShouldBe(concreteRecovers ? 1 : 0);
        calls.ShouldBe(concreteRecovers ? 2 : 1);
        if (concreteRecovers) result.OfType<ToolResultAgentMessage>().ShouldHaveSingleItem();
        else result.OfType<AssistantAgentMessage>().ShouldHaveSingleItem().Content.ShouldContain("<invoke");
    }

    [Fact]
    public async Task DeferredSteering_IsAdmittedOnceAtIdleBeforePreparation()
    {
        var selected = TestHelpers.CreateTestModel("prepared-deferred");
        var tool = new RecordingTool();
        var calls = 0;
        var histories = new List<string[]>();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, context, _) =>
        {
            histories.Add(context.Messages.Where(message => !message.IsRequestOnlyContext).OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>()
                .Select(user => user.Content.Text ?? string.Empty).ToArray());
            if (++calls == 1) return TestStreamFactory.CreateToolCallResponse(("call", tool.Name, new Dictionary<string, object?>()));
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var drains = 0;
        var routeInputs = new List<string?>();
        var deferred = new BotNexus.Agent.Core.Types.UserMessage("deferred admitted user") { DeferWhileBusy = true };
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            SteeringMessageProvider = _ => Task.FromResult<IReadOnlyList<AgentMessage>>(++drains == 2 ? [deferred] : []),
            ProviderExecutionPreparer = (request, _) =>
            {
                routeInputs.Add(request.RoutingPrompt);
                return Task.FromResult(new PreparedProviderExecution(selected, request.Context, request.Generation, request.Execution));
            }
        };
        var result = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], new AgentContext(null, [], [tool]), config, _ => Task.CompletedTask, CancellationToken.None);
        tool.Calls.ShouldBe(1);
        calls.ShouldBe(3);
        histories[0].ShouldBe(["real user"]);
        histories[1].ShouldBe(["real user"]);
        histories[2].ShouldBe(["real user", "deferred admitted user"]);
        routeInputs.ShouldBe(["real user", "real user", "deferred admitted user"]);
        result.OfType<BotNexus.Agent.Core.Types.UserMessage>().Count(user => user.Content == deferred.Content).ShouldBe(1);
    }

    [Fact]
    public async Task StaticAbsentPreparer_RetainsCompactionTransformCredentialInferenceOrder()
    {
        var selected = TestHelpers.CreateTestModel("static-preparation-order");
        var calls = new List<string>();
        using var provider = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (_, _, _) =>
        { calls.Add("inference"); return TestStreamFactory.CreateTextResponse("done"); }));
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            ContextCompactionService = _ => { calls.Add("compact"); return Task.FromResult<AgentContext?>(null); },
            ProviderExecutionOptionsProvider = (_, _) => { calls.Add("credential"); return Task.FromResult<ProviderExecutionOptions?>(null); },
            AgentContextTransformer = (messages, _) => { calls.Add("transform"); return Task.FromResult(messages); }
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
        calls.ShouldBe(["compact", "credential", "transform", "inference"]);
    }

    private sealed class RecordingTool : BotNexus.Agent.Core.Tools.IAgentTool
    {
        public int Calls { get; private set; }
        public string Name => "record";
        public string Label => Name;
        public Tool Definition => new(Name, "Synthetic", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }));
        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default) => Task.FromResult(arguments);
        public Task<AgentToolResult> ExecuteAsync(string toolCallId, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default, AgentToolUpdateCallback? onUpdate = null)
        {
            Calls++;
            return Task.FromResult(new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "ok")]));
        }
    }

    private sealed class CountingLease : IProviderExecutionLease
    {
        public int Disposals { get; private set; }
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() => Disposals++;
    }

}
