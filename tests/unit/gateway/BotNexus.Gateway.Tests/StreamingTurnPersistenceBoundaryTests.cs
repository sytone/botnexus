using BotNexus.Agent.Providers.Copilot;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;
using System.Reflection;
using System.Text.Json;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Isolation;
using BotNexus.Gateway.Sessions;
using BotNexus.Gateway.Streaming;
using BotNexus.Gateway.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using BotNexus.Agent.Core.Tools;
using BotNexus.Domain.Primitives;
using BotNexus.Memory;
using CoreAgent = BotNexus.Agent.Core.Agent;
using DomainRunId = BotNexus.Domain.Primitives.AgentRunId;

namespace BotNexus.Gateway.Tests;

public sealed class StreamingTurnPersistenceBoundaryTests
{
    private static readonly TimeSpan SignalBudget = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task StreamingCompaction_WaitsForMixedBatchPersistence_ThenRestoresStrictPairsOnce()
    {
        await using var fixture = await Fixture.CreateAsync(PersistenceOutcome.Save);
        using var cancellation = new CancellationTokenSource();
        var run = fixture.ProcessAsync(cancellation.Token);

        await fixture.SaveEntered.Task.WaitAsync(SignalBudget);
        await fixture.Handle.TurnPersistenceBoundary
            .WaitUntilAcknowledgementWaitStartsAsync(cancellation.Token)
            .WaitAsync(SignalBudget);

        fixture.CompactionEntered.Task.IsCompleted.ShouldBeFalse(
            "proactive compaction must not snapshot the authoritative session while the completed turn is uncommitted");
        fixture.Provider.Calls.ShouldBe(1);
        var whileLatched = (await fixture.InnerStore.GetAsync(fixture.SessionId)).ShouldNotBeNull();
        PersistedResults(whileLatched).Select(entry => entry.ToolCallId)
            .ShouldBe(["subagent-call"]);
        whileLatched.GetHistorySnapshot()
            .Where(entry => entry.Kind == MessageKind.ToolStart)
            .Select(entry => entry.ToolCallId)
            .Order()
            .ShouldBe(["ordinary-1", "ordinary-2", "subagent-call"]);

        fixture.ReleaseSave.TrySetResult();
        var result = await run.WaitAsync(SignalBudget);

        fixture.CompactionEntered.Task.IsCompleted.ShouldBeTrue();
        fixture.Provider.Calls.ShouldBe(2);
        fixture.OrdinaryTool.Executions.ShouldBe(2);
        fixture.SubAgentTool.Executions.ShouldBe(1);
        fixture.PublishedErrors.ShouldBeEmpty();
        var continuation = fixture.Provider.Contexts.ShouldHaveSingleItemAfterFirst();
        var restoredResults = continuation.Messages.OfType<ToolResultMessage>().ToArray();
        restoredResults.Select(resultMessage => resultMessage.ToolCallId).Order()
            .ShouldBe(["ordinary-1", "ordinary-2", "subagent-call"]);
        restoredResults.ToDictionary(message => message.ToolCallId, message =>
                message.Content.OfType<TextContent>().Select(content => content.Text).Single())
            .ShouldBe(new Dictionary<string, string>
            {
                ["ordinary-1"] = Fixture.OrdinaryPayload,
                ["ordinary-2"] = Fixture.OrdinaryPayload,
                ["subagent-call"] = Fixture.SubAgentPayload
            });

        var persisted = (await fixture.InnerStore.GetAsync(fixture.SessionId)).ShouldNotBeNull();
        var payloadRows = PersistedResults(persisted).ToArray();
        payloadRows.GroupBy(entry => entry.ToolCallId).ShouldAllBe(group => group.Count() == 1);
        payloadRows.OrderBy(entry => entry.ToolCallId, StringComparer.Ordinal)
            .ToDictionary(entry => entry.ToolCallId!, entry => entry.Content)
            .ShouldBe(new Dictionary<string, string>
            {
                ["ordinary-1"] = Fixture.OrdinaryPayload,
                ["ordinary-2"] = Fixture.OrdinaryPayload,
                ["subagent-call"] = Fixture.SubAgentPayload
            });
        persisted.History.Count(entry => entry.IsCompactionSummary).ShouldBe(1);
        persisted.History.ShouldContain(entry =>
            entry.Role == MessageRole.User
            && entry.Content == Fixture.OriginalUserMessage);
        result.HistoryEntries.Where(entry => entry.Role == MessageRole.Tool && entry.Kind == MessageKind.ToolResult)
            .Select(entry => entry.Content)
            .Order()
            .ShouldBe([Fixture.OrdinaryPayload, Fixture.OrdinaryPayload, Fixture.SubAgentPayload]);
    }

    [Fact]
    public async Task StreamingCompaction_ResultSaveFailure_StopsWithoutProviderOrToolReplay()
    {
        await using var fixture = await Fixture.CreateAsync(PersistenceOutcome.Fail);
        var run = fixture.ProcessAsync();

        await fixture.SaveEntered.Task.WaitAsync(SignalBudget);
        await fixture.Handle.TurnPersistenceBoundary
            .WaitUntilAcknowledgementWaitStartsAsync(CancellationToken.None)
            .WaitAsync(SignalBudget);
        fixture.ReleaseSave.TrySetResult();

        var failure = await Should.ThrowAsync<StreamingTurnPersistenceException>(
            () => run.WaitAsync(SignalBudget));
        failure.Message.ShouldContain("no tools were replayed", Case.Insensitive);
        failure.Message.ShouldNotContain("private-payload");
        fixture.CompactionEntered.Task.IsCompleted.ShouldBeFalse();
        fixture.Provider.Calls.ShouldBe(1);
        fixture.OrdinaryTool.Executions.ShouldBe(2);
        fixture.SubAgentTool.Executions.ShouldBe(1);

        var persisted = (await fixture.InnerStore.GetAsync(fixture.SessionId)).ShouldNotBeNull();
        PersistedResults(persisted).Select(entry => (entry.ToolCallId, entry.Content))
            .ShouldBe([("subagent-call", Fixture.SubAgentPayload)]);
        persisted.History.ShouldContain(entry =>
            entry.Role == MessageRole.User && entry.Content == Fixture.OriginalUserMessage);
    }

    [Fact]
    public async Task StreamingCompaction_ResultSaveCancellation_PromptlyStopsWithoutReplay()
    {
        await using var fixture = await Fixture.CreateAsync(PersistenceOutcome.Cancel);
        using var cancellation = new CancellationTokenSource();
        var run = fixture.ProcessAsync(cancellation.Token);

        await fixture.SaveEntered.Task.WaitAsync(SignalBudget);
        await fixture.Handle.TurnPersistenceBoundary
            .WaitUntilAcknowledgementWaitStartsAsync(cancellation.Token)
            .WaitAsync(SignalBudget);
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(SignalBudget));
        fixture.CompactionEntered.Task.IsCompleted.ShouldBeFalse();
        fixture.Provider.Calls.ShouldBe(1);
        fixture.OrdinaryTool.Executions.ShouldBe(2);
        fixture.SubAgentTool.Executions.ShouldBe(1);

        var persisted = (await fixture.InnerStore.GetAsync(fixture.SessionId)).ShouldNotBeNull();
        PersistedResults(persisted).Select(entry => (entry.ToolCallId, entry.Content))
            .ShouldBe([("subagent-call", Fixture.SubAgentPayload)]);
        persisted.History.Count(entry =>
            entry.Kind == MessageKind.ToolStart && entry.ToolName == "probe")
            .ShouldBe(2);
    }

    private static IEnumerable<SessionEntry> PersistedResults(GatewaySession session)
        => session.GetHistorySnapshot().Where(entry =>
            entry.Role == MessageRole.Tool && entry.Kind == MessageKind.ToolResult);

    private enum PersistenceOutcome
    {
        Save,
        Fail,
        Cancel
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal const string OriginalUserMessage = "original retained request";
        internal const string OrdinaryPayload = "ordinary durable payload";
        internal const string SubAgentPayload = "subagent durable payload";

        private readonly string _directory;
        private readonly InMemorySqliteDatabase _db;
        private readonly ServiceProvider _services;
        private readonly IDisposable _runIdentitySubscription;
        private readonly List<AgentStreamEvent> _published = [];
        private readonly GatewaySession _session;
        private readonly SessionWriteFence _finalSaveFence;

        private Fixture(
            string directory,
            InMemorySqliteDatabase db,
            ServiceProvider services,
            SqliteSessionStore innerStore,
            IAgentHandle handle,
            CoreAgent agent,
            GatewaySession session,
            ISessionStore streamStore,
            CapturingProvider provider,
            CountingTool ordinaryTool,
            SubAgentResultTool subAgentTool,
            TaskCompletionSource compactionEntered,
            TaskCompletionSource saveEntered,
            TaskCompletionSource releaseSave,
            PersistenceOutcome persistenceOutcome)
        {
            _directory = directory;
            _db = db;
            _services = services;
            InnerStore = innerStore;
            Handle = (InProcessAgentHandle)handle;
            Agent = agent;
            _session = session;
            _finalSaveFence = SessionWriteFence.Capture(session);
            StreamStore = streamStore;
            Provider = provider;
            OrdinaryTool = ordinaryTool;
            SubAgentTool = subAgentTool;
            CompactionEntered = compactionEntered;
            SaveEntered = saveEntered;
            ReleaseSave = releaseSave;
            PersistenceOutcome = persistenceOutcome;
            _runIdentitySubscription = Agent.Subscribe((evt, _) =>
            {
                if (evt is AgentStartEvent { AgentRunId: not null } start)
                {
                    SubAgentTool.SetRunId(DomainRunId.From(start.AgentRunId.ToString()!));
                }
                return Task.CompletedTask;
            });
        }

        internal SqliteSessionStore InnerStore { get; }
        internal InProcessAgentHandle Handle { get; }
        internal CoreAgent Agent { get; }
        internal SessionId SessionId => _session.SessionId;
        internal ISessionStore StreamStore { get; }
        internal CapturingProvider Provider { get; }
        internal CountingTool OrdinaryTool { get; }
        internal SubAgentResultTool SubAgentTool { get; }
        internal TaskCompletionSource CompactionEntered { get; }
        internal TaskCompletionSource SaveEntered { get; }
        internal TaskCompletionSource ReleaseSave { get; }
        internal PersistenceOutcome PersistenceOutcome { get; }
        internal IReadOnlyList<AgentStreamEvent> PublishedErrors
        {
            get
            {
                lock (_published)
                    return _published.Where(evt => evt.Type == AgentStreamEventType.Error).ToArray();
            }
        }

        internal static async Task<Fixture> CreateAsync(PersistenceOutcome persistenceOutcome)
        {
            var directory = Path.Combine(Path.GetTempPath(), "botnexus-5197", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var db = new InMemorySqliteDatabase();
            var conversationStore = new InMemoryConversationStore();
            var innerStore = new SqliteSessionStore(
                db.ConnectionString,
                NullLogger<SqliteSessionStore>.Instance,
                conversationStore);
            var agentId = AgentId.From("agent-5197");
            var sessionId = SessionId.From("session-5197");
            var conversationId = ConversationId.From("conversation-5197");
            await conversationStore.CreateAsync(new Conversation
            {
                ConversationId = conversationId,
                AgentId = agentId,
                ActiveSessionId = sessionId
            });
            var session = await innerStore.GetOrCreateAsync(sessionId, agentId);
            session.ConversationId = conversationId;
            session.AddEntry(new SessionEntry { Role = MessageRole.User, Content = OriginalUserMessage });
            await innerStore.SaveAsync(session);
            session = (await innerStore.GetAsync(sessionId)).ShouldNotBeNull();

            var subAgentId = "subagent-5197";
            await innerStore.SaveSubAgentSessionAsync(new SubAgentInfo
            {
                SubAgentId = subAgentId,
                SpawningToolCallId = "subagent-call",
                ParentSessionId = sessionId,
                ChildSessionId = SessionId.From("subagent-session-5197"),
                ParentAgentId = agentId.Value,
                ChildAgentId = "child-agent-5197",
                ParentConversationId = conversationId,
                ChildConversationId = ConversationId.From("subagent-conversation-5197"),
                Task = "persist independent result",
                Status = SubAgentStatus.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow
            });

            var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var saveWasLatched = 0;
            var streamStore = new Mock<ISessionStore>();
            streamStore.Setup(store => store.GetAsync(sessionId, It.IsAny<CancellationToken>()))
                .Returns((SessionId _, CancellationToken ct) => innerStore.GetAsync(sessionId, ct));
            streamStore.Setup(store => store.GetOrCreateAsync(sessionId, agentId, It.IsAny<CancellationToken>()))
                .Returns((SessionId _, AgentId _, CancellationToken ct) => innerStore.GetOrCreateAsync(sessionId, agentId, ct));
            streamStore.Setup(store => store.AppendEntriesAsync(
                    sessionId,
                    It.IsAny<IReadOnlyList<SessionEntry>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((SessionId _, IReadOnlyList<SessionEntry> entries, CancellationToken ct) =>
                    innerStore.AppendEntriesAsync(sessionId, entries, ct));
            streamStore.Setup(store => store.SaveAsync(
                    It.IsAny<GatewaySession>(),
                    It.IsAny<SessionWriteFence>(),
                    It.IsAny<CancellationToken>()))
                .Returns((GatewaySession candidate, SessionWriteFence fence, CancellationToken ct) =>
                    innerStore.SaveAsync(candidate, fence, ct));
            streamStore.Setup(store => store.SaveAsync(
                    It.IsAny<GatewaySession>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (GatewaySession candidate, CancellationToken ct) =>
                {
                    var hasCompleteBatch = PersistedResults(candidate).Count() == 3;
                    if (hasCompleteBatch && Interlocked.CompareExchange(ref saveWasLatched, 1, 0) == 0)
                    {
                        saveEntered.TrySetResult();
                        await releaseSave.Task.WaitAsync(ct);
                        if (persistenceOutcome == PersistenceOutcome.Fail)
                        {
                            throw new IOException("synthetic durable-save failure");
                        }
                    }
                    await innerStore.SaveAsync(candidate, ct);
                });

            var compactionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var checks = 0;
            var compactor = new Mock<ISessionCompactor>();
            compactor.Setup(value => value.ShouldCompact(
                    It.IsAny<Session>(),
                    It.IsAny<CompactionOptions>()))
                .Returns(() => Interlocked.Increment(ref checks) > 1);
            compactor.Setup(value => value.CompactAsync(
                    It.IsAny<GatewaySession>(),
                    It.IsAny<CompactionOptions>(),
                    It.IsAny<CancellationToken>()))
                .Returns((GatewaySession live, CompactionOptions _, CancellationToken ct) =>
                {
                    compactionEntered.TrySetResult();
                    ct.ThrowIfCancellationRequested();
                    PersistedResults(live).Select(entry => entry.ToolCallId).Order()
                        .ShouldBe(["ordinary-1", "ordinary-2", "subagent-call"]);
                    var snapshot = live.SnapshotHistoryForCompaction();
                    var compacted = snapshot.Entries.Select(entry =>
                        entry.Role == MessageRole.User && entry.Content == OriginalUserMessage
                            ? entry with { IsHistory = true }
                            : entry).ToList();
                    compacted.Add(new SessionEntry
                    {
                        Role = MessageRole.System,
                        Content = "summary of retained request",
                        IsCompactionSummary = true
                    });
                    return Task.FromResult(CompactionResult.ForSuccess(
                        "summary of retained request",
                        compacted,
                        entriesSummarized: 1,
                        entriesPreserved: compacted.Count - 1,
                        tokensBefore: 100,
                        tokensAfter: 10,
                        snapshotDestructiveVersion: snapshot.DestructiveVersion,
                        snapshotHistoryCount: snapshot.Count));
                });

            var options = new FixedOptionsMonitor<CompactionOptions>(new CompactionOptions
            {
                ContextWindowTokens = 32_000,
                TokenThresholdRatio = 0.5,
                PreservedTurns = 0
            });
            var coordinator = new SessionCompactionCoordinator(
                compactor.Object,
                streamStore.Object,
                Mock.Of<IAgentSupervisor>(),
                eventPublisher: null,
                conversations: null,
                options,
                NullLogger<SessionCompactionCoordinator>.Instance);
            var provider = new CapturingProvider();
            var models = new ModelRegistry();
            models.Register(CapturingProvider.Model.Provider, CapturingProvider.Model);
            var providers = new ApiProviderRegistry();
            providers.Register(provider);
            var llmClient = new LlmClient(providers, models);
            var ordinaryTool = new CountingTool("probe", OrdinaryPayload);
            var subAgentTool = new SubAgentResultTool(
                innerStore,
                subAgentId,
                sessionId,
                conversationId,
                SubAgentPayload);

            var services = new ServiceCollection();
            services.AddSingleton(streamStore.Object);
            services.AddSingleton<ISessionCompactor>(compactor.Object);
            services.AddSingleton<ISessionCompactionCoordinator>(coordinator);
            services.AddSingleton<IOptionsMonitor<CompactionOptions>>(options);
            var serviceProvider = services.BuildServiceProvider();
            var contextBuilder = new Mock<IContextBuilder>();
            contextBuilder.Setup(value => value.BuildSystemContextAsync(
                    It.IsAny<AgentDescriptor>(),
                    It.IsAny<AgentExecutionContext?>(),
                    It.IsAny<EffectiveExecutionSettings?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync("base prompt");
            var toolFactory = new Mock<IAgentToolFactory>();
            toolFactory.Setup(value => value.CreateTools(
                    It.IsAny<WorkingDir>(),
                    It.IsAny<BotNexus.Gateway.Abstractions.Security.IPathValidator?>(),
                    It.IsAny<string[]?>()))
                .Returns([ordinaryTool, subAgentTool]);
            var workspaceManager = new Mock<IAgentWorkspaceManager>();
            workspaceManager.Setup(value => value.GetWorkspacePath(It.IsAny<string>()))
                .Returns(directory);
            var strategy = new InProcessIsolationStrategy(
                llmClient,
                new GatewayAuthManager(
                    new FixedOptionsMonitor<PlatformConfig>(new PlatformConfig()),
                    NullLogger<GatewayAuthManager>.Instance,
                    new System.IO.Abstractions.FileSystem(), [new CopilotProviderAuthContributor()]),
                contextBuilder.Object,
                toolFactory.Object,
                workspaceManager.Object,
                new DefaultToolRegistry([]),
                [],
                Mock.Of<IMemoryStoreFactory>(),
                Mock.Of<BotNexus.Gateway.Contracts.Memory.IAgentMemoryFactory>(),
                BotNexus.Gateway.Tests.TestInfrastructure.NoProviderServices.Instance,
                serviceProvider,
                NullLogger<InProcessIsolationStrategy>.Instance);
            var descriptor = new AgentDescriptor
            {
                AgentId = agentId,
                DisplayName = "Durable turn agent",
                ModelId = CapturingProvider.Model.Id,
                ApiProvider = CapturingProvider.Model.Provider,
                SystemContext = "base prompt"
            };
            var handle = await strategy.CreateAsync(descriptor, new AgentExecutionContext
            {
                SessionId = sessionId,
                History = session.History
            });
            var agent = handle.GetType()
                .GetField("_agent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(handle)
                .ShouldBeOfType<CoreAgent>();

            return new Fixture(
                directory,
                db,
                serviceProvider,
                innerStore,
                handle,
                agent,
                session,
                streamStore.Object,
                provider,
                ordinaryTool,
                subAgentTool,
                compactionEntered,
                saveEntered,
                releaseSave,
                persistenceOutcome);
        }

        internal Task<StreamingSessionResult> ProcessAsync(CancellationToken cancellationToken = default)
            => StreamingSessionHelper.ProcessAndSaveAsync(
                Handle.StreamAsync("execute mixed batch", cancellationToken),
                _session,
                StreamStore,
                new StreamingSessionOptions(
                    OnEventAsync: (evt, _) =>
                    {
                        lock (_published)
                            _published.Add(evt);
                        return ValueTask.CompletedTask;
                    })
                {
                    TurnPersistenceBoundary = Handle.TurnPersistenceBoundary
                },
                finalSaveFence: _finalSaveFence,
                cancellationToken: cancellationToken);

        public async ValueTask DisposeAsync()
        {
            _runIdentitySubscription.Dispose();
            await Handle.DisposeAsync();
            await _services.DisposeAsync();
            _db.Dispose();
            Directory.Delete(_directory, recursive: true);
        }

    }

    private sealed class CapturingProvider : IApiProvider
    {
        internal static readonly LlmModel Model = new(
            "model-5197",
            "Durable turn model",
            "api-5197",
            "provider-5197",
            "http://localhost",
            false,
            ["text"],
            new ModelCost(0, 0, 0, 0),
            32_000,
            1_024);

        private readonly List<ProviderContext> _contexts = [];
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);
        internal IReadOnlyList<ProviderContext> Contexts
        {
            get
            {
                lock (_contexts)
                    return _contexts.ToArray();
            }
        }

        public string Api => Model.Api;

        public LlmStream Stream(LlmModel model, ProviderContext context, StreamOptions? options = null)
            => StreamSimple(model, context, null);

        public LlmStream StreamSimple(
            LlmModel model,
            ProviderContext context,
            SimpleStreamOptions? options = null)
        {
            lock (_contexts)
                _contexts.Add(context);
            var call = Interlocked.Increment(ref _calls);
            IReadOnlyList<ContentBlock> content = call == 1
                ? new ContentBlock[]
                {
                    new ToolCallContent("ordinary-1", "probe", new Dictionary<string, object?>()),
                    new ToolCallContent("ordinary-2", "probe", new Dictionary<string, object?>()),
                    new ToolCallContent("subagent-call", "manage_subagent", new Dictionary<string, object?>())
                }
                : [new TextContent("completed after compaction")];
            return Response(content, call == 1 ? StopReason.ToolUse : StopReason.Stop);
        }

        private static LlmStream Response(IReadOnlyList<ContentBlock> content, StopReason stopReason)
        {
            var message = new AssistantMessage(
                content,
                Model.Api,
                Model.Provider,
                Model.Id,
                Usage.Empty(),
                stopReason,
                null,
                null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var stream = new LlmStream();
            stream.Push(new StartEvent(message));
            for (var index = 0; index < content.Count; index++)
            {
                if (content[index] is ToolCallContent tool)
                {
                    stream.Push(new ToolCallStartEvent(index, message));
                    stream.Push(new ToolCallDeltaEvent(index, "{}", message));
                    stream.Push(new ToolCallEndEvent(index, tool, message));
                }
                else if (content[index] is TextContent text)
                {
                    stream.Push(new TextStartEvent(index, message));
                    stream.Push(new TextDeltaEvent(index, text.Text, message));
                    stream.Push(new TextEndEvent(index, text.Text, message));
                }
            }
            stream.Push(new DoneEvent(stopReason, message));
            stream.End(message);
            return stream;
        }
    }

    private sealed class CountingTool(string name, string payload) : IAgentTool
    {
        private static readonly JsonElement Schema =
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        private int _executions;

        internal int Executions => Volatile.Read(ref _executions);
        public string Name => name;
        public string Label => name;
        public Tool Definition => new(name, "test tool", Schema);

        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default)
            => Task.FromResult(arguments);

        public Task<AgentToolResult> ExecuteAsync(
            string toolCallId,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default,
            AgentToolUpdateCallback? onUpdate = null)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult(new AgentToolResult(
                [new AgentToolContent(AgentToolContentType.Text, payload)]));
        }
    }

    private sealed class SubAgentResultTool(
        SqliteSessionStore store,
        string subAgentId,
        SessionId parentSessionId,
        ConversationId conversationId,
        string payload) : IAgentTool
    {
        private static readonly JsonElement Schema =
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        private int _executions;
        private DomainRunId? _runId;

        internal int Executions => Volatile.Read(ref _executions);
        public string Name => "manage_subagent";
        public string Label => Name;
        public Tool Definition => new(Name, "consume a saved subagent result", Schema);

        internal void SetRunId(DomainRunId runId) => _runId = runId;

        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default)
            => Task.FromResult(arguments);

        public async Task<AgentToolResult> ExecuteAsync(
            string toolCallId,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default,
            AgentToolUpdateCallback? onUpdate = null)
        {
            Interlocked.Increment(ref _executions);
            var entry = new SessionEntry
            {
                AgentRunId = _runId,
                Role = MessageRole.Tool,
                Kind = MessageKind.ToolResult,
                ToolCallId = toolCallId,
                ToolName = Name,
                ToolArgs = "{}",
                Content = payload
            };
            var accepted = await store.ConsumeSubAgentResultAsync(
                subAgentId,
                parentSessionId,
                conversationId,
                entry,
                cancellationToken);
            return new AgentToolResult(
                [new AgentToolContent(AgentToolContentType.Text, accepted ?? payload)]);
        }
    }

    private sealed class FixedOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

internal static class StreamingContextAssertions
{
    internal static ProviderContext ShouldHaveSingleItemAfterFirst(this IReadOnlyList<ProviderContext> contexts)
    {
        contexts.Count.ShouldBe(2);
        return contexts[1];
    }
}
