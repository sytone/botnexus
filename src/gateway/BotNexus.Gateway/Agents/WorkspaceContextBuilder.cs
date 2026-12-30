using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Contracts.Memory;
using BotNexus.Gateway.Context;
using BotNexus.Gateway.Security;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Agents;

/// <summary>
/// Loads workspace context files and delegates prompt assembly to <see cref="SystemContextBuilder"/>.
/// </summary>
public sealed class WorkspaceContextBuilder : IVersionedContextBuilder
{
    private const string BootstrapFileName = "BOOTSTRAP.md";
    private const string MemoryFileName = "MEMORY.md";
    private const string UserFileName = "USER.md";
    private const string TrailguideAgentId = "nexus-trailguide";
    private const string TrailguideCustomFileName = "TRAILGUIDE.custom.md";
    private const string MemoryContextInjectionNone = "none";
    private const string MemoryContextInjectionFull = "full";
    private static readonly string[] DefaultContextFiles =
        ["AGENTS.md", "SOUL.md", "TOOLS.md", "BOOTSTRAP.md", "IDENTITY.md", UserFileName, MemoryFileName];

    // Striped by bootstrap path and process-wide because every live handle of an agent builds its
    // prompt with its own builder session; see LoadContextFilesAsync for the race this closes.
    private static readonly SemaphoreSlim[] BootstrapConsumptionGates =
        [.. Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1))];

    /// <summary>
    /// The workspace files that belong to the agent's owner alone and must never reach a
    /// conversation with non-owner participants (issue #2846). <c>MEMORY.md</c> is the agent's
    /// consolidated long-term memory; <c>USER.md</c> is the owner's personal profile (name,
    /// timezone, working preferences). Daily memory notes are equally private but are identified
    /// by their location under the memory root rather than by name — see
    /// <see cref="IsOwnerPrivateContextFile"/>.
    /// </summary>
    private static readonly string[] OwnerPrivateFileNames = [MemoryFileName, UserFileName];
    private readonly IAgentWorkspaceManager _workspaceManager;
    private readonly IFileSystem _fileSystem;
    private readonly IHookDispatcher? _hookDispatcher;
    private readonly ProviderModelFamilyHints? _providerFamilyHints;
    private readonly IConversationStore? _conversationStore;
    private readonly ISessionStore? _sessionStore;
    private readonly IAgentMemoryFactory? _agentMemoryFactory;
    private readonly IToolPolicyProvider? _toolPolicyProvider;
    /// <summary>
    /// Prompt contributors resolved from the host container (#3667). Null when the composing
    /// constructor was not used, which is every direct-construction test; the builder then passes
    /// an empty set and the prompt renders exactly as it did before.
    /// </summary>
    private readonly IReadOnlyList<IContextContributor>? _contextContributors;
    private readonly string? _homePath;

    public WorkspaceContextBuilder(IAgentWorkspaceManager workspaceManager, IFileSystem fileSystem)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
    }

    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        IHookDispatcher hookDispatcher)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _hookDispatcher = hookDispatcher;
    }

    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        IConversationStore conversationStore,
        ISessionStore sessionStore,
        IHookDispatcher? hookDispatcher = null)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _conversationStore = conversationStore;
        _sessionStore = sessionStore;
        _hookDispatcher = hookDispatcher;
    }

    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        BotNexusHome botNexusHome,
        IConversationStore conversationStore,
        ISessionStore sessionStore,
        IHookDispatcher? hookDispatcher = null)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _homePath = botNexusHome.RootPath;
        _conversationStore = conversationStore;
        _sessionStore = sessionStore;
        _hookDispatcher = hookDispatcher;
    }

    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        BotNexusHome botNexusHome)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _homePath = botNexusHome.RootPath;
    }

    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        BotNexusHome botNexusHome,
        IConversationStore conversationStore,
        ISessionStore sessionStore,
        IAgentMemoryFactory agentMemoryFactory,
        IHookDispatcher? hookDispatcher = null)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _homePath = botNexusHome.RootPath;
        _conversationStore = conversationStore;
        _sessionStore = sessionStore;
        _agentMemoryFactory = agentMemoryFactory;
        _hookDispatcher = hookDispatcher;
    }

    /// <summary>
    /// Full composition, including the tool policy provider used to resolve the turn's memory
    /// capability before always-on memory injection (#3468).
    /// </summary>
    /// <remarks>
    /// The provider is optional and this is an additional constructor rather than a change to the
    /// existing one, so every current caller - including the several tests that construct this
    /// type directly - keeps compiling and keeps its present behaviour. A null provider means the
    /// capability signal cannot be resolved, and the builder then falls back to "available",
    /// which is exactly the pre-#3468 behaviour. Fail-open is deliberate here: this seam is a
    /// scoping control, not the trust boundary, and a missing DI registration must not silently
    /// blind every agent's memory.
    /// </remarks>
    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        BotNexusHome botNexusHome,
        IConversationStore conversationStore,
        ISessionStore sessionStore,
        IAgentMemoryFactory agentMemoryFactory,
        IToolPolicyProvider toolPolicyProvider,
        IHookDispatcher? hookDispatcher = null)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _homePath = botNexusHome.RootPath;
        _conversationStore = conversationStore;
        _sessionStore = sessionStore;
        _agentMemoryFactory = agentMemoryFactory;
        _toolPolicyProvider = toolPolicyProvider;
        _hookDispatcher = hookDispatcher;
    }

    /// <summary>
    /// Full composition including DI-resolved prompt contributors (#3667). This is the constructor
    /// the container selects, and the only route by which an <see cref="IContextContributor"/>
    /// registered by an extension reaches the assembled system prompt.
    /// </summary>
    /// <remarks>
    /// Added as an additional overload rather than a parameter change for the same reason as the
    /// #3468 one above: several tests construct this type directly, and they must keep compiling
    /// and keep their present behaviour. A null contributor set is treated as empty, so a prompt
    /// built through any earlier constructor is byte-identical to its pre-#3667 output.
    /// <paramref name="providerFamilyHints"/> supplies the provider-declared family fallback for
    /// vanity model ids (#3104); without it only the model id selects family guidance and variants.
    /// </remarks>
    public WorkspaceContextBuilder(
        IAgentWorkspaceManager workspaceManager,
        IFileSystem fileSystem,
        BotNexusHome botNexusHome,
        IConversationStore conversationStore,
        ISessionStore sessionStore,
        IAgentMemoryFactory agentMemoryFactory,
        IToolPolicyProvider toolPolicyProvider,
        IEnumerable<IContextContributor> contextContributors,
        IHookDispatcher? hookDispatcher = null,
        ProviderModelFamilyHints? providerFamilyHints = null)
    {
        ArgumentNullException.ThrowIfNull(contextContributors);
        _providerFamilyHints = providerFamilyHints;
        _workspaceManager = workspaceManager;
        _fileSystem = fileSystem;
        _homePath = botNexusHome.RootPath;
        _conversationStore = conversationStore;
        _sessionStore = sessionStore;
        _agentMemoryFactory = agentMemoryFactory;
        _toolPolicyProvider = toolPolicyProvider;
        _contextContributors = contextContributors.Where(static c => c is not null).ToList();
        _hookDispatcher = hookDispatcher;
    }

    public async Task<string> BuildSystemContextAsync(
        AgentDescriptor descriptor,
        AgentExecutionContext? executionContext,
        EffectiveExecutionSettings? effectiveSettings = null,
        CancellationToken cancellationToken = default)
        => await BuildSystemContextAsync(descriptor, executionContext, effectiveSettings, ConversationScope.Private, cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<string> BuildSystemContextAsync(
        AgentDescriptor descriptor,
        AgentExecutionContext? executionContext,
        EffectiveExecutionSettings? effectiveSettings,
        ConversationScope scope,
        CancellationToken cancellationToken = default)
        => await BuildPromptAsync(descriptor, executionContext, effectiveSettings, scope, null, null, null, true, cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public IContextPromptSession CreatePromptSession(
        AgentDescriptor descriptor, AgentExecutionContext? executionContext, EffectiveExecutionSettings? effectiveSettings)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return new PromptSession(this, descriptor, executionContext, effectiveSettings);
    }

    private sealed class PromptSession(
        WorkspaceContextBuilder builder, AgentDescriptor descriptor,
        AgentExecutionContext? executionContext, EffectiveExecutionSettings? settings) : IContextPromptSession
    {
        private readonly ContextSnapshotCache _snapshots = new();
        private readonly ContextFileCache _files = new(builder._fileSystem);
        private int _building;
        private bool _hasBuilt;

        public async Task<string> BuildAsync(
            IReadOnlyList<string> effectiveToolNames, bool newInteraction, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(effectiveToolNames);
            if (Interlocked.CompareExchange(ref _building, 1, 0) != 0)
                throw new InvalidOperationException("A prompt session must be composed serially at safe boundaries.");
            try
            {
                _files.ForceRead = newInteraction;
                if (newInteraction)
                    _files.Bootstrap = null;
                var prompt = await builder.BuildPromptAsync(descriptor, executionContext, settings, ConversationScope.Private,
                    effectiveToolNames, _snapshots, _files, _hasBuilt, cancellationToken).ConfigureAwait(false);
                _hasBuilt = true;
                return prompt;
            }
            finally
            {
                Volatile.Write(ref _building, 0);
            }
        }
    }

    private async Task<string> BuildPromptAsync(
        AgentDescriptor descriptor,
        AgentExecutionContext? executionContext,
        EffectiveExecutionSettings? effectiveSettings,
        ConversationScope scope,
        IReadOnlyList<string>? effectiveToolNames,
        ContextSnapshotCache? snapshots,
        ContextFileCache? fileCache,
        bool consumeBootstrap,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var workspacePath = ResolveWorkspaceDirectory(_workspaceManager.GetWorkspacePath(descriptor.AgentId.Value));
        await LegacyInlineInstructionsExport.SaveAsync(
            _fileSystem, workspacePath, descriptor.SystemContext, cancellationToken).ConfigureAwait(false);
        var conversation = await ResolveConversationAsync(descriptor, executionContext, cancellationToken).ConfigureAwait(false);
        // #2984: null for every non-cron session, so interactive prompt rendering is unchanged.
        var runStartedAt = await ResolveRunStartedAtAsync(executionContext, cancellationToken).ConfigureAwait(false);

        // #2846: the caller's scope is a floor, not the last word. A conversation whose persisted
        // participant set already contains non-owner citizens is shared even if the caller did not
        // know it, so the exclusion protects call sites that have not been threaded yet.
        scope = ResolveEffectiveScope(scope, conversation);

        var memoryContextInjection = ResolveMemoryPromptInjection(descriptor.Memory?.PromptInjection);
        var promptFiles = ResolvePromptFiles(descriptor, includeMemoryFile: !IsMemoryPromptInjectionNone(memoryContextInjection));
        if (scope == ConversationScope.Shared)
            promptFiles = promptFiles.Where(static file =>
                !OwnerPrivateFileNames.Contains(ContextFileOrdering.GetInstructionBaseName(file), StringComparer.OrdinalIgnoreCase)).ToList();
        if (descriptor.AgentId.Value.Equals(TrailguideAgentId, StringComparison.OrdinalIgnoreCase)
            && !promptFiles.Contains(TrailguideCustomFileName, StringComparer.OrdinalIgnoreCase))
        {
            promptFiles = [.. promptFiles, TrailguideCustomFileName];
        }

        // #2435: the model in force for THIS conversation selects the instruction-file variant.
        // Read from the already-resolved effective settings for the same reason the runtime line
        // does (#2796) -- a second derivation from the descriptor would disagree with the model
        // actually serving the turn.
        var effectiveModelId = effectiveSettings?.Model ?? descriptor.ModelId;
        var effectiveProviderId = effectiveSettings?.Provider ?? descriptor.ApiProvider;
        var providerFamily = _providerFamilyHints?.For(effectiveProviderId);

        // Prompt-file selection is also a file-read capability. Apply the descriptor's effective
        // host-owned policy to the resolved path (including model variants) before content is read.
        // WORLD.md is operator-owned platform context outside the agent workspace and deliberately
        // remains outside this agent policy boundary.
        var pathValidator = new DefaultPathValidator(descriptor.FileAccess, workspacePath);
        var contextFiles = (await LoadContextFilesAsync(
            _fileSystem, pathValidator, workspacePath, promptFiles, effectiveModelId, providerFamily, cancellationToken,
            fileCache, consumeBootstrap)).ToList();

        // Inject world-level instructions if WORLD.md exists at ~/.botnexus/WORLD.md
        if (!string.IsNullOrWhiteSpace(_homePath))
        {
            // #2435 applies to WORLD.md too: it is an instruction file like any other, and an
            // operator who can vary AGENTS.md per model would rightly expect the same of the
            // world-level rules.
            var worldFileName = ResolveVariantFileName(
                _fileSystem, _homePath, "WORLD.md", effectiveModelId, providerFamily);
            var worldFilePath = Path.Combine(_homePath, worldFileName);
            if (_fileSystem.File.Exists(worldFilePath))
            {
                var worldContent = await ReadPromptTextAsync(_fileSystem, worldFilePath, fileCache, cancellationToken);
                if (!string.IsNullOrWhiteSpace(worldContent))
                    contextFiles.Insert(0, new ContextFile(worldFileName, worldContent.Trim()));
            }
        }

        // Automatic daily memory injection is governed by `memory.promptInjection`. Standard workspace
        // instruction-file loading and daily-memory loading are independent passes so either can be
        // filtered without silently disabling the other.
        // NOTE: like MEMORY.md and USER.md, daily notes are owner-private content. They are loaded
        // unconditionally here and withheld later by FilterOwnerPrivateContextFiles when the
        // conversation is shared (#2846), so this pass stays concerned only with memory config.
        if (scope != ConversationScope.Shared && !IsMemoryPromptInjectionNone(memoryContextInjection))
        {
            var recentMemoryFiles = await LoadDailyMemoryAsync(descriptor, workspacePath, cancellationToken, fileCache, effectiveToolNames);
            AddContextFilesWithoutDuplicates(contextFiles, recentMemoryFiles);
        }

        // #2846: hooks contribute context files here, BEFORE the owner-private exclusion and
        // BEFORE assembly. Ordering is the whole point: a hook that tries to reintroduce MEMORY.md
        // into a shared conversation has its addition dropped by the filter below, and no private
        // content is ever materialised into prompt text.
        contextFiles = await ApplyContextFileHooksAsync(descriptor, scope, contextFiles, cancellationToken)
            .ConfigureAwait(false);
        contextFiles = FilterOwnerPrivateContextFiles(contextFiles, scope, descriptor.Memory?.Path);

        // Surface the connecting client kind (e.g. SignalR "mobile" vs "desktop") on the runtime
        // line when the execution context carries it. Absent -> null, which the runtime-line
        // builder omits, so desktop / no-hint sessions render an unchanged line (#1209).
        var clientKind = ResolveClientKindParameter(executionContext);

        var parameters = new SystemContextParams
        {
            WorkspaceDir = workspacePath,
            ToolNames = effectiveToolNames,
            SnapshotCache = snapshots,
            ContextFiles = contextFiles,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = descriptor.AgentId.Value,
                Host = Environment.MachineName,
                Os = Environment.OSVersion.ToString(),
                // #2796: the provider/model reported here are the ALREADY-RESOLVED effective values
                // threaded in from the isolation strategy, never a second derivation from the
                // descriptor. Descriptor fields are the fallback only when no run context supplied
                // settings at all (descriptor-only prompt callers).
                Provider = effectiveProviderId,
                ProviderModelFamily = providerFamily,
                Model = effectiveSettings?.Model ?? descriptor.ModelId,
                DefaultModel = effectiveSettings?.DivergentDescriptorDefaultModel,
                ContextWindow = effectiveSettings?.ContextWindow,
                Channel = "signalr",
                ClientKind = clientKind,
                SessionId = executionContext?.SessionId.Value
            },
            HeartbeatPrompt = descriptor.Heartbeat?.Enabled == true
                ? descriptor.Heartbeat.Prompt ?? "Read HEARTBEAT.md if it exists and execute any pending tasks. If nothing needs attention, reply HEARTBEAT_OK."
                : null,
            // #2796: reasoning observability was never populated, so the runtime block always
            // claimed "off". It now carries the same effective thinking level applied to AgentOptions.
            ReasoningLevel = effectiveSettings?.ThinkingWireToken,
            MemoryContextInjection = memoryContextInjection,
            Scope = scope,
            ConversationContext = ToConversationContext(conversation, runStartedAt),
            SystemContextMode = SystemContextMode.Full,
            // #3667: DI-resolved prompt contributors. Null (non-composing constructor) means an
            // empty set, which the builder treats as a no-op.
            ContextContributors = _contextContributors
        };
        var prompt = SystemContextBuilder.Build(parameters);

        // Dispatch BeforePromptBuild hooks (e.g. skills injection)
        if (_hookDispatcher is not null)
        {
            var origin = executionContext is null
                ? DiagnosticExecutionOrigin.ForDescriptor(descriptor.AgentId)
                : DiagnosticExecutionOrigin.ForPromptConstruction(
                    descriptor.AgentId,
                    executionContext.SessionId,
                    conversation?.ConversationId,
                    ResolveChannelParameter(executionContext),
                    initiatorId: conversation?.Initiator);
            var hookEvent = new BeforePromptBuildEvent(descriptor.AgentId, descriptor, prompt, [], origin);
            var results = await _hookDispatcher
                .DispatchAsync<BeforePromptBuildEvent, BeforePromptBuildResult>(hookEvent, cancellationToken)
                .ConfigureAwait(false);
            prompt = SystemContextBuilder.Build(parameters with { HookContributions = MapHookResults(results) });
        }

        return prompt;
    }

    /// <summary>
    /// Builds a descriptor-only prompt for callers that do not have a runtime session context.
    /// Conversation-scoped prompt context requires the overload that accepts an <see cref="AgentExecutionContext"/>.
    /// </summary>
    public Task<string> BuildSystemContextAsync(AgentDescriptor descriptor, CancellationToken cancellationToken = default)
        => BuildSystemContextAsync(descriptor, null, null, cancellationToken);

    /// <summary>
    /// Reads the connecting client kind from the execution-context parameter bag, if present.
    /// Returns <see langword="null"/> when no kind was carried so the runtime-line builder omits
    /// the field for desktop / no-hint sessions (#1209 AC#5).
    /// </summary>
    /// <param name="executionContext">The execution context, or <see langword="null"/>.</param>
    /// <returns>The client kind string, or <see langword="null"/> when absent.</returns>
    private static string? ResolveChannelParameter(AgentExecutionContext executionContext)
    {
        if (executionContext.Parameters.TryGetValue("channel", out var raw)
            && raw is string channel
            && !string.IsNullOrWhiteSpace(channel))
        {
            return channel.Trim();
        }

        return null;
    }

    private static string? ResolveClientKindParameter(AgentExecutionContext? executionContext)
    {
        if (executionContext is not null
            && executionContext.Parameters.TryGetValue("clientKind", out var raw)
            && raw is string clientKind
            && !string.IsNullOrWhiteSpace(clientKind))
        {
            return clientKind;
        }

        return null;
    }

    private async Task<Conversation?> ResolveConversationAsync(
        AgentDescriptor descriptor,
        AgentExecutionContext? executionContext,
        CancellationToken cancellationToken)
    {
        if (_conversationStore is null || executionContext is null)
            return null;

        Conversation? conversation = null;
        if (_sessionStore is not null)
        {
            var session = await _sessionStore.GetAsync(executionContext.SessionId, cancellationToken).ConfigureAwait(false);
            if (session is not null && session.ConversationId.IsInitialized())
                conversation = await _conversationStore.GetAsync(session.ConversationId, cancellationToken).ConfigureAwait(false);
        }

        if (conversation is null)
        {
            var conversations = await _conversationStore.ListAsync(descriptor.AgentId, cancellationToken).ConfigureAwait(false);
            conversation = conversations.FirstOrDefault(candidate => candidate.ActiveSessionId == executionContext.SessionId);
        }

        return conversation;
    }

    /// <summary>
    /// Start of the current run, for a session that IS one run of a recurring job (#2984).
    /// </summary>
    /// <remarks>
    /// A cron job gets a fresh session per run but reuses one durable conversation, so the session's own
    /// creation time IS the run boundary. Read from the session rather than parsed out of the session-id
    /// string: the id format (<c>cron:{jobId}:{timestamp}:{guid}</c>, with a legacy jobId-less variant) is
    /// an internal encoding, and a parser over it would silently start returning null the day it changes.
    /// Returns null for every non-cron session, which keeps interactive prompts byte-identical.
    /// </remarks>
    private async Task<DateTimeOffset?> ResolveRunStartedAtAsync(
        AgentExecutionContext? executionContext,
        CancellationToken cancellationToken)
    {
        if (_sessionStore is null || executionContext is null || !executionContext.SessionId.IsCron)
            return null;

        var session = await _sessionStore.GetAsync(executionContext.SessionId, cancellationToken).ConfigureAwait(false);
        return session?.CreatedAt;
    }

    private static ConversationContext? ToConversationContext(Conversation? conversation, DateTimeOffset? runStartedAt = null)
        => conversation is null
            ? null
            : new ConversationContext(conversation.ConversationId.Value, conversation.Title, conversation.Purpose, conversation.Instructions, conversation.TodoJson, runStartedAt);

    /// <summary>
    /// Escalates the caller-supplied scope to <see cref="ConversationScope.Shared"/> when the
    /// resolved conversation carries a participant that is neither the owning agent nor a single
    /// human counterpart (issue #2846).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Escalation only. A caller that already knows the conversation is shared (a federation entry
    /// point, say) is never downgraded to private by a participant list that has not been
    /// backfilled yet, so this cannot reopen the disclosure it exists to close.
    /// </para>
    /// <para>
    /// "Non-owner" means: any agent participant other than the conversation's owning agent, or more
    /// than one distinct human participant. A single human plus the owning agent is the classic
    /// one-to-one channel the private file set was designed for. An empty participant list — the
    /// shape of every legacy row written before participants were tracked — stays private, which
    /// is what keeps the default path byte-identical.
    /// </para>
    /// </remarks>
    private static ConversationScope ResolveEffectiveScope(ConversationScope requestedScope, Conversation? conversation)
    {
        if (requestedScope == ConversationScope.Shared || conversation is null)
            return requestedScope;

        return HasNonOwnerParticipants(conversation) ? ConversationScope.Shared : requestedScope;
    }

    /// <summary>
    /// True when the conversation's participant set extends past the owning agent and one human.
    /// </summary>
    internal static bool HasNonOwnerParticipants(Conversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var participants = conversation.Participants;
        if (participants.Count == 0)
            return false;

        var distinctHumans = participants
            .Where(static participant => participant.CitizenId.Kind == CitizenKind.User)
            .Select(static participant => participant.CitizenId.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (distinctHumans > 1)
            return true;

        return participants.Any(participant =>
            participant.CitizenId.Kind == CitizenKind.Agent
            && !string.Equals(participant.CitizenId.Value, conversation.AgentId.Value, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<ContextFile[]> LoadContextFilesAsync(
        IFileSystem fileSystem,
        IPathValidator pathValidator,
        string workspacePath,
        IReadOnlyList<string> promptFiles,
        string? modelId,
        string? providerFamily,
        CancellationToken cancellationToken,
        ContextFileCache? fileCache = null,
        bool consumeBootstrap = true)
    {
        List<ContextFile> contextFiles = [];
        foreach (var promptFile in promptFiles)
        {
            if (string.IsNullOrWhiteSpace(promptFile))
                continue;
            if (ContextFileOrdering.GetInstructionBaseName(promptFile) == "bootstrap.md"
                && fileCache is { ForceRead: false, Bootstrap: { } retained })
            {
                contextFiles.Add(retained);
                continue;
            }

            // #2435: swap in the most specific model variant that exists next to the requested
            // file. Containment is re-checked below against the RESOLVED path, so a variant can
            // never widen where a prompt file may be read from.
            var resolvedPromptFile = ResolveVariantPromptFile(fileSystem, workspacePath, promptFile, modelId, providerFamily);

            var filePath = Path.GetFullPath(Path.Combine(workspacePath, resolvedPromptFile));
            if (!IsPathUnderWorkspace(workspacePath, filePath)
                || pathValidator.ValidateAndResolve(filePath, FileAccessMode.Read) is null)
            {
                continue;
            }

            // Keyed on the BASE name so BOOTSTRAP.gpt.md is consumed-on-read like the file it
            // varies. A bootstrap variant that survived first read would re-run its one-shot
            // instructions on every turn.
            var isBootstrap = ContextFileVariants.GetBaseFileName(Path.GetFileName(resolvedPromptFile))
                .Equals(BootstrapFileName, StringComparison.OrdinalIgnoreCase);
            if (!isBootstrap)
            {
                if (!fileSystem.File.Exists(filePath))
                    continue;

                AddContextFile(await ReadPromptTextAsync(fileSystem, filePath, fileCache, cancellationToken));
                continue;
            }

            // Concurrent first turns of one agent (different conversations) all read the same
            // one-shot bootstrap file, and the first of them deletes it. Without serialisation a
            // reader that passed the existence check could open the file while it was being
            // deleted and fail the whole turn (FileNotFound, or access denied on a Windows
            // delete-pending file). Checking, reading and consuming under one per-path gate makes
            // every reader see either the complete file or no file.
            var gate = BootstrapConsumptionGates[(int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(filePath) % (uint)BootstrapConsumptionGates.Length)];
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!fileSystem.File.Exists(filePath))
                    continue;

                var content = await ReadPromptTextAsync(fileSystem, filePath, fileCache, cancellationToken).ConfigureAwait(false);
                AddContextFile(content);

                if (consumeBootstrap && pathValidator.ValidateAndResolve(filePath, FileAccessMode.Write) is not null)
                {
                    DeleteBootstrapFile(fileSystem, filePath);
                    if (fileCache is not null && !string.IsNullOrWhiteSpace(content))
                        fileCache.Bootstrap = new ContextFile(resolvedPromptFile, content.Trim());
                }
            }
            finally
            {
                gate.Release();
            }

            void AddContextFile(string content)
            {
                if (!string.IsNullOrWhiteSpace(content))
                    contextFiles.Add(new ContextFile(resolvedPromptFile, content.Trim()));
            }
        }

        return [.. contextFiles];
    }

    /// <summary>
    /// Rewrites a workspace-relative prompt-file path to its most specific model variant (#2435),
    /// preserving any directory portion. Returns <paramref name="promptFile"/> unchanged when no
    /// variant matches — the base file is always the final fallback.
    /// </summary>
    private static string ResolveVariantPromptFile(
        IFileSystem fileSystem,
        string workspacePath,
        string promptFile,
        string? modelId,
        string? providerFamily)
    {
        var directoryPart = Path.GetDirectoryName(promptFile) ?? string.Empty;
        var fileName = Path.GetFileName(promptFile);
        if (string.IsNullOrEmpty(fileName))
            return promptFile;

        var searchDirectory = Path.GetFullPath(Path.Combine(workspacePath, directoryPart));
        if (!IsPathUnderWorkspace(workspacePath, searchDirectory))
            return promptFile;

        var resolvedName = ResolveVariantFileName(fileSystem, searchDirectory, fileName, modelId, providerFamily);

        return string.IsNullOrEmpty(directoryPart)
            ? resolvedName
            : Path.Combine(directoryPart, resolvedName);
    }

    /// <summary>
    /// Picks the winning variant file name for <paramref name="fileName"/> within
    /// <paramref name="directory"/>, or the name itself when the directory is unreadable or holds
    /// no matching variant.
    /// </summary>
    /// <remarks>
    /// A directory that cannot be enumerated degrades to the base file rather than throwing:
    /// prompt assembly failing outright because a workspace directory was momentarily locked would
    /// be a far worse outcome than reading the instructions everyone already had.
    /// </remarks>
    private static string ResolveVariantFileName(
        IFileSystem fileSystem,
        string directory,
        string fileName,
        string? modelId,
        string? providerFamily)
    {
        // Nothing can match a base name that is not itself a plain "stem.ext": the grammar needs an
        // unambiguous slot to put the suffix in.
        if (fileName.Split('.').Length != 2)
            return fileName;

        string[] candidates;
        try
        {
            if (!fileSystem.Directory.Exists(directory))
                return fileName;

            var stem = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            candidates = [.. fileSystem.Directory
                .GetFiles(directory, $"{stem}.*{extension}")
                .Select(fileSystem.Path.GetFileName)
                .Where(static name => !string.IsNullOrEmpty(name))
                .Select(static name => name!)];
        }
        catch (IOException) { return fileName; }
        catch (UnauthorizedAccessException) { return fileName; }

        return ContextFileVariants.Resolve(candidates, fileName, modelId, providerFamily);
    }

    private string ResolveWorkspaceDirectory(string workspacePath)
    {
        var resolvedPath = Path.GetFullPath(workspacePath);
        if (Path.GetFileName(resolvedPath).Equals("workspace", StringComparison.OrdinalIgnoreCase))
            return resolvedPath;

        var nestedWorkspacePath = Path.Combine(resolvedPath, "workspace");
        return _fileSystem.Directory.Exists(nestedWorkspacePath) ? nestedWorkspacePath : resolvedPath;
    }

    private static void DeleteBootstrapFile(IFileSystem fileSystem, string filePath)
    {
        try { fileSystem.File.Delete(filePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Appends <paramref name="additions"/> to <paramref name="contextFiles"/>, skipping any whose
    /// normalized path is already present. This keeps independently contributed context sections from
    /// emitting the same physical file twice.
    /// </summary>
    private static void AddContextFilesWithoutDuplicates(List<ContextFile> contextFiles, IReadOnlyList<ContextFile> additions)
    {
        if (additions.Count == 0)
            return;

        var seen = contextFiles
            .Select(file => ContextFileOrdering.NormalizePath(file.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var addition in additions)
        {
            if (seen.Add(ContextFileOrdering.NormalizePath(addition.Path)))
                contextFiles.Add(addition);
        }
    }

    /// <summary>
    /// Dispatches <see cref="BeforeContextFilesBuildEvent"/> and appends whatever handlers
    /// contribute. Runs BEFORE <see cref="FilterOwnerPrivateContextFiles"/> so hook additions are
    /// subject to the same owner-private exclusion as the loaded set (#2846 AC#4).
    /// </summary>
    private async Task<List<ContextFile>> ApplyContextFileHooksAsync(
        AgentDescriptor descriptor,
        ConversationScope scope,
        List<ContextFile> contextFiles,
        CancellationToken cancellationToken)
    {
        if (_hookDispatcher is null)
            return contextFiles;

        var hookEvent = new BeforeContextFilesBuildEvent(
            descriptor.AgentId,
            descriptor,
            scope,
            [.. contextFiles.Select(static file => new PromptContextFile(file.Path, file.Content))]);

        var results = await _hookDispatcher
            .DispatchAsync<BeforeContextFilesBuildEvent, BeforeContextFilesBuildResult>(hookEvent, cancellationToken)
            .ConfigureAwait(false);

        var additions = results
            .SelectMany(static result => result.AdditionalContextFiles)
            .Where(static file => !string.IsNullOrWhiteSpace(file.Path) && !string.IsNullOrWhiteSpace(file.Content))
            .Select(static file => new ContextFile(file.Path, file.Content))
            .ToList();

        AddContextFilesWithoutDuplicates(contextFiles, additions);
        return contextFiles;
    }

    /// <summary>
    /// Removes owner-private context files when the conversation is shared (#2846).
    /// </summary>
    /// <remarks>
    /// Applied to the FILE SET, never to assembled prompt text: a post-hoc string filter would
    /// have to have materialised the private content first, and could not tell a memory heading
    /// apart from an agent legitimately quoting one.
    /// </remarks>
    /// <param name="contextFiles">The candidate context files, hook additions included.</param>
    /// <param name="scope">The conversation scope; <see cref="ConversationScope.Private"/> is a no-op.</param>
    /// <param name="memoryPathOverride">The agent's configured memory root, when overridden.</param>
    private static List<ContextFile> FilterOwnerPrivateContextFiles(
        List<ContextFile> contextFiles,
        ConversationScope scope,
        string? memoryPathOverride)
    {
        if (scope != ConversationScope.Shared)
            return contextFiles;

        return [.. contextFiles.Where(file => !IsOwnerPrivateContextFile(file.Path, memoryPathOverride))];
    }

    /// <summary>
    /// True when a context-file path denotes owner-private content: the named private files
    /// (<c>MEMORY.md</c>, <c>USER.md</c>) anywhere in the workspace, or any note under the agent's
    /// memory root (daily notes are as private as the consolidated file they feed).
    /// </summary>
    private static bool IsOwnerPrivateContextFile(string? path, string? memoryPathOverride)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var normalized = ContextFileOrdering.NormalizePath(path);
        var fileName = Path.GetFileName(normalized);

        // #2435: compare on the BASE name, or MEMORY.claude.md would slip past the owner-private
        // exclusion that MEMORY.md is caught by — a variant of private content is still private.
        if (OwnerPrivateFileNames.Contains(ContextFileVariants.GetBaseFileName(fileName), StringComparer.OrdinalIgnoreCase))
            return true;

        var memoryRoot = string.IsNullOrWhiteSpace(memoryPathOverride)
            ? "memory"
            : memoryPathOverride.Trim().Replace('\\', '/').TrimEnd('/');
        if (memoryRoot.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            memoryRoot = Path.GetDirectoryName(memoryRoot)?.Replace('\\', '/') ?? "memory";

        return !string.IsNullOrWhiteSpace(memoryRoot)
            && normalized.StartsWith(memoryRoot + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ResolvePromptFiles(AgentDescriptor descriptor, bool includeMemoryFile)
        => includeMemoryFile ? DefaultContextFiles : FilterMemoryFiles(DefaultContextFiles, includeMemoryFile);

    private static IReadOnlyList<string> FilterMemoryFiles(IReadOnlyList<string> promptFiles, bool includeMemoryFile)
    {
        if (includeMemoryFile)
            return promptFiles;

        return promptFiles.Where(static file => !IsMemoryPromptFile(file)).ToList();
    }

    // #2435: base-name comparison, so `memory.promptInjection: none` suppresses MEMORY.gpt.md just
    // as it suppresses MEMORY.md. Matching the literal name only would let a variant reintroduce
    // the very content the setting exists to withhold.
    private static bool IsMemoryPromptFile(string? promptFile) =>
        !string.IsNullOrWhiteSpace(promptFile) &&
        ContextFileVariants.GetBaseFileName(Path.GetFileName(promptFile))
            .Equals(MemoryFileName, StringComparison.OrdinalIgnoreCase);

    private static string ResolveMemoryPromptInjection(string? promptInjection)
    {
        if (string.IsNullOrWhiteSpace(promptInjection))
            return MemoryContextInjectionFull;

        return promptInjection.Trim();
    }

    private static bool IsMemoryPromptInjectionNone(string promptInjection) =>
        promptInjection.Equals(MemoryContextInjectionNone, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Approximate token cap on daily-note memory injected into the system prompt (#2871).
    /// Matches the contract default; stated here so the budget in force is greppable from the
    /// call site rather than being an invisible parameter default.
    /// </summary>
    private const int DailyMemoryTokenBudget = 4000;

    /// <summary>
    /// Loads daily memory context, delegating to IAgentMemory when available,
    /// falling back to direct file I/O for backward compatibility.
    /// </summary>
    private async Task<IReadOnlyList<ContextFile>> LoadDailyMemoryAsync(
        AgentDescriptor descriptor,
        string workspacePath,
        CancellationToken cancellationToken,
        ContextFileCache? fileCache = null,
        IReadOnlyList<string>? effectiveToolNames = null)
    {
        if (_agentMemoryFactory is not null)
        {
            try
            {
                var agentMemory = _agentMemoryFactory.Create(descriptor.AgentId.Value);

                // #3468: resolve the turn's memory capability HERE, in the gateway layer that is
                // entitled to know about tool policy, and hand the memory provider a resolved
                // answer. Passing the provider itself would invert the dependency and couple the
                // memory assembly to gateway security.
                var memoryToolsAvailable = effectiveToolNames is null
                    ? IsAnyMemoryToolAvailable(descriptor)
                    : MemoryRecallTools.Any(tool => effectiveToolNames.Contains(tool, StringComparer.OrdinalIgnoreCase));
                var memorySearchAvailable = effectiveToolNames is null
                    ? IsToolAvailable(descriptor, MemorySearchToolName)
                    : effectiveToolNames.Contains(MemorySearchToolName, StringComparer.OrdinalIgnoreCase);

                // Pass the budget explicitly rather than leaning on the record default, so the
                // cap that reaches the provider is visible at the call site and a change to the
                // default cannot silently move it (#2871).
                var request = new AgentMemoryContextRequest(
                    descriptor.AgentId.Value,
                    MaxTokenBudget: DailyMemoryTokenBudget,
                    MemoryToolsAvailable: memoryToolsAvailable,
                    MemorySearchAvailable: memorySearchAvailable);
                var context = await agentMemory.GetPromptContextAsync(request, cancellationToken).ConfigureAwait(false);
                return MapMemoryContextToFiles(context, descriptor.Memory?.Path);
            }
            catch (NotSupportedException)
            {
                // Provider not registered — fall through to file-based loading
            }
        }

        return await LoadRecentDailyMemoryFilesAsync(_fileSystem, workspacePath, descriptor.Memory?.Path, cancellationToken, fileCache);
    }

    /// <summary>The retrieval tool the exclusion disclosure names (#3468 clause 3).</summary>
    private const string MemorySearchToolName = "memory_search";

    /// <summary>
    /// The memory tools whose collective absence means the agent has no memory capability at all.
    /// </summary>
    /// <remarks>
    /// <c>memory_save</c> is deliberately excluded: an agent that can write but not read still has
    /// no way to act on injected content, and the clause-2 question is whether recall is available,
    /// not whether capture is.
    /// </remarks>
    private static readonly string[] MemoryRecallTools = [MemorySearchToolName, "memory_get"];

    /// <summary>
    /// Resolves whether any memory recall tool survives the descriptor's effective policy.
    /// </summary>
    /// <remarks>
    /// Falls back to <see langword="true"/> when no policy provider was composed, preserving the
    /// pre-#3468 behaviour for the constructors that do not take one.
    /// </remarks>
    private bool IsAnyMemoryToolAvailable(AgentDescriptor descriptor)
        => _toolPolicyProvider is null
           || MemoryRecallTools.Any(tool => IsToolAvailable(descriptor, tool));

    private bool IsToolAvailable(AgentDescriptor descriptor, string toolName)
        => _toolPolicyProvider is null
           || _toolPolicyProvider.IsToolAvailable(toolName, descriptor.AgentId, descriptor.ToolIds);

    /// <summary>
    /// Maps an <see cref="AgentMemoryContext"/> to context files compatible with the prompt pipeline.
    /// </summary>
    private static IReadOnlyList<ContextFile> MapMemoryContextToFiles(AgentMemoryContext context, string? memoryPathOverride)
    {
        var memoryDir = string.IsNullOrWhiteSpace(memoryPathOverride) ? "memory" : memoryPathOverride.Trim().Replace('\\', '/');
        if (memoryDir.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            memoryDir = Path.GetDirectoryName(memoryDir)?.Replace('\\', '/') ?? "memory";

        List<ContextFile> result = [];
        foreach (var note in context.DailyNotes)
        {
            if (!string.IsNullOrWhiteSpace(note.Content))
            {
                var relativePath = $"{memoryDir}/{note.Date:yyyy-MM-dd}.md";
                result.Add(new ContextFile(relativePath, RenderNoteWithProvenance(note)) { Placement = ContextPlacement.Memory });
            }
        }

        return result;
    }

    /// <summary>
    /// Prefixes a daily note with a one-line provenance banner so the model can weigh where the
    /// content came from instead of reading every memory line as first-party knowledge (#2480).
    /// </summary>
    /// <remarks>
    /// The banner is emitted unconditionally, including for <c>unknown</c>. Emitting it only for
    /// untrusted content would make the absence of a banner mean two different things - "verified
    /// first-party" and "never recorded" - which is precisely the ambiguity provenance exists to
    /// remove. This issue renders provenance; it does not gate on it (that is #2519).
    /// </remarks>
    internal static string RenderNoteWithProvenance(AgentMemoryDailyNote note)
    {
        var provenance = string.IsNullOrWhiteSpace(note.Provenance) ? "unknown" : note.Provenance.Trim();
        return $"> [memory provenance: {provenance}]\n\n{note.Content.Trim()}";
    }

    private static async Task<IReadOnlyList<ContextFile>> LoadRecentDailyMemoryFilesAsync(
        IFileSystem fileSystem,
        string workspacePath,
        string? memoryPathOverride,
        CancellationToken cancellationToken,
        ContextFileCache? fileCache = null)
    {
        var memoryRoot = ResolveMemoryRoot(fileSystem, workspacePath, memoryPathOverride);
        if (!fileSystem.Directory.Exists(memoryRoot))
            return [];

        var today = DateTime.Now.Date;
        var targetNames = new HashSet<string>(StringComparer.Ordinal)
        {
            today.ToString("yyyy-MM-dd"),
            today.AddDays(-1).ToString("yyyy-MM-dd")
        };

        var files = fileSystem.Directory.GetFiles(memoryRoot, "*.md")
            .Select(path => new
            {
                FullPath = path,
                Name = fileSystem.Path.GetFileNameWithoutExtension(path),
                RelativePath = fileSystem.Path.GetRelativePath(workspacePath, path).Replace('\\', '/')
            })
            .Where(file => targetNames.Contains(file.Name))
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .ThenBy(file => file.RelativePath, StringComparer.Ordinal)
            .ToList();

        List<ContextFile> result = [];
        foreach (var file in files)
        {
            var content = await ReadPromptTextAsync(fileSystem, file.FullPath, fileCache, cancellationToken);
            if (!string.IsNullOrWhiteSpace(content))
                result.Add(new ContextFile(file.RelativePath, content.Trim()) { Placement = ContextPlacement.Memory });
        }

        return result;
    }

    private static string ResolveMemoryRoot(IFileSystem fileSystem, string workspacePath, string? memoryPathOverride)
    {
        var relative = string.IsNullOrWhiteSpace(memoryPathOverride)
            ? "memory"
            : memoryPathOverride.Trim().Replace('\\', '/');
        if (relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            relative = fileSystem.Path.GetDirectoryName(relative) ?? "memory";

        var memoryRoot = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(workspacePath, relative));
        var workspaceFullPath = fileSystem.Path.GetFullPath(workspacePath);
        var workspacePrefix = workspaceFullPath.TrimEnd(fileSystem.Path.DirectorySeparatorChar, fileSystem.Path.AltDirectorySeparatorChar)
            + fileSystem.Path.DirectorySeparatorChar;
        var comparison = GetPathComparison();
        if (!memoryRoot.StartsWith(workspacePrefix, comparison) &&
            !memoryRoot.Equals(workspaceFullPath, comparison))
            return fileSystem.Path.Combine(workspacePath, "memory");

        return memoryRoot;
    }

    private static bool IsPathUnderWorkspace(string workspacePath, string filePath)
    {
        var workspaceFullPath = Path.GetFullPath(workspacePath);
        var workspacePrefix = workspaceFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var comparison = GetPathComparison();
        return filePath.StartsWith(workspacePrefix, comparison) ||
            filePath.Equals(workspaceFullPath, comparison);
    }

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static IReadOnlyList<ContextContribution> MapHookResults(IReadOnlyList<BeforePromptBuildResult> results)
    {
        List<ContextContribution> contributions = [];
        for (var index = 0; index < results.Count; index++)
        {
            Add(results[index].PrependSystemContext, "prepend", index);
            Add(results[index].AppendSystemContext, "append", index + results.Count);
        }
        return contributions;

        void Add(string? text, string position, int order)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            contributions.Add(new ContextContribution
            {
                Definition = new($"hook-{position}-{order}", "Hook context", "extension",
                    ContextKind.Context, ContextScope.Session, ContextVisibility.Shared, ContextPlacement.Skills,
                    order, ContextRefresh.Interaction | ContextRefresh.ToolBatch | ContextRefresh.SourceChange),
                Lines = [text]
            });
        }
    }

    private static Task<string> ReadPromptTextAsync(
        IFileSystem fileSystem, string path, ContextFileCache? cache, CancellationToken cancellationToken) =>
        cache is null ? fileSystem.File.ReadAllTextAsync(path, cancellationToken) : cache.ReadAsync(path, cancellationToken);
}
