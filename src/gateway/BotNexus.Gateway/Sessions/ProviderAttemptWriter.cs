using System.Threading.Channels;
using BotNexus.Accounting;
using BotNexus.Domain.Primitives;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Sessions;

/// <summary>
/// One ordered consumer per provider host. Neither a session lock nor a synchronous SQLite
/// operation can delay the producer. Hosts without a durable session ledger have no worker.
/// </summary>
internal sealed class ProviderAttemptWriter : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);
    private readonly TimeSpan _drainTimeout;
    private readonly Guid _writerId = Guid.NewGuid();
    private volatile bool _uncertain;
    private readonly ILogger<ProviderAttemptWriter> _logger;
    private readonly Channel<ProviderAttemptUsage>? _queue;
    private readonly Task _worker;
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, int> _losses = [];
    private readonly int _capacity;
    private long _lost;
    private int _activeStreams;
    private bool _closed;

    internal ProviderAttemptWriter(IProviderUsageStore? store, ILogger<ProviderAttemptWriter> logger,
        int capacity = 512, TimeSpan? drainTimeout = null)
    {
        _logger = logger;
        _drainTimeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        _capacity = capacity;
        if (store is null)
        {
            _worker = Task.CompletedTask;
            return;
        }
        _queue = Channel.CreateBounded<ProviderAttemptUsage>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        // One startup write, never performed by Observe. A crash can strand even the first
        // queued attempt before the consumer has a chance to record its session identity.
        try { store.BeginProviderUsageWriter(_writerId); }
        catch (Exception)
        {
            // Do not expose store details or dispatch calls without durable crash coverage.
            throw new InvalidOperationException("Could not establish provider accounting coverage.");
        }
        // Do not retain the resolving request's ambient scope for the lifetime of the host.
        if (ExecutionContext.IsFlowSuppressed()) _worker = Task.Run(() => ConsumeAsync(store, _queue.Reader));
        else
        {
            using var scope = ExecutionContext.SuppressFlow();
            _worker = Task.Run(() => ConsumeAsync(store, _queue.Reader));
        }
    }

    internal Task Completion => _worker;
    internal long LostCount => Interlocked.Read(ref _lost);

    internal IDisposable? AdmitStream()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_queue is null) return null;
            _activeStreams++;
            return new StreamLease(this);
        }
    }

    private sealed class StreamLease(ProviderAttemptWriter writer) : IDisposable
    {
        private ProviderAttemptWriter? _owner = writer;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } owner) return;
            lock (owner._gate) owner._activeStreams--;
        }
    }

    internal void Observe(ProviderAttemptUsage attempt)
    {
        if (_queue is null || attempt.SessionId is not { } owner) return;
        // Serialize rejection with loss draining. A full queue guarantees a reader wake-up.
        lock (_gate)
        {
            if (_queue.Writer.TryWrite(attempt)) return;
            if (!_closed) AccumulateLoss(SessionId.From(owner));
        }
        NoteLoss();
    }

    private void AccumulateLoss(SessionId owner)
    {
        if (_losses.TryGetValue(owner, out var count))
            _losses[owner] = count == int.MaxValue ? count : count + 1;
        else if (_losses.Count < _capacity)
            _losses.Add(owner, 1);
        else
            _uncertain = true;
    }

    private void NoteLoss()
    {
        var count = Interlocked.Increment(ref _lost);
        // Keep even unpersistable losses visible without logging identifiers or exceptions.
        if ((count & (count - 1)) == 0)
            _logger.LogWarning("Provider attempt accounting incomplete: {Count} observations lost", count);
    }

    private async Task ConsumeAsync(IProviderUsageStore store, ChannelReader<ProviderAttemptUsage> reader)
    {
        await foreach (var attempt in reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (attempt.SessionId is not { } owner) continue;
            var stored = false;
            try
            {
                using var deadline = new CancellationTokenSource(WriteTimeout);
                var result = await store.AppendProviderUsageAsync(attempt, deadline.Token).ConfigureAwait(false);
                stored = result is ProviderUsageWriteResult.Stored or ProviderUsageWriteResult.Duplicate;
            }
            catch (Exception) { _logger.LogDebug("Provider usage append failed; recording loss"); }
            if (!stored)
            {
                lock (_gate) AccumulateLoss(SessionId.From(owner));
                NoteLoss();
            }

            KeyValuePair<SessionId, int>[] pending;
            lock (_gate)
            {
                if (_losses.Count == 0) continue;
                pending = _losses.ToArray();
                _losses.Clear();
            }
            foreach (var (session, count) in pending)
            {
                try
                {
                    using var deadline = new CancellationTokenSource(WriteTimeout);
                    if (await store.RecordProviderUsageLossAsync(session, count, deadline.Token).ConfigureAwait(false))
                        continue;
                }
                catch (Exception) { _logger.LogDebug("Provider usage loss write failed"); }
                _uncertain = true;
                _logger.LogWarning("Could not confirm provider usage loss count");
            }
        }

        try
        {
            using var deadline = new CancellationTokenSource(WriteTimeout);
            await store.EndProviderUsageWriterAsync(_writerId, !_uncertain, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception) { _logger.LogWarning("Could not finalize provider accounting coverage"); }
    }

    /// <summary>Complete admission and give accepted attempts a bounded shutdown drain.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true;
            // The queue cannot account for a terminal observation still in flight.
            if (_activeStreams != 0) _uncertain = true;
            _queue?.Writer.TryComplete();
        }
        try { await _worker.WaitAsync(_drainTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _uncertain = true;
            _logger.LogWarning("Provider attempt accounting drain timed out; persistence is incomplete");
        }
    }

    /// <inheritdoc />
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
