using System.IO.Abstractions;
using BotNexus.Skills.Security;

namespace BotNexus.Skills;

internal static class SkillInstallationLocks
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Dictionary<string, Entry> Entries = new(PathComparer);
    private static readonly object Gate = new();

    internal static IEnumerable<string> CandidatePaths(IEnumerable<string?> roots, string name)
        => roots.OfType<string>().Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.Combine(root, name.ToLowerInvariant()));

    internal static Lease Acquire(
        IEnumerable<string> paths, IFileSystem fileSystem, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lease = Reserve(paths, fileSystem, cancellationToken: cancellationToken);
        try
        {
            foreach (var (_, entry) in lease.Reserved)
            {
                if (!entry.Semaphore.Wait(0, cancellationToken))
                    throw new TimeoutException("Skill installation is busy.");
                lease.Acquired++;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!lease.TargetsUnchanged(fileSystem))
                throw new IOException("Skill installation link changed during lock admission.");
            cancellationToken.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static async Task<Lease> AcquireAsync(
        IEnumerable<string> paths, IFileSystem fileSystem, CancellationToken cancellationToken,
        Action<string, Exception>? onRejected = null)
    {
        var candidates = paths.ToArray();
        for (var attempt = 0; attempt < 8; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = Reserve(candidates, fileSystem, onRejected, cancellationToken);
            try
            {
                foreach (var (_, entry) in lease.Reserved)
                {
                    await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    lease.Acquired++;
                }
                cancellationToken.ThrowIfCancellationRequested();
                // A queued operation must not authorize the old target of a replaced link.
                if (lease.TargetsUnchanged(fileSystem, onRejected))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return lease;
                }
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            lease.Dispose();
        }
        throw new IOException("Skill installation links changed repeatedly during lock admission.");
    }

    private static Lease Reserve(
        IEnumerable<string> paths, IFileSystem fileSystem, Action<string, Exception>? onRejected = null,
        CancellationToken cancellationToken = default)
    {
        var targets = new Dictionary<string, string>(PathComparer);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                targets[Normalize(path, fileSystem)] = Normalize(SkillPathValidator.ResolvePath(path, fileSystem), fileSystem);
            }
            catch (Exception ex) when (onRejected is not null &&
                ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                onRejected(path, ex);
            }
        }
        // Logical keys survive link replacement; target keys serialize aliases. Acquire their
        // union in one order so overlapping multi-root requests cannot deadlock.
        var keys = targets.Keys.Concat(targets.Values).Distinct(PathComparer).Order(PathComparer).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        lock (Gate)
        {
            var reserved = keys.Select(key =>
            {
                if (!Entries.TryGetValue(key, out var entry))
                    Entries.Add(key, entry = new Entry());
                entry.Users++;
                return (key, entry);
            }).ToArray();
            return new Lease(reserved, targets, fileSystem);
        }
    }

    private static string Normalize(string path, IFileSystem fileSystem)
        => Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(path));

    internal sealed class Entry
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int Users { get; set; }
    }

    internal sealed class Lease(
        (string Key, Entry Entry)[] reserved, Dictionary<string, string> targets, IFileSystem leaseFileSystem) : IDisposable
    {
        private bool _disposed;
        internal (string Key, Entry Entry)[] Reserved { get; } = reserved;
        internal int Acquired { get; set; }

        internal bool CanAccess(string path) => targets.ContainsKey(Normalize(path, leaseFileSystem));

        internal bool TargetsUnchanged(IFileSystem fileSystem, Action<string, Exception>? onRejected = null)
        {
            foreach (var (path, target) in targets)
            {
                try
                {
                    if (!PathComparer.Equals(target, Normalize(SkillPathValidator.ResolvePath(path, fileSystem), fileSystem)))
                        return false;
                }
                catch (Exception ex) when (onRejected is not null &&
                    ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    onRejected(path, ex);
                    return false;
                }
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            for (var index = Acquired - 1; index >= 0; index--)
                Reserved[index].Entry.Semaphore.Release();
            lock (Gate)
            {
                foreach (var (key, entry) in Reserved)
                {
                    if (--entry.Users == 0)
                    {
                        Entries.Remove(key);
                        entry.Semaphore.Dispose();
                    }
                }
            }
        }
    }
}
