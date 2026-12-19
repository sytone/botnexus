using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text.Json;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core;
using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.Diagnostics;
using BotNexus.Agent.Core.ExtensionPoints.Messages;
using BotNexus.Agent.Core.ExtensionPoints.RunCompletion;
using BotNexus.Agent.Core.ExtensionPoints.ToolExecution;
using BotNexus.Agent.Core.ExtensionPoints.ToolResults;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core.Resolution;
using BotNexus.Cron;
using BotNexus.Domain.Text;
using BotNexus.Cron.Tools;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Isolation;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Services;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Dispatching;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Audit;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Diagnostics;
using BotNexus.Gateway.Security;
using BotNexus.Gateway.Sessions;
using BotNexus.Gateway.Streaming;
using BotNexus.Gateway.Telemetry;
using BotNexus.Gateway.Tools;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Contracts.Memory;
using BotNexus.Memory;
using BotNexus.Memory.Tools;
using BotNexus.Tools.Utils;
using BotNexus.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AgentCoreUserMessage = BotNexus.Agent.Core.Types.UserMessage;
using GatewayBeforeToolCallResult = BotNexus.Gateway.Abstractions.Hooks.BeforeToolCallResult;
using GatewayAfterToolCallResult = BotNexus.Gateway.Abstractions.Hooks.AfterToolCallResult;

namespace BotNexus.Gateway.Isolation;

/// <summary>
/// In-process isolation strategy — runs the agent directly inside the Gateway process
/// by wrapping <see cref="BotNexus.Agent.Core.Agent"/>. No security boundary: the agent
/// shares memory, file handles, and OS identity with the Gateway and can reach anything
/// the Gateway can reach.
/// </summary>
/// <remarks>
/// The default and fastest strategy. Appropriate for development, testing, and trusted
/// single-user deployments where the operator and the agent are in the same trust domain.
/// For untrusted agents, multi-tenant hosts, or workloads that handle data the user must
/// not leak, choose <c>sandbox</c>, <c>container</c>, or <c>remote</c> instead.
/// </remarks>
public sealed class InProcessIsolationStrategy : IIsolationStrategy
{
    private readonly LlmClient _llmClient;
    private readonly GatewayAuthManager _authManager;
    private readonly IContextBuilder _contextBuilder;
    private readonly IAgentToolFactory _toolFactory;
    private readonly IAgentWorkspaceManager _workspaceManager;
    private readonly IToolRegistry _toolRegistry;
    private readonly IEnumerable<IAgentToolContributor> _toolContributors;
    private readonly IMemoryStoreFactory _memoryStoreFactory;
    private readonly IAgentMemoryFactory _agentMemoryFactory;
    private readonly ISharedMemoryStoreRegistry? _sharedMemoryRegistry;
    private readonly IAgentRegistry? _agentRegistry;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<InProcessIsolationStrategy> _logger;

    public InProcessIsolationStrategy(
        LlmClient llmClient,
        GatewayAuthManager authManager,
        IContextBuilder contextBuilder,
        IAgentToolFactory toolFactory,
        IAgentWorkspaceManager workspaceManager,
        IToolRegistry toolRegistry,
        IEnumerable<IAgentToolContributor> toolContributors,
        IMemoryStoreFactory memoryStoreFactory,
        IAgentMemoryFactory agentMemoryFactory,
        IServiceProvider serviceProvider,
        ILogger<InProcessIsolationStrategy> logger,
        ISharedMemoryStoreRegistry? sharedMemoryRegistry = null,
        IAgentRegistry? agentRegistry = null)
    {
        _llmClient = llmClient;
        _authManager = authManager;
        _contextBuilder = contextBuilder;
        _toolFactory = toolFactory;
        _workspaceManager = workspaceManager;
        _toolRegistry = toolRegistry;
        _toolContributors = toolContributors;
        _memoryStoreFactory = memoryStoreFactory;
        _agentMemoryFactory = agentMemoryFactory;
        _sharedMemoryRegistry = sharedMemoryRegistry;
        _agentRegistry = agentRegistry;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "in-process";

    /// <inheritdoc />
    public async Task<IAgentHandle> CreateAsync(AgentDescriptor descriptor, AgentExecutionContext context, CancellationToken cancellationToken = default)
    {
        // #1382 Finding 2: resolve the conversation id at most once per CreateAsync call, shared by
        // both the #1706 conversation-override layer and the conversation-aware tools below. The
        // lookup is a read-only function of (store, sessionStore, agentId, sessionId) fixed for this
        // call, so it is safe to memoise; first invocation resolves, later ones return the cache.
        var conversationIdResolved = false;
        ConversationId? resolvedConversationId = null;
        async Task<ConversationId?> GetConversationIdAsync(IConversationStore store, ISessionStore? sessionStoreForResolve)
        {
            if (conversationIdResolved)
                return resolvedConversationId;
            resolvedConversationId = await ResolveConversationIdAsync(
                store,
                sessionStoreForResolve,
                descriptor.AgentId,
                context.SessionId,
                cancellationToken).ConfigureAwait(false);
            conversationIdResolved = true;
            return resolvedConversationId;
        }

        // #1704 / #1706: resolve the effective model through the centralized three-layer override
        // resolver (model defaults -> agent -> conversation) instead of reading descriptor.ModelId
        // ad hoc. The agent layer carries descriptor.ModelId; the conversation layer (PBI5) carries
        // the per-conversation override stored on the bound conversation and, being most-specific,
        // beats the agent default. An unset conversation override falls through unchanged. The
        // conversation-id lookup reuses the memoised GetConversationIdAsync so this adds no second
        // DB round-trip.
        var conversationOverrideLayer = await ResolveConversationOverrideLayerAsync(
            descriptor,
            conversationStore => GetConversationIdAsync(conversationStore, _serviceProvider.GetService<ISessionStore>()),
            cancellationToken).ConfigureAwait(false);

        // #2396: a per-run thinking selection (headless `agent exec --thinking`, carried as session
        // metadata by ChatController and surfaced here through AgentExecutionContext.Parameters) is
        // MORE specific than the conversation's standing override, so it overlays the conversation
        // layer rather than becoming a fourth resolver argument. Folding it in here keeps
        // ModelOverrideResolver the single precedence authority; an unrecognised token is treated as
        // unset, matching how a persisted conversation token is handled directly below.
        if (context.Parameters.TryGetValue("thinkingOverride", out var runThinkingRaw)
            && runThinkingRaw is string runThinkingToken
            && TryParseThinkingToken(runThinkingToken, out var runThinking))
        {
            conversationOverrideLayer = conversationOverrideLayer with { Thinking = runThinking };
        }

        // The scheduler already resolved and validated this occurrence. Overlay ONLY model,
        // leaving conversation thinking/context behavior to its existing authority (#4636).
        if (context.Parameters.TryGetValue("cronModelOverride", out var cronModelRaw)
            && cronModelRaw is string cronModel && !string.IsNullOrWhiteSpace(cronModel))
        {
            var separator = cronModel.LastIndexOf('/');
            conversationOverrideLayer = conversationOverrideLayer with
            {
                Model = separator >= 0 ? cronModel[(separator + 1)..] : cronModel
            };
        }

        var effectiveModel = ModelOverrideResolver.Resolve(
            modelDefaults: default,
            agent: new ModelOverrideLayer(
                Model: descriptor.ModelId,
                Thinking: ParseAgentThinking(descriptor.Thinking),
                ContextWindow: descriptor.ContextWindow),
            conversation: conversationOverrideLayer);
        var resolvedModelId = effectiveModel.Model ?? descriptor.ModelId;

        // #1639: the model is already registered with the correct per-provider endpoint (enterprise
        // vs individual GitHub Copilot resolved at registration in BuiltInModels/discovery), so no
        // consumer-side BaseUrl patch is needed here anymore.
        var model = _llmClient.Models.GetModel(descriptor.ApiProvider, resolvedModelId)
            ?? throw new InvalidOperationException($"Model '{resolvedModelId}' for provider '{descriptor.ApiProvider}' is not registered.");

        // Capture declarations separately from the selected working window. An override may enable
        // extended context, so this deliberately does not clamp it to the model's standard window.
        var contextBudget = ContextWindowResolver.ResolveBudget(
            effectiveModel.ContextWindow,
            conversationOverrideLayer.ContextWindow.HasValue ? "conversation"
                : descriptor.ContextWindow.HasValue ? "agent" : null,
            model.ToContextDeclarations());

        // #2796: hand the prompt builder the SAME resolved settings that configure the model and
        // AgentOptions below. This is the single value; the context builder must never re-resolve
        // the override or read descriptor.ModelId for the runtime block, or the block drifts from
        // what the run actually uses.
        var effectiveSettings = new EffectiveExecutionSettings(
            Provider: descriptor.ApiProvider,
            Model: resolvedModelId,
            DescriptorDefaultModel: descriptor.ModelId,
            Thinking: effectiveModel.Thinking.ToGatewayThinking(),
            ContextWindow: effectiveModel.ContextWindow);

        var isDynamic = _llmClient.ApiProviders.Get(model.Api)
            is BotNexus.Agent.Providers.Core.ProviderExecution.IProviderModelResolver;
        ActiveProviderSnapshotState? activeSnapshot = null;
        var workspacePath = _workspaceManager.GetWorkspacePath(descriptor.AgentId.Value);
        var platformHome = _serviceProvider.GetService<BotNexusHome>() ?? new BotNexusHome();
        var pathValidator = new DefaultPathValidator(BuildSkillFileAccessPolicy(descriptor, platformHome), workspacePath);
        var workspaceTools = _toolFactory.CreateTools(WorkingDir.From(workspacePath), pathValidator, descriptor.ShellCommand);
        var workspaceToolNames = new HashSet<string>(workspaceTools.Select(tool => tool.Name), StringComparer.OrdinalIgnoreCase);

        // Normalise toolIds: ["*"] is a user-friendly alias for [] (all tools).
        var effectiveToolIds = IsWildcardToolIds(descriptor.ToolIds)
            ? (IReadOnlyList<string>)[]
            : descriptor.ToolIds;

        IReadOnlyList<IAgentTool> selectedWorkspaceTools = effectiveToolIds.Count > 0
            ? [.. workspaceTools.Where(tool => effectiveToolIds.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))]
            : workspaceTools;

        var extensionTools = effectiveToolIds.Count > 0
            ? _toolRegistry.ResolveTools(effectiveToolIds)
            : _toolRegistry.GetAll();

        var tools = selectedWorkspaceTools
            .Concat(extensionTools.Where(tool => !workspaceToolNames.Contains(tool.Name)))
            .ToList();


        _logger.LogInformation(
            "Tool setup for '{AgentId}': workspace={WorkspaceCount} extension={ExtCount} total={Total} toolIds={ToolIdCount} workspace={WorkspacePath}",
            descriptor.AgentId, workspaceTools.Count, extensionTools.Count(), tools.Count,
            effectiveToolIds.Count, workspacePath);

        if (descriptor.Memory?.Enabled == true)
        {
            var memoryStore = _memoryStoreFactory.Create(descriptor.AgentId);
            // Initialize asynchronously ΓÇö don't block handle creation.
            // Memory tools work immediately; the store initializes in the background.
            _ = memoryStore.InitializeAsync(CancellationToken.None);
            var agentMemory = _agentMemoryFactory.Create(descriptor.AgentId.Value);
            // #3361: registration-time gating stays the fast path - a never-enabled agent still gets
            // no memory tools in its schema at all - but the tools now also carry a LIVE enablement
            // check, because this handle is cached and is evicted only by explicit lifecycle events,
            // none of which is configuration-driven. Without the second check, disabling memory for a
            // long-lived agent would take effect at no defined time, possibly never.
            var enablement = _agentRegistry is null
                ? null
                : new RegistryMemoryEnablementProvider(_agentRegistry, descriptor.AgentId);
            tools.Add(new MemorySaveTool(agentMemory, descriptor.AgentId.Value, _sharedMemoryRegistry, enablement));
            tools.Add(new MemorySearchTool(agentMemory, descriptor.AgentId.Value, descriptor.Memory, _sharedMemoryRegistry, enablement));
            tools.Add(new MemoryGetTool(memoryStore, MemoryGetTool.DefaultMaxLimit, enablement));
        }

        // #1382 Finding 1: the per-tool availability + allowlist gates that previously issued 23
        // inline _serviceProvider.GetService<...>() calls are now explicit IToolProvider units (see
        // Isolation/ToolProviders). Sub-agent gate diagnostics stay here because they observe an
        // invariant, not a tool; the computed flag is handed to the SubAgentToolProvider.
        //
        // Phase 5 / F-6 part 1: primary signal is the typed descriptor.Kind (AgentKind.SubAgent
        // is set exactly once by DefaultSubAgentManager.SpawnAsync). The SessionId.IsSubAgent
        // substring check is retained as defense-in-depth so the gate fails CLOSED if a future
        // path registers a sub-agent descriptor without going through SpawnAsync (or if a
        // legacy ::subagent:: session is replayed against a Kind-defaulted descriptor). The
        // architecture fence in AgentKindArchitectureTests deliberately allowlists this file
        // as the one production callsite of SessionId.IsSubAgent outside the legacy
        // SessionStoreBase read-path bucketing.
        var isSubAgentSession =
            descriptor.Kind == AgentKind.SubAgent
            || context.SessionId.IsSubAgent;

        // Defense-in-depth observability: if the typed and substring signals disagree,
        // an invariant has drifted (a sub-agent descriptor was registered without
        // Kind = SubAgent, or a sub-agent SessionId was attached to a Named descriptor).
        // Either case means a future migration removed the OR fallback would break this
        // call. Log at Warning so operators can alert on it.
        if (descriptor.Kind == AgentKind.SubAgent && !context.SessionId.IsSubAgent)
        {
            _logger.LogWarning(
                "Isolation gate: descriptor.Kind=SubAgent but SessionId '{SessionId}' is not a sub-agent shape " +
                "for agent '{AgentId}'. Spawn tools will be blocked (correct), but this indicates an invariant " +
                "drift - typed and substring signals must agree.",
                context.SessionId,
                descriptor.AgentId);
        }
        else if (descriptor.Kind != AgentKind.SubAgent && context.SessionId.IsSubAgent)
        {
            _logger.LogWarning(
                "Isolation gate: SessionId '{SessionId}' is a sub-agent shape but descriptor.Kind={Kind} for " +
                "agent '{AgentId}'. The substring fallback is correctly blocking spawn tools, but the typed " +
                "signal should also be SubAgent - this indicates the descriptor was registered outside of " +
                "DefaultSubAgentManager.SpawnAsync.",
                context.SessionId,
                descriptor.Kind,
                descriptor.AgentId);
        }

        // Shared locals still needed by the agent-options assembly further down.
        var sessionStore = _serviceProvider.GetService<ISessionStore>();
        var platformConfig = _serviceProvider.GetService<IOptions<PlatformConfig>>();

        var toolProviderContext = new ToolProviders.ToolProviderContext(
            descriptor,
            context,
            effectiveToolIds,
            new HashSet<string>(tools.Select(tool => tool.Name), StringComparer.OrdinalIgnoreCase),
            isSubAgentSession,
            pathValidator,
            store => GetConversationIdAsync(store, sessionStore),
            _logger,
            workspacePath,
            resolvedModelId,
            _llmClient.GetCapabilities(model),
            cancellationToken);

        // #1382 Finding 1: providers.Where(ShouldInclude).SelectMany(CreateTools). Kept as an
        // explicit loop rather than a LINQ SelectMany because CreateToolsAsync is asynchronous
        // (bound-conversation resolution / live-session reads); the semantics are identical.
        foreach (var toolProvider in BuildToolProviders(sessionStore, platformConfig))
        {
            if (!toolProvider.ShouldInclude(toolProviderContext))
                continue;
            var providerTools = await toolProvider.CreateToolsAsync(toolProviderContext).ConfigureAwait(false);
            if (providerTools.Count > 0)
                tools.AddRange(providerTools.Select(tool => isDynamic && tool is ModelProfileTool
                    ? new ModelProfileTool(null, descriptor.ApiProvider, workspaceDir: workspacePath,
                        activeProfile: () => activeSnapshot?.Current is { } snapshot
                            ? new ModelProfileTool.ActiveProfile(snapshot.Model.Id, snapshot.Model.Provider, snapshot.Capabilities)
                            : null)
                    : tool));
        }

        List<object> extensionResourcesToDispose = [];
        var toolContributionContext = new AgentToolContributionContext(
            descriptor,
            context,
            workspacePath,
            pathValidator,
            _authManager.GetCopilotMcpEndpoint(descriptor.ApiProvider),
            (provider, ct) => _authManager.GetApiKeyAsync(provider, ct));

        foreach (var contributor in _toolContributors)
        {
            var contribution = await contributor.ContributeAsync(toolContributionContext, cancellationToken).ConfigureAwait(false);
            if (contribution.Tools.Count > 0)
                tools.AddRange(contribution.Tools);
            if (contribution.ResourcesToDispose is { Count: > 0 })
                extensionResourcesToDispose.AddRange(contribution.ResourcesToDispose);
        }

        // #2523: apply the per-session narrowing overlay LAST, once every source (workspace,
        // registry, memory, providers, contributors) has contributed. Applying it earlier would
        // miss the tools appended after that point, which is precisely the hole that would let a
        // "disable exec for this session" instruction leave exec reachable.
        //
        // Narrowing-only by construction: SessionToolOverrideResolver filters THIS list and never
        // appends, so a conversation override cannot introduce a tool the agent was not already
        // going to receive. Pinned by SessionToolOverrideResolverTests on the resolved list.
        var eligibleTools = tools.ToList();
        tools = await ApplySessionToolOverrideAsync(
            tools,
            conversationStore => GetConversationIdAsync(conversationStore, _serviceProvider.GetService<ISessionStore>()),
            descriptor.AgentId,
            cancellationToken).ConfigureAwait(false);

        var promptSession = (_contextBuilder as IVersionedContextBuilder)?.CreatePromptSession(descriptor, context, effectiveSettings);
        var enrichedSystemContext = promptSession is null
            ? await _contextBuilder.BuildSystemContextAsync(descriptor, context, effectiveSettings, cancellationToken).ConfigureAwait(false)
            : await promptSession.BuildAsync(tools.Select(static tool => tool.Name).ToList(), newInteraction: true, cancellationToken)
                .ConfigureAwait(false);
        var retainedSummary = string.Empty;

        string WithSummary(string prompt) => string.IsNullOrWhiteSpace(retainedSummary)
            ? prompt
            : string.IsNullOrWhiteSpace(prompt)
                ? retainedSummary
                : $"{prompt}\n\n## Prior conversation (compacted summary)\n{retainedSummary}";

        var hookDispatcher = _serviceProvider.GetService<IHookDispatcher>();
        ToolAuditGate? beforeToolAudit = null;
        ToolExecutionPolicy? beforeToolCall = null;
        ToolExecutionDecisionObserver? onToolCallDisposition = null;
        ToolResultTransformer? afterToolCall = null;
        // #2615: the fail-closed tool-audit write-ahead. Pre-#2615 this existed only for sub-agents
        // (#2113), so a top-level agent's tool call was never written ahead and a crash mid-tool left
        // no evidence the tool had been invoked at all. It now runs for EVERY agent, and it is the
        // seam that both blocks a side-effecting tool whose invocation cannot be durably recorded and
        // closes out an interrupted call with an explicit incomplete record.
        var toolWriteAhead = new ToolAuditWriteAhead(
            sessionStore,
            _serviceProvider.GetService<IToolAuditSink>() ?? DefaultToolAuditSink.Instance,
            _serviceProvider.GetService<ISecretRedactor>() ?? new SecretRedactor(),
            descriptor.AgentId,
            context.SessionId,
            _logger);

        {
            var agentId = descriptor.AgentId;
            var baseInstructionEditGuard = new BaseInstructionEditGuard(descriptor, workspacePath);

            beforeToolAudit = async (ctx, ct) =>
            {
                await toolWriteAhead.PersistStartAsync(
                    ctx.ToolCallRequest.Id,
                    ctx.ToolCallRequest.Name,
                    ctx.ValidatedArgs,
                    ct).ConfigureAwait(false);
                return null;
            };

            beforeToolCall = async (ctx, ct) =>
            {
                var classificationPrompt = baseInstructionEditGuard.Evaluate(
                    ctx.ToolCallRequest.Name,
                    ctx.ValidatedArgs);
                if (classificationPrompt is not null)
                {
                    return new BotNexus.Agent.Core.ExtensionPoints.ToolExecution.ToolExecutionDecision(
                        Block: true,
                        Reason: classificationPrompt);
                }

                if (hookDispatcher is null)
                    return null;

                var hookOrigin = DiagnosticExecutionOrigin.ForToolInvocation(
                    agentId,
                    context.SessionId,
                    await GetConversationIdForOriginAsync().ConfigureAwait(false),
                    ctx.ToolCallRequest.Id,
                    ResolveExecutionChannel(context));

                using var policyDispatch = GatewayDiagnostics.Source.StartActivity("policy.dispatch", ActivityKind.Internal);
                policyDispatch?.SetTag("botnexus.agent.id", agentId.Value);
                policyDispatch?.SetTag("botnexus.session.id", context.SessionId.Value);
                policyDispatch?.SetTag("botnexus.tool.name", ctx.ToolCallRequest.Name);
                policyDispatch?.SetTag("botnexus.tool.call_id", ctx.ToolCallRequest.Id);

                var hookEvent = new BeforeToolCallEvent(
                    agentId,
                    ctx.ToolCallRequest.Name,
                    ctx.ToolCallRequest.Id,
                    ctx.ValidatedArgs,
                    hookOrigin);

                IReadOnlyList<GatewayBeforeToolCallResult> results;
                try
                {
                    results = await hookDispatcher
                        .DispatchAsync<BeforeToolCallEvent, GatewayBeforeToolCallResult>(hookEvent, ct)
                        .ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    policyDispatch?.SetTag("botnexus.policy.outcome", "success");
                    policyDispatch?.SetStatus(ActivityStatusCode.Ok);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    policyDispatch?.SetTag("botnexus.policy.outcome", "deadline");
                    policyDispatch?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    policyDispatch?.SetTag("botnexus.policy.outcome", "error");
                    policyDispatch?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    throw;
                }

                var denied = results.FirstOrDefault(r => r.Denied);
                if (denied is not null)
                {
                    return new BotNexus.Agent.Core.ExtensionPoints.ToolExecution.ToolExecutionDecision(
                        Block: true,
                        Reason: denied.DenyReason);
                }

                return null;
            };

            onToolCallDisposition = (toolCallId, willExecute) =>
            {
                if (!willExecute)
                    toolWriteAhead.RecordCompleted(toolCallId);
            };

            afterToolCall = async (ctx, ct) =>
            {
                // The call reported a result, so it is accounted for and must not later be written
                // out as an interrupted invocation.
                toolWriteAhead.RecordCompleted(ctx.ToolCallRequest.Id);

                if (hookDispatcher is null)
                    return null;

                var resultText = AgentToolResultText.Extract(ctx.Result);
                var hookOrigin = DiagnosticExecutionOrigin.ForToolInvocation(
                    agentId,
                    context.SessionId,
                    await GetConversationIdForOriginAsync().ConfigureAwait(false),
                    ctx.ToolCallRequest.Id,
                    ResolveExecutionChannel(context));
                var hookEvent = new AfterToolCallEvent(
                    agentId,
                    ctx.ToolCallRequest.Name,
                    ctx.ToolCallRequest.Id,
                    resultText,
                    ctx.IsError,
                    hookOrigin);

                await hookDispatcher
                    .DispatchAsync<AfterToolCallEvent, GatewayAfterToolCallResult>(hookEvent, ct)
                    .ConfigureAwait(false);

                return null;
            };
        }

        async Task<ConversationId?> GetConversationIdForOriginAsync()
        {
            var conversationStore = _serviceProvider.GetService<IConversationStore>();
            return conversationStore is null
                ? null
                : await GetConversationIdAsync(
                    conversationStore,
                    _serviceProvider.GetService<ISessionStore>()).ConfigureAwait(false);
        }

        List<AgentMessage>? initialMessages = null;
        var resumeSystemContext = enrichedSystemContext;
        if (context.History.Count > 0)
        {
            // The cold-start resume projection — what survives a session hydration without
            // breaking the LLM provider — is owned by SessionContextProjector. Tool entries
            // are dropped there because Anthropic rejects orphaned tool_result blocks
            // (the Assistant SessionEntry persists response text but not the paired
            // tool_use). Phase 3a/#531 added IsHistory; Phase 3b/#534 centralised the
            // filter so all isolation strategies share it.
            var resumeEntries = SessionContextProjector.ProjectForResume(context.History);

            // Compaction summaries are System entries. The default message converter
            // (agent-core) deliberately drops System messages from the LLM message list
            // because system context belongs in Context.SystemContext, not the timeline.
            // So a summary materialised into the list never reaches the model -- the agent
            // resumes blind (#1693/#1698-adjacent: lost-context-on-resume). Fold summaries
            // into the system prompt so the folded context survives the converter contract.
            var summaries = resumeEntries
                .Where(e => e.Role.Equals(MessageRole.System) && e.IsCompactionSummary)
                .Select(e => e.Content)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .ToList();
            if (summaries.Count > 0)
            {
                retainedSummary = string.Join("\n\n", summaries);
                resumeSystemContext = WithSummary(enrichedSystemContext);
            }

            initialMessages = summaries.Count > 0
                ? ConvertCompactedHistoryToAgentMessages(context.History, recoverInterruptedTools: true)
                : resumeEntries.Select(ConvertSessionEntryToAgentMessage).OfType<AgentMessage>().ToList();

            _logger.LogInformation(
                "Injecting {Count} history messages ({Summaries} summary folded into prompt, of {Total} entries) into agent context for session '{SessionId}'",
                initialMessages.Count, summaries.Count, context.History.Count, context.SessionId);
        }

        if (isDynamic)
        {
            activeSnapshot = new ActiveProviderSnapshotState(resumeSystemContext,
                resumeSystemContext[enrichedSystemContext.Length..]);
            extensionResourcesToDispose.Add(activeSnapshot);
        }

        // #1710/#4121/#4379: fail-closed mid-loop auto-compaction hook. A long dispatch re-checks
        // between outer iterations, but it must not evict the handle that is executing this callback:
        // DisposeAsync would call Agent.AbortAsync and await the same active run. Instead the
        // coordinator persists without eviction and this callback returns a replacement context for
        // the loop's next provider turn. Null preserves prior behaviour when services are unavailable.
        Func<CancellationToken, Task<AgentContext?>>? maybeCompactAsync = null;
        BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.TrustedContextCompactionService? trustedCompactAsync = null;
        var compactor = _serviceProvider.GetService<ISessionCompactor>();
        var compactionCoordinator = _serviceProvider.GetService<ISessionCompactionCoordinator>();
        var compactionOptions = _serviceProvider.GetService<IOptionsMonitor<CompactionOptions>>();
        var compactionCeilingResolver = _serviceProvider.GetService<ISessionCompactionCeilingResolver>();
        var compactionWindowResolver = _serviceProvider.GetService<ISessionContextWindowResolver>();
        var turnPersistenceBoundary = new StreamingTurnPersistenceBoundary();
        if (compactor is not null && compactionCoordinator is not null && compactionOptions is not null && sessionStore is not null)
        {
            var compactSessionId = context.SessionId;
            var compactAgentId = descriptor.AgentId;
            // Resolve live policy on every check. Legacy hosts without a resolver use the
            // handle's known capacity (or its scoped budget only when inheritance is selected).
            maybeCompactAsync = async cancellationToken =>
            {
                var acceptedSnapshot = activeSnapshot?.Current;
                if (isDynamic && acceptedSnapshot is null)
                    throw new ProactiveCompactionException("Dynamic proactive compaction requires accepted concrete preparation.", retryable: false);
                try
                {
                    await turnPersistenceBoundary.WaitForLatestAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new ProactiveCompactionException(
                        "Required proactive compaction could not confirm that the preceding turn was durably saved.",
                        retryable: true,
                        ex);
                }

                GatewaySession? liveSession = null;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    // The live session supplies policy identity, so its lookup is part of the
                    // fail-closed policy boundary, including conflict retries. Ordinary store
                    // failures must not escape as best-effort compaction errors in AgentLoopRunner.
                    CompactionOptions scopedOptions;
                    try
                    {
                        liveSession = await sessionStore.GetAsync(compactSessionId, cancellationToken).ConfigureAwait(false);
                        if (liveSession is null)
                        {
                            // Preserve the legacy no-op only for directly constructed callers
                            // without the production ceiling resolver.
                            if (attempt == 0 && compactionCeilingResolver is null)
                                return null;

                            throw new InvalidOperationException(attempt == 0
                                ? "Required proactive compaction session state is missing."
                                : "Required proactive compaction could not refresh the session after a conflict.");
                        }

                        // Resolve EVERY check from the live conversation; never cache a ceiling.
                        var currentOptions = compactionOptions.CurrentValue;
                        // A dynamic (Fusion) run compacts against the accepted concrete model's
                        // budget, never the synthetic selection's configured window.
                        var scopedContextWindow = acceptedSnapshot?.Budget.EffectiveWorkingBudgetTokens
                            ?? (compactionWindowResolver is not null
                                ? await compactionWindowResolver.ResolveAsync(
                                    compactAgentId, liveSession.ConversationId, cancellationToken).ConfigureAwait(false)
                                : currentOptions.PolicySource == CompactionPolicySource.Conversation
                                    ? contextBudget.EffectiveWorkingBudgetTokens
                                    : contextBudget.ModelContextWindowTokens);
                        scopedOptions = ScopedCompactionWindow.Apply(currentOptions, scopedContextWindow);
                        if (compactionCeilingResolver is not null)
                        {
                            var ceiling = await compactionCeilingResolver.ResolveAsync(
                                compactAgentId, liveSession.ConversationId, cancellationToken).ConfigureAwait(false);
                            scopedOptions = scopedOptions with { CompactionTokenCeiling = ceiling.Tokens };
                        }
                        _ = CompactionThreshold.Resolve(scopedOptions);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new ProactiveCompactionException(
                            "Required proactive compaction policy could not be resolved.", retryable: true, ex);
                    }

                    if (!compactor.ShouldCompact(liveSession.Session, scopedOptions))
                    {
                        if (attempt == 0)
                        {
                            return null;
                        }

                        _logger.LogInformation(
                            "Proactive compaction conflict for session {SessionId} was reconciled by a newer bounded session snapshot.",
                            compactSessionId);
                        break;
                    }

                    SessionCompactionOutcome outcome;
                    try
                    {
                        outcome = await compactionCoordinator.CompactAsync(
                            compactAgentId,
                            liveSession,
                            cancellationToken,
                            handlePolicy: CompactionHandlePolicy.KeepCurrent,
                            resolvedOptions: scopedOptions).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new ProactiveCompactionException(
                            "Required proactive compaction failed before it produced an outcome.",
                            retryable: true,
                            ex);
                    }

                    if (outcome.Applied)
                    {
                        _logger.LogInformation(
                            "Proactive compaction applied for session {SessionId} on attempt {Attempt}.",
                            compactSessionId,
                            attempt + 1);
                        break;
                    }

                    if (outcome.SkipReason != CompactionSkipReason.ConcurrentHistoryChange)
                    {
                        throw new ProactiveCompactionException(
                            $"Required proactive compaction did not apply (reason={outcome.SkipReason?.Value ?? "Unspecified"}).",
                            retryable: false);
                    }

                    if (attempt == 0)
                    {
                        _logger.LogInformation(
                            "Proactive compaction conflict for session {SessionId}; refreshing and retrying once.",
                            compactSessionId);
                        continue;
                    }

                    _logger.LogWarning(
                        "Proactive compaction conflict retry exhausted for session {SessionId}; provider invocation is blocked.",
                        compactSessionId);
                    throw new ProactiveCompactionException(
                        "Required proactive compaction conflict retry was exhausted.",
                        retryable: true);
                }

                if (liveSession is null)
                {
                    throw new InvalidOperationException("Applied proactive compaction did not retain its session snapshot.");
                }

                var compactedEntries = SessionContextProjector.ProjectForResume(liveSession.History);
                var compactedSummaries = compactedEntries
                    .Where(entry => entry.Role.Equals(MessageRole.System) && entry.IsCompactionSummary)
                    .Select(entry => entry.Content)
                    .Where(content => !string.IsNullOrWhiteSpace(content))
                    .ToList();
                List<AgentMessage> compactedMessages;
                try
                {
                    compactedMessages = ConvertCompactedHistoryToAgentMessages(liveSession.History);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    throw new ProactiveCompactionException(
                        "Required proactive compaction could not restore retained tool evidence.", retryable: false, ex);
                }

                retainedSummary = string.Join("\n\n", compactedSummaries);
                return new AgentContext(WithSummary(acceptedSnapshot?.BasePrompt ?? enrichedSystemContext), compactedMessages, tools);
            };
            if (isDynamic)
            {
                trustedCompactAsync = async (request, cancellationToken) =>
                {
                    var replacement = await maybeCompactAsync(cancellationToken).ConfigureAwait(false);
                    return replacement is null ? null : request.Stage(replacement);
                };
            }
        }

        // #3015: resolve the non-secret auth-profile identity BEFORE building options so a
        // suspension is scoped to the credential actually in use, not merely to the provider. Two
        // agents sharing github-copilot but authenticating with different credentials must not cool
        // each other. Failure here is non-fatal: a null profile degrades the scope to the provider's
        // "default" profile rather than failing the run.
        string? authProfileId = null;
        try
        {
            authProfileId = await _authManager
                .GetAuthProfileIdAsync(model.Provider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve auth profile id for provider '{Provider}'.", model.Provider);
        }

        BotNexus.Agent.Core.ExtensionPoints.RunCompletion.RunCompletionPolicy? evaluateRunCompletion = null;
        var completionConversationStore = _serviceProvider.GetService<IConversationStore>();
        var completionConversationId = completionConversationStore is null
            ? null
            : await GetConversationIdAsync(completionConversationStore, sessionStore).ConfigureAwait(false);
        if (completionConversationStore is not null && completionConversationId is not null)
        {
            evaluateRunCompletion = async completionCancellationToken =>
            {
                var conversation = await completionConversationStore
                    .GetAsync(completionConversationId.Value, completionCancellationToken)
                    .ConfigureAwait(false);
                return TodoTool.EvaluateRunCompletion(conversation);
            };
        }

        var options = new AgentOptions(
            InitialState: new AgentInitialState(
                SystemContext: resumeSystemContext,
                Model: model,
                ThinkingLevel: effectiveSettings.Thinking.ToProviderThinking(),
                Tools: tools,
                Messages: initialMessages),
            Model: model,
            LlmClient: _llmClient,
            ProviderMessageTransformer: null,
            AgentContextTransformer: null,
            ProviderExecutionOptionsProvider: async (provider, cancellationToken) =>
                await _authManager.CreateExecutionOptionsAsync(provider, cancellationToken: cancellationToken).ConfigureAwait(false),
            CredentialInvalidationService: (_, _) =>
            {
                _authManager.InvalidateCache();
                return Task.CompletedTask;
            },
            SteeringMessageProvider: null,
            FollowUpMessageProvider: null,
            ToolExecutionMode: ToolExecutionMode.Parallel,
            ToolExecutionPolicy: beforeToolCall,
            ToolResultTransformer: afterToolCall,
            GenerationSettings: new GenerationOptions
            {
                // Parse per-agent cacheRetentionMode string ("none", "short", "long").
                // Falls back to Short when absent or unrecognised.
                CacheRetention = Enum.TryParse<BotNexus.Agent.Providers.Core.Models.CacheRetention>(
                    descriptor.CacheRetentionMode, ignoreCase: true, out var parsedRetention)
                    ? parsedRetention
                    : BotNexus.Agent.Providers.Core.Models.CacheRetention.Short,
                // #1705: apply the effective thinking/context resolved through the centralized
                // three-layer resolver. Null means "provider default" and leaves the option unset.
                Reasoning = effectiveModel.Thinking,
                ContextWindow = effectiveModel.ContextWindow
            },
            SteeringMode: QueueMode.All,
            FollowUpMode: QueueMode.All,
            SessionId: context.SessionId.Value,
            // #2548: give the agent core a diagnostic sink. AgentOptions.OnDiagnostic is the only
            // channel the core has for non-fatal runtime conditions it deliberately swallows to
            // keep the run alive (an event listener threw, an agent_end notification failed, a
            // BeforeToolCall hook breached its fail-closed timeout). Nothing assigned it, so every
            // one of those was discarded at the boundary and the operator saw nothing. Agent.Core
            // deliberately carries no logging dependency, so the host - not the core - owns the
            // forwarding: the delegate closes over the gateway's existing ILogger.
            //
            // Warning is the correct severity: these conditions are never expected, and each one
            // means work was silently lost, but none of them failed the turn. Information would
            // bury them in the normal hot-path stream; Error would page on a condition the agent
            // already recovered from.
            DiagnosticObserver: diagnostic => _logger.LogWarning(
                "Agent diagnostic for '{AgentId}' session '{SessionId}': {Diagnostic}",
                descriptor.AgentId.Value, context.SessionId.Value, diagnostic),
            ToolTimeout: ResolveToolTimeout(descriptor),
            ClaimAudit: ResolveClaimAuditOptions(platformConfig?.Value.Gateway?.ClaimAudit),
            ContextCompactionService: isDynamic ? null : maybeCompactAsync,
            // Dynamic runs rebuild their prompt for the resolved concrete model during preparation;
            // a mid-run refresh for the synthetic selection would break the owned-prompt fence.
            PromptContextProvider: promptSession is null || isDynamic ? null : async (boundary, refreshCancellationToken) =>
            {
                // Reapply only the narrowing overlay to the original eligible set. A prompt refresh
                // cannot invent a new capability or bypass descriptor/provider authorization.
                var refreshedTools = await ApplySessionToolOverrideAsync(
                    eligibleTools,
                    conversationStore => GetConversationIdAsync(conversationStore, sessionStore),
                    descriptor.AgentId,
                    refreshCancellationToken).ConfigureAwait(false);
                var refreshedPrompt = await promptSession.BuildAsync(
                    refreshedTools.Select(static tool => tool.Name).ToList(),
                    newInteraction: boundary == ContextRefreshBoundary.Interaction,
                    refreshCancellationToken).ConfigureAwait(false);
                tools = refreshedTools;
                enrichedSystemContext = refreshedPrompt;
                return new AgentSystemContext(WithSummary(refreshedPrompt), refreshedTools);
            },
            RunCompletionPolicy: evaluateRunCompletion,
            // #3015: the exhaustion lane's memory. The registry is a gateway singleton so a
            // suspension recorded on one turn is still visible on the next -- pre-#3015 all retry
            // state lived in a local attempt counter and died with the call, which is precisely why
            // a billing-disabled profile re-paid four provider round-trips plus 3.5s of backoff on
            // every single turn, forever. Resolved defensively so unit tests that construct the
            // strategy without the full service graph keep working (null simply records nothing;
            // the one-attempt fail-fast still applies).
            SuspensionRegistry: _serviceProvider.GetService<BotNexus.Agent.Core.Loop.IProviderSuspensionRegistry>(),
            RecoveryCoordinator: _serviceProvider.GetService<BotNexus.Agent.Core.Loop.IProviderRecoveryCoordinator>(),
            AuthProfile: authProfileId,
            // #3162: the central tool-output backstop. Reads gateway:toolOutputBudget and defaults
            // ON (256 KiB) when the section is absent; disabled (0) only when Enabled=false or
            // MaxBytes<=0, matching the toolResultPersistence convention.
            MaxToolOutputBytes: ResolveMaxToolOutputBytes(platformConfig?.Value.Gateway?.ToolOutputBudget),
            // #4096: the host owns the shared secret vocabulary. Agent.Core owns the finalized
            // result seam but cannot depend upward on Gateway.Security, so thread the base redactor
            // into that seam. Do not use RedactForExternalDelivery: model-visible tool results must
            // retain actionable local login instructions.
            ToolResultTextTransformer: (_serviceProvider.GetService<ISecretRedactor>() ?? new SecretRedactor()).Redact,
            ToolAuditGate: beforeToolAudit,
            ToolExecutionDecisionObserver: onToolCallDisposition,
            MaxToolResults: platformConfig?.Value.Gateway?.MaxToolResults ?? 128)
        {
            ProviderExecutionPreparer = _llmClient.ApiProviders.Get(model.Api)
                is BotNexus.Agent.Providers.Core.ProviderExecution.IProviderModelResolver
                ? PrepareDynamicExecutionAsync : null,
            TrustedContextCompactionService = trustedCompactAsync
        };

        void ValidateConcrete(LlmModel concrete, ProviderExecutionOptions? execution,
            BotNexus.Agent.Providers.Core.ProviderExecution.ProviderInvocationRun run)
        {
            var liveDescriptor = _agentRegistry is null ? descriptor : _agentRegistry.Get(descriptor.AgentId);
            var currentConfig = _serviceProvider.GetService<IOptionsMonitor<PlatformConfig>>()?.CurrentValue
                ?? platformConfig?.Value;
            ProviderConfig? providerConfig = null;
            if (currentConfig?.Providers is { } configuredProviders)
                providerConfig = configuredProviders.FirstOrDefault(pair => pair.Key == descriptor.ApiProvider).Value;
            var registered = _llmClient.Models.GetModel(descriptor.ApiProvider, concrete.Id);
            var identity = execution?.AccountIdentity;
            if (!run.IsActive || liveDescriptor is null
                || !AgentModelPermission.IsPermitted(liveDescriptor, concrete.Id)
                || concrete.Provider != descriptor.ApiProvider || registered is null
                || registered.Provider != concrete.Provider || registered.Api != concrete.Api
                || registered.BaseUrl.TrimEnd('/') != concrete.BaseUrl.TrimEnd('/')
                || registered.ContextWindow != concrete.ContextWindow || registered.MaxTokens != concrete.MaxTokens
                || concrete.ContextWindow <= 0 || concrete.MaxTokens <= 0
                || concrete.Api is not ("github-copilot-responses" or "github-copilot-messages" or "github-copilot-completions")
                || _llmClient.ApiProviders.Get(concrete.Api) is null
                || (providerConfig is not null && (!providerConfig.Enabled
                    || (providerConfig.Models is { } allowed && !allowed.Contains(concrete.Id, StringComparer.Ordinal))))
                || identity is null || identity.Instance != concrete.Provider
                || identity.Endpoint != concrete.BaseUrl.TrimEnd('/')
                || !_authManager.IsExecutionIdentityCurrent(concrete.Provider, identity))
                throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
        }

        async Task<BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.PreparedProviderExecution> PrepareDynamicExecutionAsync(
            BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.ProviderExecutionPreparationContext preparation,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (preparation.Phase is { } phase)
                return await PreparePhaseExecutionAsync(preparation, phase, ct).ConfigureAwait(false);
            string? ownedSuffix = null;
            if (preparation.Previous is null)
                ownedSuffix = activeSnapshot?.Begin(preparation.Run, preparation.Context.SystemContext)
                    ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            if (preparation.Previous is { } previous)
            {
                ValidateConcrete(previous.Model, preparation.Execution, preparation.Run);
                if (previous.Invocation is not { } invocation || !invocation.BelongsTo(preparation.Run))
                    throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
                var acceptedSnapshot = activeSnapshot?.Current
                    ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
                var successorExecution = preparation.Execution
                    ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
                var successorPrompt = preparation.Context.SystemContext
                    ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
                var successorSuffix = successorPrompt.StartsWith(acceptedSnapshot.BasePrompt, StringComparison.Ordinal)
                    ? successorPrompt[acceptedSnapshot.BasePrompt.Length..]
                    : throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
                var successorContext = new BotNexus.Agent.Providers.Core.Models.Context(successorPrompt, [],
                    preparation.Context.Tools.Select(tool => tool.Definition).ToArray());
                var successor = invocation.BindSuccessor(preparation.Run, successorContext, preparation.Generation, successorExecution,
                    (actualExecution, sendCt) =>
                    {
                        sendCt.ThrowIfCancellationRequested();
                        ValidateConcrete(previous.Model, actualExecution, preparation.Run);
                        return ValueTask.CompletedTask;
                    });
                var successorSnapshot = acceptedSnapshot with { Prompt = successorPrompt };
                var successorPublication = activeSnapshot?.Stage(preparation.Run, successorSnapshot, successorSuffix)
                    ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
                return previous with
                {
                    Context = preparation.Context,
                    Execution = successorExecution,
                    Invocation = successor,
                    Publication = successorPublication
                };
            }
            var messages = await DefaultProviderMessageTransformer.TransformAsync(preparation.Context.Messages, ct).ConfigureAwait(false);
            var resolutionContext = new BotNexus.Agent.Providers.Core.Models.Context(preparation.Context.SystemContext, messages,
                preparation.Context.Tools.Select(tool => tool.Definition).ToArray());
            var resolution = await _llmClient.ResolveModelAsync(preparation.ConfiguredModel, resolutionContext,
                preparation.Generation, preparation.Execution, ct).ConfigureAwait(false);
            var concrete = resolution.Model;
            ValidateConcrete(concrete, preparation.Execution, preparation.Run);
            // Authorize every cascade phase before the draft runs; a phase the agent may not use would
            // otherwise only fail after the draft settled.
            foreach (var phaseModel in resolution.PhaseModels)
                ValidateConcrete(phaseModel, preparation.Execution, preparation.Run);
            var bounded = preparation.Generation with
            {
                MaxTokens = Math.Min(preparation.Generation.MaxTokens ?? concrete.MaxTokens, concrete.MaxTokens),
                ContextWindow = Math.Min(preparation.Generation.ContextWindow ?? concrete.ContextWindow, concrete.ContextWindow)
            };
            var concreteSettings = effectiveSettings with
            {
                Model = concrete.Id,
                Provider = concrete.Provider,
                ContextWindow = bounded.ContextWindow,
                Thinking = bounded.Reasoning.ToGatewayThinking()
            };
            var concretePrompt = await _contextBuilder.BuildSystemContextAsync(descriptor, context, concreteSettings, ct).ConfigureAwait(false);
            // Preserve the host-added resume summary verbatim, but never retain the synthetic
            // model's runtime/instruction prefix after resolving concrete identity.
            var suffix = ownedSuffix ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            var preparedContext = preparation.Context with { SystemContext = concretePrompt + suffix };
            ct.ThrowIfCancellationRequested();
            ValidateConcrete(concrete, preparation.Execution, preparation.Run);
            var execution = preparation.Execution
                ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            var binding = _llmClient.BindPreparedInvocation(resolution, preparation.Run,
                resolutionContext with { SystemContext = preparedContext.SystemContext }, bounded, execution,
                (actualExecution, sendCt) =>
                {
                    sendCt.ThrowIfCancellationRequested();
                    ValidateConcrete(concrete, actualExecution, preparation.Run);
                    return ValueTask.CompletedTask;
                });
            var preparedBudget = ContextWindowResolver.ResolveBudget(bounded.ContextWindow, "prepared", concrete.ToContextDeclarations());
            var publication = activeSnapshot?.Stage(preparation.Run,
                new(concrete, concreteSettings, _llmClient.GetCapabilities(concrete), concretePrompt,
                    preparedContext.SystemContext ?? string.Empty, preparedBudget), suffix);
            return new(concrete, preparedContext, bounded, execution, binding) { Publication = publication };
        }

        // A reserved follow-on phase of the active plan: the review binds Core's detached review
        // context and publishes nothing; the repair continues the conversation on the repair model
        // with a concrete prompt rebuilt for it and the accepted host suffix preserved.
        async Task<BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.PreparedProviderExecution> PreparePhaseExecutionAsync(
            BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.ProviderExecutionPreparationContext preparation,
            BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPhaseKind phase,
            CancellationToken ct)
        {
            if (preparation.Previous is not { Invocation: { } primary } previous || !primary.BelongsTo(preparation.Run)
                || !primary.TryGetNextPhase(out var next, out var phaseModel) || next != phase
                || preparation.Execution is not { } execution)
                throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            ValidateConcrete(previous.Model, execution, preparation.Run);
            ValidateConcrete(phaseModel, execution, preparation.Run);
            var bounded = preparation.Generation with
            {
                MaxTokens = Math.Min(preparation.Generation.MaxTokens ?? phaseModel.MaxTokens, phaseModel.MaxTokens),
                ContextWindow = Math.Min(preparation.Generation.ContextWindow ?? phaseModel.ContextWindow, phaseModel.ContextWindow)
            };
            BotNexus.Agent.Providers.Core.ProviderExecution.PreparedInvocationValidator validator = (actualExecution, sendCt) =>
            {
                sendCt.ThrowIfCancellationRequested();
                ValidateConcrete(phaseModel, actualExecution, preparation.Run);
                return ValueTask.CompletedTask;
            };
            var tools = preparation.Context.Tools.Select(tool => tool.Definition).ToArray();
            if (phase == BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPhaseKind.Review)
            {
                var review = primary.BindPhase(preparation.Run, phase,
                    new BotNexus.Agent.Providers.Core.Models.Context(preparation.Context.SystemContext, [], tools),
                    bounded, execution, validator);
                return new(phaseModel, preparation.Context, bounded, execution, review);
            }

            var acceptedSnapshot = activeSnapshot?.Current
                ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            var currentPrompt = preparation.Context.SystemContext
                ?? throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            var phaseSuffix = currentPrompt.StartsWith(acceptedSnapshot.BasePrompt, StringComparison.Ordinal)
                ? currentPrompt[acceptedSnapshot.BasePrompt.Length..]
                : throw new BotNexus.Agent.Providers.Core.ProviderExecution.ProviderPreparationException();
            var phaseSettings = effectiveSettings with
            {
                Model = phaseModel.Id,
                Provider = phaseModel.Provider,
                ContextWindow = bounded.ContextWindow,
                Thinking = bounded.Reasoning.ToGatewayThinking()
            };
            var phaseBasePrompt = await _contextBuilder.BuildSystemContextAsync(descriptor, context, phaseSettings, ct).ConfigureAwait(false);
            var phasePrompt = phaseBasePrompt + phaseSuffix;
            ct.ThrowIfCancellationRequested();
            ValidateConcrete(phaseModel, execution, preparation.Run);
            var repair = primary.BindPhase(preparation.Run, phase,
                new BotNexus.Agent.Providers.Core.Models.Context(phasePrompt, [], tools), bounded, execution, validator);
            try
            {
                var phaseBudget = ContextWindowResolver.ResolveBudget(bounded.ContextWindow, "prepared", phaseModel.ToContextDeclarations());
                var phasePublication = activeSnapshot.Stage(preparation.Run,
                    new(phaseModel, phaseSettings, _llmClient.GetCapabilities(phaseModel), phaseBasePrompt, phasePrompt, phaseBudget),
                    phaseSuffix);
                return new(phaseModel, preparation.Context with { SystemContext = phasePrompt }, bounded, execution, repair)
                {
                    Publication = phasePublication
                };
            }
            catch
            {
                repair.Dispose();
                throw;
            }
        }

        var agent = new BotNexus.Agent.Core.Agent(options);

        // PBI3 #1851: attach the hot-path metrics listener so turn/tool/provider instruments
        // actually fire for this agent. The listener subscribes to the agent's event stream and
        // is added to the handle's dispose list so its subscription is released with the handle.
        // Resolved defensively (GetService) so unit tests that construct the strategy without the
        // telemetry graph are unaffected; metrics recording never throws on the hot path.
        var hotPathMetrics = _serviceProvider.GetService<HotPathMetrics>();
        if (hotPathMetrics is not null)
        {
            var channel = context.Parameters.TryGetValue("channel", out var channelValue)
                ? channelValue as string
                : null;
            var hotPathListener = new HotPathMetricsAgentListener(
                agent,
                hotPathMetrics,
                descriptor.AgentId.Value,
                channel ?? HotPathMetrics.Unknown,
                descriptor.ApiProvider,
                resolvedModelId,
                _logger);
            extensionResourcesToDispose.Add(hotPathListener);
        }

        var inProcessHandle = new InProcessAgentHandle(
            agent,
            descriptor.AgentId,
            context.SessionId,
            _logger,
            turnPersistenceBoundary,
            tools,
            extensionResourcesToDispose,
            _serviceProvider.GetService<IActivityTracker>(),
            toolWriteAhead,
            // #3091: the diagnostics endpoint must report the window this run is ACTUALLY bound to.
            // Resolved from the same effectiveModel/model pair that configures the run below, so the
            // reported window cannot drift from the executed one (same single-derivation rule as #2796).
            contextWindowTokens: contextBudget.EffectiveWorkingBudgetTokens,
            contextBudget: contextBudget,
            agentRunEvidenceStore: _serviceProvider.GetService<ISessionStore>() as IAgentRunEvidenceStore,
            activeSnapshot: activeSnapshot)
        {
            RenderedSystemContext = resumeSystemContext
        };
        IAgentHandle handle = inProcessHandle;

        // #3746: Debug, not Warning. This sits unconditionally on the SUCCESS return path - there is
        // no failure semantics here for an operator to act on, and at fleet scale it produced 44% of
        // every warning the gateway emitted (671 lines/day), making the WRN channel useless as a
        // health signal. Information would still be redundant: the caller already records the same
        // lifecycle event at INFO ("Created agent instance '{AgentId}' for session '{SessionId}'
        // (isolation: in-process)"). What this line adds over that one is the resolved tool roster,
        // which is diagnostic detail - exactly what Debug is for. Same defect class as #2751.
        _logger.LogDebug(
            "Created agent handle for '{AgentId}' session '{SessionId}' with {ToolCount} tools: {ToolNames}",
            descriptor.AgentId, context.SessionId, tools.Count,
            string.Join(", ", tools.Select(t => t.Name)));

        return handle;
    }

    /// <summary>
    /// Returns true when <paramref name="toolIds"/> represents the all-tools wildcard ΓÇö either an
    /// empty list (legacy behaviour) or a list whose sole entry is <c>"*"</c> (intuitive form).
    /// </summary>
    internal static int? ResolveStreamIdleTimeoutMs(PlatformConfig? config, string provider)
    {
        if (config?.Providers is null)
            return null;

        foreach (var (name, providerConfig) in config.Providers)
        {
            if (string.Equals(name, provider, StringComparison.OrdinalIgnoreCase))
                return providerConfig.ResolveStreamIdleTimeoutMs();
        }

        return null;
    }

    private static FileAccessPolicy? BuildSkillFileAccessPolicy(AgentDescriptor descriptor, BotNexusHome home)
    {
        var skills = SkillsConfigResolver.Resolve(descriptor) ?? new SkillsConfig();
        if (!skills.Enabled)
            return descriptor.FileAccess;

        var sharedRoot = Path.Combine(home.RootPath, "skills");
        var agentRoot = Path.Combine(home.AgentsPath, descriptor.AgentId.Value, "skills");
        var sharedPaths = SkillRootPaths(sharedRoot);
        var agentPaths = SkillRootPaths(agentRoot);
        var policy = descriptor.FileAccess ?? new FileAccessPolicy();
        var writable = new List<string>(policy.AllowedWritePaths);
        if (!skills.ProtectionsEnabled || skills.AllowSkillCreation)
        {
            writable.AddRange(agentPaths);
            if (!skills.ProtectionsEnabled || skills.AllowSharedSkillManagement)
                writable.AddRange(sharedPaths);
        }

        // Runtime-only grants upgrade existing agents without rewriting operator allowlists.
        // Cloning preserves explicit denies; the normal validator still checks physical paths.
        return policy with
        {
            AllowedReadPaths = [.. policy.AllowedReadPaths, .. sharedPaths, .. agentPaths],
            AllowedWritePaths = writable
        };

        IReadOnlyList<string> SkillRootPaths(string root)
            => !skills.ProtectionsEnabled || skills.AllowSymlinkedSkills
                ? [root, PathUtils.NormalizePath(root)]
                : [root];
    }

    private static bool IsWildcardToolIds(IReadOnlyList<string> toolIds)
        => toolIds.Count == 0 || (toolIds.Count == 1 && toolIds[0] == "*");

    private static string? ResolveExecutionChannel(AgentExecutionContext context)
        => context.Parameters.TryGetValue("channel", out var raw)
            && raw is string channel
            && !string.IsNullOrWhiteSpace(channel)
                ? channel.Trim()
                : null;

    // Parse the descriptor's wire-form thinking string ("minimal".."max", plus "xhigh") into the
    // ThinkingLevel enum for the resolver's agent layer. Unset / unrecognised => null (fall through
    // to the model default). Capability validity is enforced at registration; this is a lenient read.
    // #1382 Finding 1: assemble the explicit tool providers that replaced the inline service-locator
    // gates. Every GetService/GetServices call that used to be scattered through CreateAsync now
    // lives here in one place, feeding each provider its dependencies through a normal constructor.
    // Providers whose dependencies are absent gate themselves out via ShouldInclude, preserving the
    // pre-refactor "is not null" semantics exactly. Order matches the original registration order so
    // the resulting tool list is identical.
    private IReadOnlyList<ToolProviders.IToolProvider> BuildToolProviders(
        ISessionStore? sessionStore,
        IOptions<PlatformConfig>? platformConfig)
    {
        var conversationStore = _serviceProvider.GetService<IConversationStore>();
        return
        [
            new ToolProviders.CronToolProvider(
                _serviceProvider.GetService<ICronStore>(),
                _serviceProvider.GetService<CronScheduler>(),
                _serviceProvider.GetService<BotNexus.Agent.Providers.Core.Registry.ModelRegistry>(),
                _serviceProvider.GetService<BotNexus.Cron.Actions.ICommandCronAuthorizer>(),
                _serviceProvider.GetService<BotNexus.Cron.ICronAlertTargetResolver>(),
                conversationStore,
                _serviceProvider.GetService<IOptions<BotNexus.Cron.CronOptions>>()?.Value),
            new ToolProviders.SessionToolProvider(sessionStore),
            new ToolProviders.ConversationToolProvider(
                conversationStore,
                sessionStore,
                _serviceProvider.GetService<IConversationChangeNotifier>(),
                _serviceProvider.GetService<IInboundMessageOrchestrator>(),
                _serviceProvider.GetService<IConversationRouter>()),
            new ToolProviders.AskUserToolProvider(
                _serviceProvider.GetService<IAskUserResponseRegistry>(),
                conversationStore,
                sessionStore),
            new ToolProviders.DelayToolProvider(_serviceProvider.GetService<IOptions<DelayToolOptions>>()),
            new ToolProviders.DateTimeToolProvider(platformConfig),
            new ToolProviders.FileWatcherToolProvider(_serviceProvider.GetService<IOptions<FileWatcherToolOptions>>()),
            new ToolProviders.AgentFilesToolProvider(_serviceProvider.GetService<System.IO.Abstractions.IFileSystem>()),
            new ToolProviders.ModelProfileToolProvider(),
            new ToolProviders.SubAgentToolProvider(
                _serviceProvider.GetService<ISubAgentManager>(),
                _serviceProvider.GetService<IOptions<GatewayOptions>>(),
                conversationStore,
                sessionStore),
            new ToolProviders.AgentConverseToolProvider(
                _serviceProvider.GetService<IAgentExchangeService>(),
                sessionStore,
                _serviceProvider.GetService<IOptions<AgentExchangeOptions>>(),
                _serviceProvider.GetService<IAgentRegistry>(),
                _serviceProvider.GetService<IAgentSupervisor>()),
            new ToolProviders.FinishAgentExchangeToolProvider(sessionStore),
            new ToolProviders.ListAgentsToolProvider(
                _serviceProvider.GetService<IAgentRegistry>(),
                _serviceProvider.GetService<IOptions<AgentExchangeOptions>>()),
            new ToolProviders.ListLocationsToolProvider(
                _serviceProvider.GetService<IOptionsMonitor<PlatformConfig>>()),
            new ToolProviders.AgentManagementToolProvider(
                _serviceProvider.GetService<IAgentRegistry>(),
                _serviceProvider.GetService<IAgentConfigurationWriter>(),
                _serviceProvider.GetService<BotNexusHome>(),
                _serviceProvider.GetServices<IAgentChangeNotifier>(),
                _serviceProvider.GetService<IOptions<PlatformConfig>>(),
                _llmClient,
                _serviceProvider.GetService<IOptions<AgentSummaryOptions>>()),
            new ToolProviders.CanvasToolProvider(
                _serviceProvider.GetService<IConversationStore>(),
                _serviceProvider.GetServices<IAgentCanvasNotifier>(),
                _serviceProvider.GetService<IOptions<PlatformConfig>>()),
            new ToolProviders.TodoToolProvider(
                _serviceProvider.GetService<IConversationStore>(),
                _serviceProvider.GetServices<IAgentTodoNotifier>()),
        ];
    }

    private static BotNexus.Agent.Providers.Core.Models.ThinkingLevel? ParseAgentThinking(string? thinking)
    {
        if (string.IsNullOrWhiteSpace(thinking))
            return null;
        return AgentDescriptorValidator.TryParseThinking(thinking, out var level) ? level : null;
    }
    /// <summary>
    /// Resolves the central tool-output backstop budget (#3162) from gateway configuration.
    /// </summary>
    /// <remarks>
    /// An absent section means the platform default (backstop ON), because an unbounded tool result
    /// reaching the context window is precisely the condition #3162 exists to prevent -- "not
    /// configured" must not mean "unprotected". Zero is returned only when an operator explicitly
    /// disabled it, which <c>ToolOutputBudget.Apply</c> treats as a no-op.
    /// </remarks>
    internal static int ResolveMaxToolOutputBytes(ToolOutputBudgetConfig? config)
    {
        var effective = config ?? new ToolOutputBudgetConfig();
        return effective is { Enabled: true, MaxBytes: > 0 } ? effective.MaxBytes : 0;
    }

    private TimeSpan? ResolveToolTimeout(AgentDescriptor descriptor)
    {
        if (!descriptor.Metadata.TryGetValue("toolTimeoutSeconds", out var raw) || raw is null)
            return null;

        if (TryConvertPositiveSeconds(raw, out var seconds))
        {
            _logger.LogDebug("Applying tool timeout for '{AgentId}': {ToolTimeoutSeconds}s", descriptor.AgentId, seconds);
            return TimeSpan.FromSeconds(seconds);
        }

        _logger.LogWarning(
            "Ignoring invalid tool timeout metadata for '{AgentId}'. Expected positive seconds but got '{ToolTimeoutSecondsRaw}'.",
            descriptor.AgentId,
            raw);
        return null;
    }

    /// <summary>
    /// Builds the post-turn claim-auditor options (#1600) from gateway configuration. When the
    /// <c>gateway:claimAudit</c> section is absent the auditor is enabled in warn mode (matching
    /// the documented config defaults), so fabricated artifact claims are caught out of the box.
    /// Returns <see langword="null"/> only when the section explicitly disables the auditor, which
    /// turns it off entirely (no scan).
    /// </summary>
    private static BotNexus.Agent.Core.Diagnostics.ClaimAuditOptions? ResolveClaimAuditOptions(ClaimAuditConfig? config)
    {
        // Absent section => on-by-default (warn). Explicitly disabled => null (off).
        if (config is { Enabled: false })
        {
            return null;
        }

        var mode = string.Equals(config?.Mode, "block", StringComparison.OrdinalIgnoreCase)
            ? BotNexus.Agent.Core.Diagnostics.ClaimAuditMode.Block
            : BotNexus.Agent.Core.Diagnostics.ClaimAuditMode.Warn;

        return BotNexus.Agent.Core.Diagnostics.ClaimAuditOptions.CreateDefault() with { Enabled = true, Mode = mode };
    }

    private static bool TryConvertPositiveSeconds(object raw, out int seconds)
    {
        seconds = 0;
        var parsed = raw switch
        {
            int value => value,
            long value when value <= int.MaxValue => (int)value,
            double value when value <= int.MaxValue && value == Math.Truncate(value) => (int)value,
            string value when int.TryParse(value, out var parsedValue) => parsedValue,
            JsonElement { ValueKind: JsonValueKind.Number } jsonNumber when jsonNumber.TryGetInt32(out var parsedValue) => parsedValue,
            JsonElement { ValueKind: JsonValueKind.String } jsonString when int.TryParse(jsonString.GetString(), out var parsedValue) => parsedValue,
            _ => -1
        };

        if (parsed <= 0)
            return false;

        seconds = parsed;
        return true;
    }

    // #1706: build the conversation-level override layer for the resolver from the conversation
    // bound to this session. Returns default (all-null) when there is no conversation store, no
    // bound conversation, or the conversation carries no overrides - so the resolver falls through
    // to the agent layer. The bound conversation id is resolved via the caller-supplied memoised
    // delegate (shared with the tool wiring) so this does not add a second DB round-trip. The
    // thinking token is parsed back to the provider enum here; an unrecognised persisted token is
    // treated as unset rather than throwing, because the API boundary validates tokens before they
    // are stored.
    private async Task<ModelOverrideLayer> ResolveConversationOverrideLayerAsync(
        AgentDescriptor descriptor,
        Func<IConversationStore, Task<ConversationId?>> resolveConversationId,
        CancellationToken cancellationToken)
    {
        var conversationStore = _serviceProvider.GetService<IConversationStore>();
        if (conversationStore is null)
            return default;

        var conversationId = await resolveConversationId(conversationStore).ConfigureAwait(false);
        if (conversationId is not { } id)
            return default;

        var conversation = await conversationStore.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (conversation is null)
            return default;

        ThinkingLevel? thinking = null;
        if (!string.IsNullOrWhiteSpace(conversation.ThinkingOverride)
            && TryParseThinkingToken(conversation.ThinkingOverride, out var parsed))
            thinking = parsed;

        var modelOverride = string.IsNullOrWhiteSpace(conversation.ModelOverride)
            ? null
            : conversation.ModelOverride.Trim();
        if (modelOverride is not null && !AgentModelPermission.IsPermitted(descriptor, modelOverride))
        {
            _logger.LogWarning(
                "Ignoring forbidden conversation model override for agent '{AgentId}' conversation '{ConversationId}': {RequestedModel}",
                descriptor.AgentId,
                conversation.ConversationId,
                modelOverride);
            modelOverride = null;
        }

        return new ModelOverrideLayer(
            Model: modelOverride,
            Thinking: thinking,
            ContextWindow: conversation.ContextWindowOverride);
    }

    private static bool TryParseThinkingToken(string token, out ThinkingLevel level)
    {
        switch (token.Trim().ToLowerInvariant())
        {
            case "minimal": level = ThinkingLevel.Minimal; return true;
            case "low": level = ThinkingLevel.Low; return true;
            case "medium": level = ThinkingLevel.Medium; return true;
            case "high": level = ThinkingLevel.High; return true;
            case "xhigh": level = ThinkingLevel.ExtraHigh; return true;
            case "max": level = ThinkingLevel.Max; return true;
            default: level = default; return false;
        }
    }

    /// <summary>
    /// Applies the bound conversation's per-session tool overlay to the fully-assembled tool list
    /// (issue #2523), returning the narrowed list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns <paramref name="tools"/> unchanged whenever there is no conversation store, no bound
    /// conversation, no persisted overlay, or an unparseable one. That is deliberate: this overlay
    /// is a convenience lever for reducing blast radius, NOT the security boundary. The agent's
    /// configured tool set is the boundary, and it is what the overlay narrows from - so failing
    /// open here can only ever restore the agent's normal, already-authorised tool set.
    /// </para>
    /// <para>
    /// A refused widening is logged at warning: an operator who asked for a tool the agent does not
    /// have needs to see that the request was dropped rather than silently ignored.
    /// </para>
    /// </remarks>
    private async Task<List<IAgentTool>> ApplySessionToolOverrideAsync(
        List<IAgentTool> tools,
        Func<IConversationStore, Task<ConversationId?>> resolveConversationId,
        AgentId agentId,
        CancellationToken cancellationToken)
    {
        var conversationStore = _serviceProvider.GetService<IConversationStore>();
        if (conversationStore is null)
            return tools;

        var conversationId = await resolveConversationId(conversationStore).ConfigureAwait(false);
        if (conversationId is not { } id)
            return tools;

        var conversation = await conversationStore.GetAsync(id, cancellationToken).ConfigureAwait(false);
        var overrides = SessionToolOverride.FromJson(conversation?.ToolOverrideJson);
        if (overrides is null || !overrides.HasRestrictions)
            return tools;

        var policyProvider = _serviceProvider.GetService<DefaultToolPolicyProvider>();
        var resolution = SessionToolOverrideResolver.Resolve(
            [.. tools.Select(tool => tool.Name)],
            overrides,
            isPinned: policyProvider is null
                ? DefaultToolPolicyProvider.RuntimePinnedTools.Contains
                : policyProvider.IsPinned);

        if (resolution.RefusedTools.Count > 0)
        {
            _logger.LogWarning(
                "Session tool override for conversation '{ConversationId}' (agent '{AgentId}') requested {Count} tool(s) the agent does not have: {Refused}. " +
                "Refused - this overlay can only narrow the agent's configured tool set, never widen it. Edit the agent's toolIds to grant a tool.",
                id.Value, agentId.Value, resolution.RefusedTools.Count, string.Join(", ", resolution.RefusedTools));
        }

        if (!resolution.IsNarrowed && resolution.RefusedTools.Count == 0)
            return tools;

        var allowed = new HashSet<string>(resolution.Tools, StringComparer.OrdinalIgnoreCase);
        var narrowed = tools.Where(tool => allowed.Contains(tool.Name)).ToList();

        _logger.LogInformation(
            "Session tool override narrowed agent '{AgentId}' from {Before} to {After} tool(s) for conversation '{ConversationId}'.",
            agentId.Value, tools.Count, narrowed.Count, id.Value);

        return narrowed;
    }

    private static async Task<ConversationId?> ResolveConversationIdAsync(
        IConversationStore conversationStore,
        ISessionStore? sessionStore,
        AgentId agentId,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        if (sessionStore is not null)
        {
            var session = await sessionStore.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is not null && session.ConversationId.IsInitialized())
                return session.ConversationId;
        }

        var conversations = await conversationStore.ListAsync(agentId, cancellationToken).ConfigureAwait(false);
        return conversations.FirstOrDefault(conversation => conversation.ActiveSessionId == sessionId)?.ConversationId;
    }

    private List<AgentMessage> ConvertCompactedHistoryToAgentMessages(
        IReadOnlyList<SessionEntry> history, bool recoverInterruptedTools = false)
    {
        // Legacy rows lack the typed pairing evidence needed for safe provider replay.
        var visible = SessionContextProjector.ProjectForLiveContext(history)
            .Where(entry => entry.Role != MessageRole.Tool
                || entry.Kind == MessageKind.ToolStart || entry.Kind == MessageKind.ToolResult).ToArray();
        foreach (var entry in visible.Where(entry => entry.Role.Equals(MessageRole.Tool)))
        {
            if (string.IsNullOrEmpty(entry.ToolCallId))
                throw new InvalidOperationException("Retained typed tool evidence is missing its call identity.");
        }
        var spans = SessionContextProjector.GetToolCallSpans(visible);
        if (spans.Any(span => span.Ambiguous
            || (!recoverInterruptedTools && (span.StartIndex is null || span.ResultIndex is null))))
            throw new InvalidOperationException("Retained tool evidence contains an unfinished or orphaned call.");
        var unpairedResults = new HashSet<SessionEntry>(
            spans.Where(span => span.StartIndex is null && span.ResultIndex is not null)
                .Select(span => visible[span.ResultIndex.GetValueOrDefault()]),
            ReferenceEqualityComparer.Instance);
        if (unpairedResults.Count > 0)
        {
            _logger.LogWarning(
                "Restoring {Count} unpaired retained tool result(s) as host-attributed evidence without fabricating calls or replaying tools.",
                unpairedResults.Count);
        }
        var results = new Dictionary<SessionEntry, SessionEntry>(ReferenceEqualityComparer.Instance);
        foreach (var span in spans)
            if (span.StartIndex is { } start && span.ResultIndex is { } end)
                results.Add(visible[start], visible[end]);

        var messages = new List<AgentMessage>();
        foreach (var entry in visible)
        {
            if (entry.Role.Equals(MessageRole.Tool))
            {
                if (unpairedResults.Contains(entry))
                {
                    messages.Add(new AssistantAgentMessage(
                        SessionContextProjector.CreateUnpairedToolResultRecovery(entry).Content));
                    continue;
                }
                if (entry.Kind != MessageKind.ToolStart)
                    continue;
                if (entry.ToolCallId is not { } id || string.IsNullOrWhiteSpace(entry.ToolName) || entry.ToolArgs is null)
                    throw new InvalidOperationException("Retained tool evidence is missing its name or arguments.");
                var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(entry.ToolArgs)
                    ?? throw new InvalidOperationException($"Retained tool arguments are null for '{id}'.");
                if (!results.TryGetValue(entry, out var result))
                {
                    // A cold handle cannot finish the old process's call. Keep its actual
                    // arguments and unknown outcome without fabricating a provider tool result.
                    messages.Add(new AssistantAgentMessage(
                        $"Interrupted tool call '{entry.ToolName}' (id '{id}') has an unknown outcome; " +
                        "no result was recorded. Inspect existing evidence before repeating side effects. " +
                        $"Arguments: {entry.ToolArgs}"));
                    continue;
                }

                // Typed audit rows preserve the observed call and result, but not the original
                // assistant batch. Replay complete exchanges rather than orphaned tool results.
                messages.Add(new AssistantAgentMessage(
                    "", [new ToolCallContent(id, entry.ToolName, args)], FinishReason: StopReason.ToolUse));
                messages.Add(new ToolResultAgentMessage(
                    id, entry.ToolName,
                    new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, result.Content)]),
                    IsError: result.ToolIsError));
            }
            else if (SessionContextProjector.IsVisibleOnResume(entry) &&
                     ConvertSessionEntryToAgentMessage(entry) is { } message)
            {
                messages.Add(message);
            }
        }
        return messages;
    }

    // Compaction-summary System entries are folded into the system prompt on resume
    // (see CreateAsync); they are not materialised into the timeline because the
    // default converter drops list-level System messages. Any other System entry is
    // excluded too -- the converter would discard it anyway -- to avoid a phantom
    // injected-count. Returns null for entries that must not appear in the message list.
    private static AgentMessage? ConvertSessionEntryToAgentMessage(SessionEntry entry)
    {
        return entry.Role.Value switch
        {
            "user" => new AgentCoreUserMessage(entry.Content),
            "assistant" => new AssistantAgentMessage(entry.Content),
            "system" => null,
            "tool" => new ToolResultAgentMessage(
                entry.ToolCallId ?? string.Empty,
                entry.ToolName ?? "tool",
                new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, entry.Content)])),
            _ => new AgentCoreUserMessage(entry.Content)
        };
    }

}

/// <summary>
/// Agent handle that wraps an in-process <see cref="BotNexus.Agent.Core.Agent"/> instance.
/// </summary>
internal sealed class InProcessAgentHandle : IAgentHandle, IHealthCheckable, IAgentHandleInspector
{
    private readonly BotNexus.Agent.Core.Agent _agent;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<object> _disposableResources;
    private readonly IReadOnlyDictionary<string, IAgentTool> _toolsByName;

    // Liveness: the handle is the single choke point through which every agent
    // execution flows — interactive StreamAsync turns AND blocking PromptAsync
    // runs (cron, soul, heartbeat, sub-agents). Recording activity here means the
    // watchdog's "no activity" window reflects genuine in-flight work regardless
    // of entry path, instead of only the arrival of a new inbound message at
    // GatewayHost.ProcessAsync. Optional so unit tests can construct the handle
    // without the gateway DI graph. (#1320)
    private readonly IActivityTracker? _activityTracker;

    // #3091: the resolved context window for this run, or null when it could not be established.
    // Never defaulted to a literal - see ContextWindowResolver.
    private readonly int? _contextWindowTokens;
    private readonly ContextBudgetDiagnostics? _contextBudget;
    private readonly ActiveProviderSnapshotState? _activeSnapshot;
    private string? _renderedSystemContext;

    /// <summary>
    /// The fail-closed tool-audit write-ahead this handle's run writes through (#2615). The handle
    /// is the single choke point every execution path crosses, so it is also the only place that
    /// can observe a run unwinding and close out the calls that started and never reported a
    /// result. Optional so unit tests can construct the handle without the gateway DI graph.
    /// </summary>
    private readonly ToolAuditWriteAhead? _toolWriteAhead;
    private readonly IDisposable? _disposableRunAudit;
    private readonly IDisposable _disposableTurnPersistenceReset;
    internal StreamingTurnPersistenceBoundary TurnPersistenceBoundary { get; }

    /// <summary>
    /// The THIRD deliberate-cancellation source (#3384): signalled when the gateway itself destroys
    /// this handle via <see cref="IAgentSupervisor.StopAsync"/> - abandoned-turn recovery (#790) and
    /// the system-prompt-refresh stop both take that path, and both land here as
    /// <see cref="DisposeAsync"/>.
    /// </summary>
    /// <remarks>
    /// The #3230 guard consults the caller's turn token and the linked prompt source. Both describe
    /// the SAME thing - the caller's turn - so a supervisor stop, which originates OUTSIDE the
    /// streaming call, trips neither: the orderly teardown fell through to the general catch and was
    /// logged as two <c>[ERR]</c> records plus a synthetic <c>Internal streaming error</c> pushed at
    /// the client while the platform was successfully recovering.
    /// <para>
    /// This is deliberately a third TERM in the existing predicate, not a fourth catch clause: the
    /// classification stays expressed once, so a future cancellation source joins the same seam
    /// (#3384 AC6) and the two teardown gates can never silently disagree.
    /// </para>
    /// </remarks>
    private readonly CancellationTokenSource _deliberateStop = new();

    /// <summary>
    /// True once the gateway has deliberately torn this handle down. The streaming guard ANDs this
    /// with the exception being cancellation-shaped, so it is a NARROWING of the fault path, never a
    /// blanket swallow: an <see cref="OperationCanceledException"/> raised while no source is
    /// signalled remains a genuine fault with its Error log, client error event and faulted channel.
    /// </summary>
    internal bool IsDeliberatelyStopped => _deliberateStop.IsCancellationRequested;

    public InProcessAgentHandle(
        BotNexus.Agent.Core.Agent agent,
        AgentId agentId,
        SessionId sessionId,
        ILogger logger,
        IReadOnlyList<IAgentTool>? tools = null,
        IReadOnlyList<object>? resourcesToDispose = null,
        IActivityTracker? activityTracker = null,
        ToolAuditWriteAhead? toolWriteAhead = null,
        int? contextWindowTokens = null,
        ContextBudgetDiagnostics? contextBudget = null,
        IAgentRunEvidenceStore? agentRunEvidenceStore = null,
        ActiveProviderSnapshotState? activeSnapshot = null)
        : this(
            agent,
            agentId,
            sessionId,
            logger,
            new StreamingTurnPersistenceBoundary(),
            tools,
            resourcesToDispose,
            activityTracker,
            toolWriteAhead,
            contextWindowTokens,
            contextBudget,
            agentRunEvidenceStore,
            activeSnapshot)
    {
    }

    internal InProcessAgentHandle(
        BotNexus.Agent.Core.Agent agent,
        AgentId agentId,
        SessionId sessionId,
        ILogger logger,
        StreamingTurnPersistenceBoundary turnPersistenceBoundary,
        IReadOnlyList<IAgentTool>? tools = null,
        IReadOnlyList<object>? resourcesToDispose = null,
        IActivityTracker? activityTracker = null,
        ToolAuditWriteAhead? toolWriteAhead = null,
        int? contextWindowTokens = null,
        ContextBudgetDiagnostics? contextBudget = null,
        IAgentRunEvidenceStore? agentRunEvidenceStore = null,
        ActiveProviderSnapshotState? activeSnapshot = null)
    {
        _activeSnapshot = activeSnapshot;
        _agent = agent;
        if (activeSnapshot is not null)
        {
            var subscription = agent.Subscribe((evt, _) =>
            {
                if (evt is AgentStartEvent) activeSnapshot.Clear();
                return Task.CompletedTask;
            });
            resourcesToDispose = [.. resourcesToDispose ?? [], subscription];
        }
        AgentId = agentId;
        SessionId = sessionId;
        _logger = logger;
        _activityTracker = activityTracker;
        _contextBudget = contextBudget;
        _contextWindowTokens = contextBudget is null ? contextWindowTokens : contextBudget.EffectiveWorkingBudgetTokens;
        _toolWriteAhead = toolWriteAhead;
        TurnPersistenceBoundary = turnPersistenceBoundary;
        _disposableTurnPersistenceReset = agent.Subscribe((evt, _) =>
        {
            if (evt is AgentStartEvent)
            {
                TurnPersistenceBoundary.BeginRun();
            }
            return Task.CompletedTask;
        });
        if (toolWriteAhead is not null || agentRunEvidenceStore is not null)
        {
            DateTimeOffset startedAt = default;
            var completedResults = 0;
            var incomplete = 0;
            _disposableRunAudit = agent.Subscribe(async (evt, _) =>
            {
                if (evt is AgentStartEvent)
                {
                    startedAt = evt.Timestamp;
                    Interlocked.Exchange(ref completedResults, 0);
                    Interlocked.Exchange(ref incomplete, 0);
                    toolWriteAhead?.BeginRun(ToDomainRunId(evt.AgentRunId));
                }
                else if (evt is ToolExecutionEndEvent toolEnd)
                {
                    if (toolEnd.Result.IsIncomplete) Interlocked.Exchange(ref incomplete, 1);
                    else Interlocked.Increment(ref completedResults);
                }
                else if (evt is AgentEndEvent && toolWriteAhead is not null)
                    await toolWriteAhead.RecordInterruptedAsync(CancellationToken.None).ConfigureAwait(false);

                if (agentRunEvidenceStore is null || ToDomainRunId(evt.AgentRunId) is not { } runId)
                    return;
                AgentRunEvidence? evidence = evt switch
                {
                    AgentStartEvent => new(runId, startedAt, null, "Running", null, []),
                    AgentEndEvent end => new(runId, startedAt, end.Timestamp,
                        end.Completion?.Status.ToString() ?? "Unknown",
                        Volatile.Read(ref incomplete) == 0 && (end.Completion?.Status is RunCompletionStatus.Completed or RunCompletionStatus.Parked)
                            ? Volatile.Read(ref completedResults) : null,
                        end.Completion is { } completion ? ProjectCompletion(completion).GuardObservations : []),
                    _ => null
                };
                if (evidence is null) return;
                try
                {
                    // The subscriber is awaited before tools and before prompt return. Terminal persistence
                    // must not inherit the cancelled run token. Failed persistence leaves an unknown sample.
                    await agentRunEvidenceStore.RecordAgentRunAsync(SessionId, evidence, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Agent-run evidence persistence failed for session {SessionId}, run {AgentRunId}", SessionId, runId);
                    throw;
                }
            });
        }
        _disposableResources = (tools ?? [])
            .Where(static tool => tool is IAsyncDisposable || tool is IDisposable)
            .Cast<object>()
            .Concat(_disposableRunAudit is null ? [] : new object[] { _disposableRunAudit })
            .Concat([_disposableTurnPersistenceReset])
            .Concat((resourcesToDispose ?? [])
                .Where(static resource => resource is IAsyncDisposable || resource is IDisposable))
            .Distinct(ReferenceEqualityComparer.Instance)
            .ToList();
        _toolsByName = (tools ?? [])
            .GroupBy(static tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public AgentId AgentId { get; }

    /// <summary>
    /// The system prompt that was rendered and injected into the agent at creation time.
    /// Populated by <see cref="InProcessIsolationStrategy.CreateAsync"/> immediately after
    /// <see cref="IContextBuilder.BuildSystemContextAsync"/> returns so that the supervisor
    /// can stamp <see cref="GatewaySession.LastRenderedSystemContext"/> without round-tripping
    /// through the isolation strategy contract.
    /// </summary>
    internal string? RenderedSystemContext
    {
        get => _activeSnapshot is null ? _renderedSystemContext : _activeSnapshot.Current?.Prompt;
        set => _renderedSystemContext = value;
    }

    /// <inheritdoc />
    public SessionId SessionId { get; }

    /// <inheritdoc />
    public bool IsRunning => _agent.Status == AgentStatus.Running;

    /// <inheritdoc />
    public IDisposable? TryReserveMaintenance() => _agent.TryReserveMaintenance();

    /// <inheritdoc />
    public IAgentHandle? GetHandle(AgentId agentId, SessionId sessionId)
        => string.Equals(AgentId.Value, agentId.Value, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(SessionId.Value, sessionId.Value, StringComparison.OrdinalIgnoreCase)
            ? this
            : null;

    /// <inheritdoc />
    public IAgentTool? ResolveTool(AgentId agentId, SessionId sessionId, string toolName)
    {
        if (!string.Equals(AgentId.Value, agentId.Value, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(SessionId.Value, sessionId.Value, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        return _toolsByName.TryGetValue(toolName, out var tool) ? tool : null;
    }

    /// <inheritdoc />
    public int? GetContextWindowTokens() => _activeSnapshot is null
        ? _contextWindowTokens : _activeSnapshot.Current?.Budget.EffectiveWorkingBudgetTokens;

    /// <inheritdoc />
    public ContextBudgetDiagnostics? GetContextBudgetDiagnostics() => _activeSnapshot is null
        ? _contextBudget : _activeSnapshot.Current?.Budget;

    /// <inheritdoc />
    public ContextDiagnostics? GetContextDiagnostics()
    {
        var state = _agent.State;
        var systemContextChars = state.SystemContext?.Length ?? 0;
        var toolDefinitions = new List<ToolDiagInfo>(state.Tools.Count);
        var toolDefinitionChars = 0;
        var toolDefinitionUnits = 0L;
        foreach (var tool in state.Tools)
        {
            var definition = tool.Definition;
            var schema = definition.Parameters.GetRawText();
            toolDefinitions.Add(new ToolDiagInfo(tool.Name, definition.Description, schema.Length));
            toolDefinitionChars += tool.Name.Length + (definition.Description?.Length ?? 0) + schema.Length;
            // JSON syntax is ASCII, but schema descriptions and property names need not be.
            toolDefinitionUnits += TokenEstimator.WeightedCharUnits(tool.Name)
                + TokenEstimator.WeightedCharUnits(definition.Description)
                + TokenEstimator.WeightedCharUnits(schema);
        }
        var historyEntries = state.Messages.Count;

        var userAssistantChars = state.Messages.Sum(static message => message switch
        {
            AgentCoreUserMessage user => user.Content?.Length ?? 0,
            AssistantAgentMessage assistant => assistant.Content?.Length ?? 0,
            SystemAgentMessage system => system.Content?.Length ?? 0,
            SubAgentCompletionMessage subAgent => subAgent.Content?.Length ?? 0,
            _ => 0
        });

        // #3655: the TOKEN figures below are script-weighted through the shared estimator, so a CJK
        // transcript is not reported at a quarter of its real cost. The CHARACTER figures beside
        // them stay raw - they are a different unit and the report shows both.
        var userAssistantUnits = state.Messages.Sum(static message => message switch
        {
            AgentCoreUserMessage user => TokenEstimator.WeightedCharUnits(user.Content),
            AssistantAgentMessage assistant => TokenEstimator.WeightedCharUnits(assistant.Content),
            SystemAgentMessage system => TokenEstimator.WeightedCharUnits(system.Content),
            SubAgentCompletionMessage subAgent => TokenEstimator.WeightedCharUnits(subAgent.Content),
            _ => 0L
        });

        var toolResultChars = state.Messages.Sum(static message => message switch
        {
            ToolResultAgentMessage tool => tool.Result.Content.Sum(static c => c.Value?.Length ?? 0),
            _ => 0
        });

        var toolResultUnits = state.Messages.Sum(static message => message switch
        {
            ToolResultAgentMessage tool => tool.Result.Content.Sum(static c => TokenEstimator.WeightedCharUnits(c.Value)),
            _ => 0L
        });

        var systemContextUnits = TokenEstimator.WeightedCharUnits(state.SystemContext);
        var historyChars = userAssistantChars + toolResultChars;
        var historyUnits = userAssistantUnits + toolResultUnits;
        // Embedded skills stay in their enclosing prompt/history category: no separate attribution
        // or second charge. Convert summed units once for each subtotal and once for the total;
        // independent truncation means the displayed integer subtotals need not sum exactly.
        var totalUnits = systemContextUnits + toolDefinitionUnits + historyUnits;
        var estimatedTokens = TokenEstimator.TokensFromUnits(totalUnits);

        return new ContextDiagnostics
        {
            SystemContextChars = systemContextChars,
            SystemContextTokens = TokenEstimator.TokensFromUnits(systemContextUnits),
            ToolCount = state.Tools.Count,
            ToolDefinitionChars = toolDefinitionChars,
            ToolDefinitionTokens = TokenEstimator.TokensFromUnits(toolDefinitionUnits),
            Tools = toolDefinitions,
            HistoryEntryCount = historyEntries,
            HistoryChars = historyChars,
            HistoryTokens = TokenEstimator.TokensFromUnits(historyUnits),
            UserAssistantChars = userAssistantChars,
            UserAssistantTokens = TokenEstimator.TokensFromUnits(userAssistantUnits),
            ToolResultChars = toolResultChars,
            ToolResultTokens = TokenEstimator.TokensFromUnits(toolResultUnits),
            TotalEstimatedTokens = estimatedTokens,
            SystemContext = state.SystemContext
        };
    }

    /// <inheritdoc />
    public async Task<AgentResponse> PromptAsync(string message, CancellationToken cancellationToken = default)
    {
        using var activity = AgentDiagnostics.Source.StartActivity("agent.prompt", ActivityKind.Internal);
        activity?.SetTag("botnexus.agent.id", AgentId);
        activity?.SetTag("botnexus.session.id", SessionId);
        activity?.SetTag("botnexus.correlation.id", System.Diagnostics.Activity.Current?.TraceId.ToString());
        // Liveness: blocking prompt path (cron / soul / heartbeat) bypasses the
        // streaming dispatcher, so record at entry to keep the watchdog honest. (#1320)
        _activityTracker?.RecordActivity();
        try
        {
            var messages = await _agent.PromptAsync(message, cancellationToken);
            var response = CompleteBlockingRun(messages);

            activity?.SetStatus(ActivityStatusCode.Ok);
            return response;
        }
        catch (OperationCanceledException oce)
        {
            activity?.SetStatus(ActivityStatusCode.Error, oce.Message);
            // Core returns admitted interruptions as run snapshots. A thrown cancellation is
            // before admission: do not read history or close tools belonging to another active run.
            throw new AgentPromptInterruptedException(BuildResponse([], null),
                cancellationToken.IsCancellationRequested ? cancellationToken : oce.CancellationToken);
        }
        catch (Exception ex) when (ex is not AgentPromptInterruptedException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<AgentResponse> PromptWithoutToolsAsync(string message, CancellationToken cancellationToken = default)
    {
        using var activity = AgentDiagnostics.Source.StartActivity("agent.finalize", ActivityKind.Internal);
        activity?.SetTag("botnexus.agent.id", AgentId);
        activity?.SetTag("botnexus.session.id", SessionId);
        _activityTracker?.RecordActivity();
        try
        {
            var messages = await _agent.PromptWithoutToolsAsync(message, cancellationToken);
            var response = CompleteBlockingRun(messages);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return response;
        }
        catch (OperationCanceledException oce)
        {
            activity?.SetStatus(ActivityStatusCode.Error, oce.Message);
            throw new AgentPromptInterruptedException(BuildResponse([], null),
                cancellationToken.IsCancellationRequested ? cancellationToken : oce.CancellationToken);
        }
        catch (Exception ex) when (ex is not AgentPromptInterruptedException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<AgentResponse> PromptAsync(AgentUserMessage message, CancellationToken cancellationToken = default)
    {
        using var activity = AgentDiagnostics.Source.StartActivity("agent.prompt", ActivityKind.Internal);
        activity?.SetTag("botnexus.agent.id", AgentId);
        activity?.SetTag("botnexus.session.id", SessionId);
        activity?.SetTag("botnexus.correlation.id", System.Diagnostics.Activity.Current?.TraceId.ToString());
        // Liveness: blocking prompt path (cron / soul / heartbeat) bypasses the
        // streaming dispatcher, so record at entry to keep the watchdog honest. (#1320)
        _activityTracker?.RecordActivity();
        try
        {
            var messages = await _agent.PromptAsync(message.ToCore(), cancellationToken);
            var response = CompleteBlockingRun(messages);

            activity?.SetStatus(ActivityStatusCode.Ok);
            return response;
        }
        catch (OperationCanceledException oce)
        {
            activity?.SetStatus(ActivityStatusCode.Error, oce.Message);
            throw new AgentPromptInterruptedException(BuildResponse([], null),
                cancellationToken.IsCancellationRequested ? cancellationToken : oce.CancellationToken);
        }
        catch (Exception ex) when (ex is not AgentPromptInterruptedException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<AgentResponse> PromptWhenAvailableAsync(
        AgentUserMessage message,
        Func<Task> onStartedAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(onStartedAsync);
        using var activity = AgentDiagnostics.Source.StartActivity("agent.prompt", ActivityKind.Internal);
        activity?.SetTag("botnexus.agent.id", AgentId);
        activity?.SetTag("botnexus.session.id", SessionId);
        activity?.SetTag("botnexus.correlation.id", System.Diagnostics.Activity.Current?.TraceId.ToString());
        _activityTracker?.RecordActivity();
        try
        {
            var messages = await _agent.PromptWhenAvailableAsync(
                message.ToCore(), onStartedAsync, cancellationToken);
            var response = CompleteBlockingRun(messages);
            // Preserve producer-owned late cancellation without re-reading mutable agent state
            // or closing a queued successor's audit. AgentEnd has already settled this run.
            if (cancellationToken.IsCancellationRequested)
                throw new AgentPromptInterruptedException(response, cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return response;
        }
        catch (OperationCanceledException oce)
        {
            activity?.SetStatus(ActivityStatusCode.Error, oce.Message);
            throw new AgentPromptInterruptedException(BuildResponse([], null),
                cancellationToken.IsCancellationRequested ? cancellationToken : oce.CancellationToken);
        }
        catch (Exception ex) when (ex is not AgentPromptInterruptedException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Projects the messages a completed blocking run produced into a gateway <see cref="AgentResponse"/>,
    /// carrying full tool-call metadata (id, name, arguments, result content, error) so a blocking caller
    /// such as the cron trigger can persist a tool timeline with parity to the interactive streaming path
    /// (issue #2118). Tool calls are surfaced in execution order.
    /// </summary>
    internal AgentResponse CompleteBlockingRun(IReadOnlyList<AgentMessage> messages)
    {
        var run = messages as AgentRunMessages;
        var response = BuildResponse(messages, run?.Completion);
        if (run?.Completion?.Status == RunCompletionStatus.Cancelled)
        {
            // Awaited AgentEnd subscribers closed this run before core released its slot.
            // A queued run may now own the mutable write-ahead; never close it here.
            // Mutation seam: RemoveInterruptedPartialPropagation replaces the next throw with return response.
            throw new AgentPromptInterruptedException(response, run.CancellationToken);
        }
        return response;
    }

    internal static AgentResponse BuildResponse(
        IReadOnlyList<AgentMessage> messages,
        RunCompletionResult? completion)
    {
        var run = messages as AgentRunMessages;
        var runId = ToDomainRunId(run?.AgentRunId);
        messages = run?.EvidenceMessages ?? messages;
        if (completion?.Status == RunCompletionStatus.Cancelled && run?.SyntheticTerminalMessage is { } synthetic)
            messages = messages.Where(message => !ReferenceEquals(message, synthetic)).ToArray();
        var lastAssistant = messages.OfType<AssistantAgentMessage>().LastOrDefault();
        var lastUsage = lastAssistant?.Usage;
        return new AgentResponse
        {
            AgentRunId = runId,
            Content = lastAssistant?.Content ?? string.Empty,
            Usage = lastUsage is { } u ? new AgentResponseUsage(u.InputTokens, u.OutputTokens, u.CacheRead, u.CacheWrite) : null,
            RunUsage = AggregateRunUsage(messages),
            TurnCount = messages.OfType<AssistantAgentMessage>().Count(),
            ToolCalls = BuildToolCalls(messages, run?.PendingToolCalls).Select(call => call with { AgentRunId = runId }).ToArray(),
            // #3565: the blocking boundary now carries the terminal message's provider error, so a
            // sub-agent run that ended on a rejected turn is distinguishable from one that merely
            // said little. Gated strictly on StopReason.Error for the same reason MapTurnError is:
            // an aborted turn also carries an ErrorMessage, and keying on a non-empty message alone
            // would promote every ordinary cancellation into a fault.
            TerminalError = DescribeTerminalError(lastAssistant),
            Completion = completion is null ? null : ProjectCompletion(completion)
        };
    }

    private static RunCompletionSignal ProjectCompletion(RunCompletionResult completion)
        => new(
            completion.Status.ToString(),
            completion.OpenItemIds,
            completion.StopReason?.ToString(),
            completion.Detail,
            completion.Evidence,
            completion.ContinuationOwner,
            completion.WakeCondition,
            completion.ContinuationAttempts)
        {
            ToolResultBudget = completion.ToolResultBudget is { } budget
                ? new ToolResultBudgetSignal(budget.Limit, budget.ExecutedResults, budget.Overshoot)
                : null,
            GuardObservations = GuardEvidenceSanitizer.Sanitize(completion.GuardObservations.Select(g => new BotNexus.Gateway.Abstractions.Models.GuardObservation(
                g.GuardKind, g.ConsecutiveCount, g.TotalResults, g.WarningThreshold, g.StopThreshold,
                g.AbsoluteLimitReached, g.Disposition, g.EvidenceReferences)).ToArray())
        };

    private static BotNexus.Domain.Primitives.AgentRunId? ToDomainRunId(BotNexus.Agent.Core.Types.AgentRunId? id)
        => id is { } value ? BotNexus.Domain.Primitives.AgentRunId.From(value.Value) : null;

    /// <summary>
    /// Returns the provider error to report for a run's terminal assistant message, or
    /// <see langword="null"/> when the message did not end in a provider error (#3565).
    /// </summary>
    /// <remarks>
    /// A provider that errors without detail still yields a non-null string: the presence of the
    /// error is the load-bearing signal, and collapsing a detail-free failure to <c>null</c> would
    /// make it indistinguishable from a clean run - the exact conflation #3565 exists to remove.
    /// </remarks>
    internal static string? DescribeTerminalError(AssistantAgentMessage? lastAssistant)
    {
        if (lastAssistant is not { FinishReason: StopReason.Error })
            return null;

        return string.IsNullOrWhiteSpace(lastAssistant.ErrorMessage)
            ? "The provider ended the turn with an error but supplied no detail."
            : lastAssistant.ErrorMessage;
    }

    /// <summary>
    /// #2641: sums provider-reported usage across every assistant message in a run so a blocking
    /// caller (cron) can record what the whole run cost, not just its final turn.
    /// </summary>
    /// <remarks>
    /// Returns <c>null</c> - not a zeroed usage - when no assistant message carried usage at all.
    /// A zero here would reach <c>cron_runs.prompt_tokens</c> as a measured zero and present an
    /// unmeasured run as a free one, which is the single most misleading value this feature can
    /// produce. Only messages that actually reported usage contribute.
    /// </remarks>
    internal static AgentResponseUsage? AggregateRunUsage(IReadOnlyList<AgentMessage> messages)
    {
        long input = 0;
        long output = 0;
        var measured = false;

        foreach (var assistant in messages.OfType<AssistantAgentMessage>())
        {
            if (assistant.Usage is not { } usage)
                continue;

            if (usage.InputTokens is null && usage.OutputTokens is null
                && usage.CacheRead is null && usage.CacheWrite is null)
            {
                continue;
            }

            measured = true;

            // Cache reads/writes are part of the prompt the model actually saw and are billed, so
            // they are folded into the prompt side - the same total ProviderTokenUsageRecorder
            // resolves. Omitting them would under-report cache-heavy providers by most of the
            // prompt.
            input += (usage.InputTokens ?? 0) + (usage.CacheRead ?? 0) + (usage.CacheWrite ?? 0);
            output += usage.OutputTokens ?? 0;
        }

        if (!measured)
            return null;

        return new AgentResponseUsage(
            InputTokens: input > int.MaxValue ? int.MaxValue : (int)input,
            OutputTokens: output > int.MaxValue ? int.MaxValue : (int)output);
    }

    /// <summary>
    /// Correlates the assistant tool-call requests (which carry arguments) with the tool-result messages
    /// (which carry result content and error state) in a run timeline, producing one
    /// <see cref="AgentToolCallInfo"/> per requested call in execution order. A missing result is
    /// incomplete: pending IDs prove a start, but absent IDs cannot distinguish an unstarted sibling
    /// from unknown completion. Neither is evidence of success. Shared by the completed and interrupted paths
    /// so both persist the same tool-timeline shape (issue #2118).
    /// </summary>
    internal static IReadOnlyList<AgentToolCallInfo> BuildToolCalls(
        IReadOnlyList<AgentMessage> messages,
        IReadOnlySet<string>? pendingToolCallIds)
    {
        // Result rows are keyed by tool call id; first result wins for a given id.
        var resultsById = new Dictionary<string, ToolResultAgentMessage>(StringComparer.Ordinal);
        foreach (var result in messages.OfType<ToolResultAgentMessage>())
        {
            resultsById.TryAdd(result.ToolCallId, result);
        }

        var toolCalls = new List<AgentToolCallInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Walk the timeline in order. Assistant messages carry the tool-call requests (with the
        // arguments the model supplied); each request is matched to its result to form a full row.
        foreach (var message in messages)
        {
            if (message is not AssistantAgentMessage assistant || assistant.ToolCalls is null)
                continue;

            foreach (var call in assistant.ToolCalls)
            {
                if (!seen.Add(call.Id))
                    continue;

                var arguments = call.Arguments is { Count: > 0 }
                    ? JsonSerializer.Serialize(call.Arguments)
                    : null;

                if (resultsById.TryGetValue(call.Id, out var result))
                {
                    toolCalls.Add(new AgentToolCallInfo(
                        call.Id,
                        call.Name,
                        result.IsError,
                        arguments,
                        AgentToolResultText.Extract(result.Result),
                        IsIncomplete: result.Result.IsIncomplete));
                }
                else
                {
                    // No result row: the call is either still in-flight at cancellation (pending) or
                    // otherwise never completed. Either way it is an incomplete/interrupted call.
                    const bool incomplete = true;
                    toolCalls.Add(new AgentToolCallInfo(
                        call.Id,
                        call.Name,
                        IsError: incomplete,
                        arguments,
                        ResultContent: null,
                        IsIncomplete: incomplete));
                }
            }
        }

        // Defensive: surface any orphan result whose request was never captured on an assistant
        // message (should not happen in normal runs, but keeps the timeline lossless).
        foreach (var result in messages.OfType<ToolResultAgentMessage>())
        {
            if (seen.Add(result.ToolCallId))
            {
                toolCalls.Add(new AgentToolCallInfo(
                    result.ToolCallId,
                    result.ToolName,
                    result.IsError,
                    Arguments: null,
                    AgentToolResultText.Extract(result.Result),
                    IsIncomplete: result.Result.IsIncomplete));
            }
        }

        return toolCalls;
    }

    /// <summary>
    /// Projects a blocking-run timeline into the shared <see cref="ToolInvocationRecord"/> shape
    /// (issue #2613). One record per requested call, in execution order, with contiguous
    /// <see cref="ToolInvocationRecord.OrderIndex"/> values, the arguments the model supplied, the
    /// result content and error state, and the start/completion timestamps carried by the timeline
    /// messages. A call whose id has no result row was interrupted mid-flight and is emitted as an
    /// incomplete record with its arguments intact and no completion timestamp.
    /// </summary>
    /// <remarks>
    /// This is the blocking-path half of the #2613 parity pair; the streaming half lives in
    /// <see cref="BotNexus.Gateway.Streaming.StreamingSessionHelper"/>. Both project into the SAME
    /// record type through the SAME <see cref="ToolInvocationRecordPolicy"/>, which is what makes
    /// the two boundaries observably equivalent rather than merely similar.
    /// </remarks>
    /// <param name="messages">The run timeline (assistant tool-call requests plus tool results).</param>
    /// <param name="pendingToolCallIds">Ids still in flight at interruption, or null.</param>
    /// <param name="policy">Redaction/truncation policy; defaults to <see cref="ToolInvocationRecordPolicy.Default"/>.</param>
    /// <returns>The ordered tool invocation records for the run.</returns>
    internal static IReadOnlyList<ToolInvocationRecord> BuildToolInvocations(
        IEnumerable<AgentMessage> messages,
        ISet<string>? pendingToolCallIds,
        ToolInvocationRecordPolicy? policy = null)
    {
        policy ??= ToolInvocationRecordPolicy.Default;
        var timeline = messages as IReadOnlyList<AgentMessage> ?? messages.ToList();

        // Result rows are keyed by tool call id; first result wins for a given id.
        var resultsById = new Dictionary<string, ToolResultAgentMessage>(StringComparer.Ordinal);
        foreach (var result in timeline.OfType<ToolResultAgentMessage>())
        {
            resultsById.TryAdd(result.ToolCallId, result);
        }

        var records = new List<ToolInvocationRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var message in timeline)
        {
            if (message is not AssistantAgentMessage assistant || assistant.ToolCalls is null)
                continue;

            foreach (var call in assistant.ToolCalls)
            {
                if (!seen.Add(call.Id))
                    continue;

                var arguments = call.Arguments is { Count: > 0 }
                    ? JsonSerializer.Serialize(call.Arguments)
                    : null;

                if (resultsById.TryGetValue(call.Id, out var result))
                {
                    records.Add(policy.Create(
                        orderIndex: records.Count,
                        toolCallId: call.Id,
                        toolName: call.Name,
                        rawArguments: arguments,
                        rawResultContent: AgentToolResultText.Extract(result.Result),
                        isError: result.IsError,
                        isIncomplete: result.Result.IsIncomplete,
                        startedAt: assistant.Timestamp,
                        completedAt: result.Result.IsIncomplete ? null : result.Timestamp ?? assistant.Timestamp));
                }
                else
                {
                    // No result row: the call was either still in flight at cancellation or never
                    // completed. Either way it is an incomplete/interrupted call.
                    const bool incomplete = true;
                    records.Add(policy.Create(
                        orderIndex: records.Count,
                        toolCallId: call.Id,
                        toolName: call.Name,
                        rawArguments: arguments,
                        rawResultContent: null,
                        isError: incomplete,
                        isIncomplete: incomplete,
                        startedAt: assistant.Timestamp,
                        completedAt: null));
                }
            }
        }

        // Defensive: surface any orphan result whose request never appeared on an assistant
        // message, so the timeline stays lossless.
        foreach (var result in timeline.OfType<ToolResultAgentMessage>())
        {
            if (seen.Add(result.ToolCallId))
            {
                records.Add(policy.Create(
                    orderIndex: records.Count,
                    toolCallId: result.ToolCallId,
                    toolName: result.ToolName,
                    rawArguments: null,
                    rawResultContent: AgentToolResultText.Extract(result.Result),
                    isError: result.IsError,
                    isIncomplete: result.Result.IsIncomplete,
                    startedAt: result.Timestamp,
                    completedAt: result.Result.IsIncomplete ? null : result.Timestamp));
            }
        }

        return records;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<AgentStreamEvent> StreamAsync(string message, CancellationToken cancellationToken = default)
        => StreamCoreAsync(ct => _agent.PromptAsync(message, ct), cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<AgentStreamEvent> StreamAsync(AgentUserMessage message, CancellationToken cancellationToken = default)
    {
        var core = message.ToCore();
        return StreamCoreAsync(ct => _agent.PromptAsync(core, ct), cancellationToken);
    }

    /// <summary>
    /// Maps a raw <see cref="AgentEvent"/> to the gateway-facing <see cref="AgentStreamEvent"/>, or
    /// <see langword="null"/> when the event has no client-visible representation.
    /// </summary>
    /// <remarks>
    /// Extracted from <see cref="StreamCoreAsync"/> as a pure function (#1382) so the agent-event
    /// translation can be unit-tested directly without driving a live agent subscription/channel
    /// pipeline. <paramref name="messageId"/> is the stable per-turn correlation id stamped onto
    /// every emitted event.
    /// </remarks>
    internal static AgentStreamEvent? MapAgentEvent(AgentEvent agentEvent, string messageId)
    {
        var mapped = MapAgentEventUncorrelated(agentEvent, messageId);
        return mapped is null ? null : mapped with { AgentRunId = ToDomainRunId(agentEvent.AgentRunId) };
    }

    private static AgentStreamEvent? MapAgentEventUncorrelated(AgentEvent agentEvent, string messageId)
        => agentEvent switch
        {
            // RunStarted/RunEnded bracket the ENTIRE loop (all turns, tool cycles, follow-up
            // continuations). They are the authoritative "agent busy" signal for clients, staying
            // asserted across the inter-step gaps (message-end -> tool-start, tool-end -> tool-start,
            // tool-end -> next message-start) that individual MessageStart/ToolStart events leave open.
            AgentStartEvent
                => new AgentStreamEvent { Type = AgentStreamEventType.RunStarted, MessageId = messageId },
            AgentEndEvent end
                => new AgentStreamEvent
                {
                    Type = AgentStreamEventType.RunEnded,
                    MessageId = messageId,
                    Completion = ProjectCompletion(end.Completion)
                },
            MessageStartEvent start when start.Message is AssistantAgentMessage
                => new AgentStreamEvent { Type = AgentStreamEventType.MessageStart, MessageId = messageId },
            MessageUpdateEvent update when update.ContentDelta is not null => update.IsThinking
                ? new AgentStreamEvent
                {
                    Type = AgentStreamEventType.ThinkingDelta,
                    ThinkingContent = update.ContentDelta,
                    MessageId = messageId
                }
                : new AgentStreamEvent
                {
                    Type = AgentStreamEventType.ContentDelta,
                    ContentDelta = update.ContentDelta,
                    MessageId = messageId
                },
            ToolExecutionStartEvent toolStart => new AgentStreamEvent
            {
                Type = AgentStreamEventType.ToolStart,
                ToolCallId = toolStart.ToolCallId,
                ToolName = toolStart.ToolName,
                ToolArgs = toolStart.Args,
                MessageId = messageId
            },
            ToolExecutionEndEvent toolEnd => new AgentStreamEvent
            {
                Type = AgentStreamEventType.ToolEnd,
                ToolCallId = toolEnd.ToolCallId,
                ToolName = toolEnd.ToolName,
                ToolResult = AgentToolResultText.Extract(toolEnd.Result),
                ToolIsError = toolEnd.IsError,
                ToolIsIncomplete = toolEnd.Result.IsIncomplete,
                MessageId = messageId
            },
            MessageEndEvent end when end.Message is AssistantAgentMessage assistant
                => new AgentStreamEvent
                {
                    Type = AgentStreamEventType.MessageEnd,
                    MessageId = messageId,
                    // #3336: carry the provider's reconciled final text to the persistence seam. The
                    // parsers now prefer the provider's own block value over delta-assembled text,
                    // but the gateway persists a concatenation of the ContentDelta events that were
                    // ALREADY emitted, so without this the correction never reached session_history.
                    FinalContent = assistant.Content,
                    Usage = assistant.Usage is null ? null : new AgentResponseUsage(
                        InputTokens: assistant.Usage.InputTokens,
                        OutputTokens: assistant.Usage.OutputTokens,
                        CacheRead: assistant.Usage.CacheRead,
                        CacheWrite: assistant.Usage.CacheWrite)
                },
            ToolExecutionUpdateEvent { PartialResult.Details: AskUserRequest askUserRequest }
                => new AgentStreamEvent
                {
                    Type = AgentStreamEventType.UserInputRequired,
                    UserInputRequest = askUserRequest,
                    MessageId = messageId
                },
            TurnEndEvent
                => new AgentStreamEvent { Type = AgentStreamEventType.TurnEnd, MessageId = messageId },
            ProviderRecoveryEvent recovery
                => new AgentStreamEvent
                {
                    Type = AgentStreamEventType.ProviderRecovery,
                    MessageId = messageId,
                    ProviderRecovery = new ProviderRecoverySignal(
                        recovery.Stage.ToString(),
                        recovery.Provider,
                        recovery.State.ToString(),
                        recovery.Attempt,
                        recovery.MaxAttempts,
                        recovery.Delay?.TotalMilliseconds,
                        recovery.Observation.InFlightCalls,
                        recovery.Observation.QueueLength,
                        recovery.Observation.NextProbeAt)
                },
            ClaimAuditEvent claimAudit
                => new AgentStreamEvent
                {
                    Type = AgentStreamEventType.ClaimAudit,
                    MessageId = messageId,
                    ClaimAudit = new ClaimAuditSignal(
                        claimAudit.Result.ShouldBlock,
                        claimAudit.Result.UnbackedClaims
                            .Select(c => new ClaimAuditClaim(c.Category.ToString(), c.Snippet))
                            .ToList())
                },
            ProviderPhaseEvent providerPhase
                => new AgentStreamEvent
                {
                    Type = AgentStreamEventType.ThinkingDelta,
                    ThinkingContent = DescribeProviderPhase(providerPhase),
                    MessageId = messageId
                },
            _ => null
        };

    /// <summary>
    /// Renders a settled cascade phase as bounded thinking text so clients see the review outcome
    /// live; a repair's outcome is persisted with the repair turn's assistant entry.
    /// </summary>
    internal static string DescribeProviderPhase(ProviderPhaseEvent phase)
    {
        var outcome = phase.Disposition switch
        {
            ProviderPhaseDisposition.Accepted => "accepted the draft response.",
            ProviderPhaseDisposition.RepairRequested => "requested a repair:"
                + string.Concat(phase.Issues.Select(issue => "\n- " + issue)),
            _ => "produced no usable verdict; the draft response stands."
        };
        return $"Model cascade {phase.Phase.ToString().ToLowerInvariant()} ({phase.ModelId}) {outcome}\n\n";
    }

    /// <summary>
    /// The single classification seam for "this cancellation was deliberate" (#3230, extended by
    /// #3384). Returns true when ANY known teardown source is signalled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three sources, and they are genuinely distinct despite the first two overlapping:
    /// <list type="number">
    /// <item><paramref name="callerToken"/> - the caller's turn token (client disconnect, host
    /// shutdown, conversation archive #3230).</item>
    /// <item><paramref name="promptCancellation"/> - the linked source over that token, which the
    /// stream's own <c>finally</c> also cancels when the enumeration ends.</item>
    /// <item><see cref="IsDeliberatelyStopped"/> - the gateway destroying this handle from OUTSIDE
    /// the streaming call via the supervisor (#3384). Neither token above is signalled in that
    /// case, which is exactly why the orderly teardown used to be logged as a fault.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Expressed ONCE and consulted by delegate so it is evaluated at throw time against live token
    /// state, never captured at subscribe time. A fourth source joins this method (#3384 AC6) rather
    /// than acquiring another catch clause, so the classification cannot fork and disagree.
    /// </para>
    /// </remarks>
    internal bool IsDeliberateTeardown(CancellationTokenSource promptCancellation, CancellationToken callerToken)
        => promptCancellation.IsCancellationRequested
            || callerToken.IsCancellationRequested
            || IsDeliberatelyStopped;

    /// <summary>
    /// Maps one agent event and writes it to the stream channel, classifying any failure as either
    /// caller-initiated cancellation (control flow) or a genuine fault (issue #3230).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Archiving a conversation cancels the in-flight turn's token, and
    /// <c>ChannelWriter.WriteAsync(token)</c> then throws <see cref="TaskCanceledException"/>. That
    /// is orderly teardown, not a fault, so it must log at Debug, must NOT push a synthetic
    /// <c>Internal streaming error</c> event at the client, and must NOT fault the channel with
    /// <c>TryComplete(ex)</c>. This is the same distinction the two sibling catches in
    /// <c>StreamCoreAsync</c> already make.
    /// </para>
    /// <para>
    /// The guard keys on <b>token state</b> via <paramref name="isCallerCancellation"/>, never on the
    /// exception type alone: an <see cref="OperationCanceledException"/> raised while no token was
    /// signalled is a genuine fault and keeps the Error path, the error event and the channel fault.
    /// Extracted as an internal static so both branches are pinned independently by test.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Projects a turn that ended in a provider error onto an <see cref="AgentStreamEventType.Error"/>
    /// stream event, or <see langword="null"/> when the turn ended normally.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="MapAgentEvent"/> maps <c>TurnEndEvent</c> onto a bare <c>TurnEnd</c> that carries
    /// neither <c>FinishReason</c> nor <c>ErrorMessage</c>, and the agent loop settles an errored turn
    /// through that same <c>TurnEndEvent</c> rather than through a distinct error event. Nothing else
    /// produced <c>AgentStreamEventType.Error</c> except the stall watchdog and the two internal
    /// exception paths, so a genuine provider failure — a 404 for a retired model id, a rejected
    /// credential — reached every consumer keyed on that type as silence. The run was then reported
    /// as "terminated on an empty assistant completion", a symptom that names neither the fault nor
    /// the provider and sends the reader looking for a bug in the agent instead of the request.
    /// </para>
    /// <para>
    /// Gated strictly on <see cref="StopReason.Error"/>. A cancelled turn also carries an
    /// <c>ErrorMessage</c> ("Operation aborted"), so keying on a non-empty message alone would
    /// promote every ordinary abort into a client-visible error.
    /// </para>
    /// </remarks>
    /// <param name="agentEvent">The agent event being written.</param>
    /// <param name="messageId">The stream message id to stamp onto the event.</param>
    /// <returns>An error stream event, or null when this is not an errored turn end.</returns>
    internal static AgentStreamEvent? MapTurnError(AgentEvent agentEvent, string messageId)
    {
        if (agentEvent is not TurnEndEvent { Message.FinishReason: StopReason.Error } turnEnd)
            return null;

        return new AgentStreamEvent
        {
            Type = AgentStreamEventType.Error,
            AgentRunId = ToDomainRunId(agentEvent.AgentRunId),
            // A provider that errors without detail is rare but must still be distinguishable from
            // a turn that simply produced nothing, so the event is emitted either way.
            ErrorMessage = string.IsNullOrWhiteSpace(turnEnd.Message.ErrorMessage)
                ? "The provider ended the turn with an error but supplied no detail."
                : turnEnd.Message.ErrorMessage,
            MessageId = messageId
        };
    }

    /// <summary>
    /// Projects a failed run that has not already surfaced a turn error. Required proactive
    /// compaction fails before TurnEnd, so its precise completion detail must reach the same
    /// error persistence and delivery seam as provider failures. Cancellation is not a fault.
    /// </summary>
    internal static AgentStreamEvent? MapRunError(
        AgentEvent agentEvent, string messageId, bool errorAlreadyEmitted)
    {
        if (errorAlreadyEmitted || agentEvent is not AgentEndEvent { Completion.Status: RunCompletionStatus.Failed } end)
            return null;

        return new AgentStreamEvent
        {
            Type = AgentStreamEventType.Error,
            AgentRunId = ToDomainRunId(agentEvent.AgentRunId),
            ErrorMessage = string.IsNullOrWhiteSpace(end.Completion.Detail)
                ? "The agent run failed but supplied no detail."
                : end.Completion.Detail,
            MessageId = messageId
        };
    }

    internal static async Task<bool> WriteAgentEventAsync(
        AgentEvent agentEvent,
        string messageId,
        System.Threading.Channels.ChannelWriter<AgentStreamEvent> writer,
        Func<AgentEvent, string, AgentStreamEvent?> map,
        CancellationToken cancellationToken,
        Func<bool> isCallerCancellation,
        ILogger logger,
        AgentId agentId,
        SessionId sessionId,
        bool errorAlreadyEmitted = false)
    {
        try
        {
            // Publish failure detail BEFORE RunEnded: clients may finalize their run on that
            // terminal event. The completion signal itself remains unchanged and authoritative.
            var runError = MapRunError(agentEvent, messageId, errorAlreadyEmitted);
            if (runError is not null)
            {
                await writer.WriteAsync(runError, cancellationToken);
                errorAlreadyEmitted = true;
            }

            var streamEvent = map(agentEvent, messageId);

            if (streamEvent is not null)
                await writer.WriteAsync(streamEvent, cancellationToken);

            // Written AFTER the mapped event on purpose: a turn that produced partial output before
            // failing still flushes that content on TurnEnd, and the error then explains why the
            // turn stopped rather than displacing what the model did manage to say.
            var turnError = MapTurnError(agentEvent, messageId);

            if (turnError is not null)
            {
                await writer.WriteAsync(turnError, cancellationToken);
                errorAlreadyEmitted = true;
            }
        }
        catch (OperationCanceledException) when (isCallerCancellation())
        {
            // Caller cancelled the stream (conversation archived, client disconnected, host
            // shutting down). Control flow, not a fault: no error event, no channel fault.
            logger.LogDebug(
                "Agent event stream cancelled for '{AgentId}' session '{SessionId}'",
                agentId,
                sessionId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing agent event in stream for '{AgentId}' session '{SessionId}'", agentId, sessionId);
            try
            {
                await writer.WriteAsync(new AgentStreamEvent
                {
                    Type = AgentStreamEventType.Error,
            AgentRunId = ToDomainRunId(agentEvent.AgentRunId),
                    ErrorMessage = $"Internal streaming error: {ex.Message}",
                    MessageId = messageId
                }, cancellationToken);
            }
            catch
            {
                // Best-effort error notification.
            }

            writer.TryComplete(ex);
        }

        return errorAlreadyEmitted;
    }

    private async IAsyncEnumerable<AgentStreamEvent> StreamCoreAsync(
        Func<CancellationToken, Task> runPrompt,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var activity = AgentDiagnostics.Source.StartActivity("agent.stream", ActivityKind.Internal);
        activity?.SetTag("botnexus.agent.id", AgentId);
        activity?.SetTag("botnexus.session.id", SessionId);
        activity?.SetTag("botnexus.correlation.id", System.Diagnostics.Activity.Current?.TraceId.ToString());

        var messageId = Guid.NewGuid().ToString("N");
        var events = System.Threading.Channels.Channel.CreateUnbounded<AgentStreamEvent>();
        using var promptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Run-local latch: a provider TurnEnd error already explains a failed AgentEnd. Agent
        // listeners are awaited in order, so this state follows the channel's event order.
        var errorAlreadyEmitted = false;

        using var subscription = _agent.Subscribe(async (agentEvent, eventCancellation) =>
        {
            // Liveness: any agent event (content delta, tool start/end, message end)
            // is proof the gateway is actively progressing this turn. (#1320)
            _activityTracker?.RecordActivity();

            // #3230: the cancellation predicate is hoisted so it is the SAME condition the two
            // sibling catches in this method already use - caller cancelled the stream, or the
            // linked prompt token tripped. Passing it as a delegate keeps the guard evaluated at
            // throw time (token state), never at subscribe time.
            if (agentEvent is TurnEndEvent)
            {
                TurnPersistenceBoundary.RegisterTurn();
            }

            errorAlreadyEmitted = await WriteAgentEventAsync(
                agentEvent,
                messageId,
                events.Writer,
                MapAgentEvent,
                eventCancellation,
                // #3384: the predicate now also covers a supervisor-initiated stop of THIS handle,
                // which originates outside the streaming call and trips neither token above.
                // Expressed once in IsDeliberateTeardown so both teardown gates cannot diverge.
                () => IsDeliberateTeardown(promptCancellation, cancellationToken),
                _logger,
                AgentId,
                SessionId,
                errorAlreadyEmitted);
        });

        async Task RunPromptAsync()
        {
            try
            {
                await runPrompt(promptCancellation.Token);
            }
            catch (OperationCanceledException) when (promptCancellation.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Agent prompt cancelled for '{AgentId}' session '{SessionId}'", AgentId, SessionId);
            }
            catch (Exception ex)
            {
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                _logger.LogError(ex, "Agent prompt failed for '{AgentId}' session '{SessionId}'", AgentId, SessionId);
                try
                {
                    await events.Writer.WriteAsync(new AgentStreamEvent
                    {
                        Type = AgentStreamEventType.Error,
                        ErrorMessage = $"Agent prompt failed: {ex.Message}",
                        MessageId = messageId
                    }, CancellationToken.None);
                }
                catch
                {
                    // Best-effort error notification.
                }

                events.Writer.TryComplete(ex);
                return;
            }
            activity?.SetStatus(ActivityStatusCode.Ok);
            events.Writer.TryComplete();
        }

        var promptTask = RunPromptAsync();

        try
        {
            await foreach (var evt in events.Reader.ReadAllAsync(cancellationToken))
                yield return evt;
        }
        finally
        {
            promptCancellation.Cancel();
            TurnPersistenceBoundary.CancelOutstanding(cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _agent.AbortAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error aborting agent after stream cancellation for '{AgentId}' session '{SessionId}'", AgentId, SessionId);
                }
            }

            try
            {
                await promptTask;
            }
            catch (OperationCanceledException) when (promptCancellation.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                // Expected when caller cancels stream.
            }

            // Awaited AgentEnd subscribers closed this run before core released its slot.
            // Do not touch write-ahead state that may already belong to a queued run.
        }
    }

    /// <inheritdoc />
    public IDisposable? ObserveActivity(Action<AgentActivityObservation> onActivity)
    {
        ArgumentNullException.ThrowIfNull(onActivity);
        return _agent.Subscribe((agentEvent, _) =>
        {
            var observation = agentEvent switch
            {
                ToolExecutionEndEvent completed => AgentActivityEvidence.Project(completed),
                TurnEndEvent => new AgentActivityObservation(AgentActivityKind.TurnCompleted, 0, 0),
                _ => null
            };
            if (observation is not null)
            {
                try { onActivity(observation); }
                catch (Exception)
                {
                    // Do not leak tool payloads through observer exception messages.
                    _logger.LogWarning("Agent activity observer threw.");
                }
            }
            return Task.CompletedTask;
        });
    }

    /// <inheritdoc />
    public IDisposable? ObserveTurns(Action onTurnCompleted)
    {
        ArgumentNullException.ThrowIfNull(onTurnCompleted);

        // TurnEndEvent is the agent loop's own per-turn boundary (one model call plus its tool
        // cycle) — the same event that drives RunMetricsAccumulator.IncrementTurns. Projecting it
        // here means a turn-budget caller counts exactly what the loop counts (#2656).
        return _agent.Subscribe((agentEvent, _) =>
        {
            if (agentEvent is TurnEndEvent)
            {
                try
                {
                    onTurnCompleted();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Turn observer threw for '{AgentId}' session '{SessionId}'.",
                        AgentId,
                        SessionId);
                }
            }

            return Task.CompletedTask;
        });
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken = default)
    {
        await _agent.AbortAsync();
    }

    /// <inheritdoc />
    public Task SteerAsync(string message, CancellationToken cancellationToken = default)
    {
        _agent.Steer(new AgentCoreUserMessage(message));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// #2484: injects the COMPOSED message (text plus any vision payload) verbatim, so a steer
    /// dispatched with draft attachments delivers them. The string overload cannot carry images.
    /// </remarks>
    public Task SteerAsync(AgentUserMessage message, CancellationToken cancellationToken = default)
    {
        _agent.Steer(message.ToCore());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SteerDeferrableAsync(string message, CancellationToken cancellationToken = default)
    {
        // #1845: mark as defer-while-busy so the agent loop holds this side turn until it reaches
        // a genuine idle boundary rather than consuming an in-flight continuation.
        _agent.Steer(new AgentCoreUserMessage(message) { DeferWhileBusy = true });
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Atomically aborts the current run (if any), clears stale steering messages from the
    /// abandoned direction, and enqueues the new direction so the agent resumes with the
    /// redirected goal. Part of #704 Phase 1b (Issue #800).
    /// </remarks>
    public async Task InterruptAndSteerAsync(string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        // 1. Abort the current run (no-op when idle; cancels CTS and waits for run to settle).
        await _agent.AbortAsync();

        // 2. Discard stale steering messages queued for the abandoned direction.
        _agent.ClearSteeringQueue();

        // 3. Enqueue the new direction. The agent picks it up at the next steering drain point.
        _agent.Steer(new AgentCoreUserMessage(message));
    }

    /// <inheritdoc />
    /// <remarks>
    /// #2484 typed counterpart: same abort/clear/enqueue sequence, but the composed message
    /// (including its vision payload) is enqueued intact instead of text only.
    /// </remarks>
    public async Task InterruptAndSteerAsync(AgentUserMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        await _agent.AbortAsync();
        _agent.ClearSteeringQueue();
        _agent.Steer(message.ToCore());
    }

    /// <inheritdoc />
    public Task FollowUpAsync(string message, CancellationToken cancellationToken = default)
    {
        _agent.FollowUp(new AgentCoreUserMessage(message));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task FollowUpAsync(AgentTranscriptMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        _agent.FollowUp(message.ToCore());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Closes the check-then-enqueue race (#2438) by enqueueing FIRST and only then re-reading
    /// the run status. Ordering argument:
    /// <list type="bullet">
    /// <item>If the run is still live after the enqueue, the loop has not yet reached its
    /// post-run drain point, so it will observe the message. Queued.</item>
    /// <item>If the run has settled, the loop's final drain either already took the message -
    /// in which case <c>TryReclaimFollowUp</c> fails and we correctly report queued - or it did
    /// not, in which case we reclaim it and report not-queued so the caller sends it normally.
    /// The reclaim is done under the queue's own lock, so exactly one of the two wins.</item>
    /// </list>
    /// The message is therefore delivered exactly once and never stranded.
    /// </remarks>
    public Task<bool> TryFollowUpWhileRunningAsync(string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return TryFollowUpCoreAsync(new AgentCoreUserMessage(message), cancellationToken);
    }

    /// <summary>
    /// Shared enqueue-then-reverify body for both <c>TryFollowUpWhileRunningAsync</c> overloads.
    /// </summary>
    /// <remarks>
    /// #4688 / #4731 review: an ABORTING run never drains its follow-up queue - it exits at the
    /// deliberate pre-drain cancellation check (#2388) and goes Idle without touching the queue.
    /// So a follow-up must never be reported as queued against an aborting run: we wait (honouring
    /// <paramref name="cancellationToken"/>) for the abort to settle and hand the message back to
    /// the caller (<c>false</c>) so it is dispatched as a fresh prompt on an idle agent. This also
    /// covers an abort that lands between the busy check and the enqueue: the post-enqueue
    /// re-check sees Aborting, waits for idle and reclaims the still-pending message.
    /// </remarks>
    private async Task<bool> TryFollowUpCoreAsync(AgentMessage queued, CancellationToken cancellationToken)
    {
        if (_agent.Status == AgentStatus.Aborting)
        {
            await _agent.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        // #4688: gate on the agent's own busy predicate (Status != Idle), NOT IsRunning
        // (Status == Running). Gating on IsRunning would send a caller down the direct-prompt
        // path while RunAsync still throws "Agent is already running.".
        if (!_agent.IsBusy)
            return false;

        // Enqueue unconditionally; a PendingMessageQueueFullException from the bounded queue
        // propagates to the caller by design - overflow is a visible refusal, not a drop.
        _agent.FollowUp(queued);
        AfterFollowUpEnqueuedForTest?.Invoke();

        // #4731 review P1: take ONE status snapshot. Reading Status and then IsBusy separately let
        // an abort land between the reads and report a message queued on a run that never drains.
        BeforeLifecycleSnapshotForTest?.Invoke();
        var status = _agent.Status;
        if (status == AgentStatus.Aborting)
        {
            // Abort raced the enqueue: the cancelled run will not drain, so wait for it to
            // settle and take the message back. If the reclaim fails the run's drain already
            // claimed it before the abort was observed, i.e. it is being delivered.
            try
            {
                await _agent.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // #4731 review P2: never leave the message ownerless when the caller gives up.
                _agent.TryReclaimFollowUp(queued);
                throw;
            }

            return !_agent.TryReclaimFollowUp(queued);
        }

        if (status != AgentStatus.Idle)
            return true;

        // The run settled between the first check and the enqueue. Either the loop's final drain
        // already claimed our message (reclaim fails -> it IS being delivered) or it did not
        // (reclaim succeeds -> we own it again and the caller must send it normally).
        return !_agent.TryReclaimFollowUp(queued);
    }

    /// <inheritdoc />
    /// <remarks>
    /// #2484 typed counterpart: identical enqueue-then-reverify ordering, but the COMPOSED message
    /// is what round-trips through the pending-message queue, so a follow-up issued with draft
    /// attachments still carries them when the queue is drained after the current run settles.
    /// </remarks>
    public Task<bool> TryFollowUpWhileRunningAsync(AgentUserMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Map ONCE: the reclaim is identity-sensitive, so the instance enqueued and the
        // instance reclaimed must be the same object (#2438 ordering preserved under #3040).
        return TryFollowUpCoreAsync(message.ToCore(), cancellationToken);
    }

    /// <summary>Test seam invoked immediately after the follow-up is enqueued.</summary>
    internal Action? AfterFollowUpEnqueuedForTest { get; set; }

    /// <summary>Test seam at the point the pre-#4731 code sat between its Status and IsBusy reads.</summary>
    internal Action? BeforeLifecycleSnapshotForTest { get; set; }

    /// <inheritdoc />
    public Task<bool> PingAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_agent.Status != AgentStatus.Aborting);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _activeSnapshot?.Dispose();
        _agent.CloseAdmission();
        // #3384: signal BEFORE aborting. AbortAsync is what cancels the in-flight run, so any
        // cancellation it raises inside the streaming pipeline must already see the deliberate-stop
        // source set, or the guard races the teardown it is classifying.
        try { await _deliberateStop.CancelAsync(); }
        catch (ObjectDisposedException) { /* already torn down; nothing to signal. */ }

        try { await _agent.AbortAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error aborting agent during dispose"); }

        foreach (var resource in _disposableResources)
        {
            if (resource is IAsyncDisposable asyncDisposable)
            {
                try { await asyncDisposable.DisposeAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Error disposing async resource {ResourceType}", resource.GetType().Name); }
                continue;
            }

            if (resource is IDisposable disposable)
            {
                try { disposable.Dispose(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Error disposing resource {ResourceType}", resource.GetType().Name); }
            }
        }

        _deliberateStop.Dispose();
    }
}
