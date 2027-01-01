using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.Diagnostics;
using BotNexus.Agent.Core.ExtensionPoints.Messages;
using BotNexus.Agent.Core.ExtensionPoints.RunCompletion;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;

namespace BotNexus.Agent.Core;

/// <summary>
/// Stateful wrapper around the low-level agent loop.
/// </summary>
/// <remarks>
/// Agent owns the current transcript, emits lifecycle events, executes tools,
/// and exposes queueing APIs for steering and follow-up messages. It enforces
/// single-run concurrency — only one PromptAsync/ContinueAsync may be active at a time.
/// Listeners are awaited in subscription order and are included in the current run's settlement.
/// </remarks>
public sealed class Agent
{
    private static readonly AgentContextTransformer IdentityAgentContextTransformer =
        (messages, _) => Task.FromResult(messages);

    // Creation-time configuration and message transformation.
    private readonly AgentOptions _options;
    private readonly ProviderMessageTransformer _providerMessageTransformer;
    private readonly AgentState _state;
    private readonly AgentContextTransformer _agentContextTransformer;
    private readonly ToolStartupDispatcher _toolStartupDispatcher = new(4);
    // Pending input and run/state synchronization.
    private readonly PendingMessageQueue _steeringQueue;
    private readonly PendingMessageQueue _followUpQueue;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly object _stateLock = new();
    private readonly object _listenersLock = new();

    // Subscriptions and the active run's lifecycle.
    private List<Func<AgentEvent, CancellationToken, Task>> _listeners = [];
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _activeRun;
    private AgentStatus _status = AgentStatus.Idle;
    private bool _skipInitialSteeringPollForNextRun;
    private TaskCompletionSource? _maintenance;
    private bool _admissionClosed;

    /// <summary>
    /// Reserves an idle agent against all run admission until disposal. Returns null when busy
    /// or permanently closed. Disposal is idempotent and wakes queued producers; no model is run.
    /// </summary>
    public IDisposable? TryReserveMaintenance()
    {
        lock (_lifecycleLock)
        {
            if (_admissionClosed || _status != AgentStatus.Idle || _maintenance is not null)
                return null;
            _maintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new MaintenanceReservation(this, _maintenance);
        }
    }

    /// <summary>
    /// Permanently refuses new runs before host teardown begins. Existing runs must still be
    /// aborted and awaited separately. A held maintenance reservation remains valid until released.
    /// </summary>
    public void CloseAdmission()
    {
        lock (_lifecycleLock) _admissionClosed = true;
    }

    private sealed class MaintenanceReservation(Agent owner, TaskCompletionSource completion) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lifecycleLock)
            {
                if (!ReferenceEquals(owner._maintenance, completion)) return;
                owner._maintenance = null;
                completion.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Agent"/> class.
    /// </summary>
    /// <param name="options">The agent configuration options.</param>
    /// <remarks>
    /// Creates internal message queues, copies initial state, and prepares the agent for runs.
    /// The agent starts in Idle status.
    /// </remarks>
    public Agent(AgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxRetryDelayMs is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxRetryDelayMs),
                options.MaxRetryDelayMs,
                "MaxRetryDelayMs must be greater than zero when set.");
        }

        AgentLoopConfig.ValidateToolResultBudget(options.MaxToolResults);
        _options = options;
        _providerMessageTransformer = options.ProviderMessageTransformer ?? DefaultProviderMessageTransformer.TransformAsync;
        _agentContextTransformer = options.AgentContextTransformer ?? IdentityAgentContextTransformer;

        var initial = options.InitialState;
        _state = new AgentState
        {

            SystemContext = initial?.SystemContext,
            Model = initial?.Model ?? options.Model,
            ThinkingLevel = initial?.ThinkingLevel,
            Tools = initial?.Tools ?? [],
            Messages = initial?.Messages ?? []

        };

        _steeringQueue = new PendingMessageQueue(options.SteeringMode);
        _followUpQueue = new PendingMessageQueue(options.FollowUpMode)
        {
            Capacity = DefaultFollowUpQueueCapacity
        };
    }

    /// <summary>
    /// Default bound on undrained follow-up messages (#2438).
    /// </summary>
    /// <remarks>
    /// 64 is chosen as "far above any legitimate human or orchestration burst, far below
    /// anything that could exhaust memory". A person queueing follow-ups behind one turn
    /// realistically sends single digits; sub-agent completion fan-in is bounded by the
    /// concurrent sub-agent cap, which is an order of magnitude below this. Anything that
    /// reaches 64 undrained follow-ups is a runaway producer, and refusing it loudly is the
    /// correct outcome. The bound is per-agent, not global.
    /// </remarks>
    public const int DefaultFollowUpQueueCapacity = 64;

    /// <summary>
    /// Gets the current agent state.
    /// </summary>
    /// <remarks>
    /// Assigning State.Tools or State.Messages copies the provided top-level array.
    /// State mutations are visible immediately but do not affect in-flight runs.
    /// </remarks>
    public AgentState State => _state;

    /// <summary>
    /// Gets the current agent execution status.
    /// </summary>
    /// <remarks>
    /// Thread-safe. Returns Idle, Running, or Aborting.
    /// </remarks>
    public AgentStatus Status
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _status;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the agent will refuse to start a new run right now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the predicate callers must use to decide "queue vs. send". It is defined as
    /// <c>Status != AgentStatus.Idle</c> so that it agrees EXACTLY with the run guard in
    /// <see cref="RunAsync"/>, which rejects any non-Idle status.
    /// </para>
    /// <para>
    /// Testing <c>Status == AgentStatus.Running</c> instead leaves a hole: during
    /// <see cref="AgentStatus.Aborting"/> such a test answers "not running" while the run guard
    /// still throws <c>InvalidOperationException: Agent is already running.</c> Callers then take
    /// the direct-send branch and the turn is lost. Because every soul/cron job for an agent shares
    /// one Agent instance, a dropped turn there silently starves all of that agent's scheduled work
    /// (upstream sytone/botnexus#4688).
    /// </para>
    /// </remarks>
    public bool IsBusy
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _admissionClosed || _maintenance is not null || _status != AgentStatus.Idle;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether steering or follow-up messages are queued.
    /// </summary>
    public bool HasQueuedMessages => _steeringQueue.HasItems || _followUpQueue.HasItems;

    /// <summary>
    /// Gets or sets the maximum number of undrained follow-up messages the agent will hold.
    /// Zero means unbounded.
    /// </summary>
    /// <remarks>
    /// Bounding exists so a producer that can enqueue faster than turns complete (a portal
    /// user hammering follow-up, a webhook fan-in) cannot grow the pending set without limit
    /// while one long turn is in flight (#2438). Enqueue past the bound throws
    /// <see cref="PendingMessageQueueFullException"/>; it never silently drops.
    /// </remarks>
    public int FollowUpQueueCapacity
    {
        get => _followUpQueue.Capacity;
        set => _followUpQueue.Capacity = value;
    }

    /// <summary>
    /// Gets or sets the queue consumption mode for steering messages.
    /// </summary>
    public QueueMode SteeringMode
    {
        get => _steeringQueue.Mode;
        set => _steeringQueue.Mode = value;
    }

    /// <summary>
    /// Gets or sets the queue consumption mode for follow-up messages.
    /// </summary>
    public QueueMode FollowUpMode
    {
        get => _followUpQueue.Mode;
        set => _followUpQueue.Mode = value;
    }

    /// <summary>
    /// Subscribe to agent lifecycle events.
    /// </summary>
    /// <param name="listener">The event listener callback.</param>
    /// <returns>A disposable subscription handle.</returns>
    /// <remarks>
    /// <para>
    /// Listener promises are awaited in subscription order and are included in
    /// the current run's settlement. Listeners also receive the active abort
    /// signal for the current run.
    /// </para>
    /// <para>
    /// agent_end is the final emitted event for a run, but the agent does not
    /// become idle until all awaited listeners for that event have settled.
    /// </para>
    /// <para>
    /// Thread-safe. Can be called while a run is active — new listeners will receive
    /// events from the next turn boundary.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// using var subscription = agent.Subscribe(async (evt, ct) =>
    /// {
    ///     if (evt is MessageUpdateEvent update)
    ///     {
    ///         Console.Write(update.ContentDelta);
    ///     }
    /// });
    /// </code>
    /// </example>
    public IDisposable Subscribe(Func<AgentEvent, CancellationToken, Task> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        lock (_listenersLock)
        {
            _listeners = [.. _listeners, listener];
        }

        return new Subscription(this, listener);
    }

    /// <summary>
    /// Start a new agent run with a user text prompt.
    /// </summary>
    /// <param name="text">The user message text.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>All messages produced during the run (prompts, assistant messages, tool results).</returns>
    /// <remarks>
    /// Convenience overload that wraps the text in a UserMessage.
    /// Blocks until the agent run completes or is aborted.
    /// </remarks>
    public Task<IReadOnlyList<AgentMessage>> PromptAsync(string text, CancellationToken cancellationToken = default)
    {
        return PromptAsync(new UserMessage(text), cancellationToken);
    }

    /// <summary>
    /// Runs exactly one model turn with no tools or completion continuations.
    /// </summary>
    /// <param name="text">The finalization instruction.</param>
    /// <param name="cancellationToken">The run deadline token.</param>
    /// <returns>The messages produced by the single text-only turn.</returns>
    public async Task<IReadOnlyList<AgentMessage>> PromptWithoutToolsAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var result = await RunAsync(
                (context, config, emit, ct) => AgentLoopRunner.RunSingleProviderTurnAsync(
                    new UserMessage(text),
                    context with { Tools = [] },
                    config,
                    emit,
                    ct),
                cancellationToken)
            .ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Start a new agent run with a single message.
    /// </summary>
    /// <param name="message">The message to append to the timeline.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>All messages produced during the run.</returns>
    /// <remarks>
    /// Convenience overload that wraps the message in a list.
    /// </remarks>
    public Task<IReadOnlyList<AgentMessage>> PromptAsync(AgentMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return PromptAsync([message], cancellationToken);
    }

    /// <summary>
    /// Waits for any active run, atomically starts this prompt next, and invokes
    /// <paramref name="onStartedAsync"/> after owning the run slot but before model execution.
    /// </summary>
    public Task<IReadOnlyList<AgentMessage>> PromptWhenAvailableAsync(
        AgentMessage message,
        Func<Task> onStartedAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(onStartedAsync);
        return RunAsync(
            (context, config, emit, ct) => AgentLoopRunner.RunAsync([message], context, config, emit, ct),
            cancellationToken,
            waitForAvailability: true,
            onStartedAsync);
    }

    /// <summary>
    /// Start a new agent run with one or more messages.
    /// </summary>
    /// <param name="messages">The messages to append to the timeline.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>All messages produced during the run.</returns>
    /// <remarks>
    /// <para>
    /// Throws InvalidOperationException if the agent is already running.
    /// Drains queued steering messages before starting the loop.
    /// </para>
    /// <para>
    /// Admitted runs return <see cref="AgentRunMessages"/>, including cancellation evidence captured
    /// before the run slot is released. Cancellation before admission throws without run evidence.
    /// Synthetic runtime terminal messages are not provider turns; their usage remains unknown.
    /// </para>
    /// <para>
    /// All lifecycle events (agent_start, turn_start, message_start/update/end, tool_execution_start/end,
    /// turn_end, agent_end) are emitted and awaited in order.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var result = await agent.PromptAsync("What is the weather?");
    /// var lastMessage = result[^1] as AssistantAgentMessage;
    /// </code>
    /// </example>
    public Task<IReadOnlyList<AgentMessage>> PromptAsync(
        IReadOnlyList<AgentMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        }

        return RunAsync(
            (context, config, emit, ct) => AgentLoopRunner.RunAsync(messages, context, config, emit, ct),
            cancellationToken);
    }

    /// <summary>
    /// Continue an agent loop from the current context without adding a new message.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>All messages produced during the run.</returns>
    /// <remarks>
    /// <para>
    /// Used for retries when the context already has a user message or tool results.
    /// If queued messages exist, drains them and calls PromptAsync instead.
    /// </para>
    /// <para>
    /// <strong>Important:</strong> The last message in context must convert to a user or tool result message
    /// via the configured <see cref="ProviderMessageTransformer"/>. If it doesn't, the LLM provider will reject the request.
    /// </para>
    /// <para>
    /// Throws InvalidOperationException if the last message is from the assistant.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<AgentMessage>> ContinueAsync(CancellationToken cancellationToken = default)
    {
        bool shouldDrainQueues;

        lock (_stateLock)
        {
            shouldDrainQueues = _state.Messages.Count > 0 && _state.Messages[^1] is AssistantAgentMessage;
        }

        if (shouldDrainQueues)
        {
            var queued = DrainQueuedMessagesWithSource(out var fromSteeringQueue);
            if (queued.Count > 0)
            {
                if (fromSteeringQueue)
                {
                    _skipInitialSteeringPollForNextRun = true;
                }

                return PromptAsync(queued, cancellationToken);
            }

            throw new InvalidOperationException("Cannot continue when the last message is from the assistant.");
        }

        return RunAsync(
            (context, config, emit, ct) => AgentLoopRunner.ContinueAsync(context, config, emit, ct),
            cancellationToken);
    }

    /// <summary>
    /// Enqueue a steering message to be injected at the next turn boundary.
    /// </summary>
    /// <param name="message">The message to enqueue.</param>
    /// <remarks>
    /// Steering messages are drained before each LLM call. Use for user interruptions,
    /// context updates, or mid-run corrections. Thread-safe.
    /// </remarks>
    public void Steer(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _steeringQueue.Enqueue(message);
    }

    /// <summary>
    /// Enqueue a follow-up message to be injected after the current run completes.
    /// </summary>
    /// <param name="message">The message to enqueue.</param>
    /// <remarks>
    /// Follow-up messages are drained after the agent finishes a run with no pending tool calls.
    /// Use for chained workflows or continuation prompts. Thread-safe.
    /// </remarks>
    public void FollowUp(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _followUpQueue.Enqueue(message);
    }

    /// <summary>
    /// Clears all enqueued steering messages.
    /// </summary>
    public void ClearSteeringQueue() => _steeringQueue.Clear();

    /// <summary>
    /// Clears all enqueued follow-up messages.
    /// </summary>
    public void ClearFollowUpQueue() => _followUpQueue.Clear();

    /// <summary>
    /// Atomically takes back a previously enqueued follow-up message by reference identity.
    /// </summary>
    /// <param name="message">The exact instance previously passed to <see cref="FollowUp"/>.</param>
    /// <returns><c>true</c> when the message was still pending and has been removed.</returns>
    /// <remarks>
    /// Exists so a caller that enqueued a follow-up against a run which then settled without
    /// consuming it can reclaim the message and re-deliver it, rather than leaving it stranded
    /// in an idle agent's queue that will never be drained again (#2438). The removal is atomic
    /// against the run loop's own drain, so the message is taken by exactly one of the two -
    /// never both, never neither. Reference identity means only the caller's own instance is
    /// reclaimed; concurrently queued follow-ups from other producers are untouched.
    /// </remarks>
    public bool TryReclaimFollowUp(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return _followUpQueue.TryRemove(message);
    }

    /// <summary>
    /// Clears both steering and follow-up message queues.
    /// </summary>
    public void ClearAllQueues()
    {
        _steeringQueue.Clear();
        _followUpQueue.Clear();
    }

    /// <summary>
    /// Abort the currently running agent loop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sets status to Aborting, cancels the internal CancellationTokenSource, and waits
    /// for the active run to settle. Swallows OperationCanceledException.
    /// </para>
    /// <para>
    /// Thread-safe. No-op if the agent is already idle.
    /// </para>
    /// </remarks>
    public async Task AbortAsync()
    {
        Task? activeRunTask;
        CancellationTokenSource? cts;

        lock (_lifecycleLock)
        {
            if (_status == AgentStatus.Idle)
            {
                return;
            }

            _status = AgentStatus.Aborting;
            activeRunTask = _activeRun?.Task;
            cts = _cts;
        }

        cts?.Cancel();
        if (activeRunTask is not null)
        {
            try
            {
                await activeRunTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>
    /// Wait for the agent to become idle.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <remarks>
    /// Returns immediately if already idle. Otherwise, waits for the active run to settle.
    /// Thread-safe.
    /// </remarks>
    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task? activeRunTask;
        lock (_lifecycleLock)
        {
            activeRunTask = _activeRun?.Task;
            if (_status == AgentStatus.Idle || activeRunTask is null)
            {
                return;
            }
        }

        await activeRunTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reset the agent to a clean initial state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Cancels any active run, clears all message queues, clears the message timeline,
    /// and resets error/streaming/pending state. Sets status to Idle.
    /// </para>
    /// <para>
    /// Use with caution — this discards the conversation history.
    /// </para>
    /// </remarks>
    public void Reset()
    {
        lock (_lifecycleLock)
        {
            if (_maintenance is not null)
                throw new InvalidOperationException("Agent is reserved for maintenance.");
            ClearAllQueues();
            lock (_stateLock)
            {
                _state.Messages = [];
                _state.SetErrorMessage(null);
                _state.SetStreamingMessage(null);
                _state.SetPendingToolCalls([]);
            }
        }
    }

    private async Task<IReadOnlyList<AgentMessage>> RunAsync(
        Func<AgentContext, AgentLoopConfig, Func<AgentEvent, Task>, CancellationToken, Task<IReadOnlyList<AgentMessage>>> runner,
        CancellationToken cancellationToken,
        bool waitForAvailability = false,
        Func<Task>? onStartedAsync = null)
    {
        CancellationTokenSource linkedCts;
        TaskCompletionSource activeRun;
        while (true)
        {
            await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task? priorRun = null;
            try
            {
                lock (_lifecycleLock)
                {
                    ObjectDisposedException.ThrowIf(_admissionClosed, this);
                    if (_status != AgentStatus.Idle || _maintenance is not null)
                    {
                        if (!waitForAvailability)
                        {
                            throw new InvalidOperationException("Agent is already running.");
                        }

                        priorRun = _maintenance?.Task ?? _activeRun?.Task;
                    }
                    else
                    {
                        linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        activeRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _cts = linkedCts;
                        _activeRun = activeRun;
                        _status = AgentStatus.Running;
                        break;
                    }
                }
            }
            finally
            {
                _runLock.Release();
            }

            if (priorRun is null)
            {
                continue;
            }
            await priorRun.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var agentRunId = AgentRunId.Create();
        var preparationFailure = new PreparationFailure();
        IReadOnlyList<GuardObservation> observedGuards = [];
        var evidenceLock = new object();
        var runMessages = new List<AgentMessage>();
        var pendingToolCalls = new HashSet<string>(StringComparer.Ordinal);
        RunCompletionResult? completion = null;
        async Task EmitRunEventAsync(AgentEvent evt, CancellationToken token)
        {
            lock (evidenceLock)
            {
                switch (evt)
                {
                    case MessageEndEvent end:
                        if (end.Message is not UserMessage)
                            runMessages.Add(end.Message);
                        break;
                    case ToolExecutionStartEvent start:
                        pendingToolCalls.Add(start.ToolCallId);
                        break;
                    case ToolExecutionEndEvent end:
                        pendingToolCalls.Remove(end.ToolCallId);
                        break;
                    case AgentEndEvent end:
                        completion = end.Completion;
                        break;
                }
            }
            await HandleEventAsync(evt with { AgentRunId = agentRunId }, token).ConfigureAwait(false);
        }

        AgentRunMessages Snapshot(IReadOnlyList<AgentMessage> messages, AssistantAgentMessage? synthetic = null,
            IReadOnlyList<AgentMessage>? evidenceMessages = null)
        {
            var token = completion?.Status == RunCompletionStatus.Cancelled
                ? cancellationToken.IsCancellationRequested ? cancellationToken
                    : linkedCts.IsCancellationRequested ? linkedCts.Token : new CancellationToken(true)
                : CancellationToken.None;
            lock (evidenceLock)
            {
                return new AgentRunMessages(messages, agentRunId, completion, pendingToolCalls, token, synthetic, evidenceMessages);
            }
        }

        lock (_stateLock)
        {
            _state.AgentRunId = agentRunId;
            _state.RunStartIndex = _state.Messages.Count;
            _state.SetErrorMessage(null);
            _state.SetLastCompletion(null);
        }

        try
        {
            if (onStartedAsync is not null)
            {
                await onStartedAsync().ConfigureAwait(false);
            }

            var messages = await runner(
                    BuildContextSnapshot(),
                    BuildLoopConfig() with
                    {
                        AgentRunId = agentRunId,
                        PreparationFailure = preparationFailure,
                        GuardEvidenceObserver = guards => observedGuards = guards,
                        TrustedHistoryApplied = count =>
                        {
                            lock (_stateLock)
                                _state.RunStartIndex = count;
                        },
                        PreparedContextApplied = prepared =>
                        {
                            lock (_stateLock)
                            {
                                _state.SystemContext = prepared.SystemContext;
                                _state.Messages = prepared.Messages.ToArray();
                                _state.Tools = prepared.Tools;
                            }
                        }
                    },
                    @event => EmitRunEventAsync(@event, linkedCts.Token),
                    linkedCts.Token)
                .ConfigureAwait(false);
            return Snapshot(messages);
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
            var abortedMessage = new AssistantAgentMessage(
                Content: string.Empty,
                FinishReason: BotNexus.Agent.Providers.Core.Models.StopReason.Aborted,
                ErrorMessage: "Operation aborted",
                Timestamp: DateTimeOffset.UtcNow);

            lock (_stateLock)
            {
                _state.SetErrorMessage(abortedMessage.ErrorMessage);
                var messages = _state.Messages.ToList();
                messages.Add(abortedMessage);
                _state.Messages = messages;
            }

            try
            {
                await EmitRunEventAsync(
                        new AgentEndEvent(
                            [abortedMessage],
                            null,
                            DateTimeOffset.UtcNow,
                            new RunCompletionResult(
                                RunCompletionStatus.Cancelled,
                                [],
                                RunStopReason.Cancellation,
                                "The run was cancelled.") { GuardObservations = observedGuards }) { AgentRunId = agentRunId },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception listenerEx)
            {
                if (_options.DiagnosticObserver is { } observer)
                    DiagnosticNotification.Report(observer, $"Listener error during agent_end: {listenerEx.Message}");
            }

            runMessages.Add(abortedMessage);
            return Snapshot(runMessages, abortedMessage);
        }
        catch (Exception ex)
        {
            var detail = preparationFailure.Describe(ex, _options.DiagnosticObserver, agentRunId,
                _options.SessionId ?? _options.GenerationSettings.SessionId);
            var failureMessage = new AssistantAgentMessage(
                Content: string.Empty,
                FinishReason: BotNexus.Agent.Providers.Core.Models.StopReason.Error,
                ErrorMessage: detail,
                Timestamp: DateTimeOffset.UtcNow);

            lock (_stateLock)
            {
                _state.SetErrorMessage(detail);
                var messages = _state.Messages.ToList();
                messages.Add(failureMessage);
                _state.Messages = messages;
            }

            try
            {
                await EmitRunEventAsync(
                        new AgentEndEvent(
                            [failureMessage],
                            null,
                            DateTimeOffset.UtcNow,
                            new RunCompletionResult(
                                RunCompletionStatus.Failed,
                                [],
                                Detail: detail) { GuardObservations = observedGuards }) { AgentRunId = agentRunId },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception listenerEx)
            {
                if (_options.DiagnosticObserver is { } observer)
                    DiagnosticNotification.Report(observer, $"Listener error during agent_end: {listenerEx.Message}");
            }

            runMessages.Add(failureMessage);
            // Preserve the core failure return contract; the gateway can separately project the
            // captured timeline without changing collection membership for existing core callers.
            return Snapshot([failureMessage], failureMessage, runMessages);
        }
        finally
        {
            linkedCts.Dispose();
            lock (_stateLock)
            {
                _state.SetIsRunning(false);
            }

            lock (_lifecycleLock)
            {
                _cts = null;
                _activeRun = null;
                _status = AgentStatus.Idle;
            }

            activeRun.TrySetResult();
        }
    }

    private AgentContext BuildContextSnapshot()
    {
        lock (_stateLock)
        {
            return new AgentContext(
                _state.SystemContext,
                _state.Messages.ToList(),
                _state.Tools.ToList());
        }
    }

    private AgentLoopConfig BuildLoopConfig()
    {
        BotNexus.Agent.Providers.Core.Models.LlmModel model;
        BotNexus.Agent.Providers.Core.Models.ThinkingLevel? thinkingLevel;
        var skipInitialSteeringPoll = _skipInitialSteeringPollForNextRun;
        _skipInitialSteeringPollForNextRun = false;
        lock (_stateLock)
        {
            model = _state.Model;
            thinkingLevel = _state.ThinkingLevel;
        }

        var generationSettings = CloneGenerationSettings(_options.GenerationSettings);
        generationSettings = generationSettings with { Reasoning = thinkingLevel };
        if (!string.IsNullOrWhiteSpace(_options.SessionId))
        {
            generationSettings = generationSettings with { SessionId = _options.SessionId };
        }

        // Name arguments for clarity without changing the record's positional compatibility or evaluation order.
        return new AgentLoopConfig(
            Model: model,
            LlmClient: _options.LlmClient,
            ProviderMessageTransformer: _providerMessageTransformer,
            AgentContextTransformer: _agentContextTransformer,
            ProviderExecutionOptionsProvider: _options.ProviderExecutionOptionsProvider,
            SteeringMessageProvider: BuildMessageProvider(_steeringQueue, _options.SteeringMessageProvider),
            FollowUpMessageProvider: BuildMessageProvider(_followUpQueue, _options.FollowUpMessageProvider),
            ToolExecutionMode: _options.ToolExecutionMode,
            ToolExecutionPolicy: _options.ToolExecutionPolicy,
            ToolResultTransformer: _options.ToolResultTransformer,
            GenerationSettings: generationSettings,
            MaxRetryDelayMs: _options.MaxRetryDelayMs,
            SkipInitialSteeringPoll: skipInitialSteeringPoll,
            ToolTimeout: _options.ToolTimeout ?? TimeSpan.FromSeconds(120),
            ClaimAudit: _options.ClaimAudit,
            ContextCompactionService: BuildContextCompactionService(),
            ToolExecutionPolicyTimeout: _options.ToolExecutionPolicyTimeout,
            DiagnosticObserver: _options.DiagnosticObserver,
            SuspensionRegistry: _options.SuspensionRegistry,
            AuthProfile: _options.AuthProfile,
            RetryRandomnessProvider: null,
            MaxToolOutputBytes: _options.MaxToolOutputBytes,
            ToolAuditGate: _options.ToolAuditGate,
            ToolExecutionDecisionObserver: _options.ToolExecutionDecisionObserver,
            ToolResultTextTransformer: _options.ToolResultTextTransformer,
            RunCompletionPolicy: _options.RunCompletionPolicy,
            MaxCompletionContinuations: _options.MaxCompletionContinuations,
            CredentialInvalidationService: _options.CredentialInvalidationService,
            RecoveryCoordinator: _options.RecoveryCoordinator,
            RecoveryAdmissionTimeout: _options.RecoveryAdmissionTimeout,
            ToolProgressPolicy: _options.ToolProgressPolicy,
            MaxToolResults: _options.MaxToolResults,
            ProviderRequestContextProvider: _options.ProviderRequestContextProvider,
            ToolCapacityObserver: _options.ToolCapacityObserver,
            PromptContextProvider: BuildPromptContextProvider())
        {
            ProviderExecutionPreparer = _options.ProviderExecutionPreparer,
            TrustedContextCompactionService = _options.TrustedContextCompactionService,
            ToolStartupDispatcher = _toolStartupDispatcher
        };
    }

    private Func<ContextRefreshBoundary, CancellationToken, Task<AgentSystemContext>>? BuildPromptContextProvider()
    {
        var provider = _options.PromptContextProvider;
        if (provider is null)
            return null;
        return async (boundary, cancellationToken) =>
        {
            var refreshed = await provider(boundary, cancellationToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                _state.SystemContext = refreshed.SystemContext;
                _state.Tools = refreshed.Tools;
            }
            return refreshed;
        };
    }

    private Func<CancellationToken, Task<AgentContext?>>? BuildContextCompactionService()
    {
        if (_options.ContextCompactionService is null)
        {
            return null;
        }

        return async cancellationToken =>
        {
            var refreshed = await _options.ContextCompactionService(cancellationToken).ConfigureAwait(false);
            if (refreshed is null)
            {
                return null;
            }

            lock (_stateLock)
            {
                _state.SystemContext = refreshed.SystemContext;
                _state.Messages = refreshed.Messages;
                _state.Tools = refreshed.Tools;
            }

            return refreshed;
        };
    }

    private static GenerationOptions CloneGenerationSettings(GenerationOptions source)
    {
        return source with { };
    }

    private static AgentMessageProvider BuildMessageProvider(
        PendingMessageQueue queue,
        AgentMessageProvider? extra)
    {
        return async cancellationToken =>
        {
            var messages = queue.Drain().ToList();
            if (extra is not null)
            {
                var extraMessages = await extra(cancellationToken).ConfigureAwait(false);
                if (extraMessages.Count > 0)
                {
                    messages.AddRange(extraMessages);
                }
            }

            return messages;
        };
    }

    private IReadOnlyList<AgentMessage> DrainQueuedMessages()
    {
        return DrainQueuedMessagesWithSource(out _);
    }

    private IReadOnlyList<AgentMessage> DrainQueuedMessagesWithSource(out bool fromSteeringQueue)
    {
        var steering = _steeringQueue.Drain().ToList();
        if (steering.Count > 0)
        {
            fromSteeringQueue = true;
            return steering;
        }

        fromSteeringQueue = false;
        return _followUpQueue.Drain().ToList();
    }

    private async Task HandleEventAsync(AgentEvent @event, CancellationToken cancellationToken)
    {
        ProcessEvent(@event);

        List<Func<AgentEvent, CancellationToken, Task>> listenersSnapshot;
        lock (_listenersLock)
        {
            listenersSnapshot = [.. _listeners];
        }

        foreach (var listener in listenersSnapshot)
        {
            try
            {
                await listener(@event, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_options.DiagnosticObserver is { } observer)
                    DiagnosticNotification.Report(observer, $"Listener threw: {ex.Message}");
            }
        }
    }

    private void ProcessEvent(AgentEvent @event)
    {
        lock (_stateLock)
        {
            switch (@event)
            {
                case MessageStartEvent messageStart:
                    if (messageStart.Message is AssistantAgentMessage startingAssistant)
                    {
                        _state.SetStreamingMessage(startingAssistant);
                    }
                    break;
                case MessageUpdateEvent messageUpdate:
                    _state.SetStreamingMessage(messageUpdate.Message);
                    if (_state.Messages.Count > 0 && _state.Messages[^1] is AssistantAgentMessage)
                    {
                        var updatedMessages = _state.Messages.ToList();
                        updatedMessages[^1] = messageUpdate.Message;
                        _state.Messages = updatedMessages;
                    }
                    break;
                case MessageEndEvent messageEnd:
                {
                    if (messageEnd.Message is AssistantAgentMessage)
                    {
                        _state.SetStreamingMessage(null);
                        var finalizedMessages = _state.Messages.ToList();
                        finalizedMessages.Add(messageEnd.Message);
                        _state.Messages = finalizedMessages;
                        break;
                    }
                    var messages = _state.Messages.ToList();
                    messages.Add(messageEnd.Message);
                    _state.Messages = messages;
                    break;
                }
                case ToolExecutionStartEvent toolStart:
                {
                    var pending = _state.PendingToolCalls.ToHashSet(StringComparer.Ordinal);
                    pending.Add(toolStart.ToolCallId);
                    _state.SetPendingToolCalls(pending);
                    break;
                }
                case ToolExecutionEndEvent toolEnd:
                {
                    var pending = _state.PendingToolCalls.ToHashSet(StringComparer.Ordinal);
                    pending.Remove(toolEnd.ToolCallId);
                    _state.SetPendingToolCalls(pending);
                    break;
                }
                case TurnEndEvent turnEnd when !string.IsNullOrWhiteSpace(turnEnd.Message.ErrorMessage):
                    _state.SetErrorMessage(turnEnd.Message.ErrorMessage);
                    break;
                case AgentEndEvent agentEnd:
                    _state.SetStreamingMessage(null);
                    _state.SetIsRunning(false);
                    _state.SetLastCompletion(agentEnd.Completion);
                    break;
                case AgentStartEvent:
                    _state.SetIsRunning(true);
                    break;
            }
        }
    }

    private void Unsubscribe(Func<AgentEvent, CancellationToken, Task> listener)
    {
        lock (_listenersLock)
        {
            var copy = _listeners.ToList();
            copy.Remove(listener);
            _listeners = copy;
        }
    }

    private sealed class Subscription(Agent owner, Func<AgentEvent, CancellationToken, Task> listener) : IDisposable
    {
        private int _disposed;

        /// <summary>
        /// Executes dispose.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            owner.Unsubscribe(listener);
        }
    }
}
