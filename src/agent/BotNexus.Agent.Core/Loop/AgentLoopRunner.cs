using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.Diagnostics;
using BotNexus.Agent.Core.ExtensionPoints.Messages;
using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Core.ExtensionPoints.RunCompletion;
using BotNexus.Agent.Core.ExtensionPoints.ToolResults;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Resilience;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Core.Loop;

/// <summary>
/// Agent loop that works with AgentMessage throughout.
/// Transforms to provider Message[] only at the LLM call boundary.
/// </summary>
/// <remarks>
/// Implements the core turn loop: drain steering → call LLM → execute tools → drain steering → repeat.
/// Follow-up messages trigger an additional loop cycle after all turns settle.
/// </remarks>
public static class AgentLoopRunner
{
    /// <summary>
    /// Start a new agent run by appending prompts to the context timeline.
    /// </summary>
    /// <param name="prompts">The messages to append before running the loop.</param>
    /// <param name="context">The current agent context.</param>
    /// <param name="config">The loop configuration.</param>
    /// <param name="emit">The event emission callback.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>All new messages produced during the run.</returns>
    /// <remarks>
    /// Emits AgentStartEvent, TurnStartEvent, then MessageStart/End for each prompt,
    /// then enters the main loop. Used by Agent.PromptAsync.
    /// </remarks>
    public static Task<IReadOnlyList<AgentMessage>> RunAsync(
        IReadOnlyList<AgentMessage> prompts,
        AgentContext context,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        CancellationToken cancellationToken)
        => ExecuteAdmittedAsync(config, emit, cancellationToken,
            (admitted, sink) => RunAsyncCore(prompts, context, admitted, sink, cancellationToken));

    private static async Task<IReadOnlyList<AgentMessage>> RunAsyncCore(
        IReadOnlyList<AgentMessage> prompts,
        AgentContext context,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        CancellationToken cancellationToken)
    {
        AgentLoopConfig.ValidateToolResultBudget(config.MaxToolResults);
        cancellationToken.ThrowIfCancellationRequested();

        config.ProviderExecutionRunState?.SetPriorHistory(context.Messages);
        var runStartIndex = context.Messages.Count;
        var timeline = context.Messages.ToList();
        var newMessages = new List<AgentMessage>(prompts.Count);
        var metrics = new RunMetricsAccumulator(DateTimeOffset.UtcNow);

        await emit(new AgentStartEvent(DateTimeOffset.UtcNow)).ConfigureAwait(false);
        await emit(new TurnStartEvent(DateTimeOffset.UtcNow)).ConfigureAwait(false);

        foreach (var prompt in prompts)
        {
            await emit(new MessageStartEvent(prompt, DateTimeOffset.UtcNow)).ConfigureAwait(false);
            timeline.Add(prompt);
            newMessages.Add(prompt);
            await emit(new MessageEndEvent(prompt, DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }

        await RunLoopAsync(
                new AgentContext(context.SystemContext, timeline, context.Tools),
                newMessages,
                config,
                emit,
                metrics,
                cancellationToken,
                runStartIndex,
                firstTurn: true)
            .ConfigureAwait(false);

        return newMessages;
    }

    /// <summary>
    /// Executes exactly one provider turn. This path deliberately bypasses steering, follow-up,
    /// compaction, completion continuation, leaked-tool recovery, and tool dispatch.
    /// </summary>
    /// <param name="prompt">The sole message appended before the provider call.</param>
    /// <param name="context">The existing conversation context; its tool set is ignored.</param>
    /// <param name="config">Provider conversion and generation settings.</param>
    /// <param name="emit">The event sink for the one-turn lifecycle.</param>
    /// <param name="cancellationToken">The absolute caller deadline.</param>
    /// <returns>The prompt and the single assistant response.</returns>
    public static Task<IReadOnlyList<AgentMessage>> RunSingleProviderTurnAsync(
        AgentMessage prompt,
        AgentContext context,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        CancellationToken cancellationToken)
        => ExecuteAdmittedAsync(config, emit, cancellationToken,
            (admitted, sink) => RunSingleProviderTurnAsyncCore(prompt, context, admitted, sink, cancellationToken));

    private static async Task<IReadOnlyList<AgentMessage>> RunSingleProviderTurnAsyncCore(
        AgentMessage prompt,
        AgentContext context,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        CancellationToken cancellationToken)
    {
        AgentLoopConfig.ValidateToolResultBudget(config.MaxToolResults);
        cancellationToken.ThrowIfCancellationRequested();

        config.ProviderExecutionRunState?.SetPriorHistory(context.Messages);
        var startedAt = DateTimeOffset.UtcNow;
        var messages = context.Messages.ToList();

        await emit(new AgentStartEvent(startedAt)).ConfigureAwait(false);
        await emit(new TurnStartEvent(startedAt)).ConfigureAwait(false);
        await emit(new MessageStartEvent(prompt, DateTimeOffset.UtcNow)).ConfigureAwait(false);
        messages.Add(prompt);
        await emit(new MessageEndEvent(prompt, DateTimeOffset.UtcNow)).ConfigureAwait(false);

        var capacityGuard = new ToolNonProgressGuard(
            config.ToolProgressPolicy ?? DefaultToolProgressPolicy.EvaluateAsync, config.GuardEvidenceObserver,
            config.MaxToolResults, config.AgentRunId, config.ToolCapacityObserver);
        var singleGeneration = config.GenerationSettings with { CancellationToken = cancellationToken, ToolChoiceMode = ToolChoice.None };
        var singlePrepared = await PrepareExecutionAsync(config, new AgentContext(context.SystemContext, messages, []), singleGeneration, cancellationToken).ConfigureAwait(false);
        config = singlePrepared.Config;
        context = singlePrepared.Context;
        var transformed = config.AgentContextTransformer is null
            ? messages
            : (await config.AgentContextTransformer(messages, cancellationToken).ConfigureAwait(false)).ToList();
        var providerContext = await ContextConverter.ToProviderContext(
                new AgentContext(context.SystemContext, transformed, []),
                config.ProviderMessageTransformer,
                cancellationToken)
            .ConfigureAwait(false);
        providerContext = await ProjectRequestContextAsync(providerContext, capacityGuard.Capacity, config, cancellationToken)
            .ConfigureAwait(false);
        var executionOptions = config.ProviderExecutionPreparer is null
            ? await config.ProviderExecutionOptionsProvider(config.Model.Provider, cancellationToken).ConfigureAwait(false)
            : singlePrepared.Execution;
        var generationOptions = singlePrepared.Generation;
        executionOptions = await PairRequestAsync(config, providerContext, generationOptions, executionOptions, cancellationToken).ConfigureAwait(false);
        var stream = config.LlmClient.StreamSimple(config.Model, providerContext, generationOptions, executionOptions);
        var messageCountBeforeAssistant = messages.Count;
        var assistant = await StreamAccumulator
            .AccumulateAsync(stream, emit, cancellationToken, messages)
            .ConfigureAwait(false);
        if (messages.Count > messageCountBeforeAssistant)
            messages[^1] = assistant;
        else
            messages.Add(assistant);

        await emit(new TurnEndEvent(assistant, [], DateTimeOffset.UtcNow)).ConfigureAwait(false);
        var endedAt = DateTimeOffset.UtcNow;
        var metrics = new RunMetricsAccumulator(startedAt);
        metrics.IncrementTurns();
        metrics.AddTokens(assistant.Usage?.InputTokens, assistant.Usage?.OutputTokens);
        var completion = assistant.FinishReason switch
        {
            StopReason.Aborted => new RunCompletionResult(
                RunCompletionStatus.Cancelled, [], RunStopReason.Cancellation, assistant.ErrorMessage),
            StopReason.Error => new RunCompletionResult(
                RunCompletionStatus.Failed, [], Detail: assistant.ErrorMessage),
            _ => RunCompletionResult.Completed
        };
        IReadOnlyList<AgentMessage> runMessages = new List<AgentMessage> { prompt, assistant };
        await emit(new AgentEndEvent(runMessages, metrics.ToMetrics(endedAt), endedAt, completion))
            .ConfigureAwait(false);
        return runMessages;
    }

    /// <summary>
    /// Continue an agent loop from the current context without adding a new message.
    /// </summary>
    /// <param name="context">The current agent context.</param>
    /// <param name="config">The loop configuration.</param>
    /// <param name="emit">The event emission callback.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>All new messages produced during the run.</returns>
    /// <remarks>
    /// <para>
    /// Used for retries when the context already has a user message or tool results.
    /// </para>
    /// <para>
    /// <strong>Important:</strong> The last message in context must convert to a user or tool result message
    /// via ProviderMessageTransformer. If it doesn't, the LLM provider will reject the request.
    /// </para>
    /// <para>
    /// Throws InvalidOperationException if the last message is from the assistant.
    /// </para>
    /// </remarks>
    public static Task<IReadOnlyList<AgentMessage>> ContinueAsync(
        AgentContext context,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        CancellationToken cancellationToken)
        => ExecuteAdmittedAsync(config, emit, cancellationToken,
            (admitted, sink) => ContinueAsyncCore(context, admitted, sink, cancellationToken));

    private static async Task<IReadOnlyList<AgentMessage>> ContinueAsyncCore(
        AgentContext context,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        CancellationToken cancellationToken)
    {
        AgentLoopConfig.ValidateToolResultBudget(config.MaxToolResults);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Messages.Count == 0)
        {
            throw new InvalidOperationException("Cannot continue: no messages in context");
        }

        if (context.Messages[^1] is AssistantAgentMessage)
        {
            throw new InvalidOperationException("Cannot continue when the last message is from the assistant.");
        }

        config.ProviderExecutionRunState?.SetPriorHistory(context.Messages);
        var runStartIndex = context.Messages.Count;
        var newMessages = new List<AgentMessage>();
        var metrics = new RunMetricsAccumulator(DateTimeOffset.UtcNow);
        await emit(new AgentStartEvent(DateTimeOffset.UtcNow)).ConfigureAwait(false);
        await emit(new TurnStartEvent(DateTimeOffset.UtcNow)).ConfigureAwait(false);

        await RunLoopAsync(context, newMessages, config, emit, metrics, cancellationToken, runStartIndex, firstTurn: true)
            .ConfigureAwait(false);

        return newMessages;
    }

    private static async Task<IReadOnlyList<AgentMessage>> ExecuteAdmittedAsync(
        AgentLoopConfig config, Func<AgentEvent, Task> emit, CancellationToken cancellationToken,
        Func<AgentLoopConfig, Func<AgentEvent, Task>, Task<IReadOnlyList<AgentMessage>>> execute)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = config.AgentRunId ?? AgentRunId.Create();
        var preparationFailure = config.PreparationFailure ?? new PreparationFailure();
        var prepare = config.ProviderExecutionPreparer;
        using var preparationState = new ProviderExecutionRunState(config.Model);
        var ended = false;
        var started = false;
        IReadOnlyList<GuardObservation> observedGuards = [];
        var priorGuardObserver = config.GuardEvidenceObserver;
        async Task Sink(AgentEvent evt)
        {
            if (evt is AgentStartEvent) started = true;
            if (evt is AgentEndEvent) ended = true;
            await emit(evt with { AgentRunId = id }).ConfigureAwait(false);
        }
        try
        {
            return await execute(config with
            {
                AgentRunId = id,
                ProviderExecutionRunState = preparationState,
                ProviderExecutionOptionsProvider = (provider, token) => preparationFailure.ObserveAsync(
                    () => config.ProviderExecutionOptionsProvider(provider, token)),
                ProviderExecutionPreparer = prepare is null ? null : (request, token) =>
                    preparationFailure.ObserveAsync(() => prepare(request, token)),
                GuardEvidenceObserver = guards =>
                {
                    observedGuards = guards;
                    priorGuardObserver?.Invoke(guards);
                }
            }, Sink).ConfigureAwait(false);
        }
        catch (Exception ex) when (config.AgentRunId is null && started && !ended)
        {
            var cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var detail = cancelled ? "Operation aborted" : preparationFailure.Describe(ex,
                config.DiagnosticObserver, id, config.GenerationSettings.SessionId);
            var failure = new AssistantAgentMessage(string.Empty,
                FinishReason: cancelled ? StopReason.Aborted : StopReason.Error,
                ErrorMessage: detail, Timestamp: DateTimeOffset.UtcNow);
            await Sink(new AgentEndEvent([failure], null, DateTimeOffset.UtcNow,
                new RunCompletionResult(cancelled ? RunCompletionStatus.Cancelled : RunCompletionStatus.Failed,
                    [], cancelled ? RunStopReason.Cancellation : null, detail) { GuardObservations = observedGuards })).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task RunLoopAsync(
        AgentContext currentContext,
        List<AgentMessage> newMessages,
        AgentLoopConfig config,
        Func<AgentEvent, Task> emit,
        RunMetricsAccumulator metrics,
        CancellationToken cancellationToken,
        int runStartIndex,
        bool firstTurn)
    {
        var messages = currentContext.Messages.ToList();
        using var toolResultContextLease = new ToolResultContextLease();
        IReadOnlyList<AgentMessage> followUpSeed = [];
        var completionContinuationAttempts = 0;
        RunCompletionDecision? lastCompletionDecision = null;
        var nonProgressGuard = new ToolNonProgressGuard(
            config.ToolProgressPolicy ?? DefaultToolProgressPolicy.EvaluateAsync, config.GuardEvidenceObserver,
            config.MaxToolResults, config.AgentRunId, config.ToolCapacityObserver);

        // #2519: taint accumulation is scoped to the whole RUN, not to each provider turn. The
        // laundering path this closes is inherently multi-turn - the model fetches a page on one
        // turn, reasons about it on the next, and calls memory_save on a third - so a per-turn
        // window would be clean again by the time the write happens and would enforce nothing.
        // Monotonic within the scope: nothing here can clear an accumulated taint.
        using var taintScope = TurnTaintScope.Begin();

        // Post-turn claim auditor (#1600, #1661): each completed turn is audited against the
        // tools that executed ON THAT TURN, so a no-tool fabrication turn is flagged even
        // when an earlier turn in the same run used a backing tool. Auditing is turn-scoped
        // rather than run-scoped to match the prompt trip-wire ("a matching tool result in
        // THIS turn"); the final turn is audited by the same per-turn pass.

        while (true)
        {
            var pendingMessages = followUpSeed.Count > 0
                ? followUpSeed.ToList()
                : (config.SkipInitialSteeringPoll
                    ? []
                    : (await GetMessagesAsync(config.SteeringMessageProvider, cancellationToken).ConfigureAwait(false)).ToList());
            config = config with { SkipInitialSteeringPoll = false };
            followUpSeed = [];

            var hasMoreToolCalls = true;

            // #1845: system-injected side turns (e.g. a pre-compaction memory flush) arrive as
            // steered messages carrying UserMessage.DeferWhileBusy. Held aside here while the run
            // still has pending tool calls so the flush cannot consume the loop's continuation and
            // abandon the original in-flight task. Released only at a genuine idle boundary, where
            // it runs as a normal user turn after the original work has settled.
            var deferredMessages = new List<AgentMessage>();

            while (hasMoreToolCalls || pendingMessages.Count > 0 || deferredMessages.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // #1710/#4302: give every provider turn a durable compaction opportunity. This
                // boundary is after the preceding tool batch and its result persistence have fully
                // completed, but before the next provider context is built, so it cannot split an
                // assistant-call/tool-result pair. It also covers the first turn and outer-loop
                // follow-ups without a second cadence path. When compaction applies, replace the
                // live in-memory snapshot so the provider sees the summary and retained tail rather
                // than the stale pre-compaction tool chain (#4121).
                if (config.ProviderExecutionPreparer is not null || config.TrustedContextCompactionService is not null)
                {
                    // Admit queued messages once before preparation or trusted replacement. The
                    // resulting live timeline owns them; do not append them again after compaction.
                    if (!hasMoreToolCalls && pendingMessages.Count == 0 && deferredMessages.Count > 0)
                    {
                        pendingMessages = deferredMessages;
                        deferredMessages = [];
                    }
                    foreach (var pending in pendingMessages)
                    {
                        await emit(new MessageStartEvent(pending, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                        messages.Add(pending);
                        newMessages.Add(pending);
                        await emit(new MessageEndEvent(pending, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                    }
                    pendingMessages.Clear();
                }
                var admittedInput = new AgentContext(currentContext.SystemContext, [.. messages, .. pendingMessages], currentContext.Tools);
                var prepared = await PrepareExecutionAsync(config, admittedInput,
                    config.GenerationSettings with { CancellationToken = cancellationToken }, cancellationToken).ConfigureAwait(false);
                config = prepared.Config;
                currentContext = prepared.Context;
                if (config.ProviderExecutionPreparer is not null)
                {
                    messages = prepared.Context.Messages.ToList();
                    newMessages.Clear();
                    newMessages.AddRange(messages.Skip(runStartIndex));
                }
                TrustedContextTransition? transition = null;
                AgentContext? refreshedContext;
                if (config.TrustedContextCompactionService is { } trustedCompactor)
                {
                    var runState = config.ProviderExecutionRunState ?? throw new ProviderPreparationException();
                    var opportunity = new TrustedContextCompactionRequest(runState.Run, currentContext, runState.PriorHistoryCount);
                    transition = await trustedCompactor(opportunity, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    transition?.Consume(opportunity, cancellationToken);
                    refreshedContext = transition?.Context;
                }
                else
                {
                    refreshedContext = await MaybeCompactAsync(config, cancellationToken).ConfigureAwait(false);
                }
                if (refreshedContext is not null)
                {
                    currentContext = refreshedContext;
                    messages = refreshedContext.Messages.ToList();
                    if (config.ProviderExecutionPreparer is not null || transition is not null)
                    {
                        prepared = await PrepareExecutionAsync(config, refreshedContext with { Messages = [.. messages, .. pendingMessages] },
                            config.GenerationSettings with { CancellationToken = cancellationToken }, cancellationToken, transition).ConfigureAwait(false);
                        config = prepared.Config;
                        currentContext = prepared.Context;
                        messages = prepared.Context.Messages.ToList();
                        if (transition is not null)
                            runStartIndex = transition.PriorHistoryCount;
                        newMessages.Clear();
                        newMessages.AddRange(messages.Skip(runStartIndex));
                    }
                    NotifyContextReplaced(currentContext.Tools);
                    DiagnosticNotification.Report(config.DiagnosticObserver,
                        "Proactive durable compaction applied before the next provider turn; live context resynchronized.");
                }

                if (config.PromptContextProvider is { } refreshPrompt)
                {
                    var boundary = firstTurn || pendingMessages.Count > 0 || (!hasMoreToolCalls && deferredMessages.Count > 0)
                        ? ContextRefreshBoundary.Interaction
                        : ContextRefreshBoundary.ToolBatch;
                    var promptContext = await refreshPrompt(boundary, cancellationToken).ConfigureAwait(false);
                    currentContext = new AgentContext(promptContext.SystemContext, currentContext.Messages, promptContext.Tools);
                }

                // Release deferred (defer-while-busy) messages only once the original run is idle:
                // no more tool calls in flight and nothing else already queued for this turn.
                if (!hasMoreToolCalls && pendingMessages.Count == 0 && deferredMessages.Count > 0)
                {
                    pendingMessages = deferredMessages;
                    deferredMessages = new List<AgentMessage>();
                }

                if (!firstTurn)
                {
                    await emit(new TurnStartEvent(DateTimeOffset.UtcNow)).ConfigureAwait(false);
                }
                else
                {
                    firstTurn = false;
                }

                foreach (var pending in pendingMessages)
                {
                    await emit(new MessageStartEvent(pending, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                    messages.Add(pending);
                    newMessages.Add(pending);
                    await emit(new MessageEndEvent(pending, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                }

                pendingMessages.Clear();

                var generationOptions = config.GenerationSettings with { CancellationToken = cancellationToken };
                var executionOptions = config.ProviderExecutionPreparer is null
                    ? await config.ProviderExecutionOptionsProvider(config.Model.Provider, cancellationToken).ConfigureAwait(false)
                    : prepared.Execution;
                var messageCountBeforeAssistant = messages.Count;
                var assistantMessage = await ExecuteWithRetryAsync(
                        messages,
                        currentContext.SystemContext,
                        currentContext.Tools,
                        config,
                        generationOptions,
                        executionOptions,
                        emit,
                        toolResultContextLease,
                        nonProgressGuard,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (messages.Count > messageCountBeforeAssistant)
                {
                    messages[messages.Count - 1] = assistantMessage;
                }
                else
                {
                    messages.Add(assistantMessage);
                }

                newMessages.Add(assistantMessage);

                // #1709 / #2432: some Copilot transports deliver a tool call as invoke/tool_use
                // XML in the assistant TEXT channel with a non-ToolUse finish reason, so the
                // continuation guard below never dispatches it. Recover such leaked calls before the
                // guard: parse the markup into real tool calls, strip it from the text, and promote
                // the turn to ToolUse. Complements the Tier 1 sanitizer (#1699) that only strips the
                // markup for delivery.
                //
                // #2432: this now fires from a DECLARED capability rather than speculatively for
                // every provider. Before, every provider in the platform paid a regex scan of every
                // assistant turn -- and, worse, risked having genuine prose containing well-formed
                // invoke markup rewritten into an executed tool call -- to compensate for one
                // transport's defect. Providers that declare RecoversLeakedToolCallMarkup keep the
                // recovery behaviour for successful Stop turns; everyone else gets their text
                // left alone. Never promote an unsuccessful terminal into executable tool calls.
                if (assistantMessage.FinishReason == StopReason.Stop
                    && assistantMessage.ToolCalls is not { Count: > 0 }
                    && config.LlmClient.GetCapabilities(config.Model).RecoversLeakedToolCallMarkup)
                {
                    var recovery = LeakedToolCallRecovery.Recover(assistantMessage.Content);
                    if (recovery.RecoveredCalls.Count > 0)
                    {
                        assistantMessage = assistantMessage with
                        {
                            Content = recovery.CleanedText,
                            ToolCalls = recovery.RecoveredCalls,
                            FinishReason = StopReason.ToolUse,
                        };
                        messages[messages.Count - 1] = assistantMessage;
                        newMessages[newMessages.Count - 1] = assistantMessage;
                    }
                }
                // #3296: StopReason.Sensitive is deliberately NOT part of this early-return.
                // Content filtering is a safety outcome, not an infrastructure failure, so a
                // filtered turn settles through the ordinary turn-completion path and its
                // TurnEndEvent/AgentEndEvent carry the normal metrics and tool-result list. It
                // still cannot continue the run: tool dispatch below is gated on ToolUse, so a
                // filtered turn sets hasMoreToolCalls = false and the loop exits at the next
                // boundary unless the caller has genuinely queued more work.
                if (assistantMessage.FinishReason is StopReason.Error or StopReason.Aborted)
                {
                    metrics.IncrementTurns();
                    metrics.AddTokens(assistantMessage.Usage?.InputTokens, assistantMessage.Usage?.OutputTokens);
                    await emit(new TurnEndEvent(assistantMessage, [], DateTimeOffset.UtcNow)).ConfigureAwait(false);
                    var endTime = DateTimeOffset.UtcNow;
                    var status = assistantMessage.FinishReason == StopReason.Aborted
                        ? RunCompletionStatus.Cancelled
                        : RunCompletionStatus.Failed;
                    var stopReason = assistantMessage.FinishReason == StopReason.Aborted
                        ? RunStopReason.Cancellation
                        : (RunStopReason?)null;
                    await emit(new AgentEndEvent(
                        messages.Skip(runStartIndex).ToList(),
                        metrics.ToMetrics(endTime),
                        endTime,
                        new RunCompletionResult(
                            status,
                            [],
                            stopReason,
                            assistantMessage.ErrorMessage) { GuardObservations = nonProgressGuard.Evidence })).ConfigureAwait(false);
                    return;
                }

                // #1666: dispatch tool calls only when the provider terminated the turn with
                // a ToolUse stop reason. A truncated turn (Length/content filter/stream EOF)
                // can still surface a parsed -- but half-formed -- tool call; executing it
                // would run with incomplete/garbled arguments. Every provider promotes a
                // legitimate, complete tool call to ToolUse at the parser/provider layer, so
                // this guard blocks only the truncated case and never a real tool turn.
                hasMoreToolCalls = assistantMessage.FinishReason == StopReason.ToolUse
                    && assistantMessage.ToolCalls is { Count: > 0 };
                var executionContext = new AgentContext(
                    currentContext.SystemContext,
                    messages,
                    currentContext.Tools);

                var toolResults = hasMoreToolCalls
                    ? await ToolExecutor.ExecuteAsync(
                            executionContext,
                            assistantMessage,
                            config,
                            emit,
                            cancellationToken)
                        .ConfigureAwait(false)
                    : [];

                var turnToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var toolResult in toolResults)
                {
                    messages.Add(toolResult);
                    newMessages.Add(toolResult);
                    turnToolNames.Add(toolResult.ToolName);
                }

                metrics.IncrementTurns();
                metrics.AddTokens(assistantMessage.Usage?.InputTokens, assistantMessage.Usage?.OutputTokens);
                metrics.AddToolCalls(toolResults.Count);

                if (hasMoreToolCalls && nonProgressGuard.WouldReachAbsoluteLimit(toolResults.Count))
                {
                    // Count the whole retained batch before boundary callbacks can cancel or
                    // stall. ObserveAsync's hard-edge path invokes no progress-policy callback.
                    var budget = await nonProgressGuard.ObserveAsync(
                        assistantMessage.ToolCalls!, toolResults, cancellationToken).ConfigureAwait(false);
                    nonProgressGuard.Record(budget, "terminal");
                    await FinalizeBudgetAsync(messages, newMessages, currentContext, config, emit,
                        metrics, budget, nonProgressGuard.Capacity, nonProgressGuard.Evidence, lastCompletionDecision, completionContinuationAttempts,
                        assistantMessage, toolResults, turnToolNames, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await emit(new TurnEndEvent(assistantMessage, toolResults, DateTimeOffset.UtcNow))
                    .ConfigureAwait(false);

                // Audit this turn's user-facing message against the tools that ran on THIS
                // turn only (#1661). Run-scoped auditing previously let an earlier tool turn
                // "back" a later no-tool fabrication turn for the whole run.
                await AuditClaimsAsync(config, assistantMessage, turnToolNames, emit).ConfigureAwait(false);

                var nonProgress = hasMoreToolCalls
                    ? await nonProgressGuard.ObserveAsync(
                            assistantMessage.ToolCalls!,
                            toolResults,
                            cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                if (nonProgress is { WarningReady: true })
                {
                    nonProgressGuard.Record(nonProgress, "warning");
                    var guidance = BuildNonProgressGuidance(nonProgress);
                    var feedback = new BotNexus.Agent.Core.Types.UserMessage(guidance);
                    await emit(new MessageStartEvent(feedback, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                    messages.Add(feedback);
                    newMessages.Add(feedback);
                    await emit(new MessageEndEvent(feedback, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                }

                var drained = (await GetMessagesAsync(config.SteeringMessageProvider, cancellationToken).ConfigureAwait(false))
                    .ToList();
                if (drained.Any(message => message is BotNexus.Agent.Core.Types.UserMessage { DeferWhileBusy: false }))
                {
                    nonProgressGuard.Reset();
                }

                cancellationToken.ThrowIfCancellationRequested();
                var hasUserSteer = drained.Any(message => message is BotNexus.Agent.Core.Types.UserMessage { DeferWhileBusy: false });
                if (nonProgress is { ShouldStop: true } && !hasUserSteer)
                {
                    // Preserve the assistant call and all of its tool results in the transcript,
                    // then stop as incomplete instead of converting repeated no-progress into success.
                    nonProgressGuard.Record(nonProgress, "terminal");
                    var detail = BuildNonProgressStopDetail(nonProgress);
                    try
                    {
                        config.DiagnosticObserver?.Invoke(detail);
                    }
                    catch
                    {
                        // Diagnostics are advisory and cannot change the terminal disposition.
                    }

                    var endTime = DateTimeOffset.UtcNow;
                    await emit(new AgentEndEvent(
                        messages.Skip(runStartIndex).ToList(),
                        metrics.ToMetrics(endTime),
                        endTime,
                        new RunCompletionResult(
                            RunCompletionStatus.Parked,
                            ["tool-non-progress"],
                            RunStopReason.ToolNonProgress,
                            Detail: detail,
                            Evidence: $"Repeated {nonProgress.Kind} tool outcomes without observable progress.",
                            ContinuationOwner: "user",
                            WakeCondition: "Provide new direction or resume after changing the underlying state.") { GuardObservations = nonProgressGuard.Evidence }))
                        .ConfigureAwait(false);
                    return;
                }

                // #1845: a defer-while-busy message (memory flush) that lands mid-flight is pulled
                // out of this turn's injection set and held until the loop reaches idle. Only the
                // mid-loop drain is filtered; the initial steering poll is left untouched so the
                // genuinely-idle flush path is unchanged.
                ExtractDeferWhileBusy(drained, deferredMessages);
                pendingMessages = drained;
            }

            // #2478: pre-flight abort check at the exact point the pending-message drain decides
            // whether to START a fresh loop iteration. Every other ThrowIfCancellationRequested in
            // this file guards work INSIDE a turn; none of them guarded the decision to begin a new
            // one from a queued follow-up. Without this, a follow-up enqueued through the #2438
            // enqueue-then-verify-then-reclaim seam could be drained and dispatched after its
            // originating request was already cancelled, starting a run nothing holds a
            // cancellation handle for.
            //
            // The check runs BEFORE GetMessagesAsync deliberately: the drain is destructive, and
            // draining under a cancelled token would remove the message from the queue and then
            // abort at the next in-loop check, losing it silently - precisely the defect #2388
            // describes. Aborting first leaves the follow-up pending, so it stays reclaimable via
            // Agent.TryReclaimFollowUp / PendingMessageQueue.TryRemove and the gateway boundary can
            // re-deliver it on the normal send path. The cancellation itself surfaces through the
            // existing reporting surface: Agent.RunAsync catches this OperationCanceledException and
            // emits the aborted AssistantAgentMessage plus AgentEndEvent. No new cancellation model,
            // no new event type, no silent drop.
            cancellationToken.ThrowIfCancellationRequested();

            var followUps = await GetMessagesAsync(config.FollowUpMessageProvider, cancellationToken).ConfigureAwait(false);
            if (followUps.Count > 0)
            {
                followUpSeed = followUps;
                continue;
            }

            if (config.RunCompletionPolicy is not null)
            {
                lastCompletionDecision = ValidateCompletionDecision(
                    await config.RunCompletionPolicy(cancellationToken).ConfigureAwait(false));
                if (lastCompletionDecision.Status == RunCompletionStatus.Working)
                {
                    if (completionContinuationAttempts >= config.EffectiveMaxCompletionContinuations)
                    {
                        break;
                    }

                    completionContinuationAttempts++;
                    followUpSeed = [BuildCompletionContinuation(lastCompletionDecision, completionContinuationAttempts)];
                    continue;
                }
            }

            break;
        }

        var completion = BuildCompletionResult(lastCompletionDecision, completionContinuationAttempts) with { GuardObservations = nonProgressGuard.Evidence };
        var endTime2 = DateTimeOffset.UtcNow;
        await emit(new AgentEndEvent(
            messages.Skip(runStartIndex).ToList(),
            metrics.ToMetrics(endTime2),
            endTime2,
            completion)).ConfigureAwait(false);
    }

    private static async Task FinalizeBudgetAsync(
        List<AgentMessage> messages, List<AgentMessage> newMessages, AgentContext context,
        AgentLoopConfig config, Func<AgentEvent, Task> emit, RunMetricsAccumulator metrics,
        ToolNonProgressObservation observation, ToolCapacitySnapshot capacity, IReadOnlyList<GuardObservation> guardObservations,
        RunCompletionDecision? priorDecision,
        int continuationAttempts, AssistantAgentMessage boundaryMessage,
        IReadOnlyList<ToolResultAgentMessage> boundaryResults, IReadOnlySet<string> boundaryToolNames,
        CancellationToken cancellationToken)
    {
        var evidence = new ToolResultBudgetEvidence(config.MaxToolResults, observation.TotalResults,
            observation.TotalResults - config.MaxToolResults);
        var detail = $"Tool result budget exhausted (absolute-tool-result-limit): {evidence.ExecutedResults} executed results, limit {evidence.Limit}, overshoot {evidence.Overshoot}. " +
            "The entire batch is retained. Work remains incomplete; no side effects will be retried automatically.";
        // One absolute deadline also bounds lifecycle listeners. Caller cancellation ends generation,
        // but cannot prevent the controlled message/end notifications from persisting the decision.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var summaryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var summaryToken = summaryCancellation.Token;
        var summaryMessages = new List<AgentMessage>();
        AssistantAgentMessage? assistant = null;
        AssistantAgentMessage? emittedSummary = null;
        var assistantEndEmitted = false;

        void ThrowIfSummaryCancelled()
        {
            // The deadline's WaitAsync callback can resume this lane before cancellation
            // propagates to the linked token. Consult the source tokens before any work.
            deadline.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            summaryToken.ThrowIfCancellationRequested();
        }

        // A provider may ignore ToolChoice.None. No summary call is executable, so neither
        // streaming observers nor transcript consumers may see it as an attempted dispatch.
        // Copy snapshots rather than mutating provider-owned partials; retain text and usage.
        static AssistantAgentMessage SanitizeSummary(AssistantAgentMessage message) => message with
        {
            ToolCalls = null,
            ContentBlocks = message.ContentBlocks?.Where(block => block is not ToolCallContent).ToList()
        };

        async Task EmitSummaryAsync(AgentEvent evt)
        {
            ThrowIfSummaryCancelled();
            evt = evt switch
            {
                MessageStartEvent { Message: AssistantAgentMessage message } start => start with { Message = SanitizeSummary(message) },
                MessageUpdateEvent update => update with
                {
                    Message = SanitizeSummary(update.Message), ToolCallId = null, ToolName = null, ArgumentsDelta = null
                },
                MessageEndEvent { Message: AssistantAgentMessage message } end => end with { Message = SanitizeSummary(message) },
                _ => evt
            };
            // MessageEnd may have reached Agent.ProcessEvent before a listener fails or stalls.
            // Do not append that same assistant a second time during controlled terminalization.
            if (evt is MessageEndEvent { Message: AssistantAgentMessage completed })
            {
                assistantEndEmitted = true;
                emittedSummary = completed;
            }
            await emit(evt).WaitAsync(summaryToken).ConfigureAwait(false);
        }

        async Task EmitTerminalAsync(AgentEvent evt)
        {
            try
            {
                // Invoke even after the deadline: the synchronous state transition precedes
                // listener waits. Never allow callback cancellation to escape this terminal lane.
                await emit(evt).WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Only this already-decided budget finalizer isolates authoritative callbacks.
            }
        }

        // Preserve completed-turn ordering and emit once, inside the already-decided lane.
        // A failed/stalled boundary listener cannot replace Parked with cancellation or failure.
        await EmitTerminalAsync(new TurnEndEvent(boundaryMessage, boundaryResults, DateTimeOffset.UtcNow))
            .ConfigureAwait(false);
        await AuditClaimsAsync(config, boundaryMessage, boundaryToolNames, EmitTerminalAsync).ConfigureAwait(false);

        try
        {
            ThrowIfSummaryCancelled();
            var steering = await GetMessagesAsync(config.SteeringMessageProvider, summaryToken)
                .WaitAsync(summaryToken).ConfigureAwait(false);
            foreach (var message in steering)
            {
                await EmitSummaryAsync(new MessageStartEvent(message, DateTimeOffset.UtcNow)).ConfigureAwait(false);
                messages.Add(message);
                newMessages.Add(message);
                await EmitSummaryAsync(new MessageEndEvent(message, DateTimeOffset.UtcNow)).ConfigureAwait(false);
            }
            var summaryGeneration = config.GenerationSettings with
            {
                CancellationToken = summaryToken, MaxTokens = Math.Clamp(config.GenerationSettings.MaxTokens ?? 1024, 1, 1024),
                ToolChoiceMode = ToolChoice.None, Reasoning = null, ThinkingBudgets = null
            };
            var summaryPrepared = await PrepareExecutionAsync(config, new AgentContext(context.SystemContext, messages, []), summaryGeneration, summaryToken).ConfigureAwait(false);
            config = summaryPrepared.Config;
            context = summaryPrepared.Context;
            var prompt = new BotNexus.Agent.Core.Types.UserMessage(
                "[Tool result budget] " + detail +
                " Summarize existing evidence, prior failures and unresolved work only. Do not claim completion or request tools.");
            await EmitSummaryAsync(new TurnStartEvent(DateTimeOffset.UtcNow)).ConfigureAwait(false);
            await EmitSummaryAsync(new MessageStartEvent(prompt, DateTimeOffset.UtcNow)).ConfigureAwait(false);
            messages.Add(prompt);
            newMessages.Add(prompt);
            await EmitSummaryAsync(new MessageEndEvent(prompt, DateTimeOffset.UtcNow)).ConfigureAwait(false);
            // Abandoned transformers and producers must never hold either live run list.
            var isolatedContext = messages.ToList();
            var transformed = config.AgentContextTransformer is null ? isolatedContext
                : (await config.AgentContextTransformer(isolatedContext, summaryToken).WaitAsync(summaryToken).ConfigureAwait(false)).ToList();
            var providerContext = await ContextConverter.ToProviderContext(
                new AgentContext(context.SystemContext, transformed, []), config.ProviderMessageTransformer, summaryToken)
                .WaitAsync(summaryToken).ConfigureAwait(false);
            providerContext = await ProjectRequestContextAsync(providerContext, capacity, config, summaryToken)
                .WaitAsync(summaryToken).ConfigureAwait(false);
            var execution = config.ProviderExecutionPreparer is null
                ? await config.ProviderExecutionOptionsProvider(config.Model.Provider, summaryToken).WaitAsync(summaryToken).ConfigureAwait(false)
                : summaryPrepared.Execution;
            var generation = config.GenerationSettings with
            {
                CancellationToken = summaryToken,
                MaxTokens = Math.Clamp(config.GenerationSettings.MaxTokens ?? 1024, 1, 1024),
                ToolChoiceMode = ToolChoice.None,
                Reasoning = null,
                ThinkingBudgets = null
            };
            // The deadline bounds asynchronous work, not synchronous user code invoked to
            // obtain a stream. Providers/callbacks must return promptly; do not spawn orphan
            // invocations to pretend that synchronous code can be forcibly interrupted.
            ThrowIfSummaryCancelled();
            execution = await PairRequestAsync(config, providerContext, generation, execution, summaryToken).ConfigureAwait(false);
            var stream = config.LlmClient.StreamSimple(config.Model, providerContext, generation, execution);
            // Do not race the accumulator itself against WaitAsync: its emitter and channel reads
            // observe cancellation, so it fully unwinds before its isolated partial is inspected.
            assistant = await StreamAccumulator.AccumulateAsync(stream, EmitSummaryAsync, summaryToken, summaryMessages)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            detail += ex is OperationCanceledException ? " Summary cancelled or timed out." : " Summary generation failed.";
            if (!assistantEndEmitted && summaryMessages.LastOrDefault() is AssistantAgentMessage partial)
            {
                assistant = partial with
                {
                    FinishReason = ex is OperationCanceledException ? StopReason.Aborted : StopReason.Error,
                    ErrorMessage = "Budget summary interrupted.",
                    ToolCalls = null,
                    ContentBlocks = partial.ContentBlocks?.Where(block => block is not ToolCallContent).ToList()
                };
            }
            else
            {
                assistant = summaryMessages.LastOrDefault() as AssistantAgentMessage;
            }
        }
        if (assistant is not null)
        {
            // Accumulator return/partial storage is independent of the sanitized event surface,
            // including result-only and failed-listener paths. Keep terminal messages identical.
            assistant = emittedSummary ?? SanitizeSummary(assistant);
            messages.Add(assistant);
            newMessages.Add(assistant);
            metrics.IncrementTurns();
            metrics.AddTokens(assistant.Usage?.InputTokens, assistant.Usage?.OutputTokens);
            if (!assistantEndEmitted)
                await EmitTerminalAsync(new MessageEndEvent(assistant, DateTimeOffset.UtcNow)).ConfigureAwait(false);
            await EmitTerminalAsync(new TurnEndEvent(assistant, [], DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        var open = (priorDecision?.OpenItemIds ?? []).Append("tool-result-budget").Distinct().ToArray();
        var end = DateTimeOffset.UtcNow;
        await EmitTerminalAsync(new AgentEndEvent(newMessages.ToArray(), metrics.ToMetrics(end), end,
            new RunCompletionResult(RunCompletionStatus.Parked, open, RunStopReason.ToolResultBudget,
                detail, detail, "user", "Review retained evidence and explicitly start a new run with new direction.",
                continuationAttempts, evidence) { GuardObservations = guardObservations })).ConfigureAwait(false);
    }

    private static string BuildNonProgressGuidance(ToolNonProgressObservation observation)
        => observation.Guidance
            ?? "[Tool progress guard] Repeated tool calls produced no observable progress. Check for new state or evidence, change the approach, or ask the user for direction instead of repeating the same operation.";

    private static string BuildNonProgressStopDetail(ToolNonProgressObservation observation)
        => $"Tool non-progress guard stopped the loop after {observation.ConsecutiveCount} consecutive {observation.Kind} outcomes. " +
            "Executed tool results are retained. The run is incomplete; provide new direction or change the underlying state before resuming.";

    private static RunCompletionDecision ValidateCompletionDecision(RunCompletionDecision decision)
    {
        if (decision.Status != RunCompletionStatus.Parked)
        {
            return decision;
        }

        var hasValidReason = decision.StopReason is { } reason && Enum.IsDefined(reason);
        var hasStructuredEvidence = !string.IsNullOrWhiteSpace(decision.Evidence)
            && !string.IsNullOrWhiteSpace(decision.ContinuationOwner)
            && !string.IsNullOrWhiteSpace(decision.WakeCondition);
        if (hasValidReason && hasStructuredEvidence)
        {
            return decision;
        }

        return RunCompletionDecision.Continue(
            decision.OpenItemIds,
            "The host reported parked work without a complete structured stop disposition; " +
            "a reason, evidence, continuation owner, and wake condition are all required.");
    }

    private static BotNexus.Agent.Core.Types.UserMessage BuildCompletionContinuation(RunCompletionDecision decision, int attempt)
    {
        var openItems = decision.OpenItemIds.Count == 0
            ? "(identities unavailable)"
            : string.Join(", ", decision.OpenItemIds);
        var detail = string.IsNullOrWhiteSpace(decision.Detail) ? string.Empty : $"\nEvaluator detail: {decision.Detail}";
        return new BotNexus.Agent.Core.Types.UserMessage(
            $"[Runtime completion gate: continuation {attempt}]\n" +
            "The prior assistant response was progress, not successful completion. " +
            "Continue the same authorized loop now. Do not repeat the progress summary.\n" +
            $"Open actionable checklist items: {openItems}.{detail}");
    }

    private static RunCompletionResult BuildCompletionResult(
        RunCompletionDecision? decision,
        int continuationAttempts)
    {
        if (decision is null || decision.Status == RunCompletionStatus.Completed)
        {
            return RunCompletionResult.Completed with { ContinuationAttempts = continuationAttempts };
        }

        if (decision.Status == RunCompletionStatus.Parked)
        {
            return new RunCompletionResult(
                RunCompletionStatus.Parked,
                decision.OpenItemIds,
                decision.StopReason,
                decision.Detail,
                decision.Evidence,
                decision.ContinuationOwner,
                decision.WakeCondition,
                continuationAttempts);
        }

        return new RunCompletionResult(
            RunCompletionStatus.IncompleteWithoutStopReason,
            decision.OpenItemIds,
            Detail: decision.Detail,
            ContinuationAttempts: continuationAttempts);
    }

    /// <summary>
    /// Runs the post-turn claim auditor (#1600, #1661) over a single completed turn's
    /// user-facing assistant message and emits a <see cref="ClaimAuditEvent"/> when one or
    /// more artifact-shaped claims have no backing tool call <em>on that turn</em>. No-op
    /// when the auditor is not configured, is disabled, the turn produced no assistant
    /// message, or the message was an error/abort placeholder.
    /// </summary>
    /// <param name="config">The loop configuration carrying the auditor options.</param>
    /// <param name="turnMessage">The assistant message produced on the turn being audited.</param>
    /// <param name="turnToolNames">The names of the tools that executed on this turn only.</param>
    /// <param name="emit">The event emission callback.</param>
    private static async Task AuditClaimsAsync(
        AgentLoopConfig config,
        AssistantAgentMessage? turnMessage,
        IReadOnlySet<string> turnToolNames,
        Func<AgentEvent, Task> emit)
    {
        if (config.ClaimAudit is not { Enabled: true } options || turnMessage is null)
        {
            return;
        }

        // Only audit a real, completed user-facing message. Error/abort placeholders are
        // surfaced through their own paths and are not narration to verify.
        //
        // #3296: a content-filtered turn (StopReason.Sensitive) is excluded for the same reason.
        // The provider truncated or suppressed the text as a safety decision, so whatever survived
        // is a fragment of an intent the model never got to finish, not a claim it is asserting.
        // Auditing it would generate unbacked-claim noise about text the model was prevented from
        // completing. This exclusion is deliberate, not inherited: before #3296 the Completions
        // content_filter arm mapped to StopReason.Error and was excluded by the Error clause below,
        // so remapping it to Sensitive would otherwise have silently pulled filtered turns INTO the
        // auditor as a side effect of a mapping fix.
        if (turnMessage.FinishReason is StopReason.Error or StopReason.Aborted or StopReason.Sensitive)
        {
            return;
        }

        var result = ClaimAuditor.Audit(turnMessage.Content, turnToolNames, options);
        if (!result.HasUnbackedClaims)
        {
            return;
        }

        await emit(new ClaimAuditEvent(result, turnMessage, DateTimeOffset.UtcNow)).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<AgentMessage>> GetMessagesAsync(
        AgentMessageProvider? getMessages,
        CancellationToken cancellationToken)
    {
        if (getMessages is null)
        {
            return [];
        }

        return await getMessages(cancellationToken).ConfigureAwait(false) ?? [];
    }

    /// <summary>
    /// Moves any defer-while-busy user messages (#1845 - e.g. a pre-compaction memory flush)
    /// out of <paramref name="drained"/> and into <paramref name="deferred"/>, preserving order.
    /// A defer-while-busy message must not be injected into a turn while the run still has
    /// pending tool calls, because the model typically answers such a system side turn with plain
    /// text; injecting it mid-chain would let that plain-text turn terminate the loop and abandon
    /// the original in-flight task. Non-deferred messages are left in place and drive turns as usual.
    /// </summary>
    private static void ExtractDeferWhileBusy(List<AgentMessage> drained, List<AgentMessage> deferred)
    {
        if (drained.Count == 0)
        {
            return;
        }

        for (var i = drained.Count - 1; i >= 0; i--)
        {
            if (drained[i] is BotNexus.Agent.Core.Types.UserMessage { DeferWhileBusy: true })
            {
                deferred.Insert(0, drained[i]);
                drained.RemoveAt(i);
            }
        }
    }

    private static void NotifyContextReplaced(IReadOnlyList<IAgentTool> tools)
    {
        foreach (var tool in tools)
        {
            if (tool is IContextReplacementAwareTool contextAwareTool)
                contextAwareTool.OnContextReplaced();
        }
    }

    /// <summary>
    /// Mid-loop auto-compaction (#1710/#4121/#4379). Awaits
    /// <see cref="AgentLoopConfig.ContextCompactionService"/> and returns a replacement context when the
    /// persisted session changed. Required compaction failures fail closed; cancellation propagates.
    /// </summary>
    private static async Task<AgentContext?> MaybeCompactAsync(AgentLoopConfig config, CancellationToken cancellationToken)
    {
        if (config.ContextCompactionService is null)
        {
            return null;
        }

        try
        {
            return await config.ContextCompactionService(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProactiveCompactionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Hosts that have not declared compaction required retain the historical best-effort
            // behavior. A host that crossed its threshold uses ProactiveCompactionException instead,
            // which is deliberately not swallowed above (#4379).
            if (config.DiagnosticObserver is { } observer)
                DiagnosticNotification.Report(observer,
                    $"Proactive durable compaction failed before a provider turn; continuing with the existing bounded overflow recovery. {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Computes the wall-clock delay before a transient-failure retry (#3035).
    /// <para>
    /// Two defects motivated extracting this. First, the delay was <em>purely deterministic</em>, so every
    /// agent throttled by the shared provider endpoint at the same instant slept for an identical interval
    /// and woke in lockstep, re-triggering the throttle - a self-inflicted thundering herd. Bounded
    /// one-sided jitter from <see cref="AgentLoopConfig.RetryRandomnessProvider"/> desynchronises them.
    /// </para>
    /// <para>
    /// Second, a server-supplied <c>Retry-After</c> was honoured <em>verbatim with no ceiling at all</em>,
    /// so one malformed or hostile header could park a turn for hours. It is now clamped to the same
    /// ceiling as the local backoff. Jitter is applied to the local backoff only: a <c>Retry-After</c> is
    /// an explicit server instruction, and stretching it past what the server asked for would be the
    /// caller second-guessing the provider. The clamp is applied <em>after</em> jitter so the ceiling is a
    /// true hard bound rather than one the jitter can overshoot.
    /// </para>
    /// Internal rather than private so the schedule can be asserted directly at both pinned bounds of the
    /// randomness source; the awaited delay alone cannot distinguish jitter applied from jitter removed.
    /// </summary>
    /// <param name="backoffMs">The current un-jittered exponential backoff (500/1000/2000...).</param>
    /// <param name="retryAfter">The server-supplied <c>Retry-After</c>, when the provider sent one.</param>
    /// <param name="config">Supplies the ceiling and the randomness seam.</param>
    internal static int ComputeRetryDelayMs(int backoffMs, TimeSpan? retryAfter, AgentLoopConfig config)
    {
        var ceiling = config.EffectiveMaxRetryDelayMs;

        double candidate;
        if (retryAfter is { } after)
        {
            // A negative Retry-After is nonsense; floor it at zero rather than producing a negative delay.
            candidate = Math.Max(0d, after.TotalMilliseconds);
        }
        else
        {
            var random = (config.RetryRandomnessProvider ?? RetryJitter.DefaultRandomSource)();
            candidate = RetryJitter.ApplyMs(backoffMs, random);
        }

        return (int)Math.Min(candidate, ceiling);
    }

    private static async Task<Context> ProjectRequestContextAsync(
        Context context, ToolCapacitySnapshot capacity, AgentLoopConfig config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new ProviderRequestContext(capacity);
        var section = await (config.ProviderRequestContextProvider ?? DefaultProviderRequestContextProvider.RenderAsync)(request, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(section))
            section = await DefaultProviderRequestContextProvider.RenderAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // Copy only the provider message list. Never expose this dynamic section to transforms,
        // stored run lists, result leases, compaction or the cache-stable system prefix.
        return context with { Messages = [.. context.Messages, new BotNexus.Agent.Providers.Core.Models.UserMessage(
            new UserMessageContent(section ?? throw new InvalidOperationException("Missing default capacity section.")),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { IsRequestOnlyContext = true }] };
    }

    private static async Task<(AgentLoopConfig Config, AgentContext Context, GenerationOptions Generation, ProviderExecutionOptions? Execution)> PrepareExecutionAsync(
        AgentLoopConfig config, AgentContext context, GenerationOptions generation, CancellationToken cancellationToken,
        TrustedContextTransition? transition = null)
    {
        const int maxAttempts = 4;
        var backoffMs = 500;
        ProviderTransientPreparationException? exhausted = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await PrepareExecutionCoreAsync(config, context, generation, cancellationToken, transition).ConfigureAwait(false);
            }
            catch (ProviderTransientPreparationException exception)
            {
                exhausted = exception;
                if (attempt >= maxAttempts - 1)
                    break;
                await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                backoffMs *= 2;
            }
        }
        if (exhausted is not null)
            throw exhausted;
        throw new ProviderPreparationException();
    }

    private static async Task<(AgentLoopConfig Config, AgentContext Context, GenerationOptions Generation, ProviderExecutionOptions? Execution)> PrepareExecutionCoreAsync(
        AgentLoopConfig config, AgentContext context, GenerationOptions generation, CancellationToken cancellationToken,
        TrustedContextTransition? transition = null)
    {
        if (config.ProviderExecutionPreparer is null)
        {
            if (transition is not null)
            {
                var staticState = config.ProviderExecutionRunState ?? throw new ProviderPreparationException();
                cancellationToken.ThrowIfCancellationRequested();
                if (!staticState.Run.IsActive) throw new ProviderPreparationException();
                var replacement = context.Messages.Take(transition.PriorHistoryCount).ToArray();
                staticState.CommitTransition(transition.PriorHistoryCount, replacement);
                cancellationToken.ThrowIfCancellationRequested();
                if (!staticState.Run.IsActive) throw new ProviderPreparationException();
                config.TrustedHistoryApplied?.Invoke(transition.PriorHistoryCount);
                config.PreparedContextApplied?.Invoke(context);
            }
            return (config, context, generation, null);
        }
        var execution = await config.ProviderExecutionOptionsProvider(config.Model.Provider, cancellationToken).ConfigureAwait(false);
        var state = config.ProviderExecutionRunState ?? throw new ProviderPreparationException();
        var lastUser = context.Messages.OfType<BotNexus.Agent.Core.Types.UserMessage>().LastOrDefault(user => !string.IsNullOrWhiteSpace(user.Content));
        if (state.Previous is null && lastUser is null) throw new ProviderPreparationException();
        if (lastUser?.Content.Length > 256 * 1024) throw new ProviderPreparationException();
        var prepared = await config.ProviderExecutionPreparer(new(state.Configured, context, generation, execution,
            state.Run, state.Previous, lastUser?.Content, context.Messages.OfType<BotNexus.Agent.Core.Types.UserMessage>().Any(user => user.Images is { Count: > 0 })), cancellationToken).ConfigureAwait(false)
            ?? throw new ProviderPreparationException();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.Run.IsActive || prepared.Model is null || prepared.Context is null || prepared.Generation is null
                || prepared.Generation.MaxTokens is <= 0 || prepared.Generation.ContextWindow is <= 0
                || generation.MaxTokens is <= 0 || generation.ContextWindow is <= 0
                || (prepared.Invocation is { } binding && !binding.BelongsTo(state.Run))
                || prepared.Model.ContextWindow <= 0 || prepared.Model.MaxTokens <= 0
                || (state.Previous is { } previous && (prepared.Model.Id != previous.Model.Id || prepared.Model.Api != previous.Model.Api
                    || prepared.Model.Provider != previous.Model.Provider || prepared.Model.BaseUrl != previous.Model.BaseUrl)))
                throw new ProviderPreparationException();
            var bounded = prepared.Generation with
            {
                CancellationToken = cancellationToken,
                MaxTokens = Math.Min(Math.Min(generation.MaxTokens ?? prepared.Model.MaxTokens, prepared.Generation.MaxTokens ?? prepared.Model.MaxTokens), prepared.Model.MaxTokens),
                ContextWindow = Math.Min(Math.Min(generation.ContextWindow ?? prepared.Model.ContextWindow,
                    prepared.Generation.ContextWindow ?? prepared.Model.ContextWindow), prepared.Model.ContextWindow),
                ToolChoiceMode = generation.ToolChoiceMode == ToolChoice.None ? ToolChoice.None : prepared.Generation.ToolChoiceMode,
                Reasoning = generation.Reasoning is null ? null : prepared.Generation.Reasoning,
                ThinkingBudgets = generation.ThinkingBudgets is null ? null : prepared.Generation.ThinkingBudgets
            };
            if (transition is null)
            {
                state.ValidatePriorHistory(prepared.Context.Messages);
            }
            else if (!prepared.Context.Messages.SequenceEqual(transition.Context.Messages)
                || prepared.Context.SystemContext != transition.Context.SystemContext
                || !prepared.Context.Tools.SequenceEqual(transition.Context.Tools))
            {
                throw new ProviderPreparationException();
            }
            var activeContext = prepared.Context with { Tools = generation.ToolChoiceMode == ToolChoice.None ? [] : prepared.Context.Tools };
            if (transition is not null && prepared.Invocation is { } transitionBinding)
            {
                // Validate the new binding's exact semantic intent and live account/run before
                // committing the history baseline. Provider projection still runs once at send.
                var bindingContext = new Context(activeContext.SystemContext, [], activeContext.Tools.Select(tool => tool.Definition).ToArray());
                var bindingRequest = transitionBinding.CreateRequest(bindingContext, bounded);
                await transitionBinding.ValidateAsync(prepared.Model, bindingContext, bounded, prepared.Execution,
                    bindingRequest, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            prepared.Publication?.Accept(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.Run.IsActive) throw new ProviderPreparationException();
            if (transition is not null)
            {
                state.CommitTransition(transition.PriorHistoryCount, activeContext.Messages.Take(transition.PriorHistoryCount).ToArray());
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.Run.IsActive) throw new ProviderPreparationException();
                config.TrustedHistoryApplied?.Invoke(transition.PriorHistoryCount);
            }
            config.PreparedContextApplied?.Invoke(activeContext);
            if (state.Previous?.Invocation is { } oldBinding && !ReferenceEquals(oldBinding, prepared.Invocation)) oldBinding.Dispose();
            state.Previous = prepared with { Context = activeContext, Generation = bounded };
            return (config with { Model = prepared.Model, GenerationSettings = bounded }, activeContext, bounded, prepared.Execution);
        }
        catch
        {
            prepared.Publication?.Reject();
            if (!ReferenceEquals(state.Previous?.Invocation, prepared.Invocation)) prepared.Invocation?.Dispose();
            throw;
        }
    }

    private static async Task<ProviderExecutionOptions?> PairRequestAsync(AgentLoopConfig config, Context context,
        GenerationOptions generation, ProviderExecutionOptions? execution, CancellationToken cancellationToken)
    {
        if (config.ProviderExecutionRunState?.Previous?.Invocation is not { } invocation)
            return execution;
        var request = invocation.CreateRequest(context, generation);
        await invocation.ValidateAsync(config.Model, context, generation, execution, request, cancellationToken).ConfigureAwait(false);
        return (execution ?? new ProviderExecutionOptions()) with { PreparedInvocation = invocation, PreparedRequest = request };
    }

    private static async Task<AssistantAgentMessage> ExecuteWithRetryAsync(
        List<AgentMessage> messages,
        string? systemContext,
        IReadOnlyList<IAgentTool> tools,
        AgentLoopConfig config,
        GenerationOptions generationOptions,
        ProviderExecutionOptions? executionOptions,
        Func<AgentEvent, Task> emit,
        ToolResultContextLease toolResultContextLease,
        ToolNonProgressGuard nonProgressGuard,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        var attempt = 0;
        var backoffMs = 500;
        var overflowRecovered = false;
        var authenticationRecovered = false;
        var recoveryIncidentId = Guid.NewGuid();
        var recoveryScope = new ProviderRecoveryScope(config.Model.Provider, config.AuthProfile ?? string.Empty);
        var pendingRecoveryObservations = new System.Collections.Concurrent.ConcurrentQueue<ProviderRecoveryObservation>();

        Task EmitRecoveryAsync(ProviderRecoveryObservation observation)
            => emit(new ProviderRecoveryEvent(observation, DateTimeOffset.UtcNow));

        ProviderRecoveryObservation AttemptObservation(
            ProviderRecoveryStage stage,
            int currentAttempt,
            TimeSpan? delay = null)
        {
            var snapshot = config.RecoveryCoordinator?.GetSnapshot(recoveryScope)
                ?? new ProviderRecoverySnapshot(ProviderRecoveryState.Closed, 0, 0, 0, 0, null);
            return new ProviderRecoveryObservation(
                stage,
                recoveryScope.Provider,
                snapshot.State,
                snapshot.Generation,
                snapshot.InFlightCalls,
                snapshot.QueuedCalls,
                snapshot.NextProbeAt,
                currentAttempt,
                maxAttempts,
                delay);
        }

        // #3015: the suspension's payoff. A provider + auth profile already known to be exhausted is
        // short-circuited BEFORE the first provider call, so a wedged credential costs zero
        // round-trips per turn rather than one. Without this read the registry would be a write-only
        // record and the "subsequent turns short-circuit" half of the issue would be unimplemented.
        // Only the exhaustion lane ever writes here, so a transient overload can never trip it.
        if (config.SuspensionRegistry is not null
            && config.SuspensionRegistry.IsSuspended(config.Model.Provider, config.AuthProfile ?? string.Empty))
        {
            throw new ProviderExhaustedException(config.Model.Provider);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (config.ProviderExecutionPreparer is not null && (attempt > 0 || overflowRecovered || authenticationRecovered))
            {
                var revalidated = await PrepareExecutionAsync(config, new AgentContext(systemContext, messages, tools), generationOptions, cancellationToken).ConfigureAwait(false);
                config = revalidated.Config;
                systemContext = revalidated.Context.SystemContext;
                tools = revalidated.Context.Tools;
                generationOptions = revalidated.Generation;
                executionOptions = revalidated.Execution;
            }

            // Re-run transforms per attempt so context overflow compaction is visible. Typed
            // stored-result detail remains leased across retries; only a successful assistant
            // continuation commits the offered batch and makes later requests receipt-only.
            var toolResultProjection = toolResultContextLease.Project(messages);
            var transformedMessages = config.AgentContextTransformer is null
                ? toolResultProjection.Messages
                : await config.AgentContextTransformer(toolResultProjection.Messages, cancellationToken).ConfigureAwait(false);
            var transformedContext = new AgentContext(systemContext, transformedMessages, tools);
            var providerContext = await ContextConverter.ToProviderContext(
                    transformedContext,
                    config.ProviderMessageTransformer,
                    cancellationToken)
                .ConfigureAwait(false);
            providerContext = await ProjectRequestContextAsync(providerContext, nonProgressGuard.Capacity, config, cancellationToken)
                .ConfigureAwait(false);

            var messageCountBeforeStream = messages.Count;
            ProviderRecoveryLease? recoveryLease = null;
            try
            {
                if (config.RecoveryCoordinator is not null)
                {
                    recoveryLease = await config.RecoveryCoordinator.AcquireAsync(
                            recoveryScope,
                            recoveryIncidentId,
                            config.RecoveryAdmissionTimeout ?? TimeSpan.FromMilliseconds(config.EffectiveMaxRetryDelayMs),
                            cancellationToken,
                            pendingRecoveryObservations.Enqueue)
                        .ConfigureAwait(false);
                    while (pendingRecoveryObservations.TryDequeue(out var observation))
                    {
                        await EmitRecoveryAsync(observation).ConfigureAwait(false);
                    }
                }

                executionOptions = await PairRequestAsync(config, providerContext, generationOptions, executionOptions, cancellationToken).ConfigureAwait(false);
                var stream = config.LlmClient.StreamSimple(config.Model, providerContext, generationOptions, executionOptions);
                var attemptFailure = new ProviderAttemptFailure();
                var assistantMessage = await StreamAccumulator
                    .AccumulateAsync(stream, emit, cancellationToken, messages, attemptFailure)
                    .ConfigureAwait(false);
                if (assistantMessage.FinishReason == StopReason.Error
                    && ContextOverflowDetector.IsContextOverflow(assistantMessage.ErrorMessage)
                    && !overflowRecovered)
                {
                    recoveryLease?.ReportNonTransientFailure();
                    RestoreMessagesAfterFailedStream(messages, messageCountBeforeStream);
                    overflowRecovered = true;
                    DiagnosticNotification.Report(config.DiagnosticObserver,
                        "Reactive lossy context-overflow truncation applied after terminal provider overflow; this is not durable compaction.");
                    var compacted = CompactForOverflow(messages);
                    messages.Clear();
                    messages.AddRange(compacted);
                    continue;
                }

                var providerFailed = assistantMessage.FinishReason is StopReason.Error or StopReason.Aborted;
                if (providerFailed)
                {
                    if (attemptFailure.DiagnosticDetail is { } detail)
                        DiagnosticNotification.Report(config.DiagnosticObserver, detail);
                    if (attemptFailure.Classification == ProviderFailureClass.Transient)
                        recoveryLease?.ReportTransientFailure(null);
                    else
                        recoveryLease?.ReportNonTransientFailure();
                    // Unsafe-to-replay partials still carry authoritative exhaustion evidence.
                    // Keep their transcript while protecting subsequent turns on this profile.
                    if (attemptFailure.Classification == ProviderFailureClass.Exhausted)
                        config.SuspensionRegistry?.Suspend(
                            config.Model.Provider,
                            config.AuthProfile ?? string.Empty,
                            ProviderSuspensionRegistry.DefaultDuration,
                            assistantMessage.ErrorMessage ?? "Provider exhausted after partial output.");
                }
                else
                {
                    recoveryLease?.ReportSuccess();
                }
                if (attempt > 0 && !providerFailed)
                {
                    await EmitRecoveryAsync(AttemptObservation(ProviderRecoveryStage.Recovered, attempt + 1))
                        .ConfigureAwait(false);
                }

                var consumptionOutcome = assistantMessage.FinishReason switch
                {
                    StopReason.Stop or StopReason.ToolUse => ToolResultConsumptionOutcome.Success,
                    StopReason.Sensitive => ToolResultConsumptionOutcome.ContentFiltered,
                    StopReason.Aborted => ToolResultConsumptionOutcome.Cancelled,
                    _ => ToolResultConsumptionOutcome.ProviderFailure,
                };
                toolResultContextLease.Complete(toolResultProjection, consumptionOutcome);
                return assistantMessage;
            }
            catch (Exception ex) when (ContextOverflowDetector.IsContextOverflow(ex) && !overflowRecovered)
            {
                recoveryLease?.ReportNonTransientFailure();
                RestoreMessagesAfterFailedStream(messages, messageCountBeforeStream);
                overflowRecovered = true;
                DiagnosticNotification.Report(config.DiagnosticObserver,
                    "Reactive lossy context-overflow truncation applied after provider rejection; this is not durable compaction.");
                var compacted = CompactForOverflow(messages);
                messages.Clear();
                messages.AddRange(compacted);
                continue;
            }
            catch (ProviderAuthenticationException) when
                (!authenticationRecovered && config.CredentialInvalidationService is not null)
            {
                recoveryLease?.ReportNonTransientFailure();
                RestoreMessagesAfterFailedStream(messages, messageCountBeforeStream);
                authenticationRecovered = true;
                await config.CredentialInvalidationService(config.Model.Provider, cancellationToken)
                    .ConfigureAwait(false);
                executionOptions = await config.ProviderExecutionOptionsProvider(config.Model.Provider, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (ClassifyFailure(ex) == ProviderFailureClass.Exhausted)
            {
                if (ex is ProviderInBandFailureException inBand)
                    DiagnosticNotification.Report(config.DiagnosticObserver, inBand.DiagnosticDetail);
                recoveryLease?.ReportNonTransientFailure();
                // #3015 -- the non-transient exhaustion lane. Quota exhausted / billing disabled /
                // credential rejected will not clear by waiting, so spending the remaining three
                // attempts plus 500+1000+2000ms of backoff buys exactly the same answer three more
                // times. Fail after this ONE attempt and remember the condition, scoped to the
                // provider + auth profile, so the next turn short-circuits instead of re-paying the
                // full discovery cost. A transient failure never reaches here: Classify checks the
                // transient table FIRST, so a provider overload keeps its retries and -- critically --
                // cannot cool a perfectly healthy auth profile.
                RestoreMessagesAfterFailedStream(messages, messageCountBeforeStream);
                config.SuspensionRegistry?.Suspend(
                    config.Model.Provider,
                    config.AuthProfile ?? string.Empty,
                    ProviderSuspensionRegistry.DefaultDuration,
                    ex.Message);
                if (config.DiagnosticObserver is { } observer)
                    DiagnosticNotification.Report(observer,
                        $"Provider '{config.Model.Provider}' reported non-transient exhaustion; " +
                        $"failing after one attempt and suspending this auth profile. {ex.Message}");
                throw;
            }
            catch (Exception ex) when (ClassifyFailure(ex) == ProviderFailureClass.Transient && attempt < maxAttempts - 1)
            {
                RestoreMessagesAfterFailedStream(messages, messageCountBeforeStream);
                if (ex is ProviderInBandFailureException inBand)
                    DiagnosticNotification.Report(config.DiagnosticObserver, inBand.DiagnosticDetail);
                var retryAfterDelay = (ex as ProviderRateLimitException)?.RetryAfter;
                recoveryLease?.ReportTransientFailure(retryAfterDelay);
                var delayMs = ComputeRetryDelayMs(backoffMs, retryAfterDelay, config);
                await EmitRecoveryAsync(AttemptObservation(
                        ProviderRecoveryStage.RetryScheduled,
                        attempt + 1,
                        TimeSpan.FromMilliseconds(delayMs)))
                    .ConfigureAwait(false);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                attempt++;
                backoffMs *= 2;
                continue;
            }
            catch (Exception ex)
            {
                if (ex is ProviderInBandFailureException inBand)
                    DiagnosticNotification.Report(config.DiagnosticObserver, inBand.DiagnosticDetail);
                if (ClassifyFailure(ex) == ProviderFailureClass.Transient)
                {
                    recoveryLease?.ReportTransientFailure((ex as ProviderRateLimitException)?.RetryAfter);
                    await EmitRecoveryAsync(AttemptObservation(ProviderRecoveryStage.Exhausted, attempt + 1))
                        .ConfigureAwait(false);
                }
                else
                {
                    recoveryLease?.ReportNonTransientFailure();
                }

                RestoreMessagesAfterFailedStream(messages, messageCountBeforeStream);
                throw;
            }
        }
    }

    private static void RestoreMessagesAfterFailedStream(List<AgentMessage> messages, int expectedCount)
    {
        if (messages.Count <= expectedCount)
        {
            return;
        }

        messages.RemoveRange(expectedCount, messages.Count - expectedCount);
    }

    /// <summary>
    /// Truncates the transcript after a provider context-overflow so the retry has room, keeping the
    /// most recent messages.
    /// <para>
    /// The cut index is <em>aligned forward</em> to the next turn boundary (#3014). A raw count-based
    /// cut can land in the middle of a tool turn, leaving the retained tail beginning with a
    /// <see cref="ToolResultAgentMessage"/> whose originating assistant tool call was dropped.
    /// Anthropic and the Copilot messages API reject that shape with a hard 400, and overflow
    /// recovery is allowed exactly once, so the recoverable overflow would become a terminal turn
    /// failure. Advancing past any leading tool results costs at most a few extra dropped messages
    /// and guarantees a structurally valid transcript at the seam that produced it.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Internal rather than private so the boundary invariant can be asserted directly; the cut index
    /// is not observable from <c>RunAsync</c> alone.
    /// </remarks>
    internal static IReadOnlyList<AgentMessage> CompactForOverflow(IReadOnlyList<AgentMessage> messages)
    {
        if (messages.Count <= 12)
        {
            return messages.ToList(); // Return a copy to avoid aliasing with the source list
        }

        var keep = Math.Max(8, messages.Count / 3);
        var start = messages.Count - keep;

        // Advance past any tool results stranded at the head of the retained tail. Their originating
        // assistant tool call sits before the cut and is being dropped, so emitting them would produce
        // an orphan tool_result block.
        while (start < messages.Count && messages[start] is ToolResultAgentMessage)
        {
            start++;
        }

        return messages.Skip(start).ToList();
    }

    /// <summary>
    /// Resolves the retry lane for a provider failure (#3015). Delegates to
    /// <see cref="TransientErrorClassifier"/> so the loop's retry decision and the classifier's
    /// tested pattern table can never drift apart (issue #2856) -- the loop must never grow a
    /// second, divergent copy of the classification rules.
    /// </summary>
    private static ProviderFailureClass ClassifyFailure(Exception exception)
        => exception is ProviderInBandFailureException inBand
            ? inBand.FailureClass
            : TransientErrorClassifier.Classify(exception);
}
