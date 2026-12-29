using System.IO.Abstractions;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Serialises the save phase of <c>botnexus provider setup</c> - the configuration write, the
/// provider's commit and any rollback - across processes sharing one BotNexus home. Without it two
/// setups could interleave so that one's rollback removes the other's successful entry, or two
/// sign-ins rewrite <c>auth.json</c> from the same stale read and one is lost.
/// </summary>
/// <remarks>
/// It is the <see cref="SidecarFileLock"/> over the home's <c>locks/provider-setup.lock</c>. It is
/// taken before the canonical writer's own configuration lock and the <c>auth.json</c> lock, and
/// never while either is held, so they cannot deadlock. A setup that cannot get the lock in time
/// fails instead of saving unserialised.
/// </remarks>
internal sealed class ProviderSetupLock
{
    private const string GuardedName = "provider-setup";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly IFileSystem _fileSystem;
    private readonly SidecarFileLock _lock;

    /// <summary>Creates the lock over the real file system with the production acquisition budget.</summary>
    public ProviderSetupLock()
        : this(new FileSystem(), DefaultTimeout)
    {
    }

    internal ProviderSetupLock(TimeSpan timeout)
        : this(new FileSystem(), timeout)
    {
    }

    internal ProviderSetupLock(IFileSystem fileSystem, TimeSpan timeout)
    {
        _fileSystem = fileSystem;
        _lock = new SidecarFileLock(fileSystem, timeout);
    }

    /// <summary>
    /// Takes the lock for <paramref name="home"/>. Returns <see langword="null"/> when another
    /// process still holds it after the timeout; dispose the returned handle to release it.
    /// </summary>
    public Task<IDisposable?> TryAcquireAsync(string home, CancellationToken cancellationToken)
        => _lock.TryAcquireAsync(_fileSystem.Path.Combine(home, GuardedName), cancellationToken);
}
