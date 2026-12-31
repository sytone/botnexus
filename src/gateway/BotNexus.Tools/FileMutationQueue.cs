using System.Collections.Concurrent;

namespace BotNexus.Tools;

/// <summary>
/// Represents file mutation queue.
/// </summary>
public sealed class FileMutationQueue
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the shared.
    /// </summary>
    public static FileMutationQueue Shared { get; } = new();

    public Task<T> WithFileLockAsync<T>(string path, Func<Task<T>> operation)
        => WithFileLockAsync(path, operation, CancellationToken.None);

    /// <summary>
    /// Serializes one file mutation and cancels admission without starting a queued operation.
    /// </summary>
    /// <param name="path">File whose mutations share an admission gate.</param>
    /// <param name="operation">Operation invoked only after admission and a cancellation check.</param>
    /// <param name="cancellationToken">Cancels admission; the operation must also honor it during execution.</param>
    /// <returns>The admitted operation's result.</returns>
    public async Task<T> WithFileLockAsync<T>(string path, Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(operation);

        var key = Path.GetFullPath(path);
        var gate = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
