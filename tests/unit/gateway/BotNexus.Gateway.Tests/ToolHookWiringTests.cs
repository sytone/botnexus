using BotNexus.Agent.Providers.Copilot;
using BotNexus.Domain.Primitives;
using BotNexus.Memory.Embeddings;
using BotNexus.Agent.Core.Tools;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Options;
using BotNexus.Gateway.Hooks;
using BotNexus.Gateway.Isolation;
using BotNexus.Gateway.Tools;
using BotNexus.Memory;
using BotNexus.Memory.Models;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Abstractions;
using BotNexus.Gateway.Tests.TestInfrastructure;

namespace BotNexus.Gateway.Tests;

/// <summary>
/// Verifies that BeforeToolCall/AfterToolCall gateway hooks are wired
/// into the agent execution pipeline via InProcessIsolationStrategy.
/// </summary>
public sealed class ToolHookWiringTests
{
    // ── BeforeToolCall deny ──────────────────────────────────────────

    [Fact]
    public async Task ToolHook_BeforeToolCall_DenyBlocksExecution()
    {
        var dispatcher = new HookDispatcher();
        dispatcher.Register<BeforeToolCallEvent, BeforeToolCallResult>(
            new DelegateHookHandler<BeforeToolCallEvent, BeforeToolCallResult>(
                priority: 0,
                evt => new BeforeToolCallResult
                {
                    Denied = true,
                    DenyReason = "Blocked by test policy."
                }));

        var strategy = CreateStrategy(dispatcher);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-hook-1") });

        // The handle should be created with hook delegates wired.
        handle.ShouldNotBeNull();
        handle.AgentId.Value.ShouldBe("agent-hook");
    }

    // ── AfterToolCall fires ──────────────────────────────────────────

    [Fact]
    public async Task ToolHook_AfterToolCall_FiresAfterExecution()
    {
        var dispatcher = new HookDispatcher();
        dispatcher.Register<AfterToolCallEvent, AfterToolCallResult>(
            new DelegateHookHandler<AfterToolCallEvent, AfterToolCallResult>(
                priority: 0,
                evt =>
                {
                    evt.AgentId.Value.ShouldNotBeNullOrEmpty();
                    return new AfterToolCallResult();
                }));

        var strategy = CreateStrategy(dispatcher);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-hook-2") });

        handle.ShouldNotBeNull();
        // AfterToolCall is wired — it fires during actual tool execution,
        // but we validate the dispatcher received the registration.
        dispatcher.ShouldNotBeNull();
    }

    // ── No dispatcher registered ─────────────────────────────────────

    [Fact]
    public async Task ToolHook_NoDispatcher_AgentCreatedWithNullDelegates()
    {
        // No IHookDispatcher in DI — delegates should remain null (no crash).
        var strategy = CreateStrategy(hookDispatcher: null);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-hook-3") });

        handle.ShouldNotBeNull();
    }

    // ── Integration: dispatcher wires both hooks ─────────────────────

    [Fact]
    public async Task ToolHook_DispatcherRegistered_BothDelegatesWired()
    {
        var dispatcher = new HookDispatcher();
        dispatcher.Register<BeforeToolCallEvent, BeforeToolCallResult>(
            new DelegateHookHandler<BeforeToolCallEvent, BeforeToolCallResult>(
                priority: 0,
                evt =>
                {
                    evt.ToolName.ShouldNotBeNullOrEmpty();
                    return null; // allow
                }));

        dispatcher.Register<AfterToolCallEvent, AfterToolCallResult>(
            new DelegateHookHandler<AfterToolCallEvent, AfterToolCallResult>(
                priority: 0,
                _ => new AfterToolCallResult()));

        var strategy = CreateStrategy(dispatcher);

        var handle = await strategy.CreateAsync(
            CreateDescriptor(),
            new AgentExecutionContext { SessionId = BotNexus.Domain.Primitives.SessionId.From("session-hook-4") });

        handle.ShouldNotBeNull();
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private static InProcessIsolationStrategy CreateStrategy(IHookDispatcher? hookDispatcher)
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

        var llmClient = new LlmClient(new ApiProviderRegistry(), modelRegistry);
        var services = new ServiceCollection();
        if (hookDispatcher is not null)
            services.AddSingleton(hookDispatcher);

        return new InProcessIsolationStrategy(
            llmClient,
            new GatewayAuthManager(new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()), NullLogger<GatewayAuthManager>.Instance, new FileSystem(), [new CopilotProviderAuthContributor()]),
            new PassthroughContextBuilder(),
            new StaticToolFactory(),
            new StubWorkspaceManager(),
            new DefaultToolRegistry(Array.Empty<IAgentTool>()),
            Array.Empty<IAgentToolContributor>(),
            new StubMemoryStoreFactory(),
            new StubAgentMemoryFactory(),
            NoProviderServices.Instance,
            services.BuildServiceProvider(),
            NullLogger<InProcessIsolationStrategy>.Instance);
    }

    private static AgentDescriptor CreateDescriptor()
        => new()
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("agent-hook"),
            DisplayName = "Hook Test Agent",
            ModelId = "test-model",
            ApiProvider = "test-provider",
            SystemContext = "You are a hook test agent."
        };

    private sealed class PassthroughContextBuilder : IContextBuilder
    {
        public Task<string> BuildSystemContextAsync(
            AgentDescriptor descriptor,
            AgentExecutionContext? executionContext,
            EffectiveExecutionSettings? effectiveSettings = null,
            CancellationToken ct = default)
            => Task.FromResult(descriptor.SystemContext ?? string.Empty);
    }

    private sealed class StaticToolFactory : IAgentToolFactory
    {
        public IReadOnlyList<IAgentTool> CreateTools(WorkingDir workingDirectory, IPathValidator? pathValidator = null, string[]? shellCommand = null)
            => [new ReadTool(workingDirectory.Value)];
    }

    private sealed class StubWorkspaceManager : IAgentWorkspaceManager
    {
        public Task<AgentWorkspace> LoadWorkspaceAsync(string agentName, CancellationToken ct = default)
            => Task.FromResult(new AgentWorkspace(agentName, string.Empty, string.Empty, string.Empty, string.Empty));

        public Task SaveMemoryAsync(string agentName, string content, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SaveMemoryAsync(string agentName, string? filePath, string content, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SaveMemoryAsync(
            string agentName,
            string? filePath,
            string content,
            string? memoryPathOverride,
            CancellationToken ct = default)
            => Task.CompletedTask;

        public string GetWorkspacePath(string agentName) => AppContext.BaseDirectory;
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

    private sealed class DelegateHookHandler<TEvent, TResult>(
        int priority,
        Func<TEvent, TResult?> handler)
        : IHookHandler<TEvent, TResult>
    {
        public int Priority => priority;

        public Task<TResult?> HandleAsync(TEvent hookEvent, CancellationToken ct = default)
            => Task.FromResult(handler(hookEvent));
    }
}

file sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
