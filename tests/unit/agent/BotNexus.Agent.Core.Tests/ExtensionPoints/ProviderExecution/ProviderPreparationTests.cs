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
            context.SystemContext.ShouldBe("concrete host prompt");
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
                    request.Context with { SystemContext = "concrete host prompt" }, request.Generation, request.Execution));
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
    public async Task Preparation_TransientThrow_RetriesWithFreshPreparationBeforeInference()
    {
        var preparations = 0;
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("preparation-transient", simpleStreamFactory: (_, _, _) =>
        { sends++; return TestStreamFactory.CreateTextResponse("recovered"); }));
        var configured = TestHelpers.CreateTestModel("preparation-transient");
        var config = TestHelpers.CreateTestConfig(configured) with
        {
            MaxRetryDelayMs = 1,
            ProviderExecutionPreparer = (_, _) =>
            {
                preparations++;
                if (preparations < 3)
                    throw new ProviderTransientPreparationException("routing temporarily unavailable");
                return Task.FromResult(new PreparedProviderExecution(configured,
                    TestHelpers.CreateEmptyContext(), new GenerationOptions { MaxTokens = 1024, ContextWindow = 2048 }, null));
            }
        };

        var result = await AgentLoopRunner.RunAsync(
            [new BotNexus.Agent.Core.Types.UserMessage("user")], TestHelpers.CreateEmptyContext(), config,
            _ => Task.CompletedTask, CancellationToken.None);

        preparations.ShouldBe(3);
        sends.ShouldBe(1);
        result.OfType<AssistantAgentMessage>().ShouldContain(message => message.Content == "recovered");
    }

    [Fact]
    public async Task Preparation_PersistentTransientThrow_SpendsFourAttemptsBeforeInference()
    {
        var preparations = 0;
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("preparation-persistent", simpleStreamFactory: (_, _, _) =>
        { sends++; return TestStreamFactory.CreateTextResponse("must not run"); }));
        var config = TestHelpers.CreateTestConfig(TestHelpers.CreateTestModel("preparation-persistent")) with
        {
            ProviderExecutionPreparer = (_, _) =>
            {
                preparations++;
                throw new ProviderTransientPreparationException("routing temporarily unavailable");
            }
        };

        await Should.ThrowAsync<ProviderTransientPreparationException>(() => AgentLoopRunner.RunAsync(
            [new BotNexus.Agent.Core.Types.UserMessage("user")], TestHelpers.CreateEmptyContext(), config,
            _ => Task.CompletedTask, CancellationToken.None));

        preparations.ShouldBe(4);
        sends.ShouldBe(0);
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
        var model = TestHelpers.CreateTestModel("preparation-bind") with { BaseUrl = "https://api.individual.githubcopilot.com" };
        using var lease = new Lease();
        var resolution = new ProviderModelResolution(model, lease);
        var context = new Context("prompt", [], []);
        Should.Throw<ProviderPreparationException>(() => client.StreamSimple(resolution.Model, context, new SimpleStreamOptions()));
        sends.ShouldBe(0);
        using var run = ProviderInvocationRun.Create();
        var generation = new GenerationOptions { MaxTokens = 1024 };
        var execution = new ProviderExecutionOptions { AccountIdentity = new(model.Provider, new object(), "g", model.BaseUrl, "synthetic-mode") };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var request = invocation.CreateRequest(context, generation);
        await invocation.ValidateAsync(resolution.Model, context, generation, execution, request, CancellationToken.None);
        run.Dispose();
        await Should.ThrowAsync<ProviderPreparationException>(async () => await invocation.ValidateAsync(resolution.Model, context, generation, execution, request, CancellationToken.None));
        typeof(PreparedProviderInvocation).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public async Task Continue_WithoutRealUser_DeniesBeforePreparation()
    {
        var calls = 0;
        var config = TestHelpers.CreateTestConfig() with
        {
            ProviderExecutionPreparer = (request, _) =>
            {
                calls++;
                return Task.FromResult(new PreparedProviderExecution(request.ConfiguredModel, request.Context, request.Generation, request.Execution));
            }
        };
        var tool = new ToolResultAgentMessage("call", "tool", new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "tool only")]), false);
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.ContinueAsync(
            new AgentContext(null, [tool], []), config, _ => Task.CompletedTask, CancellationToken.None));
        calls.ShouldBe(0);
    }

    [Fact]
    public async Task CompletionContinuation_RevalidatesSameConcreteAndOriginalSelection()
    {
        var selected = TestHelpers.CreateTestModel("prepared-continuation") with { Id = "configured" };
        var concrete = selected with { Id = "concrete" };
        var models = new List<string>();
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (model, _, _) =>
        {
            models.Add(model.Id);
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var preparations = new List<ProviderExecutionPreparationContext>();
        var evaluations = 0;
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            ProviderExecutionPreparer = (request, _) =>
            {
                preparations.Add(request);
                return Task.FromResult(new PreparedProviderExecution(concrete, request.Context, request.Generation, request.Execution));
            },
            RunCompletionPolicy = _ => Task.FromResult(++evaluations == 1
                ? BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Continue(["work"], "continue")
                : BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionDecision.Completed)
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
        models.ShouldBe(["concrete", "concrete"]);
        preparations.Count.ShouldBe(2);
        preparations[0].Previous.ShouldBeNull();
        preparations[1].Previous.ShouldNotBeNull().Model.Id.ShouldBe("concrete");
        preparations.ShouldAllBe(request => request.ConfiguredModel.Id == "configured");
        ReferenceEquals(preparations[0].Run, preparations[1].Run).ShouldBeTrue();
        config.Model.Id.ShouldBe("configured");
    }

    [Fact]
    public async Task Binding_CopiesPreservePair_WrongModelRequestAndDisposedRunDeny()
    {
        var model = TestHelpers.CreateTestModel("prepared-copy") with { BaseUrl = "https://api.individual.githubcopilot.com" };
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider(model.Api, simpleStreamFactory: (_, _, options) =>
        {
            options.ShouldNotBeNull().PreparedInvocation.ShouldNotBeNull();
            options.PreparedRequest.ShouldNotBeNull();
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var client = TestHelpers.CreateLlmClient();
        var resolution = new ProviderModelResolution(model, new Lease());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 1024 };
        var accountExecution = new ProviderExecutionOptions { AccountIdentity = new(model.Provider, new object(), "g", model.BaseUrl, "synthetic-mode") };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, accountExecution, (_, _) => ValueTask.CompletedTask);
        var request = invocation.CreateRequest(context, generation);
        var execution = accountExecution with { PreparedInvocation = invocation, PreparedRequest = request };
        _ = await client.CompleteSimpleAsync(resolution.Model, context, generation, execution);
        var simple = new SimpleStreamOptions { MaxTokens = 1024, PreparedInvocation = invocation, PreparedRequest = request };
        var copied = simple with { };
        ReferenceEquals(copied.PreparedInvocation, invocation).ShouldBeTrue();
        ReferenceEquals(copied.PreparedRequest, request).ShouldBeTrue();
        var baseOptions = BotNexus.Agent.Providers.Core.Utilities.SimpleOptionsHelper.BuildBaseOptions(resolution.Model, copied, "synthetic");
        ReferenceEquals(baseOptions.PreparedInvocation, invocation).ShouldBeTrue();
        ReferenceEquals(baseOptions.PreparedRequest, request).ShouldBeTrue();
        Should.Throw<ProviderPreparationException>(() => client.Stream(resolution.Model with { Id = "other" }, context, baseOptions));
        Should.Throw<ProviderPreparationException>(() => client.Stream(resolution.Model, new Context("other", [], []), baseOptions));
        var anotherResolution = new ProviderModelResolution(model, new Lease());
        using var anotherRun = ProviderInvocationRun.Create();
        using var anotherInvocation = client.BindPreparedInvocation(anotherResolution, anotherRun, context, generation, accountExecution, (_, _) => ValueTask.CompletedTask);
        var wrongPair = baseOptions with { PreparedInvocation = anotherInvocation };
        Should.Throw<ProviderPreparationException>(() => client.Stream(resolution.Model, context, wrongPair));
        run.Dispose();
        Should.Throw<ProviderPreparationException>(() => client.StreamSimple(resolution.Model, context, copied));
    }

    [Fact]
    public async Task Resolver_QueryDoesNotAuthorizeDirectExecution()
    {
        var provider = new ResolverProvider();
        var registry = new BotNexus.Agent.Providers.Core.Registry.ApiProviderRegistry();
        registry.Register(provider);
        var client = new LlmClient(registry, new BotNexus.Agent.Providers.Core.Registry.ModelRegistry());
        var selected = TestHelpers.CreateTestModel(provider.Api);
        var context = new Context("prompt", [], []);
        var resolution = await client.ResolveModelAsync(selected, context, new GenerationOptions(), null);
        resolution.Model.Id.ShouldBe("resolved");
        provider.Resolutions.ShouldBe(1);
        Should.Throw<ProviderPreparationException>(() => client.StreamSimple(selected, context));
        await Should.ThrowAsync<ProviderPreparationException>(() => client.CompleteAsync(resolution.Model, context));
        provider.Inferences.ShouldBe(0);
    }

    [Fact]
    public async Task BudgetSummary_PreparesSameConcreteWithNoToolsAndBoundedIntent()
    {
        var tool = new SummaryTool();
        var selected = TestHelpers.CreateTestModel("prepared-summary") with { Id = "configured", MaxTokens = 512 };
        var calls = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (model, context, options) =>
        {
            model.Id.ShouldBe("concrete");
            if (++calls == 1) return TestStreamFactory.CreateToolCallResponse(("call", tool.Name, new Dictionary<string, object?>()));
            options.ShouldNotBeNull().ToolChoiceMode.ShouldBe(ToolChoice.None);
            options.MaxTokens.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(512);
            options.Reasoning.ShouldBeNull();
            context.Tools.ShouldBeEmpty();
            return TestStreamFactory.CreateTextResponse("summary");
        }));
        var preparationCalls = 0;
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            MaxToolResults = 1,
            GenerationSettings = new GenerationOptions { MaxTokens = 4000, Reasoning = ThinkingLevel.High },
            ProviderExecutionPreparer = (request, _) =>
            {
                if (++preparationCalls == 2)
                {
                    request.Previous.ShouldNotBeNull();
                    request.Generation.ToolChoiceMode.ShouldBe(ToolChoice.None);
                    request.Generation.Reasoning.ShouldBeNull();
                    request.RoutingPrompt.ShouldBe("real user");
                }
                return Task.FromResult(new PreparedProviderExecution(selected with { Id = "concrete" }, request.Context,
                    request.Generation with { MaxTokens = 9999, Reasoning = ThinkingLevel.High }, request.Execution));
            }
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")],
            new AgentContext(null, [], [tool]), config, _ => Task.CompletedTask, CancellationToken.None);
        calls.ShouldBe(2);
        preparationCalls.ShouldBe(2);
        tool.Calls.ShouldBe(1);
    }

    private sealed class SummaryTool : BotNexus.Agent.Core.Tools.IAgentTool
    {
        public int Calls { get; private set; }
        public string Name => "summary-tool";
        public string Label => Name;
        public Tool Definition => new(Name, "Synthetic", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }));
        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default) => Task.FromResult(arguments);
        public Task<AgentToolResult> ExecuteAsync(string toolCallId, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default, AgentToolUpdateCallback? onUpdate = null)
        {
            Calls++;
            return Task.FromResult(new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "evidence")]));
        }
    }

    private sealed class ResolverProvider : BotNexus.Agent.Providers.Core.Registry.IApiProvider, IProviderModelResolver
    {
        public string Api => "prepared-resolver";
        public int Resolutions { get; private set; }
        public int Inferences { get; private set; }
        public Task<ProviderModelResolution> ResolveAsync(ProviderModelResolutionRequest request, CancellationToken cancellationToken)
        {
            Resolutions++;
            return Task.FromResult(new ProviderModelResolution(request.SelectedModel with { Id = "resolved" }, new Lease()));
        }
        public bool AdmitsConcrete(LlmModel concrete) => true;
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
        { Inferences++; return TestStreamFactory.CreateTextResponse("must not run"); }
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
            => Stream(model, context, options);
    }

    private sealed class Lease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
