using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.Tests.ExtensionPoints.ProviderExecution;

[Collection(ApiProviderRegistryCollection.Name)]
public sealed class PreparedBindingSafetyTests
{
    [Theory]
    [InlineData("generation")]
    [InlineData("supplier")]
    [InlineData("mode")]
    [InlineData("endpoint")]
    [InlineData("instance")]
    [InlineData("credential")]
    [InlineData("headers")]
    [InlineData("payload")]
    public async Task Binding_AccountOrExecutionChange_DeniesBeforeValidator(string change)
    {
        var client = TestHelpers.CreateLlmClient();
        var model = TestHelpers.CreateTestModel() with { BaseUrl = "https://api.individual.githubcopilot.com", Provider = "instance" };
        var resolution = new ProviderModelResolution(model, new Lease());
        using var run = ProviderInvocationRun.Create();
        var supplier = new object();
        var identity = new ProviderAccountIdentity("instance", supplier, "generation", model.BaseUrl, "copilot-exchanged");
        var execution = new ProviderExecutionOptions { AccountIdentity = identity, ApiKey = "synthetic", Headers = new() { ["safe"] = "original" } };
        var context = new Context("prepared prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048, Temperature = 0.2f, ToolChoiceMode = ToolChoice.None };
        var validators = 0;
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution,
            (_, _) => { validators++; return ValueTask.CompletedTask; });
        var request = invocation.CreateRequest(context, generation);
        await invocation.ValidateAsync(resolution.Model, context, generation, execution, request, CancellationToken.None);
        validators.ShouldBe(1);
        var changedIdentity = new ProviderAccountIdentity(change == "instance" ? "other" : "instance", change == "supplier" ? new object() : supplier,
            change == "generation" ? "rotated" : "generation", change == "endpoint" ? "https://other.githubcopilot.com" : model.BaseUrl,
            change == "mode" ? "copilot-direct-oauth" : "copilot-exchanged");
        var changed = execution with { AccountIdentity = changedIdentity };
        if (change == "credential") changed = changed with { ApiKey = "rotated" };
        if (change == "headers") execution.Headers.ShouldNotBeNull()["safe"] = "mutated";
        if (change == "payload") changed = changed with { OnPayload = (payload, _) => Task.FromResult<object?>(payload) };
        await Should.ThrowAsync<ProviderPreparationException>(async () => await invocation.ValidateAsync(resolution.Model, context, generation, changed, request, CancellationToken.None));
        validators.ShouldBe(1);
    }

    [Theory]
    [InlineData("output")]
    [InlineData("temperature")]
    [InlineData("context")]
    [InlineData("system")]
    [InlineData("tools")]
    public void Binding_RequestCannotWidenOrReplacePreparedIntent(string change)
    {
        var model = TestHelpers.CreateTestModel() with { BaseUrl = "https://api.individual.githubcopilot.com", Provider = "instance" };
        var resolution = new ProviderModelResolution(model, new Lease());
        using var run = ProviderInvocationRun.Create();
        var execution = new ProviderExecutionOptions { AccountIdentity = new("instance", new object(), "g", model.BaseUrl, "copilot-exchanged") };
        var context = new Context("prepared", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048, Temperature = 0.2f, ToolChoiceMode = ToolChoice.None };
        using var invocation = TestHelpers.CreateLlmClient().BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var altered = change switch { "output" => generation with { MaxTokens = 513 }, "temperature" => generation with { Temperature = 0.9f },
            "context" => generation with { ContextWindow = 2049 }, _ => generation };
        var input = change == "system" ? context with { SystemContext = "other" } : context;
        if (change == "tools") input = context with { Tools = [new Tool("forged", "forged", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }))] };
        Should.Throw<ProviderPreparationException>(() => invocation.CreateRequest(input, altered));
    }

    [Fact]
    public async Task ResolverWithoutLease_IsStillUnpreparedOrigin()
    {
        var registry = new BotNexus.Agent.Providers.Core.Registry.ApiProviderRegistry();
        registry.Register(new NoLeaseResolver());
        var sends = 0;
        registry.Register(new TestApiProvider("static-concrete", simpleStreamFactory: (_, _, _) =>
        { sends++; return TestStreamFactory.CreateTextResponse("must not run"); }));
        var client = new LlmClient(registry, new BotNexus.Agent.Providers.Core.Registry.ModelRegistry());
        var context = new Context(null, [], []);
        var resolution = await client.ResolveModelAsync(TestHelpers.CreateTestModel("no-lease-resolver"), context, new GenerationOptions(), null);
        Should.Throw<ProviderPreparationException>(() => client.StreamSimple(resolution.Model, context));
        sends.ShouldBe(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Loop_InvalidPreparedBudget_DeniesBeforeInference(int budget)
    {
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("bad-prepared-budget", simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("bad"); }));
        var config = TestHelpers.CreateTestConfig(TestHelpers.CreateTestModel("bad-prepared-budget")) with
        {
            ProviderExecutionPreparer = (request, _) => Task.FromResult(new BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.PreparedProviderExecution(
                request.ConfiguredModel, request.Context, request.Generation with { MaxTokens = budget }, request.Execution))
        };
        await Should.ThrowAsync<ProviderPreparationException>(() => AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None));
        sends.ShouldBe(0);
    }

    [Fact]
    public void LegacyBinding_WithLeasedOrigin_DeniesWithoutConcreteHostAttribution()
    {
        using var run = ProviderInvocationRun.Create();
        var resolution = new ProviderModelResolution(TestHelpers.CreateTestModel(), new Lease());
        Should.Throw<ProviderPreparationException>(() => TestHelpers.CreateLlmClient().BindPreparedInvocation(resolution, run, (_, _) => ValueTask.CompletedTask));
    }

    [Fact]
    public async Task Binding_LateValidatorAfterRunDisposal_DeniesAndDisposesLease()
    {
        var model = TestHelpers.CreateTestModel() with { Provider = "instance", BaseUrl = "https://api.individual.githubcopilot.com" };
        var lease = new CountingLease();
        var resolution = new ProviderModelResolution(model, lease);
        using var run = ProviderInvocationRun.Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = new ProviderExecutionOptions { AccountIdentity = new("instance", new object(), "g", model.BaseUrl, "mode") };
        var context = new Context("prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512 };
        using var invocation = TestHelpers.CreateLlmClient().BindPreparedInvocation(resolution, run, context, generation, execution,
            async (_, _) => { entered.SetResult(); await release.Task; });
        var request = invocation.CreateRequest(context, generation);
        var validation = invocation.ValidateAsync(resolution.Model, context, generation, execution, request, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        run.Dispose();
        lease.Disposals.ShouldBe(1);
        release.SetResult();
        await Should.ThrowAsync<ProviderPreparationException>(() => validation);
        invocation.Dispose();
        lease.Disposals.ShouldBe(1);
    }

    [Fact]
    public async Task Loop_CancelledPreparationCannotPublishLateConcreteState()
    {
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider("late-prepare", simpleStreamFactory: (_, _, _) => { sends++; return TestStreamFactory.CreateTextResponse("must not run"); }));
        using var cancellation = new CancellationTokenSource();
        var config = TestHelpers.CreateTestConfig(TestHelpers.CreateTestModel("late-prepare")) with
        {
            ProviderExecutionPreparer = (request, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(new BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.PreparedProviderExecution(request.ConfiguredModel,
                    request.Context, request.Generation, request.Execution));
            }
        };
        await Should.ThrowAsync<OperationCanceledException>(() => AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")],
            TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, cancellation.Token));
        sends.ShouldBe(0);
    }

    [Fact]
    public async Task Compaction_RepreparesConcretePromptBeforeTransform()
    {
        var selected = TestHelpers.CreateTestModel("prepared-compaction");
        var calls = new List<string>();
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider(selected.Api, simpleStreamFactory: (model, context, _) =>
        {
            model.Id.ShouldBe("concrete");
            context.SystemContext.ShouldBe("prepared-concrete");
            calls.Add("inference");
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var config = TestHelpers.CreateTestConfig(selected) with
        {
            ProviderExecutionPreparer = (request, _) =>
            {
                calls.Add("prepare");
                return Task.FromResult(new BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.PreparedProviderExecution(selected with { Id = "concrete" },
                    request.Context with { SystemContext = "prepared-concrete" }, request.Generation, request.Execution));
            },
            ContextCompactionService = _ =>
            {
                calls.Add("compact");
                return Task.FromResult<AgentContext?>(new AgentContext("stale-configured", [new BotNexus.Agent.Core.Types.UserMessage("retained real user")], []));
            },
            AgentContextTransformer = (messages, _) => { calls.Add("transform"); return Task.FromResult(messages); }
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
        calls.ShouldBe(["prepare", "compact", "prepare", "transform", "inference"]);
    }

    [Fact]
    public async Task RealLoop_ResolverHostBindingAndOpaqueCopies_ReachConcreteOnce()
    {
        var supplier = new object();
        var model = TestHelpers.CreateTestModel("loop-concrete") with { Provider = "instance", BaseUrl = "https://api.individual.githubcopilot.com" };
        var resolution = new ProviderModelResolution(model, new Lease());
        var sends = 0;
        using var registration = TestHelpers.RegisterProvider(new TestApiProvider(model.Api, simpleStreamFactory: (actual, context, options) =>
        {
            actual.Id.ShouldBe(model.Id);
            options.ShouldNotBeNull().PreparedInvocation.ShouldNotBeNull();
            options.PreparedRequest.ShouldNotBeNull();
            options.AccountIdentity.ShouldNotBeNull().Supplier.ShouldBeSameAs(supplier);
            sends++;
            return TestStreamFactory.CreateTextResponse("done");
        }));
        var client = TestHelpers.CreateLlmClient();
        var config = TestHelpers.CreateTestConfig(model with { Id = "configured" }) with
        {
            LlmClient = client,
            GenerationSettings = new GenerationOptions { MaxTokens = 512, ToolChoiceMode = ToolChoice.None },
            ProviderExecutionOptionsProvider = (_, _) => Task.FromResult<ProviderExecutionOptions?>(new ProviderExecutionOptions
            { AccountIdentity = new("instance", supplier, "g", model.BaseUrl, "synthetic-mode"), ApiKey = "synthetic" }),
            ProviderExecutionPreparer = (request, _) =>
            {
                var generation = request.Generation with { MaxTokens = 512 };
                var execution = request.Execution.ShouldNotBeNull();
                var invocation = client.BindPreparedInvocation(resolution, request.Run, new Context("prepared", [], []), generation, execution, (_, _) => ValueTask.CompletedTask);
                return Task.FromResult(new BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.PreparedProviderExecution(resolution.Model,
                    request.Context with { SystemContext = "prepared", Tools = [] }, generation, execution, invocation));
            }
        };
        _ = await AgentLoopRunner.RunAsync([new BotNexus.Agent.Core.Types.UserMessage("real user")], TestHelpers.CreateEmptyContext(), config, _ => Task.CompletedTask, CancellationToken.None);
        sends.ShouldBe(1);
    }

    private sealed class CountingLease : IProviderExecutionLease
    {
        public int Disposals { get; private set; }
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() => Disposals++;
    }

    private sealed class Lease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
    private sealed class NoLeaseResolver : BotNexus.Agent.Providers.Core.Registry.IApiProvider, IProviderModelResolver
    {
        public string Api => "no-lease-resolver";
        public Task<ProviderModelResolution> ResolveAsync(ProviderModelResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new ProviderModelResolution(request.SelectedModel with { Api = "static-concrete" }));
        public bool AdmitsConcrete(LlmModel concrete) => concrete.Api != Api;
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null) => TestStreamFactory.CreateTextResponse("bad");
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null) => Stream(model, context, options);
    }
}
