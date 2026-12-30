using System.Diagnostics;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// A cross-process lock over one file, held across a read-modify-write so that two processes cannot
/// each rewrite the file from a stale read. Every writer of <c>auth.json</c> holds it, as does the
/// CLI provider setup around its save phase.
/// </summary>
/// <remarks>
/// The lock is a sidecar <c>locks/&lt;name&gt;.lock</c> beside the guarded file, opened with
/// <see cref="FileShare.None"/>, which every platform .NET targets honours across processes (a named
/// mutex is process-local on Linux). Locking a sidecar leaves the writer free to swap the guarded
/// file itself. Acquisition is bounded and retries only while another handle holds the sidecar; any
/// other failure, such as denied access, surfaces. Hold no other cross-process lock while waiting for
/// this one, except a lock that is always taken before it.
/// </remarks>
public sealed class SidecarFileLock
{
    private const string LockDirectoryName = "locks";
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(100);

    private readonly IFileSystem _fileSystem;
    private readonly TimeSpan _timeout;

    /// <summary>Creates a lock that waits at most <paramref name="timeout"/> for another holder.</summary>
    public SidecarFileLock(IFileSystem fileSystem, TimeSpan timeout)
    {
        _fileSystem = fileSystem;
        _timeout = timeout;
    }

    /// <summary>
    /// Takes the lock guarding <paramref name="guardedPath"/>, blocking the calling thread between
    /// attempts. For callers that are synchronous by contract; returns <see langword="null"/> when
    /// another holder kept it past the timeout. Dispose the handle to release it.
    /// </summary>
    public IDisposable? TryAcquire(string guardedPath)
    {
        var lockPath = PrepareLockPath(guardedPath);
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
    /// Takes the lock guarding <paramref name="guardedPath"/> without blocking a thread between attempts.
    /// Returns <see langword="null"/> when another holder kept it past the timeout. Dispose the
    /// handle to release it.
    /// </summary>
    public async Task<IDisposable?> TryAcquireAsync(string guardedPath, CancellationToken cancellationToken)
    {
        var lockPath = PrepareLockPath(guardedPath);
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

    private string PrepareLockPath(string guardedPath)
    {
        var guardedDirectory = _fileSystem.Path.GetDirectoryName(_fileSystem.Path.GetFullPath(guardedPath)) ?? string.Empty;
        var lockDirectory = _fileSystem.Path.Combine(guardedDirectory, LockDirectoryName);
        _fileSystem.Directory.CreateDirectory(lockDirectory);
        return _fileSystem.Path.Combine(lockDirectory, _fileSystem.Path.GetFileName(guardedPath) + ".lock");
    }

    private Stream? TryOpen(string lockPath)
    {
        try
        {
            return _fileSystem.FileStream.New(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when (IsHeldByAnotherHandle(exception))
        {
            // Anything else (a full disk, a bad path, denied access) is not contention and must not
            // be retried into a timeout reported as another holder.
            return null;
        }
    }

    // .NET reports a FileShare.None conflict as ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION on
    // Windows, and as the raw EWOULDBLOCK (EAGAIN) errno from flock on Unix: Linux 11, macOS/FreeBSD 35.
    private static bool IsHeldByAnotherHandle(IOException exception) =>
        exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        || (OperatingSystem.IsLinux() && exception.HResult == 11)
        || ((OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()) && exception.HResult == 35);

    private static TimeSpan Next(TimeSpan backoff) => backoff * 2 < MaxBackoff ? backoff * 2 : MaxBackoff;
}
