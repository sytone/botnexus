using System.Diagnostics;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// The cross-process lock every writer of <c>auth.json</c> holds across its read-modify-write, so a
/// CLI sign-in and a gateway token refresh cannot each rewrite the file from a stale read and lose
/// the other's entry, and the gateway's change detection is re-baselined on its own write only.
/// </summary>
/// <remarks>
/// The lock is a sidecar <c>locks/auth.json.lock</c> beside the auth file, opened with
/// <see cref="FileShare.None"/>, which every platform .NET targets honours across processes (a named
/// mutex is process-local on Linux). Locking a sidecar leaves the writer free to swap
/// <c>auth.json</c> itself. Acquisition is bounded and retries only while another handle holds the
/// file; any other failure, such as denied access, surfaces. Hold no other cross-process lock while
/// waiting for this one, except a lock that is always taken before it.
/// </remarks>
public sealed class AuthFileLock
{
    private const string LockDirectoryName = "locks";
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(100);

    private readonly IFileSystem _fileSystem;
    private readonly TimeSpan _timeout;

    /// <summary>Creates a lock that waits at most <paramref name="timeout"/> for another holder.</summary>
    public AuthFileLock(IFileSystem fileSystem, TimeSpan timeout)
    {
        _fileSystem = fileSystem;
        _timeout = timeout;
    }

    /// <summary>
    /// Takes the lock guarding <paramref name="authPath"/>, blocking the calling thread between
    /// attempts. For callers that are synchronous by contract; returns <see langword="null"/> when
    /// another holder kept it past the timeout. Dispose the handle to release it.
    /// </summary>
    public IDisposable? TryAcquire(string authPath)
    {
        var lockPath = PrepareLockPath(authPath);
        var startedAt = Stopwatch.GetTimestamp();
        var backoff = InitialBackoff;
        while (true)
        {
            if (TryOpen(lockPath) is { } handle)
                return handle;
            if (Stopwatch.GetElapsedTime(startedAt) >= _timeout)
                return null;

            Thread.Sleep(backoff);
            backoff = Next(backoff);
        }
    }

    /// <summary>
    /// Takes the lock guarding <paramref name="authPath"/> without blocking a thread between attempts.
    /// Returns <see langword="null"/> when another holder kept it past the timeout. Dispose the
    /// handle to release it.
    /// </summary>
    public async Task<IDisposable?> TryAcquireAsync(string authPath, CancellationToken cancellationToken)
    {
        var lockPath = PrepareLockPath(authPath);
        var startedAt = Stopwatch.GetTimestamp();
        var backoff = InitialBackoff;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryOpen(lockPath) is { } handle)
                return handle;
            if (Stopwatch.GetElapsedTime(startedAt) >= _timeout)
                return null;

            await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
            backoff = Next(backoff);
        }
    }

    private string PrepareLockPath(string authPath)
    {
        var authDirectory = _fileSystem.Path.GetDirectoryName(_fileSystem.Path.GetFullPath(authPath)) ?? string.Empty;
        var lockDirectory = _fileSystem.Path.Combine(authDirectory, LockDirectoryName);
        _fileSystem.Directory.CreateDirectory(lockDirectory);
        return _fileSystem.Path.Combine(lockDirectory, _fileSystem.Path.GetFileName(authPath) + ".lock");
    }

    private Stream? TryOpen(string lockPath)
    {
        try
        {
            return _fileSystem.FileStream.New(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            // Another handle holds the sidecar; anything else (denied access, a bad path) is not
            // contention and must not be retried into a misleading timeout.
            return null;
        }
    }

    private static TimeSpan Next(TimeSpan backoff) => backoff * 2 < MaxBackoff ? backoff * 2 : MaxBackoff;
}
