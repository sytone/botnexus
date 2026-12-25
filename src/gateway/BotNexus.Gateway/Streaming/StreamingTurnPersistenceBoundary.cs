namespace BotNexus.Gateway.Streaming;

/// <summary>
/// Coordinates producer turn boundaries with the consumer's durable session-save acknowledgement.
/// </summary>
internal sealed class StreamingTurnPersistenceBoundary
{
    private readonly object _sync = new();
    private readonly Queue<TaskCompletionSource> _unacknowledged = new();
    private TaskCompletionSource? _latest;
    private TaskCompletionSource _acknowledgementWaitStarted = NewCompletion();

    internal void BeginRun()
    {
        lock (_sync)
        {
            FailOutstanding(new InvalidOperationException(
                "A new streaming run started before the previous turn persistence boundary settled."));
            _latest = null;
            _acknowledgementWaitStarted = NewCompletion();
        }
    }

    internal void RegisterTurn()
    {
        lock (_sync)
        {
            var acknowledgement = NewCompletion();
            _unacknowledged.Enqueue(acknowledgement);
            _latest = acknowledgement;
            _acknowledgementWaitStarted = NewCompletion();
        }
    }

    internal async Task WaitForLatestAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? latest;
        TaskCompletionSource waitStarted;
        lock (_sync)
        {
            latest = _latest;
            waitStarted = _acknowledgementWaitStarted;
        }

        if (latest is null)
        {
            return;
        }

        waitStarted.TrySetResult();
        await latest.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task WaitUntilAcknowledgementWaitStartsAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource waitStarted;
        lock (_sync)
        {
            waitStarted = _acknowledgementWaitStarted;
        }

        return waitStarted.Task.WaitAsync(cancellationToken);
    }

    internal void AcknowledgePersisted()
    {
        TaskCompletionSource? acknowledgement;
        lock (_sync)
        {
            if (!_unacknowledged.TryDequeue(out acknowledgement))
            {
                throw new InvalidOperationException(
                    "The streaming consumer acknowledged a turn that the producer did not register.");
            }
        }

        acknowledgement.TrySetResult();
    }

    internal void AcknowledgeFailed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        TaskCompletionSource? acknowledgement;
        lock (_sync)
        {
            if (!_unacknowledged.TryDequeue(out acknowledgement))
            {
                throw new InvalidOperationException(
                    "The streaming consumer failed a turn that the producer did not register.", exception);
            }
        }

        acknowledgement.TrySetException(exception);
    }

    internal void AcknowledgeCancelled(OperationCanceledException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        TaskCompletionSource? acknowledgement;
        lock (_sync)
        {
            if (!_unacknowledged.TryDequeue(out acknowledgement))
            {
                throw new InvalidOperationException(
                    "The streaming consumer cancelled a turn that the producer did not register.", exception);
            }
        }

        acknowledgement.TrySetCanceled(exception.CancellationToken);
    }

    internal void CancelOutstanding(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            while (_unacknowledged.TryDequeue(out var acknowledgement))
            {
                acknowledgement.TrySetCanceled(cancellationToken);
            }
        }
    }

    private void FailOutstanding(Exception exception)
    {
        while (_unacknowledged.TryDequeue(out var acknowledgement))
        {
            acknowledgement.TrySetException(exception);
        }
    }

    private static TaskCompletionSource NewCompletion()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class StreamingTurnPersistenceException(Exception innerException)
    : Exception(
        "Completed tool results could not be durably saved. Agent continuation stopped; no tools were replayed. Inspect the session before retrying.",
        innerException);
