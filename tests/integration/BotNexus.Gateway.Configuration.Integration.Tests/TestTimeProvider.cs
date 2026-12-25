namespace BotNexus.Gateway.Configuration.Integration.Tests;

/// <summary>
/// Deterministic timer source for the provider's background detector. Advancing it invokes due
/// callbacks directly, so the regression proves automatic detection without sleeping.
/// </summary>
internal sealed class TestTimeProvider : TimeProvider
{
    private readonly List<TestTimer> _timers = [];

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new TestTimer(callback, state, dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan elapsed)
    {
        foreach (var timer in _timers.ToArray())
        {
            timer.Advance(elapsed);
        }
    }

    private sealed class TestTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period) : ITimer
    {
        private TimeSpan _remaining = dueTime;
        private bool _disposed;

        public void Advance(TimeSpan elapsed)
        {
            if (_disposed)
            {
                return;
            }

            _remaining -= elapsed;
            while (_remaining <= TimeSpan.Zero && !_disposed)
            {
                callback(state);
                if (period == Timeout.InfiniteTimeSpan)
                {
                    _disposed = true;
                    return;
                }

                _remaining += period;
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
