using BotNexus.Accounting;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>One producer, possibly already finished when LlmClient receives its stream.</summary>
internal sealed class StreamAttemptCapture
{
    private readonly Lock _gate = new();
    private Action<ProviderAttemptOutcome, ReportedUsage?>? _observer;
    private List<(ProviderAttemptOutcome Outcome, ReportedUsage? Usage)>? _pending;
    private ReportedUsage? _latest;
    private bool _finished;

    internal void Attach(Action<ProviderAttemptOutcome, ReportedUsage?> observer)
    {
        lock (_gate)
        {
            if (_pending is not null)
            {
                foreach (var attempt in _pending) observer(attempt.Outcome, attempt.Usage);
                _pending = null;
            }
            if (!_finished) _observer = observer;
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
            var usage = reported?.MergeOver(_latest) ?? _latest;
            _latest = null;
            if (_observer is null)
                (_pending ??= []).Add((outcome, usage));
            else
                _observer(outcome, usage);
            if (_finished) _observer = null;
        }
    }

    internal static ProviderAttemptOutcome Outcome(StopReason reason) => reason switch
    {
        StopReason.Aborted => ProviderAttemptOutcome.Cancelled,
        StopReason.Error => ProviderAttemptOutcome.Failed,
        _ => ProviderAttemptOutcome.Succeeded
    };
}
