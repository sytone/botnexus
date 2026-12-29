using System.Diagnostics;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Serialises the save phase of <c>botnexus provider setup</c> - the configuration write, the
/// provider's commit and any rollback - across processes sharing one BotNexus home. Without it two
/// setups could interleave so that one's rollback removes the other's successful entry, or two
/// sign-ins rewrite <c>auth.json</c> from the same stale read and one is lost.
/// </summary>
/// <remarks>
/// The lock is a sidecar file in the home's <c>locks/</c> directory opened with
/// <see cref="FileShare.None"/>, which every platform .NET targets honours across processes (a named
/// mutex is process-local on Linux). It is taken before the canonical writer's own configuration
/// lock and never while that lock is held, so the two cannot deadlock. Acquisition is bounded: a
/// setup that cannot get the lock fails instead of saving unserialised.
/// </remarks>
internal sealed class ProviderSetupLock
{
    private const string LockFileName = "provider-setup.lock";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(100);

    private readonly TimeSpan _timeout;

    /// <summary>Creates the lock with the production acquisition budget.</summary>
    public ProviderSetupLock()
        : this(DefaultTimeout)
    {
    }

    internal ProviderSetupLock(TimeSpan timeout)
    {
        _timeout = timeout;
    }

    /// <summary>
    /// Takes the lock for <paramref name="home"/>, retrying with bounded backoff. Returns
    /// <see langword="null"/> when another process still holds it after the timeout; dispose the
    /// returned handle to release it.
    /// </summary>
    public async Task<IDisposable?> TryAcquireAsync(string home, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(home, "locks");
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, LockFileName);

        var startedAt = Stopwatch.GetTimestamp();
        var backoff = TimeSpan.FromMilliseconds(5);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                // Another process holds the lock; denied access or a bad path is not contention and
                // surfaces instead of turning into a misleading timeout.
                if (Stopwatch.GetElapsedTime(startedAt) >= _timeout)
                    return null;
            }

            await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
            backoff = backoff * 2 < MaxBackoff ? backoff * 2 : MaxBackoff;
        }
    }
}
