using BotNexus.Accounting;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>One producer, possibly already finished when LlmClient receives its stream.</summary>
internal sealed class StreamAttemptCapture
{
    private const int MaxPendingRetries = 32;
    private readonly Lock _gate = new();
    private Action<ProviderAttemptOutcome, ReportedUsage?>? _observer;
    private List<(ProviderAttemptOutcome Outcome, ReportedUsage? Usage)>? _pending;
    private ReportedUsage? _latest;
    private IDisposable? _lease;
    private bool _finished;
    private bool _incomplete;

    // Forwarding parsers share this state but only the destination closes the attempt.
    internal void MarkIncomplete()
    {
        lock (_gate)
        {
            if (!_finished) _incomplete = true;
        }
    }

    internal void Attach(Action<ProviderAttemptOutcome, ReportedUsage?> observer, IDisposable? lease)
    {
        lock (_gate)
        {
            if (_pending is not null)
            {
                foreach (var attempt in _pending) observer(attempt.Outcome, attempt.Usage);
                _pending = null;
            }
            // Pending retries alone do not close the stream. Replay before releasing coverage.
            if (_finished) lease?.Dispose();
            else
            {
                _observer = observer;
                _lease = lease;
            }
        }
    }

    internal void Capture(ReportedUsage? reported)
    {
        if (reported is null) return;
        lock (_gate)
        {
            if (!_finished) _latest = reported.MergeOver(_latest);
        }
    }

    internal void Finish(ProviderAttemptOutcome outcome, ReportedUsage? reported = null, bool retry = false)
    {
        lock (_gate)
        {
            if (_finished) return;
            _finished = !retry;
            if (_incomplete && outcome == ProviderAttemptOutcome.Succeeded)
                outcome = ProviderAttemptOutcome.Incomplete;
            _incomplete = false;
            var usage = reported?.MergeOver(_latest) ?? _latest;
            _latest = null;
            if (_observer is not null)
                _observer(outcome, usage);
            else if (retry && _pending is { Count: MaxPendingRetries })
            {
                // Flag lost coverage on a real retry without replacing its usage or adding a call.
                _pending[^1] = (ProviderAttemptOutcome.Incomplete, _pending[^1].Usage);
            }
            else
            {
                // The single terminal event always follows the retained retries, even at capacity.
                (_pending ??= []).Add((outcome, usage));
            }
            if (_finished)
            {
                _observer = null;
                _lease?.Dispose();
                _lease = null;
            }
        }
    }

    internal static ProviderAttemptOutcome Outcome(StopReason reason) => reason switch
    {
        StopReason.Aborted => ProviderAttemptOutcome.Cancelled,
        StopReason.Error => ProviderAttemptOutcome.Failed,
        _ => ProviderAttemptOutcome.Succeeded
    };
}
