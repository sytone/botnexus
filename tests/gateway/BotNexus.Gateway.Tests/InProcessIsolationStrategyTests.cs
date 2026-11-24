using BotNexus.Domain.Primitives;
using BotNexus.Memory.Embeddings;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Core;
using BotNexus.Gateway.Abstractions.Isolation;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Isolation;
using BotNexus.Gateway.Sessions;
using Microsoft.Extensions.Options;
using BotNexus.Gateway.Tools;
using BotNexus.Memory;
using BotNexus.Memory.Models;
using BotNexus.Tools;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.Loop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Abstractions;
using System.Reflection;
using System.Text.Json;
using Moq;
using AgentCoreUserMessage = BotNexus.Agent.Core.Types.UserMessage;
using BotNexus.Gateway.Tests.TestInfrastructure;
using BotNexus.Gateway.Api.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace BotNexus.Gateway.Tests;

public sealed class InProcessIsolationStrategyTests
{
    [Fact]
    public async Task CreateAsync_WithValidDescriptor_ReturnsAgentHandle()
    {
        var strategy = CreateStrategyWithRegisteredModel();

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-1") });

        handle.ShouldNotBeNull();
    }

    [Fact]
    public async Task CreateAsync_WithDynamicResolver_InstallsHostPreparationBoundary()
    {
        var resolver = new Mock<IApiProvider>();
        resolver.SetupGet(provider => provider.Api).Returns("test-api");
        resolver.As<BotNexus.Agent.Providers.Core.ProviderExecution.IProviderModelResolver>();
        var providers = new ApiProviderRegistry();
        providers.Register(resolver.Object);
        var strategy = CreateStrategyWithRegisteredModel(apiProviders: providers);
        await using var handle = await strategy.CreateAsync(
            CreateDescriptor(), new AgentExecutionContext { SessionId = SessionId.From("dynamic-host-boundary") });

        var options = GetAgentOptions(handle);
        options.ProviderExecutionPreparer.ShouldNotBeNull();
        options.TrustedContextCompactionService.ShouldBeNull();
    }

    [Theory]
    [InlineData("positive")]
    [InlineData("two-runs")]
    [InlineData("snapshot")]
    [InlineData("denied-new")]
    [InlineData("acceptance")]
    [InlineData("rejected-preparation")]
    [InlineData("compaction")]
    [InlineData("unresolved-compaction")]
    [InlineData("forbidden")]
    [InlineData("missing")]
    [InlineData("throw")]
    [InlineData("cancel")]
    public async Task DynamicHost_RealAgent_ResolvesBeforeConcreteInference(string scenario)
    {
        var concrete = new LlmModel("gpt-5", "concrete", "github-copilot-responses", "github-copilot",
            "https://api.individual.githubcopilot.com", false, ["text"], new ModelCost(0, 0, 0, 0), 8192, 1024);
        var selected = concrete with { Id = "synthetic-selection", Api = "test-dynamic", ContextWindow = 64000 };
        var dynamicProvider = new HostDynamicProvider(concrete, scenario);
        var concreteProvider = new HostConcreteProvider();
        var providers = new ApiProviderRegistry();
        providers.Register(dynamicProvider);
        providers.Register(concreteProvider);
        var models = new ModelRegistry();
        models.Register("github-copilot", selected);
        if (scenario != "missing") models.Register("github-copilot", concrete);
        models.Register("github-copilot", concrete with { Id = "gpt-5.1", ContextWindow = 16384 });
        var fileSystem = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var authPath = Path.Combine(Path.GetTempPath(), "synthetic-host-auth.json");
        fileSystem.AddFile(authPath, new System.IO.Abstractions.TestingHelpers.MockFileData("""
            {"github-copilot":{"type":"oauth","refresh":"synthetic-refresh","access":"synthetic-access","expires":4102444800000,"endpoint":"https://api.individual.githubcopilot.com"}}
            """));
        var auth = new GatewayAuthManager(new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()),
            NullLogger<GatewayAuthManager>.Instance, fileSystem);
        typeof(GatewayAuthManager).GetField("_authFilePath", BindingFlags.NonPublic | BindingFlags.Instance)
            .ShouldNotBeNull().SetValue(auth, authPath);
        typeof(GatewayAuthManager).GetField("_legacyAuthFilePath", BindingFlags.NonPublic | BindingFlags.Instance)
            .ShouldNotBeNull().SetValue(auth, authPath + ".absent");
        var builder = new HostModelContextBuilder();
        CompactionOptions? concreteCompactionOptions = null;
        var compactionCalls = 0;
        var services = new ServiceCollection();
        if (scenario is "compaction" or "unresolved-compaction")
        {
            var session = new GatewaySession
            {
                SessionId = SessionId.From("dynamic-host-real"), AgentId = AgentId.From("agent-a"),
                History = [new SessionEntry { Role = MessageRole.System, Content = "new-durable-summary", IsCompactionSummary = true },
                    new SessionEntry { Role = MessageRole.User, Content = "prior-user" },
                    new SessionEntry { Role = MessageRole.User, Content = "current-route-input" }]
            };
            var store = new Mock<ISessionStore>();
            store.Setup(value => value.GetAsync(session.SessionId, It.IsAny<CancellationToken>())).ReturnsAsync(session);
            var compactor = new Mock<ISessionCompactor>();
            compactor.Setup(value => value.ShouldCompact(session.Session, It.IsAny<CompactionOptions>()))
                .Callback<Session, CompactionOptions>((_, options) => concreteCompactionOptions = options).Returns(true);
            var coordinator = new Mock<ISessionCompactionCoordinator>();
            coordinator.Setup(value => value.CompactAsync(session.AgentId, session, It.IsAny<CancellationToken>(),
                    false, CompactionHandlePolicy.KeepCurrent, It.IsAny<CompactionOptions?>()))
                .Callback(() => compactionCalls++)
                .ReturnsAsync(new SessionCompactionOutcome(true, true, HistoryReplaceOutcome.Applied, 1, 0, 100, 10, null));
            services.AddSingleton(store.Object);
            services.AddSingleton(compactor.Object);
            services.AddSingleton(coordinator.Object);
            services.AddSingleton<IOptionsMonitor<CompactionOptions>>(new StaticOptionsMonitor<CompactionOptions>(
                new CompactionOptions { ContextWindowTokens = 200000 }));
        }
        using var serviceProvider = services.BuildServiceProvider();
        var strategy = new InProcessIsolationStrategy(new LlmClient(providers, models), auth, builder,
            new StaticAgentToolFactory(), new TestWorkspaceManager(), new DefaultToolRegistry([]), [],
            new StubMemoryStoreFactory(), new StubAgentMemoryFactory(), serviceProvider,
            NullLogger<InProcessIsolationStrategy>.Instance);
        var descriptor = CreateDescriptor("synthetic-selection") with
        {
            ApiProvider = "github-copilot",
            AllowedModelIds = scenario == "forbidden" ? ["synthetic-selection"] : ["synthetic-selection", "gpt-5", "gpt-5.1"]
        };
        await using var handle = await strategy.CreateAsync(descriptor, new AgentExecutionContext
        {
            SessionId = SessionId.From("dynamic-host-real"),
            History = [new SessionEntry { Role = MessageRole.User, Content = "prior-user" },
                new SessionEntry { Role = MessageRole.System, Content = "prior-summary", IsCompactionSummary = true }]
        });
        var inspector = handle.ShouldBeAssignableTo<IAgentHandleInspector>();
        var profile = GetTools(handle).OfType<ModelProfileTool>().ShouldHaveSingleItem();
        if (scenario == "snapshot")
        {
            inspector.GetContextWindowTokens().ShouldBeNull();
            inspector.GetContextBudgetDiagnostics().ShouldBeNull();
            profile.BuildReport(null).ShouldContain("unresolved");
            profile.BuildReport(null).ShouldNotContain("synthetic-selection");
        }
        var originalOptions = GetAgentOptions(handle);
        if (scenario is "compaction")
        {
            originalOptions.TrustedContextCompactionService.ShouldNotBeNull();
            originalOptions.ContextCompactionService.ShouldBeNull();
        }
        if (scenario == "unresolved-compaction")
        {
            originalOptions.TrustedContextCompactionService.ShouldNotBeNull();
            originalOptions.ContextCompactionService.ShouldBeNull();
            var originalPreparer = originalOptions.ProviderExecutionPreparer.ShouldNotBeNull();
            typeof(BotNexus.Agent.Core.Agent).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
                .ShouldNotBeNull().SetValue(GetAgent(handle), originalOptions with
                {
                    ProviderExecutionPreparer = (_, _) =>
                        Task.FromException<PreparedProviderExecution>(new ProviderPreparationException())
                });
            Exception? unresolvedError = null;
            try { await GetAgent(handle).PromptAsync("current-route-input"); }
            catch (Exception ex) { unresolvedError = ex; }
            unresolvedError.ShouldNotBeNull();
            concreteProvider.Calls.ShouldBe(0);
            compactionCalls.ShouldBe(0);
            concreteCompactionOptions.ShouldBeNull();
            builder.Models.ShouldNotContain("gpt-5");
            typeof(BotNexus.Agent.Core.Agent).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
                .ShouldNotBeNull().SetValue(GetAgent(handle), originalOptions);
            return;
        }
        if (scenario is "acceptance" or "rejected-preparation")
        {
            var originalPreparer = originalOptions.ProviderExecutionPreparer.ShouldNotBeNull();
            var replacement = originalOptions with
            {
                ProviderExecutionPreparer = async (preparation, ct) =>
                {
                    var prepared = await originalPreparer(preparation, ct);
                    if (scenario == "acceptance")
                    {
                        inspector.GetContextWindowTokens().ShouldBeNull();
                        profile.BuildReport(null).ShouldContain("unresolved");
                        handle.ShouldBeOfType<InProcessAgentHandle>().RenderedSystemPrompt.ShouldBeNull();
                    }
                    return scenario == "rejected-preparation"
                        ? prepared with { Context = prepared.Context with { Messages = [] } } : prepared;
                }
            };
            typeof(BotNexus.Agent.Core.Agent).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
                .ShouldNotBeNull().SetValue(GetAgent(handle), replacement);
        }
        Exception? error = null;
        try { await GetAgent(handle).PromptAsync("current-route-input"); }
        catch (Exception ex) { error = ex; }
        dynamicProvider.Resolutions.ShouldBe(1);
        if (scenario is "positive" or "two-runs" or "snapshot" or "denied-new" or "acceptance" or "compaction")
        {
            if (scenario == "compaction")
                GetAgent(handle).State.ErrorMessage.ShouldBeNull(
                    $"Compaction successor preparation failed: {GetAgent(handle).State.ErrorMessage}");
            error.ShouldBeNull();
            concreteProvider.Calls.ShouldBe(1);
            var request = concreteProvider.LastContext.ShouldNotBeNull();
            request.SystemPrompt.ShouldNotBeNull().ShouldContain("runtime-model:gpt-5");
            if (scenario == "compaction")
            {
                compactionCalls.ShouldBe(1);
                concreteCompactionOptions.ShouldNotBeNull().ContextWindowTokens.ShouldBe(8192);
                request.SystemPrompt.ShouldNotBeNull().ShouldContain("new-durable-summary");
                profile.BuildReport(null).ShouldContain("`gpt-5`");
                handle.ShouldBeOfType<InProcessAgentHandle>().RenderedSystemPrompt.ShouldBe(request.SystemPrompt);
                request.Tools.ShouldNotBeNull().Count.ShouldBe(GetTools(handle).Count);
            }
            else request.SystemPrompt.ShouldNotBeNull().ShouldContain("prior-summary");
            request.Messages.OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>().Count().ShouldBeGreaterThanOrEqualTo(2);
            concreteProvider.LastOptions.ShouldNotBeNull().PreparedInvocation.ShouldNotBeNull();
            concreteProvider.LastOptions.ShouldNotBeNull().PreparedRequest.ShouldNotBeNull();
            concreteProvider.LastOptions.ShouldNotBeNull().MaxTokens.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(1024);
            builder.Models.ShouldContain("gpt-5");
            GetAgent(handle).State.Model.ShouldNotBeNull().Id.ShouldBe("synthetic-selection");
            if (scenario is "snapshot")
            {
                inspector.GetContextWindowTokens().ShouldBe(8192);
                inspector.GetContextBudgetDiagnostics().ShouldNotBeNull().ModelContextWindowTokens.ShouldBe(8192);
                profile.BuildReport(null).ShouldContain("`gpt-5`");
                handle.ShouldBeOfType<InProcessAgentHandle>().RenderedSystemPrompt.ShouldBe(request.SystemPrompt);
            }
            if (scenario is "two-runs" or "denied-new")
            {
                try { await GetAgent(handle).PromptAsync("second-user-input"); }
                catch (Exception ex) { error = ex; }
                dynamicProvider.Resolutions.ShouldBe(2);
                if (scenario == "two-runs")
                {
                    error.ShouldBeNull();
                    concreteProvider.Calls.ShouldBe(2);
                    concreteProvider.LastContext.ShouldNotBeNull().SystemPrompt.ShouldNotBeNull().ShouldContain("runtime-model:gpt-5.1");
                    concreteProvider.LastContext.ShouldNotBeNull().SystemPrompt.ShouldNotBeNull().ShouldContain("prior-summary");
                    concreteProvider.LastContext.ShouldNotBeNull().Messages.OfType<BotNexus.Agent.Providers.Core.Models.UserMessage>()
                        .Count(message => !message.IsRequestOnlyContext).ShouldBe(3);
                    inspector.GetContextWindowTokens().ShouldBe(16384);
                    profile.BuildReport(null).ShouldContain("`gpt-5.1`");
                    handle.ShouldBeOfType<InProcessAgentHandle>().RenderedSystemPrompt.ShouldBe(concreteProvider.LastContext.ShouldNotBeNull().SystemPrompt);
                    GetAgent(handle).State.Model.ShouldNotBeNull().Id.ShouldBe("synthetic-selection");
                }
                else
                {
                    concreteProvider.Calls.ShouldBe(1);
                    inspector.GetContextWindowTokens().ShouldBeNull();
                    inspector.GetContextBudgetDiagnostics().ShouldBeNull();
                    profile.BuildReport(null).ShouldContain("unresolved");
                    profile.BuildReport(null).ShouldNotContain("`gpt-5`");
                }
            }
        }
        else
        {
            concreteProvider.Calls.ShouldBe(0);
            if (scenario == "rejected-preparation")
            {
                inspector.GetContextWindowTokens().ShouldBeNull();
                profile.BuildReport(null).ShouldContain("unresolved");
                handle.ShouldBeOfType<InProcessAgentHandle>().RenderedSystemPrompt.ShouldBeNull();
                typeof(BotNexus.Agent.Core.Agent).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
                    .ShouldNotBeNull().SetValue(GetAgent(handle), originalOptions);
                await GetAgent(handle).PromptAsync("valid-after-rejection");
                concreteProvider.Calls.ShouldBe(1);
                profile.BuildReport(null).ShouldContain("`gpt-5`");
            }
            else builder.Models.ShouldNotContain("gpt-5");
        }
    }

    private sealed class HostModelContextBuilder : IContextBuilder
    {
        public List<string> Models { get; } = [];
        public Task<string> BuildSystemPromptAsync(AgentDescriptor descriptor, AgentExecutionContext? executionContext,
            EffectiveExecutionSettings? effectiveSettings = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Models.Add(effectiveSettings?.Model ?? "missing");
            return Task.FromResult($"{descriptor.SystemPrompt}\nruntime-model:{effectiveSettings?.Model}");
        }
    }

    private sealed class HostDynamicProvider(LlmModel concrete, string scenario)
        : IApiProvider, BotNexus.Agent.Providers.Core.ProviderExecution.IProviderModelResolver
    {
        public string Api => "test-dynamic";
        public int Resolutions { get; private set; }
        public Task<BotNexus.Agent.Providers.Core.ProviderExecution.ProviderModelResolution> ResolveAsync(
            BotNexus.Agent.Providers.Core.ProviderExecution.ProviderModelResolutionRequest request, CancellationToken cancellationToken)
        {
            Resolutions++;
            if (scenario == "throw" || (scenario == "denied-new" && Resolutions > 1)) throw new InvalidOperationException("synthetic resolver denial");
            if (scenario == "cancel") throw new OperationCanceledException(new CancellationToken(true));
            return Task.FromResult(new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderModelResolution(
                scenario == "two-runs" && Resolutions > 1 ? concrete with { Id = "gpt-5.1", ContextWindow = 16384 } : concrete));
        }
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
            => throw new InvalidOperationException("synthetic selection cannot infer");
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
            => throw new InvalidOperationException("synthetic selection cannot infer");
    }

    private sealed class HostConcreteProvider : IApiProvider
    {
        public string Api => "github-copilot-responses";
        public int Calls { get; private set; }
        public Context? LastContext { get; private set; }
        public SimpleStreamOptions? LastOptions { get; private set; }
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
            => throw new InvalidOperationException("simple path required");
        public BotNexus.Agent.Providers.Core.Streaming.LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
        {
            Calls++;
            LastContext = context;
            LastOptions = options;
            var stream = new BotNexus.Agent.Providers.Core.Streaming.LlmStream();
            var message = new AssistantMessage([new TextContent("prepared")], model.Api, model.Provider, model.Id,
                Usage.Empty(), StopReason.Stop, null, null, 0);
            stream.Push(new BotNexus.Agent.Providers.Core.Streaming.DoneEvent(StopReason.Stop, message));
            return stream;
        }
    }

    [Theory]
    [InlineData(null, "model", 8192)]
    [InlineData(32_000, "agent", 32_000)]
    public async Task CreateAsync_InspectorCapturesBudgetAndIndependentRegisteredCapacities(
        int? agentWindow, string expectedSource, int expectedBudget)
    {
        var strategy = CreateStrategyWithRegisteredModel();
        await using var handle = await strategy.CreateAsync(
            CreateDescriptor() with { ContextWindow = agentWindow },
            new AgentExecutionContext { SessionId = SessionId.From("session-budget") });
        var inspector = handle.ShouldBeAssignableTo<IAgentHandleInspector>();
        var budget = inspector.GetContextBudgetDiagnostics();
        budget.ShouldNotBeNull();
        budget.EffectiveWorkingBudgetTokens.ShouldBe(expectedBudget);
        budget.EffectiveWorkingBudgetSource.ShouldBe(expectedSource);
        budget.ModelContextWindowTokens.ShouldBe(8192);
        budget.ModelMaxOutputTokens.ShouldBe(1024);
        budget.ModelContextWindowSource.ShouldBe("registered");
        budget.ModelMaxOutputSource.ShouldBe("registered");
        inspector.GetContextWindowTokens().ShouldBe(expectedBudget);
        var settings = GetAgentOptions(handle).GenerationSettings;
        settings.ContextWindow.ShouldBe(agentWindow);
    }

    [Fact]
    public async Task GetContext_RealSupervisorAndHandle_ReportConversationBudgetWithoutChangingModelDeclarations()
    {
        var agentId = AgentId.From("agent-a");
        var sessionId = SessionId.From("session-conversation-budget");
        var conversations = new InMemoryConversationStore();
        await conversations.CreateAsync(new Conversation
        {
            AgentId = agentId, ConversationId = ConversationId.From("conversation-budget"),
            ActiveSessionId = sessionId, ContextWindowOverride = 64_000
        });
        var sessions = new InMemorySessionStore();
        using var provider = new ServiceCollection()
            .AddSingleton<IConversationStore>(conversations)
            .AddSingleton<ISessionStore>(sessions)
            .BuildServiceProvider();
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: provider);
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(CreateDescriptor() with { ContextWindow = 32_000 });
        var supervisor = new DefaultAgentSupervisor(registry, [strategy], sessions,
            NullLogger<DefaultAgentSupervisor>.Instance);
        var handle = await supervisor.GetOrCreateAsync(agentId, sessionId);
        try
        {
            var inspector = handle.ShouldBeAssignableTo<IAgentHandleInspector>();
            var budget = inspector.GetContextBudgetDiagnostics();
            budget.ShouldNotBeNull();
            budget.EffectiveWorkingBudgetTokens.ShouldBe(64_000);
            budget.EffectiveWorkingBudgetSource.ShouldBe("conversation");
            budget.ModelContextWindowTokens.ShouldBe(8192);
            budget.ModelMaxOutputTokens.ShouldBe(1024);
            GetAgentOptions(handle).GenerationSettings.ContextWindow.ShouldBe(64_000);
            var controller = new AgentsController(registry, supervisor, new NoOpAgentConfigurationWriter());
            var response = controller.GetContext(agentId.Value, sessionId.Value).ShouldBeOfType<OkObjectResult>();
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response.Value,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            json.RootElement.GetProperty("contextWindowTokens").GetInt32().ShouldBe(64_000);
            var reported = json.RootElement.GetProperty("contextBudget");
            reported.GetProperty("effectiveWorkingBudgetSource").GetString().ShouldBe("conversation");
            reported.GetProperty("modelContextWindowTokens").GetInt32().ShouldBe(8192);
            reported.GetProperty("modelMaxOutputTokens").GetInt32().ShouldBe(1024);
            reported.GetProperty("modelContextWindowSource").GetString().ShouldBe("registered");
            reported.GetProperty("modelMaxOutputSource").GetString().ShouldBe("registered");
        }
        finally
        {
            await supervisor.StopAsync(agentId, sessionId);
        }
    }

    [Fact]
    public async Task CreateAsync_WhenModelNotRegistered_ThrowsInvalidOperationException()
    {
        var llmClient = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var strategy = new InProcessIsolationStrategy(
            llmClient,
            new GatewayAuthManager(new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()), NullLogger<GatewayAuthManager>.Instance, new FileSystem()),
            new PassthroughContextBuilder(),
            new StaticAgentToolFactory(),
            new TestWorkspaceManager(),
            new DefaultToolRegistry(Array.Empty<IAgentTool>()),
            Array.Empty<IAgentToolContributor>(),
            new StubMemoryStoreFactory(),
            new StubAgentMemoryFactory(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<InProcessIsolationStrategy>.Instance);

        Func<Task> act = () => strategy.CreateAsync(
            CreateDescriptor(modelId: "missing-model"),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-1") });

        await act.ShouldThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task CreateAsync_WithValidDescriptor_SetsAgentAndSessionIds()
    {
        var strategy = CreateStrategyWithRegisteredModel();

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-123") });

        handle.AgentId.Value.ShouldBe("agent-a");
        handle.SessionId.Value.ShouldBe("session-123");
    }

    [Fact]
    public void Name_WhenRead_ReturnsInProcess()
    {
        var strategy = CreateStrategyWithRegisteredModel();

        strategy.Name.ShouldBe("in-process");
    }

    [Fact]
    public async Task CreateAsync_WhenToolContributorRegistered_AddsContributedTool()
    {
        var contributor = new TestToolContributor();
        var strategy = CreateStrategyWithRegisteredModel(contributors: [contributor]);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-contrib") });

        var tools = GetTools(handle);
        tools.Any(t => string.Equals(t.Name, "contributed_tool", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
        contributor.Invocations.ShouldBe(1);
    }

    [Fact]
    public async Task CreateAsync_AddsDateTimeToolWithAgentTimezoneDefault()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = CreateDescriptor() with
        {
            Soul = new SoulAgentConfig
            {
                Enabled = true,
                Timezone = "America/Los_Angeles"
            }
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-datetime") });

        var tool = GetTools(handle).Single(t => string.Equals(t.Name, "get_datetime", StringComparison.OrdinalIgnoreCase));
        var result = await tool.ExecuteAsync("call-datetime-test", new Dictionary<string, object?>());
        var json = JsonDocument.Parse(result.Content.Single(c => c.Type == AgentToolContentType.Text).Value).RootElement;

        json.GetProperty("timezone").GetString().ShouldBe("America/Los_Angeles");
    }

    [Fact]
    public async Task CreateAsync_WithHistoryInContext_SeedsOnlyUserAndAssistantMessages()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var context = new AgentExecutionContext
        {
            SessionId = BotNexus.Domain.Primitives.SessionId.From("session-history"),
            History =
            [
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.User, Content = "hi" },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.Assistant, Content = "hello" },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.System, Content = "rules" },
                new SessionEntry
                {
                    Role = BotNexus.Domain.Primitives.MessageRole.Tool,
                    Content = "tool output",
                    ToolName = "read",
                    ToolCallId = "call-1"
                }
            ]
        };

        var handle = await strategy.CreateAsync(CreateDescriptor(), context);
        var messages = GetMessages(handle);

        // Tool and system entries are filtered out to prevent orphaned tool results
        // from causing LLM provider rejection.
        messages.Count().ShouldBe(2);
        messages[0].ShouldBe(new AgentCoreUserMessage("hi"));
        messages[1].ShouldBe(new AssistantAgentMessage("hello"));
    }

    [Fact]
    public async Task CreateAsync_WithMixedHistoryTypes_FiltersToolAndSystemEntries()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var context = new AgentExecutionContext
        {
            SessionId = BotNexus.Domain.Primitives.SessionId.From("session-mixed"),
            History =
            [
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.User, Content = "search for cats" },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.Assistant, Content = "I'll search for that." },
                new SessionEntry
                {
                    Role = BotNexus.Domain.Primitives.MessageRole.Tool,
                    Content = "Tool 'search' started.",
                    ToolName = "search",
                    ToolCallId = "call-1"
                },
                new SessionEntry
                {
                    Role = BotNexus.Domain.Primitives.MessageRole.Tool,
                    Content = "Found 3 results.",
                    ToolName = "search",
                    ToolCallId = "call-1"
                },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.Assistant, Content = "Here are the results." },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.System, Content = "Agent stream error: timeout" },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.User, Content = "thanks" },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.Assistant, Content = "You're welcome!" },
            ]
        };

        var handle = await strategy.CreateAsync(CreateDescriptor(), context);
        var messages = GetMessages(handle);

        messages.Count().ShouldBe(5);
        messages[0].ShouldBe(new AgentCoreUserMessage("search for cats"));
        messages[1].ShouldBe(new AssistantAgentMessage("I'll search for that."));
        messages[2].ShouldBe(new AssistantAgentMessage("Here are the results."));
        messages[3].ShouldBe(new AgentCoreUserMessage("thanks"));
        messages[4].ShouldBe(new AssistantAgentMessage("You're welcome!"));
    }

    [Fact]
    public async Task CreateAsync_WithWildcardToolIds_ReturnsAllToolsLikeEmptyList()
    {
        // toolIds: ["*"] should behave identically to toolIds: [] (all tools available)
        var strategy = CreateStrategyWithRegisteredModel();
        var wildcardDescriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-wc"),
            DisplayName = "Wildcard Agent",
            ModelId = "test-model",
            ApiProvider = "test-provider",
            SystemPrompt = "You are a test agent.",
            ToolIds = ["*"]
        };
        var emptyDescriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-empty"),
            DisplayName = "Empty ToolIds Agent",
            ModelId = "test-model",
            ApiProvider = "test-provider",
            SystemPrompt = "You are a test agent.",
            ToolIds = []
        };

        var wildcardHandle = await strategy.CreateAsync(wildcardDescriptor, new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-wc") });
        var emptyHandle = await strategy.CreateAsync(emptyDescriptor, new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-empty") });

        var wildcardTools = GetTools(wildcardHandle);
        var emptyTools = GetTools(emptyHandle);

        wildcardTools.Count.ShouldBe(emptyTools.Count);
        wildcardTools.Select(t => t.Name).ShouldBe(emptyTools.Select(t => t.Name), ignoreOrder: true);
    }

    [Fact]
    public async Task CreateAsync_WithWildcardToolIds_IncludesWorkspaceTools()
    {
        // Ensures workspace tools (like read) are not filtered out when toolIds is ["*"]
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-wc2"),
            DisplayName = "Wildcard Agent 2",
            ModelId = "test-model",
            ApiProvider = "test-provider",
            SystemPrompt = "You are a test agent.",
            ToolIds = ["*"]
        };

        var handle = await strategy.CreateAsync(descriptor, new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-wc2") });
        var tools = GetTools(handle);

        // StaticAgentToolFactory always registers a ReadTool — it must be present with wildcard
        tools.ShouldContain(t => string.Equals(t.Name, "read", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CreateAsync_WithMemoryEnabled_ExposesMemorySaveAsCanonicalAgentTool()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = CreateDescriptor() with
        {
            Memory = new MemoryAgentConfig { Enabled = true }
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-memory-canonical") });
        var tools = GetTools(handle);

        tools.ShouldContain(t => string.Equals(t.Name, "memory_save", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CreateAsync_WithMemoryEnabled_DoesNotExposeSeparateMemoryStoreTool()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = CreateDescriptor() with
        {
            Memory = new MemoryAgentConfig { Enabled = true }
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-memory-no-store") });
        var tools = GetTools(handle);

        tools.ShouldNotContain(t => string.Equals(t.Name, "memory_store", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CreateAsync_WithMemoryEnabled_AgentFacingToolDescriptionsAvoidMemoryStoreTerminology()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = CreateDescriptor() with
        {
            Memory = new MemoryAgentConfig { Enabled = true }
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-memory-description") });
        var tools = GetTools(handle);

        foreach (var tool in tools)
            tool.Definition.Description.ShouldNotContain("memory store", Case.Insensitive);
    }

    [Fact]
    public async Task CreateAsync_WhenDescriptorSpecifiesToolTimeout_PropagatesToAgentOptions()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = CreateDescriptor() with
        {
            Metadata = new Dictionary<string, object?>
            {
                ["toolTimeoutSeconds"] = 7
            }
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-timeout") });

        var options = GetAgentOptions(handle);
        options.ToolTimeout.ShouldBe(TimeSpan.FromSeconds(7));
    }


    [Fact]
    public async Task CreateAsync_WithCompactionSummaryInHistory_FoldsSummaryIntoSystemPrompt()
    {
        // Arrange: simulate a session that has been compacted -- history starts with a
        // compaction summary entry (Role=System, IsCompactionSummary=true) followed by
        // recent user/assistant turns. After a gateway restart the handle is recreated;
        // the compaction summary must reach the model. It must be FOLDED INTO THE SYSTEM
        // PROMPT, not the message list: the agent-core default converter drops list-level
        // System messages, so a summary placed in the list never reaches the provider
        // (the lost-context-on-resume bug). It must NOT appear as a list SystemAgentMessage.
        var strategy = CreateStrategyWithRegisteredModel();
        var context = new AgentExecutionContext
        {
            SessionId = BotNexus.Domain.Primitives.SessionId.From("session-compact-restore"),
            History =
            [
                new SessionEntry
                {
                    Role = BotNexus.Domain.Primitives.MessageRole.System,
                    Content = "## Summary\nDecisions: picked option A. Open TODOs: deploy by Friday.",
                    IsCompactionSummary = true
                },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.User, Content = "what was decided?" },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.Assistant, Content = "Option A was chosen." }
            ]
        };

        // Act
        var handle = await strategy.CreateAsync(CreateDescriptor(), context);
        var messages = GetMessages(handle);
        var options = GetAgentOptions(handle);

        // Assert: summary folded into the system prompt (survives the converter)...
        var foldedPrompt = options.InitialState!.SystemPrompt;
        foldedPrompt.ShouldNotBeNull();
        foldedPrompt!.ShouldContain("Option A");
        // ...and only the user + assistant turns are in the list -- no list SystemAgentMessage.
        messages.Count.ShouldBe(2);
        messages.ShouldNotContain(m => m is SystemAgentMessage);
        messages[0].ShouldBe(new AgentCoreUserMessage("what was decided?"));
        messages[1].ShouldBe(new AssistantAgentMessage("Option A was chosen."));
    }

    [Fact]
    public async Task CreateAsync_MidLoopCompaction_PassesScopedDecisionSnapshotAndKeepsHandle()
    {
        var session = new GatewaySession { SessionId = SessionId.From("scoped-midloop"), AgentId = AgentId.From("agent-a") };
        var store = new Mock<ISessionStore>();
        store.Setup(value => value.GetAsync(session.SessionId, It.IsAny<CancellationToken>())).ReturnsAsync(session);
        CompactionOptions? decisionOptions = null;
        CompactionOptions? executionOptions = null;
        var compactor = new Mock<ISessionCompactor>();
        compactor.Setup(value => value.ShouldCompact(session.Session, It.IsAny<CompactionOptions>()))
            .Callback<Session, CompactionOptions>((_, options) => decisionOptions = options).Returns(true);
        var coordinator = new Mock<ISessionCompactionCoordinator>();
        coordinator.Setup(value => value.CompactAsync(session.AgentId, session, It.IsAny<CancellationToken>(),
                false, CompactionHandlePolicy.KeepCurrent, It.IsAny<CompactionOptions?>()))
            .Callback<AgentId, GatewaySession, CancellationToken, bool, CompactionHandlePolicy, CompactionOptions?>((_, _, _, _, _, options) => executionOptions = options)
            .ReturnsAsync(new SessionCompactionOutcome(true, true, HistoryReplaceOutcome.Applied, 1, 0, 100, 10, null));
        var global = new CompactionOptions { ContextWindowTokens = 200_000, TokenThresholdRatio = 0.6, CompactionTokenCeiling = 50_000 };
        var services = new ServiceCollection();
        services.AddSingleton(store.Object);
        services.AddSingleton(compactor.Object);
        services.AddSingleton(coordinator.Object);
        services.AddSingleton<IOptionsMonitor<CompactionOptions>>(new StaticOptionsMonitor<CompactionOptions>(global));
        using var serviceProvider = services.BuildServiceProvider();
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: serviceProvider);
        var descriptor = CreateDescriptor() with { ContextWindow = 128_000 };
        await using var handle = await strategy.CreateAsync(descriptor, new AgentExecutionContext { SessionId = session.SessionId });
        using var cancellation = new CancellationTokenSource();
        var hook = GetAgentOptions(handle).ContextCompactionService;
        hook.ShouldNotBeNull();

        var replacement = await hook(cancellation.Token);

        replacement.ShouldNotBeNull();
        decisionOptions.ShouldNotBeNull();
        decisionOptions.ContextWindowTokens.ShouldBe(128_000);
        decisionOptions.TokenThresholdRatio.ShouldBe(0.6);
        decisionOptions.CompactionTokenCeiling.ShouldBe(50_000);
        executionOptions.ShouldBeSameAs(decisionOptions);
        global.ContextWindowTokens.ShouldBe(200_000);
        coordinator.Verify(value => value.CompactAsync(session.AgentId, session, cancellation.Token,
            false, CompactionHandlePolicy.KeepCurrent, It.IsAny<CompactionOptions?>()), Times.Once);
    }

    [Fact]
    public async Task CreateAsync_CeilingFreshEachLoopAndFailuresAreClosed()
    {
        var session = new GatewaySession { SessionId = SessionId.From("ceiling-midloop"), AgentId = AgentId.From("agent-a"), ConversationId = ConversationId.From("ceiling-conversation") };
        var store = new Mock<ISessionStore>();
        store.Setup(value => value.GetAsync(session.SessionId, It.IsAny<CancellationToken>())).ReturnsAsync(session);
        var resolver = new Mock<ISessionCompactionCeilingResolver>();
        resolver.SetupSequence(value => value.ResolveAsync(session.AgentId, session.ConversationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScopedCompactionCeiling(100, "world"))
            .ReturnsAsync(new ScopedCompactionCeiling(200, "conversation"))
            .ReturnsAsync(new ScopedCompactionCeiling(null, null))
            .ThrowsAsync(new IOException("policy unavailable"))
            .ReturnsAsync(new ScopedCompactionCeiling(0, "conversation"))
            .ThrowsAsync(new OperationCanceledException());
        var observed = new List<int?>();
        var compactor = new Mock<ISessionCompactor>();
        compactor.Setup(value => value.ShouldCompact(session.Session, It.IsAny<CompactionOptions>()))
            .Callback<Session, CompactionOptions>((_, options) => observed.Add(options.CompactionTokenCeiling)).Returns(false);
        var coordinator = new Mock<ISessionCompactionCoordinator>();
        var services = new ServiceCollection();
        services.AddSingleton(store.Object);
        services.AddSingleton(resolver.Object);
        services.AddSingleton(compactor.Object);
        services.AddSingleton(coordinator.Object);
        services.AddSingleton<IOptionsMonitor<CompactionOptions>>(new StaticOptionsMonitor<CompactionOptions>(new CompactionOptions()));
        using var provider = services.BuildServiceProvider();
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: provider);
        await using var handle = await strategy.CreateAsync(CreateDescriptor(), new AgentExecutionContext { SessionId = session.SessionId });
        var hook = GetAgentOptions(handle).ContextCompactionService;
        hook.ShouldNotBeNull();
        for (var turn = 0; turn < 3; turn++) (await hook(CancellationToken.None)).ShouldBeNull();
        observed.ShouldBe(new int?[] { 100, 200, null });
        (await Should.ThrowAsync<ProactiveCompactionException>(async () => await hook(CancellationToken.None))).Message.ShouldContain("policy");
        (await Should.ThrowAsync<ProactiveCompactionException>(async () => await hook(CancellationToken.None))).Message.ShouldContain("policy");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await hook(cancellation.Token));
        observed.Count.ShouldBe(3);
        coordinator.Verify(value => value.CompactAsync(It.IsAny<AgentId>(), It.IsAny<GatewaySession>(), It.IsAny<CancellationToken>(), false, CompactionHandlePolicy.KeepCurrent, It.IsAny<CompactionOptions?>()), Times.Never);
    }

    [Fact]
    public Task CreateAsync_CeilingSessionReadFailure_BlocksFirstCheck()
        => VerifyCeilingSessionReadFailure("io", retry: false);

    [Fact]
    public Task CreateAsync_CeilingSessionReadFailure_BlocksConflictRetry()
        => VerifyCeilingSessionReadFailure("io", retry: true);

    [Fact]
    public Task CreateAsync_CeilingMissingSession_BlocksFirstCheck()
        => VerifyCeilingSessionReadFailure("missing", retry: false);

    [Fact]
    public Task CreateAsync_CeilingMissingSession_BlocksConflictRetry()
        => VerifyCeilingSessionReadFailure("missing", retry: true);

    [Fact]
    public Task CreateAsync_CeilingSessionReadCancellation_PreservesCallerCancellation()
        => VerifyCeilingSessionReadFailure("cancel", retry: false);

    [Fact]
    public Task CreateAsync_CeilingSessionReadUnexpectedCancellation_FailsClosed()
        => VerifyCeilingSessionReadFailure("unexpected-cancel", retry: false);

    [Fact]
    public Task CreateAsync_MissingSessionWithoutCeilingResolver_PreservesLegacyNoOp()
        => VerifyCeilingSessionReadFailure("legacy-missing", retry: false);

    private static async Task VerifyCeilingSessionReadFailure(string failure, bool retry)
    {
        var session = new GatewaySession
        {
            SessionId = SessionId.From("ceiling-session-read"), AgentId = AgentId.From("agent-a"),
            ConversationId = ConversationId.From("ceiling-session-conversation")
        };
        var store = new Mock<ISessionStore>();
        store.Setup(value => value.GetAsync(session.SessionId, It.IsAny<CancellationToken>())).ReturnsAsync(session);
        var resolver = new Mock<ISessionCompactionCeilingResolver>();
        resolver.Setup(value => value.ResolveAsync(session.AgentId, session.ConversationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScopedCompactionCeiling(100, "conversation"));
        var compactor = new Mock<ISessionCompactor>();
        compactor.Setup(value => value.ShouldCompact(It.IsAny<Session>(), It.IsAny<CompactionOptions>())).Returns(true);
        var coordinator = new Mock<ISessionCompactionCoordinator>();
        coordinator.Setup(value => value.CompactAsync(session.AgentId, session, It.IsAny<CancellationToken>(),
                false, CompactionHandlePolicy.KeepCurrent, It.IsAny<CompactionOptions?>()))
            .ReturnsAsync(new SessionCompactionOutcome(false, false, HistoryReplaceOutcome.Aborted, 0, 0, 100, 100,
                "concurrent history change", CompactionSkipReason.ConcurrentHistoryChange));
        var services = new ServiceCollection();
        services.AddSingleton(store.Object);
        if (failure != "legacy-missing") services.AddSingleton(resolver.Object);
        services.AddSingleton(compactor.Object);
        services.AddSingleton(coordinator.Object);
        services.AddSingleton<IOptionsMonitor<CompactionOptions>>(new StaticOptionsMonitor<CompactionOptions>(new CompactionOptions()));
        using var provider = services.BuildServiceProvider();
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: provider);
        await using var handle = await strategy.CreateAsync(CreateDescriptor(), new AgentExecutionContext { SessionId = session.SessionId });
        var hook = GetAgentOptions(handle).ContextCompactionService;
        hook.ShouldNotBeNull();
        using var cancellation = new CancellationTokenSource();
        if (failure == "cancel") cancellation.Cancel();
        Exception readFailure = failure == "io" ? new IOException("session store unavailable")
            : new OperationCanceledException("session read canceled", cancellation.Token);
        var reads = store.SetupSequence(value => value.GetAsync(session.SessionId, It.IsAny<CancellationToken>()));
        if (retry) reads.ReturnsAsync(session);
        if (failure.Contains("missing", StringComparison.Ordinal)) reads.ReturnsAsync((GatewaySession?)null);
        else reads.ThrowsAsync(readFailure);

        if (failure == "legacy-missing") (await hook(cancellation.Token)).ShouldBeNull();
        else if (failure == "cancel")
        {
            OperationCanceledException? error = null;
            try { _ = await hook(cancellation.Token); }
            catch (OperationCanceledException caught) { error = caught; }
            error.ShouldNotBeNull();
            error.ShouldBeSameAs(readFailure);
            error.CancellationToken.ShouldBe(cancellation.Token);
        }
        else
        {
            var error = await Should.ThrowAsync<ProactiveCompactionException>(async () => await hook(cancellation.Token));
            error.Retryable.ShouldBeTrue();
            if (!failure.Contains("missing", StringComparison.Ordinal)) error.InnerException.ShouldBeSameAs(readFailure);
        }
        resolver.Verify(value => value.ResolveAsync(It.IsAny<AgentId>(), It.IsAny<ConversationId>(), It.IsAny<CancellationToken>()), Times.Exactly(retry ? 1 : 0));
        compactor.Verify(value => value.ShouldCompact(It.IsAny<Session>(), It.IsAny<CompactionOptions>()), Times.Exactly(retry ? 1 : 0));
        coordinator.Verify(value => value.CompactAsync(It.IsAny<AgentId>(), It.IsAny<GatewaySession>(), It.IsAny<CancellationToken>(),
            false, CompactionHandlePolicy.KeepCurrent, It.IsAny<CompactionOptions?>()), Times.Exactly(retry ? 1 : 0));
    }

    [Fact]
    public async Task CreateAsync_MidLoopCompactionConflict_RefreshesOnceAndUsesNewestAppliedContext()
    {
        var sessionId = SessionId.From("session-compaction-conflict-retry");
        var ceilings = new Mock<ISessionCompactionCeilingResolver>();
        ceilings.SetupSequence(value => value.ResolveAsync(It.IsAny<AgentId>(), It.IsAny<ConversationId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScopedCompactionCeiling(100, "world"))
            .ReturnsAsync(new ScopedCompactionCeiling(200, "conversation"));
        var observedCeilings = new List<int?>();
        var agentId = AgentId.From("agent-a");
        var stale = new GatewaySession { SessionId = sessionId, AgentId = agentId };
        stale.AddEntry(new SessionEntry { Role = MessageRole.User, Content = "stale history" });
        var refreshed = new GatewaySession { SessionId = sessionId, AgentId = agentId };
        refreshed.AddEntries(
        [
            new SessionEntry
            {
                Role = MessageRole.System,
                Content = "newest compacted summary",
                IsCompactionSummary = true
            },
            new SessionEntry { Role = MessageRole.User, Content = "newest retained tail" }
        ]);

        var sessionStore = new Mock<ISessionStore>();
        sessionStore.SetupSequence(store => store.GetAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stale)
            .ReturnsAsync(stale)
            .ReturnsAsync(refreshed);
        var compactor = new Mock<ISessionCompactor>();
        compactor.Setup(value => value.ShouldCompact(It.IsAny<Session>(), It.IsAny<CompactionOptions>()))
            .Callback<Session, CompactionOptions>((_, options) => observedCeilings.Add(options.CompactionTokenCeiling))
            .Returns(true);
        var coordinator = new Mock<ISessionCompactionCoordinator>();
        coordinator.SetupSequence(value => value.CompactAsync(
                agentId,
                It.IsAny<GatewaySession>(),
                It.IsAny<CancellationToken>(),
                false,
                CompactionHandlePolicy.KeepCurrent, It.Is<CompactionOptions?>(options => options != null && options.ContextWindowTokens == 8192)))
            .ReturnsAsync(new SessionCompactionOutcome(
                false, false, HistoryReplaceOutcome.Aborted, 0, 0, 100, 100,
                "concurrent history change", CompactionSkipReason.ConcurrentHistoryChange))
            .ReturnsAsync(new SessionCompactionOutcome(
                true, true, HistoryReplaceOutcome.Applied, 1, 1, 100, 10, null));

        var services = new ServiceCollection();
        services.AddSingleton(ceilings.Object);
        services.AddSingleton(sessionStore.Object);
        services.AddSingleton(compactor.Object);
        services.AddSingleton(coordinator.Object);
        services.AddSingleton<IOptionsMonitor<CompactionOptions>>(
            new StaticOptionsMonitor<CompactionOptions>(new CompactionOptions()));
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: services.BuildServiceProvider());
        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = sessionId });

        var compacted = await GetAgentOptions(handle).ContextCompactionService!(CancellationToken.None);

        compacted.ShouldNotBeNull();
        compacted.SystemPrompt.ShouldNotBeNull();
        compacted.SystemPrompt.ShouldContain("newest compacted summary");
        observedCeilings.ShouldBe(new int?[] { 100, 200 });
        compacted.Messages.OfType<AgentCoreUserMessage>()
            .Select(message => message.Content)
            .ShouldBe(["newest retained tail"]);
        sessionStore.Verify(store => store.GetAsync(sessionId, It.IsAny<CancellationToken>()), Times.Exactly(3));
        coordinator.Verify(value => value.CompactAsync(
            agentId,
            It.IsAny<GatewaySession>(),
            It.IsAny<CancellationToken>(),
            false,
            CompactionHandlePolicy.KeepCurrent, It.Is<CompactionOptions?>(options => options != null && options.ContextWindowTokens == 8192)), Times.Exactly(2));
    }

    [Fact]
    public async Task CreateAsync_MidLoopCompactionConflict_RefreshedBoundedSessionReplacesStaleContext()
    {
        var sessionId = SessionId.From("session-compaction-conflict-already-reconciled");
        var agentId = AgentId.From("agent-a");
        var stale = new GatewaySession { SessionId = sessionId, AgentId = agentId };
        stale.AddEntry(new SessionEntry { Role = MessageRole.User, Content = "stale oversized history" });
        var refreshed = new GatewaySession { SessionId = sessionId, AgentId = agentId };
        refreshed.AddEntries(
        [
            new SessionEntry
            {
                Role = MessageRole.System,
                Content = "concurrently compacted summary",
                IsCompactionSummary = true
            },
            new SessionEntry { Role = MessageRole.User, Content = "concurrently retained tail" }
        ]);

        var sessionStore = new Mock<ISessionStore>();
        sessionStore.SetupSequence(store => store.GetAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stale)
            .ReturnsAsync(stale)
            .ReturnsAsync(refreshed);
        var compactor = new Mock<ISessionCompactor>();
        compactor.SetupSequence(value => value.ShouldCompact(It.IsAny<Session>(), It.IsAny<CompactionOptions>()))
            .Returns(true)
            .Returns(false);
        var coordinator = new Mock<ISessionCompactionCoordinator>();
        coordinator.Setup(value => value.CompactAsync(
                agentId,
                stale,
                It.IsAny<CancellationToken>(),
                false,
                CompactionHandlePolicy.KeepCurrent, It.Is<CompactionOptions?>(options => options != null && options.ContextWindowTokens == 8192)))
            .ReturnsAsync(new SessionCompactionOutcome(
                false, false, HistoryReplaceOutcome.Aborted, 0, 0, 100, 100,
                "concurrent history change", CompactionSkipReason.ConcurrentHistoryChange));

        var services = new ServiceCollection();
        services.AddSingleton(sessionStore.Object);
        services.AddSingleton(compactor.Object);
        services.AddSingleton(coordinator.Object);
        services.AddSingleton<IOptionsMonitor<CompactionOptions>>(
            new StaticOptionsMonitor<CompactionOptions>(new CompactionOptions()));
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: services.BuildServiceProvider());
        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = sessionId });

        var compacted = await GetAgentOptions(handle).ContextCompactionService!(CancellationToken.None);

        compacted.ShouldNotBeNull();
        compacted.SystemPrompt.ShouldNotBeNull();
        compacted.SystemPrompt.ShouldContain("concurrently compacted summary");
        compacted.Messages.OfType<AgentCoreUserMessage>()
            .Select(message => message.Content)
            .ShouldBe(["concurrently retained tail"]);
        coordinator.Verify(value => value.CompactAsync(
            agentId,
            It.IsAny<GatewaySession>(),
            It.IsAny<CancellationToken>(),
            false,
            CompactionHandlePolicy.KeepCurrent, It.Is<CompactionOptions?>(options => options != null && options.ContextWindowTokens == 8192)), Times.Once);
    }

    [Fact]
    public async Task CreateAsync_MidLoopCompactionConflictRetryExhausted_ThrowsRetryableFailure()
    {
        var sessionId = SessionId.From("session-compaction-conflict-exhausted");
        var agentId = AgentId.From("agent-a");
        var sessionStore = new Mock<ISessionStore>();
        sessionStore.Setup(store => store.GetAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new GatewaySession { SessionId = sessionId, AgentId = agentId });
        var compactor = new Mock<ISessionCompactor>();
        compactor.Setup(value => value.ShouldCompact(It.IsAny<Session>(), It.IsAny<CompactionOptions>()))
            .Returns(true);
        var coordinator = new Mock<ISessionCompactionCoordinator>();
        coordinator.Setup(value => value.CompactAsync(
                agentId,
                It.IsAny<GatewaySession>(),
                It.IsAny<CancellationToken>(),
                false,
                CompactionHandlePolicy.KeepCurrent, It.Is<CompactionOptions?>(options => options != null && options.ContextWindowTokens == 8192)))
            .ReturnsAsync(new SessionCompactionOutcome(
                false, false, HistoryReplaceOutcome.Aborted, 0, 0, 100, 100,
                "concurrent history change", CompactionSkipReason.ConcurrentHistoryChange));

        var services = new ServiceCollection();
        services.AddSingleton(sessionStore.Object);
        services.AddSingleton(compactor.Object);
        services.AddSingleton(coordinator.Object);
        services.AddSingleton<IOptionsMonitor<CompactionOptions>>(
            new StaticOptionsMonitor<CompactionOptions>(new CompactionOptions()));
        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: services.BuildServiceProvider());
        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = sessionId });

        Func<Task> act = async () => _ = await GetAgentOptions(handle).ContextCompactionService!(CancellationToken.None);

        var exception = await act.ShouldThrowAsync<ProactiveCompactionException>();
        exception.Retryable.ShouldBeTrue();
        sessionStore.Verify(store => store.GetAsync(sessionId, It.IsAny<CancellationToken>()), Times.Exactly(3));
        coordinator.Verify(value => value.CompactAsync(
            agentId,
            It.IsAny<GatewaySession>(),
            It.IsAny<CancellationToken>(),
            false,
            CompactionHandlePolicy.KeepCurrent, It.Is<CompactionOptions?>(options => options != null && options.ContextWindowTokens == 8192)), Times.Exactly(2));
    }

    [Fact]
    public async Task CreateAsync_WithOnlyCompactionSummary_FoldsSummaryIntoSystemPromptAndEmptyList()
    {
        // Regression: a session with only a compaction summary (no preserved turns yet)
        // must still have the summary reach the model via the system prompt, with an
        // empty message list (a lone list System entry would be dropped by the converter).
        var strategy = CreateStrategyWithRegisteredModel();
        var context = new AgentExecutionContext
        {
            SessionId = BotNexus.Domain.Primitives.SessionId.From("session-summary-only"),
            History =
            [
                new SessionEntry
                {
                    Role = BotNexus.Domain.Primitives.MessageRole.System,
                    Content = "## Summary\nAgent helped user set up CI.",
                    IsCompactionSummary = true
                }
            ]
        };

        var handle = await strategy.CreateAsync(CreateDescriptor(), context);
        var messages = GetMessages(handle);
        var options = GetAgentOptions(handle);

        var foldedPrompt = options.InitialState!.SystemPrompt;
        foldedPrompt.ShouldNotBeNull();
        foldedPrompt!.ShouldContain("CI");
        messages.ShouldNotContain(m => m is SystemAgentMessage);
        messages.Count.ShouldBe(0);
    }

    [Fact]
    public async Task CreateAsync_WithRegularSystemEntryInHistory_ExcludesNonSummarySystemMessages()
    {
        // Non-compaction system entries are excluded from both list and prompt -- only
        // IsCompactionSummary=true entries are folded. This prevents duplicate prompt content.
        var strategy = CreateStrategyWithRegisteredModel();
        var context = new AgentExecutionContext
        {
            SessionId = BotNexus.Domain.Primitives.SessionId.From("session-non-summary-system"),
            History =
            [
                new SessionEntry
                {
                    Role = BotNexus.Domain.Primitives.MessageRole.System,
                    Content = "You are a helpful assistant.",
                    IsCompactionSummary = false   // regular system entry -- exclude
                },
                new SessionEntry { Role = BotNexus.Domain.Primitives.MessageRole.User, Content = "hello" }
            ]
        };

        var handle = await strategy.CreateAsync(CreateDescriptor(), context);
        var messages = GetMessages(handle);
        var options = GetAgentOptions(handle);

        // Only the user message; the plain system entry is excluded and not folded.
        messages.Count.ShouldBe(1);
        messages.ShouldNotContain(m => m is SystemAgentMessage);
        messages[0].ShouldBe(new AgentCoreUserMessage("hello"));
        var folded = options.InitialState!.SystemPrompt ?? string.Empty;
        folded.ShouldNotContain("helpful assistant");
    }

    [Fact]
    public void ProviderConfig_ResolvesStreamIdleTimeoutMs()
    {
        var config = new ProviderConfig { StreamIdleTimeoutMs = 12_345 };

        config.ResolveStreamIdleTimeoutMs().ShouldBe(12_345);
    }

    [Fact]
    public void ResolveStreamIdleTimeoutMs_UsesProviderSpecificValueCaseInsensitively()
    {
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["Example-Provider"] = new() { StreamIdleTimeoutMs = 12_345 }
            }
        };

        var result = InProcessIsolationStrategy.ResolveStreamIdleTimeoutMs(config, "example-provider");

        result.ShouldBe(12_345);
    }

    [Fact]
    public void ResolveStreamIdleTimeoutMs_MissingProviderUsesDefaultSentinel()
    {
        var result = InProcessIsolationStrategy.ResolveStreamIdleTimeoutMs(new PlatformConfig(), "missing");

        result.ShouldBeNull();
    }

    private static InProcessIsolationStrategy CreateStrategyWithRegisteredModel(
        IReadOnlyList<IAgentToolContributor>? contributors = null,
        IServiceProvider? serviceProvider = null,
        ApiProviderRegistry? apiProviders = null)
    {
        var modelRegistry = new ModelRegistry();
        modelRegistry.Register("test-provider", new LlmModel(
            Id: "test-model",
            Name: "test-model",
            Api: "test-api",
            Provider: "test-provider",
            BaseUrl: "http://localhost",
            Reasoning: false,
            Input: ["text"],
            Cost: new ModelCost(0, 0, 0, 0),
            ContextWindow: 8192,
            MaxTokens: 1024));

        var llmClient = new LlmClient(apiProviders ?? new ApiProviderRegistry(), modelRegistry);
        return new InProcessIsolationStrategy(
            llmClient,
            new GatewayAuthManager(new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()), NullLogger<GatewayAuthManager>.Instance, new FileSystem()),
            new PassthroughContextBuilder(),
            new StaticAgentToolFactory(),
            new TestWorkspaceManager(),
            new DefaultToolRegistry(Array.Empty<IAgentTool>()),
            contributors ?? Array.Empty<IAgentToolContributor>(),
            new StubMemoryStoreFactory(),
            new StubAgentMemoryFactory(),
            serviceProvider ?? new ServiceCollection().BuildServiceProvider(),
            NullLogger<InProcessIsolationStrategy>.Instance);
    }

    private static AgentDescriptor CreateDescriptor(string modelId = "test-model")
        => new()
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-a"),
            DisplayName = "Agent A",
            ModelId = modelId,
            ApiProvider = "test-provider",
            SystemPrompt = "You are a test agent."
        };

    private static IReadOnlyList<AgentMessage> GetMessages(IAgentHandle handle)
    {
        var agentField = handle.GetType().GetField("_agent", BindingFlags.Instance | BindingFlags.NonPublic);
        agentField.ShouldNotBeNull();
        var agent = agentField!.GetValue(handle) as BotNexus.Agent.Core.Agent;
        agent.ShouldNotBeNull();
        return agent!.State.Messages;
    }

    private static IReadOnlyList<IAgentTool> GetTools(IAgentHandle handle)
    {
        var agentField = handle.GetType().GetField("_agent", BindingFlags.Instance | BindingFlags.NonPublic);
        agentField.ShouldNotBeNull();
        var agent = agentField!.GetValue(handle) as BotNexus.Agent.Core.Agent;
        agent.ShouldNotBeNull();
        return agent!.State.Tools;
    }

    private static BotNexus.Agent.Core.Agent GetAgent(IAgentHandle handle)
    {
        var agentField = handle.GetType().GetField("_agent", BindingFlags.Instance | BindingFlags.NonPublic);
        agentField.ShouldNotBeNull();
        return agentField!.GetValue(handle).ShouldBeOfType<BotNexus.Agent.Core.Agent>();
    }

    private static AgentOptions GetAgentOptions(IAgentHandle handle)
    {
        var agent = GetAgent(handle);
        var optionsField = typeof(BotNexus.Agent.Core.Agent).GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic);
        optionsField.ShouldNotBeNull();
        return optionsField!.GetValue(agent).ShouldBeOfType<AgentOptions>();
    }

    private sealed class PassthroughContextBuilder : IContextBuilder
    {
        public Task<string> BuildSystemPromptAsync(
            AgentDescriptor descriptor,
            AgentExecutionContext? executionContext,
            EffectiveExecutionSettings? effectiveSettings = null,
            CancellationToken ct = default)
            => Task.FromResult(descriptor.SystemPrompt ?? string.Empty);
    }

    private sealed class StaticAgentToolFactory : IAgentToolFactory
    {
        public IReadOnlyList<IAgentTool> CreateTools(WorkingDir workingDirectory, IPathValidator? pathValidator = null, string[]? shellCommand = null)
            => [new ReadTool(workingDirectory.Value)];
    }

    private sealed class TestWorkspaceManager : IAgentWorkspaceManager
    {
        public Task<AgentWorkspace> LoadWorkspaceAsync(string agentName, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentWorkspace(agentName, string.Empty, string.Empty, string.Empty, string.Empty));

        public Task SaveMemoryAsync(string agentName, string content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SaveMemoryAsync(string agentName, string? filePath, string content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SaveMemoryAsync(
            string agentName,
            string? filePath,
            string content,
            string? memoryPathOverride,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public string GetWorkspacePath(string agentName)
            => AppContext.BaseDirectory;
    }

    private sealed class StubMemoryStoreFactory : IMemoryStoreFactory
    {
        private readonly IMemoryStore _store = new StubMemoryStore();

        public IMemoryStore Create(AgentId agentId) => _store;
    }

    private sealed class StubMemoryStore : IMemoryStore
    {
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<MemoryEntry> InsertAsync(MemoryEntry entry, CancellationToken ct = default) => Task.FromResult(entry);
        public Task<MemoryEntry?> GetByIdAsync(string id, CancellationToken ct = default) => Task.FromResult<MemoryEntry?>(null);
        public Task<IReadOnlyList<MemoryEntry>> GetBySessionAsync(string sessionId, int limit = 20, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MemoryEntry>>([]);
        public Task<IReadOnlyList<MemoryEntry>> SearchAsync(string query, int topK = 10, MemorySearchFilter? filter = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MemoryEntry>>([]);

        // #2781: explicit pass-through. Required (not default-implemented) on IMemoryStore because
        // Moq returns null for default interface methods rather than running the default body.
        public async Task<IReadOnlyList<ScoredMemoryEntry>> SearchScoredAsync(string query, int topK = 10, MemorySearchFilter? filter = null, CancellationToken ct = default)
        {
            var entries = await SearchAsync(query, topK, filter, ct);
            return entries.Select(entry => new ScoredMemoryEntry(entry, 0d)).ToList();
        }

        // #3244: explicit pass-through with a NotAttempted scan report - this stub runs no bounded
        // vector scan, so claiming any coverage would be a lie the caller could act on.
        public async Task<MemorySearchResult> SearchWithReportAsync(string query, int topK = 10, MemorySearchFilter? filter = null, CancellationToken ct = default)
            => new(await SearchScoredAsync(query, topK, filter, ct), MemoryVectorScanReport.NotAttempted);
        public Task DeleteAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<MemoryStoreStats> GetStatsAsync(CancellationToken ct = default) => Task.FromResult(new MemoryStoreStats(0, 0, null));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestToolContributor : IAgentToolContributor
    {
        public int Invocations { get; private set; }

        public Task<AgentToolContribution> ContributeAsync(AgentToolContributionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations++;
            return Task.FromResult(new AgentToolContribution([new ContributedTool()]));
        }
    }

    private sealed class ContributedTool : IAgentTool
    {
        public string Name => "contributed_tool";
        public string Label => "Contributed Tool";
        public Tool Definition => new(Name, "test", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone());

        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default) => Task.FromResult(arguments);

        public Task<AgentToolResult> ExecuteAsync(
            string toolCallId,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default,
            AgentToolUpdateCallback? onUpdate = null)
            => Task.FromResult(new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "ok")]));
    }

    // #1705 -- agent-level thinking + context forwarding through ModelOverrideResolver into GenerationSettings

    private static InProcessIsolationStrategy CreateStrategyWithReasoningModel()
    {
        var modelRegistry = new ModelRegistry();
        modelRegistry.Register("test-provider", new LlmModel(
            Id: "reasoning-model",
            Name: "reasoning-model",
            Api: "test-api",
            Provider: "test-provider",
            BaseUrl: "http://localhost",
            Reasoning: true,
            Input: ["text"],
            Cost: new ModelCost(0, 0, 0, 0),
            ContextWindow: 200_000,
            MaxTokens: 64_000,
            SupportsExtraHighThinking: true,
            SupportsExtendedContextWindow: true));

        var llmClient = new LlmClient(new ApiProviderRegistry(), modelRegistry);
        return new InProcessIsolationStrategy(
            llmClient,
            new GatewayAuthManager(new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()), NullLogger<GatewayAuthManager>.Instance, new FileSystem()),
            new PassthroughContextBuilder(),
            new StaticAgentToolFactory(),
            new TestWorkspaceManager(),
            new DefaultToolRegistry(Array.Empty<IAgentTool>()),
            Array.Empty<IAgentToolContributor>(),
            new StubMemoryStoreFactory(),
            new StubAgentMemoryFactory(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<InProcessIsolationStrategy>.Instance);
    }

    [Fact]
    public async Task CreateAsync_WithAgentThinkingAndContext_ForwardsToGenerationSettings()
    {
        var strategy = CreateStrategyWithReasoningModel();
        var descriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-a"),
            DisplayName = "Agent A",
            ModelId = "reasoning-model",
            ApiProvider = "test-provider",
            SystemPrompt = "You are a test agent.",
            Thinking = "high",
            ContextWindow = 1_000_000
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-think") });

        var agent = GetAgent(handle);
        var settings = GetAgentOptions(handle).GenerationSettings.ShouldBeOfType<GenerationOptions>();
        agent.State.ThinkingLevel.ShouldBe(ThinkingLevel.High);
        settings.Reasoning.ShouldBe(ThinkingLevel.High);
        settings.ContextWindow.ShouldBe(1_000_000);
    }

    [Fact]
    public async Task CreateAsync_WithoutAgentThinking_LeavesReasoningUnset()
    {
        var strategy = CreateStrategyWithReasoningModel();
        var descriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-a"),
            DisplayName = "Agent A",
            ModelId = "reasoning-model",
            ApiProvider = "test-provider",
            SystemPrompt = "You are a test agent."
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-nothink") });

        var options = GetAgentOptions(handle);
        var settings = options.GenerationSettings.ShouldBeOfType<GenerationOptions>();
        settings.Reasoning.ShouldBeNull();
        settings.ContextWindow.ShouldBeNull();
    }

    // #803 -- CacheRetention forwarding from AgentDescriptor to GenerationSettings

    [Fact]
    public async Task CreateAsync_WithCacheRetentionNoneInDescriptor_SetsNoneCacheRetentionOnOptions()
    {
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-cr"),
            DisplayName = "Cache Retention Agent",
            ModelId = "test-model",
            ApiProvider = "test-provider",
            SystemPrompt = "Test.",
            CacheRetentionMode = "none"
        };

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-cr") });

        var options = GetAgentOptions(handle);
        options.GenerationSettings.CacheRetention.ShouldBe(CacheRetention.None);
    }

    [Fact]
    public async Task CreateAsync_WithoutCacheRetentionInDescriptor_DefaultsToShortCacheRetention()
    {
        // When descriptor.CacheRetention is null, the strategy must fall back to Short (provider default).
        var strategy = CreateStrategyWithRegisteredModel();
        var descriptor = CreateDescriptor(); // CacheRetention = null

        var handle = await strategy.CreateAsync(
            descriptor,
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-cr2") });

        var options = GetAgentOptions(handle);
        options.GenerationSettings.CacheRetention.ShouldBe(CacheRetention.Short);
    }

    // #1382 Finding 2 — the per-tool conversation-id resolution must happen ONCE per
    // CreateAsync call, not once per conversation-aware tool. Before the fix the same
    // store lookup ran up to four times (ConversationTool, AskUserTool, SubAgentSpawnTool,
    // CanvasTool) with identical arguments, producing redundant DB round-trips on the hot
    // agent-handle-creation path.

    [Fact]
    public async Task CreateAsync_WithConversationStore_ResolvesConversationIdOnce()
    {
        // Two conversation-aware tools fire for an all-tools descriptor when only the
        // conversation store is registered: ConversationTool and CanvasTool. Both previously
        // resolved the conversation id independently. The session store returns null for the
        // session so resolution falls through to conversationStore.ListAsync — counting that
        // call proves the resolution is memoised.
        var sessionId = BotNexus.Domain.Primitives.SessionId.From("session-resolve-once");
        var agentId = BotNexus.Domain.Primitives.AgentId.From("agent-a");
        var inner = new InMemoryConversationStore();
        await inner.CreateAsync(new Conversation
        {
            ConversationId = BotNexus.Domain.Primitives.ConversationId.From("conv-resolve-once"),
            AgentId = agentId,
            ActiveSessionId = sessionId
        });
        var counting = new CountingConversationStore(inner);

        var services = new ServiceCollection();
        services.AddSingleton<IConversationStore>(counting);
        services.AddSingleton<ISessionStore>(new InMemorySessionStore());
        var provider = services.BuildServiceProvider();

        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: provider);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = sessionId });

        handle.ShouldNotBeNull();
        // Exactly one resolution, even though ConversationTool and CanvasTool both need it.
        counting.ListAsyncCalls.ShouldBe(1);
    }

    [Fact]
    public async Task CreateAsync_WithConversationStore_BindsResolvedConversationIdToCanvasTool()
    {
        // Memoising the resolution must not change the value tools receive. The CanvasTool
        // (which exposes its bound conversation id via a field) must still bind to the
        // conversation resolved for this session.
        var sessionId = BotNexus.Domain.Primitives.SessionId.From("session-resolve-correct");
        var agentId = BotNexus.Domain.Primitives.AgentId.From("agent-a");
        var conversationId = BotNexus.Domain.Primitives.ConversationId.From("conv-resolve-correct");
        var inner = new InMemoryConversationStore();
        await inner.CreateAsync(new Conversation
        {
            ConversationId = conversationId,
            AgentId = agentId,
            ActiveSessionId = sessionId
        });
        var counting = new CountingConversationStore(inner);

        var services = new ServiceCollection();
        services.AddSingleton<IConversationStore>(counting);
        services.AddSingleton<ISessionStore>(new InMemorySessionStore());
        var provider = services.BuildServiceProvider();

        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: provider);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = sessionId });

        var tools = GetTools(handle);
        // Both conversation-aware tools are present (they shared the single resolution).
        tools.ShouldContain(t => string.Equals(t.Name, "conversation", StringComparison.OrdinalIgnoreCase));
        var canvasTool = tools.Single(t => string.Equals(t.Name, "canvas", StringComparison.OrdinalIgnoreCase));

        GetPrivateConversationId(canvasTool).ShouldBe(conversationId);
        // The single resolution returned the right value.
        counting.ListAsyncCalls.ShouldBe(1);
    }

    [Fact]
    public async Task CreateAsync_WithoutConversationStore_DoesNotResolve()
    {
        // When no conversation store is registered there is nothing to resolve; the strategy
        // must not attempt a lookup. Registering only a session store keeps the resolution
        // path inert.
        var counting = new CountingConversationStore(new InMemoryConversationStore());
        var services = new ServiceCollection();
        services.AddSingleton<ISessionStore>(new InMemorySessionStore());
        // Deliberately NOT registering IConversationStore.
        var provider = services.BuildServiceProvider();

        var strategy = CreateStrategyWithRegisteredModel(serviceProvider: provider);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-no-store") });

        handle.ShouldNotBeNull();
        counting.ListAsyncCalls.ShouldBe(0);
    }

    private static BotNexus.Domain.Primitives.ConversationId? GetPrivateConversationId(IAgentTool tool)
    {
        var field = tool.GetType().GetField("_conversationId", BindingFlags.Instance | BindingFlags.NonPublic);
        field.ShouldNotBeNull();
        return (BotNexus.Domain.Primitives.ConversationId?)field!.GetValue(tool);
    }
}

file sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

/// <summary>
/// Test decorator over a real <see cref="IConversationStore"/> that counts how many times
/// <see cref="ListAsync"/> is invoked. Used by the #1382 Finding 2 tests to assert the
/// per-tool conversation-id resolution is memoised to a single lookup per CreateAsync call.
/// </summary>
file sealed class CountingConversationStore(IConversationStore inner) : IConversationStore
{
    public int ListAsyncCalls { get; private set; }

    public Task<BotNexus.Gateway.Abstractions.Models.Conversation?> GetAsync(BotNexus.Domain.Primitives.ConversationId conversationId, CancellationToken ct = default)
        => inner.GetAsync(conversationId, ct);

    public Task<IReadOnlyList<BotNexus.Gateway.Abstractions.Models.Conversation>> ListAsync(BotNexus.Domain.Primitives.AgentId? agentId = null, CancellationToken ct = default)
    {
        ListAsyncCalls++;
        return inner.ListAsync(agentId, ct);
    }

    public Task<IReadOnlyList<BotNexus.Gateway.Abstractions.Models.Conversation>> ListForCitizenAsync(BotNexus.Domain.World.CitizenId citizen, CancellationToken ct = default)
        => inner.ListForCitizenAsync(citizen, ct);

    public Task AddParticipantsAsync(BotNexus.Domain.Primitives.ConversationId conversationId, IEnumerable<BotNexus.Domain.Primitives.SessionParticipant> participants, CancellationToken ct = default)
        => inner.AddParticipantsAsync(conversationId, participants, ct);

    public Task<BotNexus.Gateway.Abstractions.Models.Conversation> CreateAsync(BotNexus.Gateway.Abstractions.Models.Conversation conversation, CancellationToken ct = default)
        => inner.CreateAsync(conversation, ct);

    public Task SaveAsync(BotNexus.Gateway.Abstractions.Models.Conversation conversation, CancellationToken ct = default)
        => inner.SaveAsync(conversation, ct);

    public Task ArchiveAsync(BotNexus.Domain.Primitives.ConversationId conversationId, CancellationToken ct = default)
        => inner.ArchiveAsync(conversationId, ct);

    public Task<BotNexus.Gateway.Abstractions.Models.Conversation?> ResolveByBindingAsync(BotNexus.Domain.Primitives.AgentId agentId, BotNexus.Domain.Primitives.ChannelKey channelType, BotNexus.Domain.Primitives.ChannelAddress channelAddress, CancellationToken ct = default)
        => inner.ResolveByBindingAsync(agentId, channelType, channelAddress, ct);

    public Task TouchAsync(BotNexus.Domain.Primitives.ConversationId conversationId, CancellationToken ct = default)
        => inner.TouchAsync(conversationId, ct);

    public Task PinAsync(BotNexus.Domain.Primitives.ConversationId conversationId, bool pin, CancellationToken ct = default)
        => inner.PinAsync(conversationId, pin, ct);
    public Task<bool> AddBindingAsync(BotNexus.Domain.Primitives.ConversationId conversationId, BotNexus.Gateway.Abstractions.Models.ChannelBinding binding, CancellationToken ct = default)
        => inner.AddBindingAsync(conversationId, binding, ct);
    public Task<bool> RemoveBindingAsync(BotNexus.Domain.Primitives.ConversationId conversationId, BotNexus.Domain.Primitives.BindingId bindingId, CancellationToken ct = default)
        => inner.RemoveBindingAsync(conversationId, bindingId, ct);
    public Task<bool> MoveBindingAsync(BotNexus.Domain.Primitives.ConversationId fromConversationId, BotNexus.Domain.Primitives.ConversationId toConversationId, BotNexus.Domain.Primitives.BindingId bindingId, CancellationToken ct = default)
        => inner.MoveBindingAsync(fromConversationId, toConversationId, bindingId, ct);
    public Task<BotNexus.Gateway.Abstractions.Models.Conversation?> PatchMetadataAsync(BotNexus.Domain.Primitives.ConversationId conversationId, BotNexus.Gateway.Abstractions.Conversations.ConversationMetadataPatch patch, CancellationToken ct = default)
        => inner.PatchMetadataAsync(conversationId, patch, ct);
    public Task<BotNexus.Gateway.Abstractions.Models.Conversation?> PatchOverrideAsync(BotNexus.Domain.Primitives.ConversationId conversationId, BotNexus.Gateway.Abstractions.Conversations.ConversationOverridePatch patch, CancellationToken ct = default)
        => inner.PatchOverrideAsync(conversationId, patch, ct);

    public Task<IReadOnlyList<ConversationSummary>> GetSummariesAsync(CancellationToken ct = default)
        => inner.GetSummariesAsync(ct);
    public Task<IReadOnlyList<PendingAskUserCheckpoint>> GetPendingAskUserCheckpointsAsync(CancellationToken ct = default)
        => inner.GetPendingAskUserCheckpointsAsync(ct);

    public Task<Dictionary<string, System.Text.Json.JsonElement>?> GetCanvasStateAsync(BotNexus.Domain.Primitives.ConversationId conversationId, CancellationToken ct = default)
        => inner.GetCanvasStateAsync(conversationId, ct);

    public Task<bool> SetCanvasStateKeyAsync(BotNexus.Domain.Primitives.ConversationId conversationId, string key, System.Text.Json.JsonElement value, CancellationToken ct = default)
        => inner.SetCanvasStateKeyAsync(conversationId, key, value, ct);

    public Task DeleteCanvasStateKeyAsync(BotNexus.Domain.Primitives.ConversationId conversationId, string key, CancellationToken ct = default)
        => inner.DeleteCanvasStateKeyAsync(conversationId, key, ct);

    public Task ClearCanvasStateAsync(BotNexus.Domain.Primitives.ConversationId conversationId, CancellationToken ct = default)
        => inner.ClearCanvasStateAsync(conversationId, ct);
}
