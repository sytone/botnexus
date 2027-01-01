using BotNexus.Gateway.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.AccountUsage;
using System.Text.Json;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Events;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Dispatching;
using BotNexus.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using BotNexus.Gateway.Abstractions.Activity;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Citizens;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Isolation;
using BotNexus.Gateway.Abstractions.Media;
using BotNexus.Gateway.Abstractions.Routing;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Abstractions.Services;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Abstractions.Configuration;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Abstractions.Satellites;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Activity;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Citizens;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Commands;
using BotNexus.Gateway.Diagnostics;
using BotNexus.Gateway.Hooks;
using BotNexus.Gateway.Isolation;
using BotNexus.Gateway.Media;
using BotNexus.Gateway.Routing;
using BotNexus.Gateway.Ralph;
using BotNexus.Gateway.Services;
using BotNexus.Gateway.Sessions;
using BotNexus.Gateway.Security;
using BotNexus.Gateway.Search;
using BotNexus.Gateway.Federation;
using BotNexus.Gateway.Channels;
using BotNexus.Gateway.Contracts.Memory;
using BotNexus.Gateway.Providers;
using BotNexus.Gateway.Abstractions.Providers;
using BotNexus.Gateway.Contracts.Agents;
using BotNexus.Gateway.Agents.Proposals;
using BotNexus.Gateway.Contracts.Events;
using BotNexus.Gateway.Events;
using BotNexus.Gateway.Evaluations;
using BotNexus.Gateway.Abstractions.Evaluations;
using BotNexus.Agent.Providers.Core.Embeddings;
using BotNexus.Memory;
using BotNexus.Memory.Embeddings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Telemetry;
using Microsoft.FeatureManagement;
using System.Globalization;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Extensions;

/// <summary>
/// DI registration extensions for the Gateway runtime services.
/// </summary>
public static class GatewayServiceCollectionExtensions
{
    /// <summary>
    /// Registers the core Gateway services: registry, supervisor, router, broadcaster,
    /// registered isolation strategies, and the Gateway host background service.
    /// </summary>
    /// <remarks>
    /// Registers <see cref="InMemorySessionStore"/> as the default <see cref="ISessionStore"/> via
    /// <see cref="ServiceCollectionDescriptorExtensions.TryAddSingleton(IServiceCollection, Type, Type)"/>.
    /// Consumers can replace it by registering their own <see cref="ISessionStore"/> implementation
    /// before or after calling this method.
    /// </remarks>
    public static IServiceCollection AddBotNexusGateway(
        this IServiceCollection services,
        IConfiguration? config = null,
        Action<GatewayOptions>? configure = null)
    {
        services.AddOptions<GatewayOptions>();
        services.AddOptions<SessionCleanupOptions>();
        services.AddOptions<ConversationRetentionOptions>();
        services.AddOptions<SubAgentWorkspaceSweepOptions>();
        services.AddOptions<SubAgentWorktreeSnapshotOptions>();
        services.AddOptions<SessionWarmupOptions>();
        services.AddOptions<DelayToolOptions>();
        services.AddOptions<AgentSummaryOptions>();
        services.AddOptions<FileWatcherToolOptions>();
        services.AddOptions<CompactionOptions>()
            .ValidateDataAnnotations();
        services.AddOptions<SqliteWalCheckpointOptions>();
        services.AddOptions<LivenessWatchdogOptions>();
        services.AddOptions<SessionConsistencyOptions>();
        services.AddOptions<SearchAggregationOptions>();
        services.AddOptions<MemoryReembeddingOptions>()
            .Validate(options => options.AgentBatchSize is > 0 and <= MemoryReembeddingOptions.MaxAgentBatchSize, $"AgentBatchSize must be between 1 and {MemoryReembeddingOptions.MaxAgentBatchSize}.")
            .Validate(options => options.ItemBatchSize is > 0 and <= MemoryReembeddingOptions.MaxItemBatchSize, $"ItemBatchSize must be between 1 and {MemoryReembeddingOptions.MaxItemBatchSize}.")
            .Validate(options => options.PassDelay > TimeSpan.Zero, "PassDelay must be positive.")
            .Validate(options => options.ItemYieldDelay > TimeSpan.Zero, "ItemYieldDelay must be positive.");
        if (configure is not null)
            services.Configure(configure);
        if (config is not null)
        {
            services.Configure<GatewayOptions>(config.GetSection("gateway"));
            services.Configure<SessionCleanupOptions>(config.GetSection("gateway:sessionCleanup"));
            services.Configure<SessionWarmupOptions>(config.GetSection("gateway:sessionWarmup"));
            services.Configure<SubAgentOptions>(config.GetSection("gateway:subAgents"));
            services.Configure<DelayToolOptions>(config.GetSection("gateway:delayTool"));
            services.Configure<AgentSummaryOptions>(config.GetSection("gateway:agentSummary"));
            services.Configure<FileWatcherToolOptions>(config.GetSection("gateway:fileWatcherTool"));
            services.Configure<AgentExchangeOptions>(config.GetSection("gateway:agentExchange"));
            services.Configure<AgentExchangeBudgetOptions>(config.GetSection("gateway:agentExchange"));
            services.Configure<ConversationRetentionOptions>(config.GetSection("gateway:conversations"));
            services.Configure<SubAgentWorkspaceSweepOptions>(config.GetSection("gateway:subAgentWorkspace"));
            services.Configure<SubAgentWorktreeSnapshotOptions>(config.GetSection("gateway:subAgents:worktreeSnapshot"));
            services.Configure<LivenessWatchdogOptions>(config.GetSection("gateway:livenessWatchdog"));
            services.Configure<SessionConsistencyOptions>(config.GetSection("gateway:sessionConsistency"));
            services.Configure<SearchAggregationOptions>(config.GetSection("gateway:search"));
            services.Configure<SqliteWalCheckpointOptions>(o =>
                o.IntervalMinutes = ParseInt(
                    config["gateway:walCheckpointIntervalMinutes"],
                    SqliteWalCheckpointOptions.DefaultIntervalMinutes));
            services.Configure<TranscriptExportOptions>(config.GetSection("gateway:" + TranscriptExportOptions.SectionName));
            services.Configure<MemoryEmbeddingsConfig>(config.GetSection("gateway:memoryEmbeddings"));

            services.Configure<CompactionOptions>(config.GetSection("gateway:compaction"));
        }

        services.TryAddSingleton<SearchAggregator>();

        // Core services. AddPlatformConfiguration replaces this inert default with a verified home
        // rooted at the already-resolved configuration directory (#3411).
        services.TryAddSingleton<IFileSystem, FileSystem>();
        services.TryAddSingleton(serviceProvider =>
            new SqliteWalMaintenance(serviceProvider.GetRequiredService<IFileSystem>()));
        services.TryAddSingleton<BotNexusHome>();

        // Credential resolution. Providers are registered per scheme with TryAddEnumerable so a
        // second registration of the same one is a no-op rather than a duplicate - SecretResolver
        // treats two providers claiming one scheme as a fatal configuration error, since silently
        // letting one win means a credential could resolve from a store nobody expected.
        // Both registered by implementation type, not by factory: TryAddEnumerable rejects a
        // factory descriptor outright ("indistinguishable from other services registered for
        // ISecretProvider"), because it has no type to deduplicate on. FileSecretProvider takes
        // its IFileSystem through the constructor, so the container supplies it anyway.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecretProvider, EnvironmentSecretProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecretProvider, FileSecretProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecretProvider, SqliteSecretProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecretProvider, KeyringSecretProvider>());
        services.TryAddSingleton<ISecretResolver, SecretResolver>();
        // #2855: the OPTIONAL embeddings capability registry. Always registered; it holds the
        // configured embeddings endpoint when one is complete, and an empty registry resolves
        // every key to absent, which is the lexical-only default.
        services.TryAddSingleton(serviceProvider => ComposeEmbeddingProviders(
            serviceProvider.GetService<IOptions<MemoryEmbeddingsConfig>>()?.Value,
            serviceProvider.GetServices<IEmbeddingProviderFactory>()));
        services.TryAddSingleton<IMemoryEmbeddingService>(serviceProvider =>
            MemoryEmbeddingComposition.Build(
                serviceProvider.GetService<IOptions<MemoryEmbeddingsConfig>>()?.Value,
                serviceProvider.GetService<EmbeddingProviderRegistry>(),
                serviceProvider.GetService<ILoggerFactory>()));
        services.TryAddSingleton<IMemoryStoreFactory>(serviceProvider =>
        {
            var workspaceManager = serviceProvider.GetRequiredService<IAgentWorkspaceManager>();
            var fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
            return new EmbeddingAwareMemoryStoreFactory(agentId =>
            {
                var agentDirectory = workspaceManager is FileAgentWorkspaceManager fileWorkspaces
                    ? fileWorkspaces.GetAgentRootPath(agentId)
                    : fileSystem.Path.GetDirectoryName(workspaceManager.GetWorkspacePath(agentId))
                        ?? throw new InvalidOperationException($"Agent '{agentId}' workspace has no parent directory.");
                return fileSystem.Path.Combine(agentDirectory, "data", "memory.sqlite");
            },
            serviceProvider.GetRequiredService<IMemoryEmbeddingService>(),
            fileSystem,
            serviceProvider.GetService<ILoggerFactory>(),
            serviceProvider.GetRequiredService<IAgentRegistry>());
        });
        services.AddSingleton<IAgentWorkspaceManager, FileAgentWorkspaceManager>();
        services.TryAddSingleton<IAgentMemoryFactory, DefaultAgentMemoryFactory>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISearchContributor, MemorySearchContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISearchContributor, FileSearchContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISearchContributor, AgentSearchContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISearchContributor, ConversationSearchContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISearchContributor, SessionSearchContributor>());
         services.AddSingleton(BotNexus.Gateway.Context.ContextSectionRegistry.Shared);
         // Provider packages declare single-family instances; prompt building consults them for vanity model ids.
         services.TryAddSingleton<BotNexus.Gateway.Context.ProviderModelFamilyHints>();
         services.AddSingleton<IContextBuilder, WorkspaceContextBuilder>();
         services.AddSingleton<IAgentRegistry, DefaultAgentRegistry>();
         // #3569: the backstop workspace sweep must consult a lifecycle authority before deleting.
         // The registry holds a child agent descriptor for exactly as long as its sub-agent run
         // lasts, so it is the liveness signal the age-only sweep was missing.
         services.TryAddSingleton<ISubAgentWorkspaceLivenessProbe, RegistrySubAgentWorkspaceLivenessProbe>();
         services.AddSingleton<IUserRegistry, DefaultUserRegistry>();
         services.AddSingleton<ICitizenRegistry, DefaultCitizenRegistry>();
         services.TryAddSingleton<IAgentConfigurationWriter, NoOpAgentConfigurationWriter>();
        services.AddSingleton<IAgentSupervisor, DefaultAgentSupervisor>();
        // #2614: the ONE execution-layer tool-audit sink, registered once. Both the streaming
        // delivery path and every blocking PromptAsync caller render their durable tool history
        // through this single implementation, so the audit guarantee no longer depends on which
        // transport the caller picked.
        services.TryAddSingleton<BotNexus.Gateway.Audit.IToolAuditSink>(
            sp => new BotNexus.Gateway.Audit.DefaultToolAuditSink(
                new ToolInvocationRecordPolicy(redactor: sp.GetRequiredService<ISecretRedactor>())));
        services.AddSingleton<AgentExchangeBudgetTracker>();
        // #3494: per-agent inbound admission control. MUST be a singleton - a per-scope queue would
        // gate nothing, since two concurrent exchanges targeting one agent would each see their own
        // empty mailbox and both barge into the same single execution slot.
        services.TryAddSingleton<AgentExchangeInboundQueue>();
        // #1542: the shared turn loop and cross-world federation routing are their own
        // single-responsibility collaborators, injected into AgentExchangeService.
        services.AddSingleton<AgentExchangeTurnEngine>(serviceProvider =>
            new AgentExchangeTurnEngine(
                serviceProvider.GetRequiredService<ISessionStore>(),
                serviceProvider.GetRequiredService<IConversationStore>(),
                serviceProvider.GetRequiredService<ILogger<AgentExchangeTurnEngine>>(),
                serviceProvider.GetService<AgentExchangeBudgetTracker>()));
        services.AddSingleton<ICrossWorldExchangeRouter>(serviceProvider =>
            new CrossWorldExchangeRouter(
                serviceProvider.GetRequiredService<AgentExchangeTurnEngine>(),
                serviceProvider.GetRequiredService<ISessionStore>(),
                serviceProvider.GetRequiredService<IConversationStore>(),
                serviceProvider.GetRequiredService<IOptions<PlatformConfig>>(),
                serviceProvider.GetRequiredService<CrossWorldChannelAdapter>()));
        services.AddSingleton<IAgentExchangeService, AgentExchangeService>();
        services.AddSingleton<CrossWorldInboundAuthService>();
        services.TryAddSingleton<IWorldContext, PlatformWorldContext>();
        services.TryAddSingleton<CrossWorldChannelOptions>();
        services.AddSingleton<CrossWorldChannelAdapter>(serviceProvider =>
            new CrossWorldChannelAdapter(
                serviceProvider.GetRequiredService<ILogger<CrossWorldChannelAdapter>>(),
                serviceProvider.GetService<HttpClient>() ?? new HttpClient(),
                serviceProvider.GetService<CrossWorldChannelOptions>(),
                // #3399: without this the relay error path falls back to the null no-op redactor and
                // a peer world reflecting X-Cross-World-Key into its error page leaks the shared key.
                serviceProvider.GetService<ISecretRedactor>()));
        services.AddSingleton<IChannelAdapter>(serviceProvider => serviceProvider.GetRequiredService<CrossWorldChannelAdapter>());
        services.TryAddSingleton<IGitSnapshotProcessRunner, GitSnapshotProcessRunner>();
        services.TryAddSingleton<ISubAgentWorktreeSnapshotService>(serviceProvider =>
            new SubAgentWorktreeSnapshotService(
                serviceProvider.GetRequiredService<IFileSystem>(),
                serviceProvider.GetRequiredService<IOptions<SubAgentWorktreeSnapshotOptions>>(),
                serviceProvider.GetRequiredService<IGitSnapshotProcessRunner>(),
                serviceProvider.GetRequiredService<ISecretRedactor>(),
                serviceProvider.GetRequiredService<BotNexusHome>(),
                serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
                serviceProvider.GetRequiredService<ILogger<SubAgentWorktreeSnapshotService>>()));
        services.AddHostedService<SubAgentWorktreeSnapshotRetentionHostedService>();
        services.AddSingleton<ISubAgentManager, DefaultSubAgentManager>();
        // Managed task-flow hosts supply the durable ledger-backed IManagedTaskAttemptStore.
        // Use a factory so the ordinary gateway can validate its service graph without that optional
        // host capability; resolving the executor still fails explicitly when no ledger is supplied.
        services.TryAddSingleton<IManagedTaskExecutor>(serviceProvider =>
        {
            var attempts = serviceProvider.GetRequiredService<IManagedTaskAttemptStore>();
            var subAgents = serviceProvider.GetRequiredService<ISubAgentManager>();
            return new LocalManagedTaskExecutor(subAgents, attempts);
        });
        // Optional runtime integration: inert without a host-supplied managed-task ledger; when present,
        // startup recovers interrupted continuation claims and dispatches pending owner callbacks.
        services.TryAddSingleton(serviceProvider => new ManagedTaskWaitCoordinator(
            serviceProvider.GetRequiredService<SqliteManagedTaskFlowLedger>(),
            serviceProvider.GetServices<IManagedTaskContinuationOwner>(),
            serviceProvider.GetRequiredService<ILogger<ManagedTaskWaitCoordinator>>()));
        services.AddHostedService<ManagedTaskWaitRecoveryService>();
        services.TryAddSingleton<SessionLifecycleEvents>();
        services.TryAddSingleton<ISessionLifecycleEvents>(serviceProvider =>
            serviceProvider.GetRequiredService<SessionLifecycleEvents>());
        services.TryAddSingleton<SessionWarmupService>();
        // #2818: the ralph loop is a plain subscriber to the turn-end lifecycle event the gateway
        // already publishes, registered as a hosted service so it subscribes at startup.
        services.TryAddSingleton<IRalphIterationRunner, RalphIterationRunner>();
        services.TryAddSingleton<RalphLoopTrigger>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<RalphLoopTrigger>());
        services.TryAddSingleton<ISessionWarmupService>(serviceProvider =>
            serviceProvider.GetRequiredService<SessionWarmupService>());
        services.AddSingleton<IMessageRouter, DefaultMessageRouter>();
        services.TryAddSingleton<IChannelManager, ChannelManager>();
        // Channel-neutral conversation event seam (#2085). Registered here so gateway code can
        // publish conversation facts today; sinks are supplied by channel extensions as the
        // migration slices land. With zero registered sinks publication is a no-op, so this
        // registration is inert until an extension opts in.
        services.TryAddSingleton<ConversationEventPublisherOptions>();
        services.TryAddSingleton<ConversationEventPublisher>();
        services.TryAddSingleton<IConversationEventPublisher>(serviceProvider =>
            serviceProvider.GetRequiredService<ConversationEventPublisher>());
        services.TryAddSingleton<ISessionRunDrain>(serviceProvider =>
            new SupervisorSessionRunDrain(
                serviceProvider,
                serviceProvider.GetService<ILogger<SupervisorSessionRunDrain>>()));
        services.TryAddSingleton<ISessionStore>(serviceProvider =>
            AttachArchiveDrain(new InMemorySessionStore(), serviceProvider));
        services.TryAddSingleton<ISessionWriteLock, SessionWriteLock>();
        services.TryAddSingleton<IConversationStore, InMemoryConversationStore>();
        services.TryAddSingleton<IConversationReadStateStore, InMemoryConversationReadStateStore>();
        services.TryAddSingleton<IConversationSectionStore, InMemoryConversationSectionStore>();
        services.TryAddSingleton<IAgentIdentityResolver, AgentIdentityResolver>();
        services.AddSingleton<IAgentCanvasNotifier, ConversationCanvasNotifier>();
        services.TryAddSingleton<IConversationRouter, DefaultConversationRouter>();
        services.TryAddSingleton<IConversationDispatcher, DefaultConversationDispatcher>();
        services.TryAddSingleton<IAskUserResponseRegistry, AskUserResponseRegistry>();
        services.TryAddSingleton<IAskUserPromptResolver, AskUserPromptResolver>();
        // #2047: durable ask_user checkpoint resolution + restart resume. The resumer dispatches a
        // continuation turn through the router/orchestrator; the checkpoint service is the single
        // source of truth for resolving a response against persisted state; the hosted reconciliation
        // service rehydrates the in-memory interception map from durable checkpoints on startup.
        services.TryAddSingleton<IAskUserCheckpointResumer, AskUserCheckpointResumer>();
        services.TryAddSingleton<IAskUserCheckpointService, AskUserCheckpointService>();
        services.AddHostedService<AskUserCheckpointReconciliationService>();
        services.TryAddSingleton<PendingAskUserInterceptor>();
        services.AddSingleton<InternalChannelAdapter>();
        services.AddSingleton<IChannelAdapter>(serviceProvider => serviceProvider.GetRequiredService<InternalChannelAdapter>());
        services.AddSingleton<ISessionCompactor, LlmSessionCompactor>();
        // #2896: scope the auto-compaction budget to the agent's / conversation's own context window
        // instead of the process-global CompactionOptions.ContextWindowTokens.
        services.TryAddSingleton<ISessionContextWindowResolver, SessionContextWindowResolver>();
        services.TryAddSingleton<ISessionCompactionCeilingResolver, SessionCompactionCeilingResolver>();
        services.TryAddSingleton<ISessionCompactionDiagnostics, SessionCompactionDiagnostics>();
        // #3535: turns a context-exhausted empty completion from a silent blank turn into an
        // explicit MessageRole.Notification, discriminated against the SAME scope-resolved window.
        services.TryAddSingleton<IContextExhaustionNotifier, ContextExhaustionNotifier>();
        services.AddSingleton<IPreCompactionMemoryFlusher, PreCompactionMemoryFlusher>();
        services.AddSingleton<ISessionCompactionCoordinator>(serviceProvider => new SessionCompactionCoordinator(
            serviceProvider.GetRequiredService<ISessionCompactor>(),
            serviceProvider.GetRequiredService<ISessionStore>(),
            serviceProvider.GetRequiredService<IAgentSupervisor>(),
            serviceProvider.GetRequiredService<IConversationEventPublisher>(),
            serviceProvider.GetRequiredService<IConversationStore>(),
            serviceProvider.GetRequiredService<IOptionsMonitor<CompactionOptions>>(),
            serviceProvider.GetRequiredService<ILogger<SessionCompactionCoordinator>>(),
            serviceProvider.GetService<IPreCompactionMemoryFlusher>()));
        services.AddSingleton<ISessionEndMemoryFlusher, SessionEndMemoryFlusher>();
        services.AddSingleton<IConversationResetService, DefaultConversationResetService>();
        services.AddSingleton<IMediaPipeline, MediaPipeline>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICommandContributor, BuiltInCommandContributor>());
        BotNexus.Skills.SkillsServiceCollectionExtensions.AddBotNexusSkills(services);
        services.TryAddSingleton<CommandRegistry>();
        services.AddSingleton<IActivityBroadcaster, InMemoryActivityBroadcaster>();
        // Feature flags (#1931 rollout safety): AddFeatureManagement binds onto the same
        // IConfiguration that config.json is loaded into, exposing flags under a
        // "FeatureManagement" section. Registered idempotently so repeated composition is safe.
        services.AddFeatureManagement();
        services.AddSingleton<IGatewayAuthHandler>(sp =>
            new ApiKeyGatewayAuthHandler(
                apiKey: null,
                sp.GetRequiredService<ILogger<ApiKeyGatewayAuthHandler>>(),
                sp.GetService<ISecurityEventSink>(),
                sp.GetService<IFeatureManager>()));
        services.AddSingleton<IModelFilter, ConfigModelFilter>();

        // Hook dispatcher: register as a concrete singleton instance so that
        // LoadConfiguredExtensionsAsync can locate it via ImplementationInstance
        // and register extension-discovered hook handlers on the same instance.
        // Built-in handlers are registered during startup via HookDispatcherInitializer.
        services.TryAddSingleton<IHookDispatcher>(new HookDispatcher());
        services.AddHostedService<HookDispatcherInitializer>();

        // Tool policy
        services.TryAddSingleton<DefaultToolPolicyProvider>();
        services.TryAddSingleton<IToolPolicyProvider>(sp => sp.GetRequiredService<DefaultToolPolicyProvider>());
        services.AddSingleton<ToolPolicyHookHandler>(sp =>
            new ToolPolicyHookHandler(
                sp.GetRequiredService<DefaultToolPolicyProvider>(),
                sp.GetRequiredService<ILogger<ToolPolicyHookHandler>>(),
                sp.GetService<ISecurityEventSink>()));
        services.AddSingleton<AgentsMdContextHookHandler>();
        // #2727: operator-supplied redaction patterns are compiled here, at startup. Compile()
        // throws on a malformed/all-matching pattern, which surfaces as a startup failure naming the
        // offending entry rather than an exception on the transcript-writing path later. The
        // built-in pattern set is unconditional and unaffected by this configuration.
        services.TryAddSingleton<ISecretRedactor>(sp =>
        {
            var redaction = sp.GetService<IOptions<PlatformConfig>>()?.Value?.Gateway?.SecretRedaction;
            var options = redaction is null
                ? null
                : new SecretRedactionOptions(
                    redaction.Patterns,
                    redaction.MatchTimeoutMilliseconds is { } ms and > 0
                        ? TimeSpan.FromMilliseconds(ms)
                        : null);

            return new SecretRedactor(sp.GetService<ISecurityEventSink>(), options);
        });

        // #2557: opt-in cron failure alerts delivered into a configured conversation. Registered
        // here (not in AddBotNexusCron) because the delivery seam lives in the gateway assembly.
        services.TryAddSingleton<BotNexus.Cron.ICronFailureAlertSink, BotNexus.Gateway.Cron.ConversationCronFailureAlertSink>();

        // #3168: the resolver CronAlertTarget validation needs to verify a failure-alert target.
        // Without it, validation fails closed on every write, so `failureAlertConversationId`
        // could never be set and alerting was unreachable. Registered alongside the sink because
        // both seams are cron-owned interfaces implemented over gateway conversation state.
        services.TryAddSingleton<BotNexus.Cron.ICronAlertTargetResolver, BotNexus.Gateway.Cron.ConversationCronAlertTargetResolver>();

        // Trusted security-event sink (#1532, #1645): captures approval/auth/tool boundary
        // decisions for the future trusted diagnostics surface. Deliberately a separate bounded
        // ring buffer so these never leak onto the public diagnostic stream.
        services.TryAddSingleton<ISecurityEventSink>(_ => new RingBufferSecurityEventSink());

        // Exec/shell approval boundary. Wired to the trusted sink so every allow/deny/ask decision
        // emits one SecurityEvent; emission is best-effort and never breaks the approval path.
        services.TryAddSingleton<IExecApprovalManager>(sp =>
            new ExecApprovalManager(
                sp.GetService<ISecurityEventSink>(),
                sp.GetService<ILogger<ExecApprovalManager>>()));

        // Built-in isolation strategies. The in-process strategy depends on the provider host
        // (auth manager, provider contributors and the provider service resolver), so it is
        // composed here with it; AddPlatformConfiguration adds it again idempotently.
        services.AddProviderHost();
        services.AddSingleton<IIsolationStrategy, InProcessIsolationStrategy>();
        services.AddSingleton<IIsolationStrategy, SandboxIsolationStrategy>();
        services.AddSingleton<IIsolationStrategy, ContainerIsolationStrategy>();
        services.AddSingleton<IIsolationStrategy, RemoteIsolationStrategy>();
        services.AddSingleton<IIsolationStrategy, DockerSandboxIsolationStrategy>();
        services.TryAddSingleton<IDockerSandboxRunner, NullDockerSandboxRunner>();

        // SQLite WAL maintenance (#1438 Step 3): shared database registry + network-path detector
        // consumed by the periodic checkpoint hosted service. Stores opt in by registering their
        // resolved on-disk path with the registry as they are wired below.
        services.TryAddSingleton<ISqliteDatabaseRegistry, SqliteDatabaseRegistry>();
        services.TryAddSingleton<INetworkPathDetector>(sp =>
            new NetworkPathDetector(sp.GetRequiredService<IFileSystem>()));

        // Governed proposals are runtime state, not configuration. Keep this ledger in the writable
        // data directory and deliberately give the store no registry or configuration-writer
        // dependency: approval application belongs to the later lifecycle slice (#4093).
        services.TryAddSingleton<IAgentProposalStore>(serviceProvider =>
        {
            var home = serviceProvider.GetRequiredService<BotNexusHome>();
            var fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
            var databasePath = fileSystem.Path.Combine(home.DataPath, "agent-proposals.sqlite");
            serviceProvider.GetRequiredService<ISqliteDatabaseRegistry>().Register(databasePath);
            return new SqliteAgentProposalStore(
                databasePath,
                fileSystem,
                serviceProvider.GetRequiredService<INetworkPathDetector>(),
                serviceProvider.GetService<ILogger<SqliteWalMaintenance>>());
        });

        // Extension state store
        services.TryAddSingleton<IExtensionStateStore>(serviceProvider =>
        {
            var home = serviceProvider.GetRequiredService<BotNexusHome>();
            var dbPath = SqliteStorePathPolicy.ResolveOwnedStorePath(
                Path.Combine(home.RootPath, "data"),
                "extension-state");
            serviceProvider.GetRequiredService<ISqliteDatabaseRegistry>().Register(dbPath);
            var fs = serviceProvider.GetRequiredService<IFileSystem>();
            var storeLogger = serviceProvider.GetRequiredService<ILogger<SqliteExtensionStateStore>>();
            return new SqliteExtensionStateStore(dbPath, fs, storeLogger);
        });

        // Periodic WAL checkpoint (#1438): PASSIVE on interval, TRUNCATE on shutdown.
        services.AddHostedService<SqliteWalCheckpointHostedService>();

        // Memory pressure diagnostics
        services.AddSingleton<Diagnostics.MemoryPressureMonitor>();
        services.AddHostedService<Diagnostics.MemoryPressureHostedService>();

        // Built-in tools
        services.AddBotNexusTools();

        // Outbound fan-out delivery (#1811): focused collaborator extracted from GatewayHost.
        services.TryAddSingleton<IOutboundResponseDeliverer, OutboundResponseDeliverer>();

        // Agent-to-agent handoff progress (#3176): reports exchange milestones back into the
        // INITIATING conversation over the same outbound fan-out path assistant replies use.
        services.TryAddSingleton<Abstractions.Agents.IAgentExchangeProgressNotifier, Agents.AgentExchangeProgressNotifier>();

        // Live-turn tracker for write-time self-heal of orphaned crash sentinels (#2030).
        // Singleton so GatewayHost shares one view of which sessions have a turn in flight.
        services.TryAddSingleton<Sessions.ISessionTurnTracker, Sessions.SessionTurnTracker>();

        // #2447: startup outcomes are published into a singleton report so the API layer can
        // answer "which configured adapters actually started" without reaching into the host.
        services.TryAddSingleton<BotNexus.Gateway.Channels.Startup.ChannelStartupReport>();

        // Best-effort asynchronous post-run evaluation foundation (#4319). The coordinator is a
        // singleton hosted service so GatewayHost and the background worker share one bounded queue.
        services.TryAddSingleton(new PostRunEvaluationOptions());
        services.TryAddSingleton<PostRunEvaluationCoordinator>();
        services.TryAddSingleton<IPostRunEvaluationCoordinator>(serviceProvider =>
            serviceProvider.GetRequiredService<PostRunEvaluationCoordinator>());
        services.TryAddSingleton<PostRunEvaluationDispatcher>();
        services.AddSingleton<IHostedService>(serviceProvider =>
            serviceProvider.GetRequiredService<PostRunEvaluationCoordinator>());

        // Gateway host
        services.TryAddSingleton<GatewayHost>();
        services.TryAddSingleton<IChannelDispatcher>(serviceProvider => serviceProvider.GetRequiredService<GatewayHost>());
        services.TryAddSingleton<IInboundMessageProcessor>(serviceProvider => serviceProvider.GetRequiredService<GatewayHost>());
        services.TryAddSingleton<IInboundMessageOrchestrator>(serviceProvider => serviceProvider.GetRequiredService<GatewayHost>().Orchestrator);
        services.TryAddSingleton<IInboundAdmissionControl>(serviceProvider =>
            (IInboundAdmissionControl)serviceProvider.GetRequiredService<GatewayHost>().Orchestrator);
        services.AddSingleton<IHostedService>(serviceProvider => serviceProvider.GetRequiredService<GatewayHost>());
        services.AddSingleton<IHostedService>(serviceProvider =>
            serviceProvider.GetRequiredService<SessionWarmupService>());
        services.AddHostedService(sp => new InterruptedTurnNotificationService(
            sp.GetRequiredService<ISessionStore>(),
            sp.GetRequiredService<IAgentRegistry>(),
            sp.GetRequiredService<IActivityBroadcaster>(),
            sp.GetRequiredService<IConversationEventPublisher>(),
            sp.GetRequiredService<ILogger<InterruptedTurnNotificationService>>(),
            sp.GetService<IInboundMessageOrchestrator>(),
            sp.GetService<IOptions<GatewayOptions>>(),
            sp.GetService<IConversationStore>(),
            sp.GetService<SessionLifecycleEvents>(),
            sp.GetService<Diagnostics.CleanShutdownMarker>()));
        services.AddHostedService<SessionCleanupService>();
        // Session/conversation consistency monitor + safe auto-heal path (#2046).
        services.TryAddSingleton<Sessions.SessionConsistencyChecker>();
        services.AddHostedService<SessionConsistencyHostedService>();
        services.TryAddSingleton<IConversationChangeNotifier, NullConversationChangeNotifier>();
        services.AddHostedService<ConversationRetentionHostedService>();
        services.AddHostedService<LegacyToolInvocationBackfillHostedService>();
        services.AddHostedService<SubAgentWorkspaceSweepHostedService>();
        services.AddHostedService<MemoryIndexer>();
        services.AddHostedService<MemoryReembeddingWorker>();

        // #2956: converge memory rows left behind by sessions deleted while the gateway was down
        // (or before the delete path existed). Fails closed on a session-corpus scan error.
        services.TryAddSingleton<MemorySessionReconciler>();
        services.AddHostedService<MemorySessionReconciliationService>();

        // Liveness watchdog: monitors gateway activity and logs warnings on stalls
        services.AddSingleton<IActivityTracker, ActivityTracker>();
        services.AddSingleton<IThreadPoolProbe, ThreadPoolProbe>();
        // #4689: real dispatch evidence (due-but-unfired cron jobs), not another liveness proxy.
        services.AddSingleton<IDispatchFreshnessProbe>(sp => new CronDispatchFreshnessProbe(
            sp,
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetService<ILogger<CronDispatchFreshnessProbe>>()));
        services.AddHostedService<LivenessWatchdogService>();

        // Satellite registry and stale detection
        services.AddSingleton<ISatelliteRegistry, Satellites.InMemorySatelliteRegistry>();
        services.AddHostedService<Satellites.SatelliteStaleDetectionService>();

        // Auto-update: register once as singleton, expose as interface and hosted service.
        services.AddSingleton<Updates.UpdateCheckService>();
        services.AddSingleton<Updates.IUpdateCheckService>(sp =>
            sp.GetRequiredService<Updates.UpdateCheckService>());
        services.AddHostedService(sp =>
            sp.GetRequiredService<Updates.UpdateCheckService>());

        return services;
    }

    /// <summary>
    /// Loads platform configuration from <c>~/.botnexus/config.json</c> and maps supported settings
    /// into Gateway service registration.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <param name="providerAuth">
    /// The process's provider-owned configuration rules, built once by the composition root. The same
    /// instance guards the configuration source, every writer and options validation, and its resolver
    /// serves the credential manager, so the process applies one set of provider rules everywhere.
    /// </param>
    /// <param name="configPath">Optional explicit path to platform config.</param>
    /// <param name="configuration">The host's configuration pipeline; when null the same pipeline is built here.</param>
    public static IServiceCollection AddPlatformConfiguration(
        this IServiceCollection services,
        ProviderAuthConfigurationValidator providerAuth,
        string? configPath = null,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(providerAuth);
        var fileSystem = new FileSystem();
        var resolvedConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? PlatformConfigLoader.GetDefaultConfigPath(fileSystem)
            : Path.GetFullPath(configPath);
        var configDirectory = Path.GetDirectoryName(resolvedConfigPath) ?? PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem);

        PlatformConfigLoader.EnsureConfigDirectory(configDirectory, fileSystem);
        var config = LoadConfigForRegistration(configuration, resolvedConfigPath, fileSystem, providerAuth);

        // #3504: ONE registration path. Previously an `IConfiguration`-present branch bound from the
        // pipeline while an else-branch hand-loaded the file on every options access - two ways to
        // populate the same type, with only the first getting hot reload, store values, and
        // last-known-good. When no configuration was threaded in we now build the same pipeline
        // instead of reading the file, so every host binds identically.
        configuration ??= new ConfigurationBuilder()
            .AddPlatformConfiguration(resolvedConfigPath, providerAuth: providerAuth)
            .Build();

        // Bind PlatformConfig from the IConfiguration root. IOptionsMonitor hot-reload comes free
        // from reloadOnChange on the file provider and the store's reload token.
        services.AddOptions<PlatformConfig>().Bind(configuration);
        services.TryAddSingleton(configuration);
        services.AddSingleton<IPostConfigureOptions<PlatformConfig>>(
            new PlatformConfigPostConfigure(configuration, resolvedConfigPath));
        // Explicit factory: the validator has a second, internal constructor used only by
        // tests, so resolve the logger deliberately rather than relying on constructor
        // selection. Without the logger the #3037 unknown-property warning would be silent.
        services.AddSingleton<IValidateOptions<PlatformConfig>>(sp =>
            new PlatformConfigOptionsValidator(
                sp.GetService<ILogger<PlatformConfigOptionsValidator>>()));
        // #5287: provider-owned configuration rules (for example a provider's host binding) are
        // validated by the provider package that owns the instance, never by the gateway.
        services.AddSingleton(providerAuth);
        services.AddSingleton<IValidateOptions<PlatformConfig>>(providerAuth);
        services.Replace(ServiceDescriptor.Singleton(providerAuth.Policies));

        // #3281: the world event bus and the provider-health observer are registered together
        // because neither is useful alone. The bus had no publisher and no registration at all -
        // WorldEventTypes.HealthDegraded was a declared constant nothing ever emitted - so a
        // credential outage reached no channel. Registering the observer without the bus, or the
        // bus without a publisher, would leave that gap exactly where it was.
        services.TryAddSingleton<IEventDeliveryHandler, LoggingEventDeliveryHandler>();
        services.TryAddSingleton<IWorldEventBus, InMemoryWorldEventBus>();
        // Constructed explicitly rather than by convention: the threshold and cooldown are optional
        // constructor parameters, and DI would otherwise be choosing the debounce policy implicitly.
        services.TryAddSingleton<IProviderHealthObserver>(serviceProvider =>
            new WorldEventProviderHealthObserver(
                serviceProvider.GetRequiredService<IWorldEventBus>(),
                serviceProvider.GetRequiredService<ILogger<WorldEventProviderHealthObserver>>(),
                serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System));

        services.AddProviderHost();

        // #3015: singleton by design. The whole point of the exhaustion lane is that the condition
        // is REMEMBERED between turns -- a per-scope registry would forget it immediately and
        // restore the four-round-trips-per-turn tax the split exists to remove.
        services.TryAddSingleton<BotNexus.Agent.Core.Loop.IProviderSuspensionRegistry>(
            _ => new BotNexus.Agent.Core.Loop.ProviderSuspensionRegistry());
        services.TryAddSingleton<BotNexus.Agent.Core.Loop.IProviderRecoveryCoordinator>(
            _ => new BotNexus.Agent.Core.Loop.ProviderRecoveryCoordinator());

        services.TryAddSingleton<ILocationResolver>(serviceProvider =>
            new DefaultLocationResolver(
                serviceProvider.GetRequiredService<IOptionsMonitor<PlatformConfig>>(),
                serviceProvider.GetService<IAgentRegistry>(),
                serviceProvider.GetServices<IIsolationStrategy>()));
        services.Replace(ServiceDescriptor.Singleton<IGatewayAuthHandler>(serviceProvider =>
            new ApiKeyGatewayAuthHandler(
                serviceProvider.GetRequiredService<IOptionsMonitor<PlatformConfig>>(),
                serviceProvider.GetRequiredService<ILogger<ApiKeyGatewayAuthHandler>>(),
                serviceProvider.GetService<ISecurityEventSink>(),
                serviceProvider.GetService<IFeatureManager>())));

        var defaultAgentId = config.Gateway?.DefaultAgentId;
        if (!string.IsNullOrWhiteSpace(defaultAgentId))
        {
            services.PostConfigure<GatewayOptions>(options => options.DefaultAgentId = defaultAgentId);
        }
        // The canonical provider owns both updates and removals. Do not layer a stale
        // registration snapshot underneath it or freeze these options in a static monitor.
        services.RemoveAll<IConfigureOptions<CompactionOptions>>();
        services.Configure<CompactionOptions>(configuration.GetSection("gateway:compaction"));

        ConfigureSessionStore(services, config, configDirectory);
        ConfigureConversationStore(services, config, configDirectory);

        services.AddSingleton<IAgentConfigurationSource>(serviceProvider =>
            new PlatformConfigAgentSource(
                serviceProvider.GetRequiredService<IOptionsMonitor<PlatformConfig>>(),
                configDirectory,
                serviceProvider.GetRequiredService<ILogger<PlatformConfigAgentSource>>(),
                serviceProvider.GetRequiredService<ILocationResolver>(),
                serviceProvider.GetService<BotNexus.Agent.Providers.Core.Registry.ModelRegistry>(),
                serviceProvider.GetService<BotNexus.Gateway.Telemetry.IMetrics>()));
        services.Replace(ServiceDescriptor.Singleton(serviceProvider =>
            CreatePlatformConfigWriter(
                resolvedConfigPath,
                serviceProvider.GetRequiredService<IFileSystem>(),
                serviceProvider.GetRequiredService<ProviderAuthConfigurationValidator>())));

        // #2834: the world identity is resolved EXACTLY ONCE, here, against the same resolved config
        // path the writer uses. Both the injected value and the bootstrap write below consume this
        // single resolution - nothing re-derives it - so a broken resolver cannot produce two
        // independently-wrong answers that agree with each other.
        var worldId = WorldIdResolver.Resolve(resolvedConfigPath, fileSystem, out var worldIdGenerated);
        services.Replace(ServiceDescriptor.Singleton(worldId));
        services.Replace(ServiceDescriptor.Singleton(new WorldIdOrigin(worldIdGenerated)));
        // #3411: bind both the identity and home path to this one composition resolution. Passing the
        // configuration directory explicitly avoids a second process-global home lookup and hands
        // every file-backed guard the same WorldId used by the SQLite identity seam below.
        services.Replace(ServiceDescriptor.Singleton<BotNexusHome>(serviceProvider =>
            new BotNexusHome(
                serviceProvider.GetRequiredService<IFileSystem>(),
                homePath: configDirectory,
                dataPath: BotNexusHome.ResolveDataPath(),
                worldId: worldId.Value,
                logger: serviceProvider.GetService<ILogger<BotNexusHome>>())));
        services.AddHostedService<WorldIdPersistenceService>();

        // #2833: hand that SAME resolved value to the SQLite connection seam, so every store this
        // process opens is stamped with - and verified against - this world. Installed here rather
        // than from a hosted service because stores are opened during registration and early
        // startup; a guard that arrives after the first open has already missed the failure it
        // exists to catch. The logger is attached later (see SetLogger) since the logging pipeline
        // does not exist yet at this point.
        SqliteStoreIdentityGuard.Configure(
            new SqliteStoreIdentity(worldId.Value, configDirectory));
        services.Replace(ServiceDescriptor.Singleton<IAgentConfigurationWriter>(serviceProvider =>
        {
            var home = serviceProvider.GetRequiredService<BotNexusHome>();
            var writer = serviceProvider.GetRequiredService<PlatformConfigWriter>();
            // #3547: the resolver lets the writer recognise an incoming absolute path as the
            // resolved form of a stored '@location' alias and write the alias back instead.
            // Optional by design - without it the writer persists the caller's values verbatim.
            var locationResolver = serviceProvider.GetService<ILocationResolver>();
            return new PlatformConfigAgentWriter(writer, home, locationResolver);
        }));
        // Config hydration — populate missing keys with defaults on startup
        services.AddSingleton<IConfigSchemaContributor, GatewaySchemaContributor>();
        services.AddSingleton<IConfigSchemaContributor, CompactionSchemaContributor>();
        services.AddSingleton<IConfigSchemaContributor, AuxiliarySchemaContributor>();
        services.AddSingleton<IConfigSchemaContributor, AutoUpdateSchemaContributor>();
        services.AddSingleton<IConfigSchemaContributor, CronSchemaContributor>();
        services.AddSingleton<IConfigSchemaContributor, SessionStoreSchemaContributor>();
        services.AddSingleton<IConfigSchemaContributor, RateLimitSchemaContributor>();
        services.AddHostedService<ConfigHydrationService>();

        // #3509: the shadow verification harness is gone. It migrated config.json into the store and
        // diffed the round-trip to prove the copy was faithful - which mattered when the store was
        // being introduced behind a flag. It writes a report nothing reads, and the store is now an
        // ordinary configuration provider whose values are simply served, so there is no separate
        // copy left to verify.
        services.TryAddSingleton<IConfigStore>(sp =>
        {
            // Sits beside config.json rather than in a separate location, so "delete the store to roll
            // back" is an obvious operation for whoever needs it at 3am.
            var fs = sp.GetRequiredService<IFileSystem>();
            var directory = PlatformConfigLoader.GetDefaultConfigDirectory(fs);
            var storePath = ConfigStoreBootstrap.ResolveStorePath(
                Path.Combine(directory, "config.json"),
                fs);
            return new SqliteConfigStore($"Data Source={storePath}");
        });

        // #2635: additively reconcile the bundled agent catalog into config.json. Registered
        // HERE, ahead of AgentConfigurationHostedService below, so an entry inserted on this
        // startup is visible to the config agent source in the same startup rather than only
        // after the next restart. Hosted services start in registration order, so this ordering
        // is the mechanism, not a comment about one.
        services.AddHostedService(serviceProvider => PlatformAgentReconciliationService.Create(
            serviceProvider.GetRequiredService<BotNexusHome>(),
            serviceProvider.GetRequiredService<IFileSystem>(),
            serviceProvider.GetRequiredService<ProviderAuthConfigurationValidator>(),
            serviceProvider.GetRequiredService<ILogger<PlatformAgentReconciliationService>>()));

        // Reconcile config-defined model registrations before agent descriptors consume the live
        // registry. Both services subscribe to the same options monitor; registration order keeps
        // the catalogue revision ahead of agent validation for each reload.
        services.TryAddSingleton<ConfigDefinedModelRegistryReconciler>();
        services.AddSingleton<IHostedService>(serviceProvider =>
            serviceProvider.GetRequiredService<ConfigDefinedModelRegistryReconciler>());

        // #2136: the six worker archetypes (researcher, coder, planner, reviewer, writer, analyst)
        // are no longer registered as named conversational agents. They are resolved at spawn time
        // from BuiltInArchetypes, cloning the parent descriptor and applying the archetype tool set.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AgentConfigurationHostedService>());

        return services;
    }

    /// <summary>
    /// Hosts the provider-neutral contracts (#5286): provider packages contribute catalogues and
    /// services, and the gateway discovers them rather than naming each provider. The ports those
    /// contracts read are bound to the gateway's single configuration and credential authorities,
    /// so a provider never sees a second copy of either.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="IOptionsMonitor{TOptions}"/> of <see cref="PlatformConfig"/>, logging and
    /// <see cref="IFileSystem"/>, which <see cref="AddPlatformConfiguration"/> supplies.
    /// </remarks>
    public static IServiceCollection AddProviderHost(this IServiceCollection services)
    {
        // The credential store and policy resolver are process singletons. AddPlatformConfiguration
        // replaces the resolver with the configuration validator's, so writes and credentials are
        // judged by one set of contributors.
        services.TryAddSingleton<AuthFileCredentialCache>();
        services.TryAddSingleton<ProviderAuthPolicyResolver>();
        // The observer is optional: AddPlatformConfiguration registers the world-event observer, and
        // a host without it reports refresh outcomes nowhere.
        services.TryAddSingleton(sp => new GatewayAuthManager(
            sp.GetRequiredService<IOptionsMonitor<PlatformConfig>>(),
            sp.GetRequiredService<ILogger<GatewayAuthManager>>(),
            sp.GetRequiredService<AuthFileCredentialCache>(),
            sp.GetRequiredService<ProviderAuthPolicyResolver>(),
            sp.GetService<IProviderHealthObserver>() ?? NullProviderHealthObserver.Instance));
        services.AddProviderContributors().AddProviderModules();
        services.TryAddSingleton<IProviderInstanceSource, PlatformConfigProviderInstanceSource>();
        services.TryAddSingleton<PlatformConfigSnapshotSource>();
        services.TryAddSingleton<IPlatformConfigSnapshotSource>(sp => sp.GetRequiredService<PlatformConfigSnapshotSource>());
        services.TryAddSingleton<IProviderConfigurationRevisionSource, PlatformConfigProviderConfigurationRevisionSource>();
        // Transports and catalogues are composed once at startup; both read this one revision so a
        // reload between them cannot pair a transport with another revision's catalogue.
        services.TryAddSingleton(sp => sp.GetRequiredService<IProviderConfigurationRevisionSource>().Capture());
        services.TryAddSingleton<IProviderEndpointResolver>(sp => sp.GetRequiredService<GatewayAuthManager>());
        services.TryAddSingleton<IProviderCredentialSource>(sp => sp.GetRequiredService<GatewayAuthManager>());
        services.TryAddSingleton<IProviderAccountCredentialSource>(sp => sp.GetRequiredService<GatewayAuthManager>());
        services.TryAddSingleton<IProviderServiceResolver, ProviderServiceResolver>();
        // Discovery and every transport use the host's provider clients so the host owns handler
        // lifetimes and the provider handler pipeline.
        services.AddProviderHttpPipeline();
        services.TryAddSingleton(sp => ComposeApiProviders(sp.GetServices<IApiProviderContributor>()));
        services.TryAddSingleton<ModelRegistry>();
        // Use the configured session store, never a second SQLite connection authority or
        // the unrelated in-memory provider rate-limit store. Provider-only hosts omit it.
        services.TryAddSingleton(sp => new ProviderAttemptWriter(
            sp.GetService<ISessionStore>() as BotNexus.Gateway.Sessions.IProviderUsageStore,
            sp.GetService<ILogger<ProviderAttemptWriter>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderAttemptWriter>.Instance));
        // Admission resolves the DI-owned singleton before dispatch. PublicationOnly lets a
        // failed registration retry; late observations reuse the published writer after shutdown.
        services.TryAddSingleton(sp => new Lazy<ProviderAttemptWriter>(
            () => sp.GetRequiredService<ProviderAttemptWriter>(), LazyThreadSafetyMode.PublicationOnly));
        services.TryAddSingleton<Action<BotNexus.Accounting.ProviderAttemptUsage>>(sp =>
        {
            var writer = sp.GetRequiredService<Lazy<ProviderAttemptWriter>>();
            return attempt => writer.Value.Observe(attempt);
        });
        services.TryAddSingleton<ProviderStreamAdmission>(sp =>
        {
            var writer = sp.GetRequiredService<Lazy<ProviderAttemptWriter>>();
            return () => writer.Value.AdmitStream();
        });
        services.TryAddSingleton<LlmClient>();
        services.TryAddSingleton<WithheldProviderInstances>();
        // Provider-key aliases follow configuration reloads, not just the startup composition.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ProviderAliasRegistryReconciler>());
        services.TryAddSingleton<ProviderModelCatalogComposition>();
        // Auxiliary model selection applies provider-declared tenant boundaries (#4789).
        services.TryAddSingleton<AuxiliaryModelBoundary>();
        services.AddHostedService<ProviderDiagnosticsLoggingService>();
        services.AddHostedService<ProviderCatalogStartupService>();
        return services;
    }

    // Every transport is registered once, here, before anything reads the registry: the config
    // reconciler validates operator-chosen APIs against it and the LlmClient dispatches through it.
    // Two contributors claiming one API is a packaging defect, so composition fails loudly rather
    // than letting registration order pick a winner.
    private static ApiProviderRegistry ComposeApiProviders(IEnumerable<IApiProviderContributor> contributors)
    {
        var registry = new ApiProviderRegistry();
        var owners = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var contributor in contributors)
        {
            foreach (var provider in contributor.CreateApiProviders())
            {
                if (owners.TryGetValue(provider.Api, out var owner))
                    throw new InvalidOperationException(
                        $"API '{provider.Api}' is contributed by both {owner.FullName} and {contributor.GetType().FullName}.");
                owners.Add(provider.Api, contributor.GetType());
                registry.Register(provider);
            }
        }

        return registry;
    }

    // #2855: the OPTIONAL embeddings capability for the configured backend. Embeddings and chat are
    // different endpoints, so this is a separate registry from the API providers. When the section
    // is absent, disabled or names a protocol no provider package speaks, nothing is registered,
    // every lookup misses, and memory retrieval stays lexical-only. Two factories claiming one
    // protocol is a packaging defect, so it fails composition whatever the configuration says,
    // exactly as a duplicate chat API does in ComposeApiProviders.
    private static EmbeddingProviderRegistry ComposeEmbeddingProviders(
        MemoryEmbeddingsConfig? config,
        IEnumerable<IEmbeddingProviderFactory> factories)
    {
        var byApi = new Dictionary<string, IEmbeddingProviderFactory>(StringComparer.Ordinal);
        foreach (var candidate in factories)
        {
            if (byApi.TryGetValue(candidate.Api, out var owner))
                throw new InvalidOperationException(
                    $"Embeddings protocol '{candidate.Api}' is contributed by both {owner.GetType().FullName} and {candidate.GetType().FullName}.");
            byApi.Add(candidate.Api, candidate);
        }

        var registry = new EmbeddingProviderRegistry();
        if (config is not { Provider: { } provider, BaseUrl: { } baseUrl, Model: { } model } || !config.IsComplete())
            return registry;

        if (byApi.GetValueOrDefault(MemoryEmbeddingsConfig.ProviderApi) is { } factory)
            registry.Register(factory.Create(new EmbeddingEndpoint(provider, baseUrl, model, config.Dimensions, config.ApiKey)));

        return registry;
    }

    private static string ResolveConfiguredPath(string configDirectory, string configuredPath)
        => Path.IsPathRooted(configuredPath)
            ? Path.GetFullPath(configuredPath)
            : Path.GetFullPath(Path.Combine(configDirectory, configuredPath));

    private static void ApplyPlatformConfig(PlatformConfig target, PlatformConfig source)
    {
        target.Gateway = source.Gateway;
        target.Agents = source.Agents;
        target.Providers = source.Providers;
        target.Channels = source.Channels;
        target.ApiKey = source.ApiKey;
        target.Cron = source.Cron;
    }

    private static PlatformConfig LoadConfigForRegistration(
        IConfiguration? configuration, string resolvedConfigPath, IFileSystem fileSystem, ProviderAuthConfigurationValidator providerAuth)
    {
        // #3504: no hand-rolled load. When no IConfiguration was threaded in (tests, CLI-only
        // usage) build the same provider pipeline the gateway uses rather than reading the file
        // directly - so the store is visible and last-known-good applies in every host.
        configuration ??= new ConfigurationBuilder()
            .AddPlatformConfiguration(resolvedConfigPath, providerAuth: providerAuth)
            .Build();

        var config = new PlatformConfig();
        configuration.Bind(config);
        var rawJson = TryReadConfigFile(resolvedConfigPath, fileSystem);
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            // A malformed config.json must not abort registration. Program.cs already guards the
            // IConfiguration pipeline, but the legacy-migration and agent-defaults extraction below
            // re-parse the raw file directly and would throw on invalid JSON. Fall back to the
            // already-bound config (defaults + any valid IConfiguration sources) on parse failure.
            try
            {
                PlatformConfigLoader.MigrateLegacyGatewaySettings(config, rawJson);
                PlatformConfigLoader.ExtractAgentDefaults(config, rawJson);
            }
            catch (JsonException)
            {
                // Invalid JSON — keep the bound config and let the gateway start on defaults.
            }
        }

        return config;
    }

    private static string? TryReadConfigFile(string path, IFileSystem fileSystem)
    {
        try
        {
            return fileSystem.File.Exists(path)
                ? fileSystem.File.ReadAllText(path)
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the platform config writer, fanning writes out to every backing store (#3527).
    /// </summary>
    /// <remarks>
    /// Delegates to <see cref="BotNexus.Gateway.Configuration.Writers.ConfigWriterFactory"/> so the DI
    /// path and the seven direct call sites in the CLI and API assemble the same backend set. Two
    /// copies of "which writers does this path need" is precisely how the gateway and the CLI would
    /// drift into disagreeing about where a write lands.
    /// </remarks>
    private static PlatformConfigWriter CreatePlatformConfigWriter(
        string configPath,
        IFileSystem fileSystem,
        ProviderAuthConfigurationValidator providerAuth)
    {
        var directory = Path.GetDirectoryName(configPath) ?? PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem);
        var backup = new ConfigBackupService(Path.Combine(directory, "backups"), fileSystem);
        return BotNexus.Gateway.Configuration.Writers.ConfigWriterFactory.Create(configPath, fileSystem, providerAuth, backup);
    }

    /// <summary>
    /// Extracts the on-disk data-source path from a SQLite connection string and registers it with
    /// the shared <see cref="ISqliteDatabaseRegistry"/> so the periodic WAL checkpoint service (#1438)
    /// includes it in each sweep. Best-effort: an unparseable connection string is skipped silently.
    /// </summary>
    private static void RegisterSqliteDatabasePath(IServiceProvider serviceProvider, string connectionString)
    {
        try
        {
            if (!SqliteDataSource.IsInMemory(connectionString))
            {
                var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
                serviceProvider.GetRequiredService<ISqliteDatabaseRegistry>().Register(dataSource);
            }
        }
        catch
        {
            // Non-fatal: a connection string we cannot parse simply is not checkpointed.
        }
    }

    private static int ParseInt(string? value, int defaultValue)
        => int.TryParse(value, out var parsed) ? parsed : defaultValue;

    private sealed class StaticOptionsMonitor<TOptions>(TOptions currentValue) : IOptionsMonitor<TOptions>
    {
        public TOptions CurrentValue { get; } = currentValue;

        public TOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<TOptions, string?> listener) => null;
    }

    private static void ConfigureSessionStore(IServiceCollection services, PlatformConfig config, string configDirectory)
    {
        var sessionStore = config.Gateway?.SessionStore;
        var explicitType = sessionStore?.Type?.Trim();
        var sessionsDirectory = config.Gateway?.SessionsDirectory;
        var resolvedType = !string.IsNullOrWhiteSpace(explicitType)
            ? explicitType
            : !string.IsNullOrWhiteSpace(sessionsDirectory)
                ? "File"
                : "Sqlite"; // Default to SQLite — InMemory loses all data on restart

        // Writable runtime-state directory. Honors BOTNEXUS_DATA_DIR (set in the container image)
        // so the SQLite/File session store lands on a writable volume even when the config
        // directory is mounted read-only. Falls back to the config directory for local installs
        // where the two are the same.
        var dataDirectory = BotNexusHome.ResolveDataPath() ?? configDirectory;

        if (resolvedType.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
        {
            // Phase 9 / P9-B (#615): thread the conversation store so save-time legacy
            // backfill applies in InMemory test/dev deployments too.
            services.Replace(ServiceDescriptor.Singleton<ISessionStore>(serviceProvider =>
                AttachArchiveDrain(
                    new InMemorySessionStore(
                        redactor: serviceProvider.GetService<ISecretRedactor>(),
                        conversationStore: serviceProvider.GetService<IConversationStore>(),
                        logger: serviceProvider.GetService<ILogger<InMemorySessionStore>>()),
                    serviceProvider)));
            return;
        }

        if (resolvedType.Equals("File", StringComparison.OrdinalIgnoreCase))
        {
            var configuredPath = sessionStore?.FilePath ?? sessionsDirectory;
            if (string.IsNullOrWhiteSpace(configuredPath))
                throw new OptionsValidationException(nameof(PlatformConfig), typeof(PlatformConfig), ["gateway.sessionStore.filePath is required when gateway.sessionStore.type is 'File'."]);

            // Resolve relative paths against the writable data directory so the default lands on
            // a writable volume; absolute user-configured paths are honored as-is.
            var sessionsPath = ResolveConfiguredPath(dataDirectory, configuredPath);
            services.Replace(ServiceDescriptor.Singleton<ISessionStore>(serviceProvider =>
            {
                var fs = serviceProvider.GetRequiredService<IFileSystem>();
                return AttachArchiveDrain(
                    new FileSessionStore(
                        sessionsPath,
                        serviceProvider.GetRequiredService<ILogger<FileSessionStore>>(),
                        fs,
                        conversationStore: serviceProvider.GetRequiredService<IConversationStore>(),
                        redactor: serviceProvider.GetService<ISecretRedactor>(),
                        home: serviceProvider.GetRequiredService<BotNexusHome>()),
                    serviceProvider);
            }));
            return;
        }

        if (resolvedType.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            // Use explicit connection string, or default to sessions.sqlite in the writable data
            // directory (BOTNEXUS_DATA_DIR) so it works even when the config dir is read-only.
            var connectionString = !string.IsNullOrWhiteSpace(sessionStore?.ConnectionString)
                ? sessionStore!.ConnectionString!
                : $"Data Source={Path.Combine(dataDirectory, "sessions.sqlite")}";

            services.Replace(ServiceDescriptor.Singleton<ISessionStore>(serviceProvider =>
            {
                RegisterSqliteDatabasePath(serviceProvider, connectionString);
                return AttachArchiveDrain(
                    new SqliteSessionStore(
                        connectionString,
                        serviceProvider.GetRequiredService<ILogger<SqliteSessionStore>>(),
                        serviceProvider.GetRequiredService<IConversationStore>(),
                        storeMetrics: serviceProvider.GetService<StoreMetrics>(),
                        journalModeMaintenance: serviceProvider.GetRequiredService<SqliteWalMaintenance>()),
                    serviceProvider);
            }));
            return;
        }

        throw new OptionsValidationException(nameof(PlatformConfig), typeof(PlatformConfig), ["gateway.sessionStore.type must be either 'InMemory', 'File', or 'Sqlite'."]);
    }

    /// <summary>
    /// Wires the archive run-fence (#2903) onto a freshly constructed store. Done here, at the
    /// composition root, rather than through the store constructors: the fence needs
    /// <c>IAgentSupervisor</c>, which needs <c>ISessionStore</c>, so a constructor parameter would
    /// be an unresolvable cycle. <see cref="SupervisorSessionRunDrain"/> resolves the supervisor
    /// lazily at drain time, so attaching it here costs nothing until an archive actually runs.
    /// </summary>
    private static TStore AttachArchiveDrain<TStore>(TStore store, IServiceProvider serviceProvider)
        where TStore : SessionStoreBase
    {
        store.ConfigureArchiveDrain(serviceProvider.GetService<ISessionRunDrain>());
        return store;
    }

    private static void ConfigureConversationStore(IServiceCollection services, PlatformConfig config, string configDirectory)
    {
        var sessionStore = config.Gateway?.SessionStore;
        var explicitType = sessionStore?.Type?.Trim();
        var sessionsDirectory = config.Gateway?.SessionsDirectory;
        var resolvedType = !string.IsNullOrWhiteSpace(explicitType)
            ? explicitType
            : !string.IsNullOrWhiteSpace(sessionsDirectory)
                ? "File"
                : "Sqlite"; // Default to SQLite — InMemory loses all data on restart

        // Writable runtime-state directory (BOTNEXUS_DATA_DIR), mirroring ConfigureSessionStore,
        // so conversation persistence survives a read-only config mount.
        var dataDirectory = BotNexusHome.ResolveDataPath() ?? configDirectory;

        if (resolvedType.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
        {
            services.Replace(ServiceDescriptor.Singleton<IConversationStore, InMemoryConversationStore>());
            services.Replace(ServiceDescriptor.Singleton<IConversationReadStateStore, InMemoryConversationReadStateStore>());
            services.Replace(ServiceDescriptor.Singleton<IConversationSectionStore, InMemoryConversationSectionStore>());
            return;
        }

        if (resolvedType.Equals("File", StringComparison.OrdinalIgnoreCase))
        {
            var configuredPath = sessionStore?.FilePath ?? sessionsDirectory;
            if (string.IsNullOrWhiteSpace(configuredPath))
                throw new OptionsValidationException(nameof(PlatformConfig), typeof(PlatformConfig), ["gateway.sessionStore.filePath is required when gateway.sessionStore.type is 'File'."]);

            var conversationsPath = Path.Combine(ResolveConfiguredPath(dataDirectory, configuredPath), "conversations");
            services.Replace(ServiceDescriptor.Singleton<IConversationStore>(serviceProvider =>
            {
                var fs = serviceProvider.GetRequiredService<IFileSystem>();
                fs.Directory.CreateDirectory(conversationsPath);
                return new FileConversationStore(
                    conversationsPath,
                    serviceProvider.GetRequiredService<ILogger<FileConversationStore>>(),
                    fs,
                    serviceProvider.GetService<IWorldContext>());
            }));
            services.Replace(ServiceDescriptor.Singleton<IConversationReadStateStore>(serviceProvider =>
                new FileConversationReadStateStore(
                    Path.Combine(conversationsPath, "read-state"),
                    serviceProvider.GetRequiredService<IFileSystem>())));
            services.Replace(ServiceDescriptor.Singleton<IConversationSectionStore>(serviceProvider =>
                new SqliteConversationSectionStore(
                    $"Data Source={Path.Combine(dataDirectory, "sections.sqlite")}",
                    serviceProvider.GetRequiredService<ILogger<SqliteConversationSectionStore>>(),
                    serviceProvider.GetService<IWorldContext>())));
            return;
        }

        if (resolvedType.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var connectionString = !string.IsNullOrWhiteSpace(sessionStore?.ConnectionString)
                ? sessionStore!.ConnectionString!
                : $"Data Source={Path.Combine(dataDirectory, "sessions.sqlite")}";

            services.Replace(ServiceDescriptor.Singleton<IConversationStore>(serviceProvider =>
            {
                RegisterSqliteDatabasePath(serviceProvider, connectionString);
                return new SqliteConversationStore(
                    connectionString,
                    serviceProvider.GetRequiredService<ILogger<SqliteConversationStore>>(),
                    serviceProvider.GetService<IWorldContext>(),
                    storeMetrics: serviceProvider.GetService<StoreMetrics>(),
                    journalModeMaintenance: serviceProvider.GetRequiredService<SqliteWalMaintenance>());
            }));

            services.AddSingleton<IConversationAuditLog>(
                new SqliteConversationAuditLog(connectionString));
            services.Replace(ServiceDescriptor.Singleton<IConversationReadStateStore>(
                new SqliteConversationReadStateStore(connectionString)));
            services.Replace(ServiceDescriptor.Singleton<IConversationSectionStore>(serviceProvider =>
                new SqliteConversationSectionStore(
                    connectionString,
                    serviceProvider.GetRequiredService<ILogger<SqliteConversationSectionStore>>(),
                    serviceProvider.GetService<IWorldContext>())));
            return;
        }

        throw new OptionsValidationException(nameof(PlatformConfig), typeof(PlatformConfig), ["gateway.sessionStore.type must be either 'InMemory', 'File', or 'Sqlite'."]);
    }

    /// <summary>
    /// Sets the default routed agent through options configuration.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <param name="agentId">Default agent ID to route to.</param>
    public static IServiceCollection SetDefaultAgent(this IServiceCollection services, string agentId)
    {
        ArgumentNullException.ThrowIfNull(agentId);
        services.PostConfigure<GatewayOptions>(options => options.DefaultAgentId = agentId);
        return services;
    }

    /// <summary>
    /// Registers an agent configuration source and ensures configuration-driven agent loading is hosted.
    /// </summary>
    /// <typeparam name="T">The configuration source type.</typeparam>
    /// <param name="services">Service collection.</param>
    public static IServiceCollection AddAgentConfigurationSource<T>(this IServiceCollection services)
        where T : class, IAgentConfigurationSource
    {
        services.AddSingleton<IAgentConfigurationSource, T>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AgentConfigurationHostedService>());
        return services;
    }

}

