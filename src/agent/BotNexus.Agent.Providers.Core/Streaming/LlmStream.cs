using BotNexus.Accounting;
using System.Threading.Channels;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>
/// Core streaming primitive for LLM responses.
/// Providers push events in; consumers iterate asynchronously.
/// Uses System.Threading.Channels as the C# equivalent of pi-mono's queue+waiting pattern.
/// </summary>
public sealed class LlmStream : IAsyncEnumerable<AssistantMessageEvent>
{
    private readonly Channel<AssistantMessageEvent> _channel =
        Channel.CreateUnbounded<AssistantMessageEvent>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true
        });

    private readonly TaskCompletionSource<AssistantMessage> _resultTcs = new();
    private int _done;
    private readonly StreamAttemptCapture _attempts = new();
    private readonly bool _forwardOnly;
    internal static readonly HttpRequestOptionsKey<Action> RetryNotification = new("BotNexus.InferenceRetry");

    public LlmStream() { }

    /// <summary>A parser forwarding events to another stream shares its counters, not terminal ownership.</summary>
    public LlmStream(LlmStream destination)
    {
        _attempts = destination._attempts;
        _forwardOnly = true;
    }

    internal void ObserveAttempts(Action<ProviderAttemptOutcome, ReportedUsage?> observer, IDisposable? lease) =>
        _attempts.Attach(observer, lease);

    /// <summary>Retain a wire snapshot even when this frame emits no content event.</summary>
    public void CaptureUsage(ReportedUsage? reported) => _attempts.Capture(reported);

    /// <summary>Record missing protocol completion without changing the consumer result or overriding failure or cancellation.</summary>
    public void MarkAttemptIncomplete() => _attempts.MarkIncomplete();

    /// <summary>Associate only inference requests with the transport retry notification. Never sent on the wire.</summary>
    public void TrackRequest(HttpRequestMessage request) => request.Options.Set(RetryNotification, BeginRetry);

    /// <summary>Close the prior attempt only when dispatching its replacement, not during backoff.</summary>
    public void BeginRetry() => _attempts.Finish(ProviderAttemptOutcome.Failed, retry: true);

    private bool Finish(ProviderAttemptOutcome outcome, AssistantMessage? message = null)
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return false;
        if (!_forwardOnly) _attempts.Finish(outcome, message?.Usage?.Reported);
        return true;
    }

    /// <summary>Emit a consumer error for missing protocol completion, not an explicit provider failure.</summary>
    public void PushIncompleteError(AssistantMessage message) =>
        PushError(new ErrorEvent(StopReason.Error, message), ProviderAttemptOutcome.Incomplete);

    private void PushError(ErrorEvent error, ProviderAttemptOutcome outcome)
    {
        if (!Finish(outcome, error.Error)) return;
        _resultTcs.TrySetResult(error.Error);
        _channel.Writer.TryWrite(error);
        _channel.Writer.TryComplete();
    }

    /// <summary>
    /// Push an event into the stream. Providers call this to emit events.
    /// When a DoneEvent or ErrorEvent is pushed, the final result is captured.
    /// </summary>
    /// <remarks>
    /// <see cref="WarningEvent"/> is explicitly <b>not</b> terminal (#3291): it is written to the
    /// channel like any other mid-stream event and leaves <c>_done</c>, the channel writer and the
    /// result task untouched, so a recoverable condition can reach the consumer without ending the
    /// turn. It needs no case in the switch below - the absence of one is the behaviour - but the
    /// absence is load-bearing, so it is stated here rather than left to be inferred.
    /// </remarks>
    public void Push(AssistantMessageEvent evt)
    {
        if (Volatile.Read(ref _done) != 0) return;

        switch (evt)
        {
            case DoneEvent done:
                if (!Finish(StreamAttemptCapture.Outcome(done.Reason), done.Message)) return;
                _resultTcs.TrySetResult(done.Message);
                break;
            case ErrorEvent error:
                PushError(error, error.Reason == StopReason.Aborted ? ProviderAttemptOutcome.Cancelled : ProviderAttemptOutcome.Failed);
                return;
            default:
                var partial = evt switch
                {
                    StartEvent e => e.Partial,
                    TextStartEvent e => e.Partial,
                    TextDeltaEvent e => e.Partial,
                    TextEndEvent e => e.Partial,
                    ThinkingStartEvent e => e.Partial,
                    ThinkingDeltaEvent e => e.Partial,
                    ThinkingEndEvent e => e.Partial,
                    ToolCallStartEvent e => e.Partial,
                    ToolCallDeltaEvent e => e.Partial,
                    ToolCallEndEvent e => e.Partial,
                    WarningEvent e => e.Partial,
                    _ => null
                };
                CaptureUsage(partial?.Usage?.Reported);
                _channel.Writer.TryWrite(evt);
                return;
        }

        _channel.Writer.TryWrite(evt);
        _channel.Writer.TryComplete();
    }

    /// <summary>
    /// Signal the stream is complete with a final result.
    /// </summary>
    /// <param name="result">The turn's final message. Required.</param>
    /// <remarks>
    /// The result is mandatory by design (#3293). It was previously optional and defaulted to
    /// <c>null</c>, which made <c>End()</c> and <c>End(message)</c> look equally legitimate at a
    /// call site even though only the latter left the stream usable: the <c>null</c> path completed
    /// the event channel but never completed the result task, so <see cref="GetResultAsync"/> hung
    /// forever with no error and no cancellation. Producers that genuinely have no message to report
    /// must now say so explicitly via <see cref="EndWithoutResult(string)"/>, which fails the
    /// awaiter loudly instead of stranding it.
    /// </remarks>
    public void End(AssistantMessage result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (!Finish(StreamAttemptCapture.Outcome(result.StopReason), result)) return;
        _resultTcs.TrySetResult(result);

        _channel.Writer.TryComplete();
    }

    /// <summary>
    /// Signal the stream is complete with no final result, faulting any awaiter of
    /// <see cref="GetResultAsync"/> with a <see cref="LlmStreamIncompleteException"/>.
    /// </summary>
    /// <param name="reason">Why no result was produced; surfaced in the exception message.</param>
    /// <remarks>
    /// This is the explicit, representable form of the state that <c>End(null)</c> used to express
    /// silently (#3293). If a terminal event already supplied a result, that result stands - the
    /// underlying <see cref="TaskCompletionSource{TResult}"/> is only transitioned when it is still
    /// pending, so a late abort cannot retroactively fail a turn that already succeeded.
    /// </remarks>
    public void EndWithoutResult(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        if (!Finish(ProviderAttemptOutcome.Incomplete)) return;
        _resultTcs.TrySetException(new LlmStreamIncompleteException(reason));

        _channel.Writer.TryComplete();
    }

    /// <summary>
    /// Cancellation-aware form of <see cref="EndWithoutResult(string)"/>: ends the stream as
    /// <em>cancelled</em> when <paramref name="cancellationToken"/> is signalled, and as an
    /// incomplete <em>fault</em> otherwise.
    /// </summary>
    /// <param name="reason">Why no result was produced; used only on the fault path.</param>
    /// <param name="cancellationToken">The turn's token. Its state - not the exception type that
    /// prompted the call - decides which path is taken.</param>
    /// <remarks>
    /// This is the single shared seam for the #3382 distinction, so no provider has to restate it.
    /// A cancelled turn is normal control flow: the consumer has already unwound and nothing awaits
    /// <see cref="GetResultAsync"/>, so faulting the result task left an
    /// <see cref="LlmStreamIncompleteException"/> permanently unobserved. The finalizer thread then
    /// raised it as a <c>TaskScheduler.UnobservedTaskException</c> and the last-chance handler wrote
    /// a fatal-looking breadcrumb for a gateway that was serving normally.
    /// <para>
    /// Cancelling the result task rather than faulting it is what actually closes the hole: a task in
    /// the <see cref="TaskStatus.Canceled"/> state is never reported as an unobserved exception,
    /// whereas a faulted one is.
    /// </para>
    /// <para>
    /// The guard keys off <b>token state, not exception type</b>. An
    /// <see cref="OperationCanceledException"/> raised with no cancellation requested is a genuine
    /// fault - a socket abort, or a library misreporting a failure - and keeps the incomplete-result
    /// path unchanged, so this can never degenerate into a blanket swallow.
    /// </para>
    /// </remarks>
    public void EndWithoutResult(string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        if (cancellationToken.IsCancellationRequested)
        {
            EndCancelled(cancellationToken);
            return;
        }

        EndWithoutResult(reason);
    }

    /// <summary>
    /// Signal the stream was cancelled: completes the event channel and transitions the result task
    /// to <see cref="TaskStatus.Canceled"/> rather than faulted, so an unobserved result cannot
    /// escape to the finalizer thread as an unobserved exception (#3382).
    /// </summary>
    /// <param name="cancellationToken">The token that was signalled; recorded on the cancelled task.</param>
    /// <remarks>
    /// Uses <c>TrySetCanceled</c> for the same reason <see cref="EndWithoutResult(string)"/> uses
    /// <c>TrySetException</c>: a result already captured from a terminal event wins, so a late
    /// cancellation cannot retroactively cancel a turn that already produced a message.
    /// </remarks>
    public void EndCancelled(CancellationToken cancellationToken)
    {
        if (!Finish(ProviderAttemptOutcome.Cancelled)) return;
        _resultTcs.TrySetCanceled(cancellationToken);

        _channel.Writer.TryComplete();
    }

    /// <summary>
    /// Terminate the stream as FAULTED: the event channel is completed with
    /// <paramref name="exception"/> so a consumer enumerating the stream observes the throw, and the
    /// result task is faulted with the same exception (#3567).
    /// </summary>
    /// <param name="exception">The failure that terminated the turn.</param>
    /// <remarks>
    /// <para>
    /// This is the seam that lets a provider-layer failure reach the agent loop's retry lane at all.
    /// <c>AgentLoopRunner.ExecuteWithRetryAsync</c> retries only inside a <c>catch</c>, so a producer
    /// that reports a transport failure as a returned <see cref="Models.StopReason.Error"/> message -
    /// which is what <c>EmitError</c> does - is structurally invisible to it. Faulting the channel
    /// re-raises the exception inside the consumer's <c>await foreach</c>, where the existing
    /// classification, backoff and jitter machinery applies with no changes.
    /// </para>
    /// <para>
    /// The result task's exception is explicitly observed. It is normally nobody's to await once the
    /// enumeration has thrown, and an unobserved faulted task would be re-raised on the finalizer
    /// thread as a <c>TaskScheduler.UnobservedTaskException</c> - the #3382 failure mode.
    /// </para>
    /// </remarks>
    public void EndFaulted(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!Finish(ProviderAttemptOutcome.Failed)) return;
        if (_resultTcs.TrySetException(exception))
        {
            _ = _resultTcs.Task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        _channel.Writer.TryComplete(exception);
    }

    /// <summary>
    /// Iterate over streaming events as they arrive.
    /// </summary>
    public async IAsyncEnumerator<AssistantMessageEvent> GetAsyncEnumerator(
        CancellationToken cancellationToken = default)
    {
        await foreach (var evt in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Await the final AssistantMessage result.
    /// </summary>
    public Task<AssistantMessage> GetResultAsync() => _resultTcs.Task;
}
