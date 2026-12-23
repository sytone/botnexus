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

    internal static Lease Acquire(IEnumerable<string> paths, IFileSystem fileSystem)
    {
        var lease = Reserve(paths, fileSystem);
        try
        {
            foreach (var (_, entry) in lease.Reserved)
            {
                entry.Semaphore.Wait();
                lease.Acquired++;
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static async Task<Lease> AcquireAsync(
        IEnumerable<string> paths, IFileSystem fileSystem, CancellationToken cancellationToken)
    {
        var lease = Reserve(paths, fileSystem);
        try
        {
            foreach (var (_, entry) in lease.Reserved)
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                lease.Acquired++;
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static Lease Reserve(IEnumerable<string> paths, IFileSystem fileSystem)
    {
        // Canonical keys coordinate aliases; deterministic ordering prevents cross-scope deadlocks.
        var keys = paths.Select(path => Path.TrimEndingDirectorySeparator(SkillPathValidator.ResolvePath(path, fileSystem)))
            .Distinct(PathComparer).Order(PathComparer).ToArray();
        lock (Gate)
        {
            var reserved = keys.Select(key =>
            {
                if (!Entries.TryGetValue(key, out var entry))
                    Entries.Add(key, entry = new Entry());
                entry.Users++;
                return (key, entry);
            }).ToArray();
            return new Lease(reserved);
        }
    }

    internal sealed class Entry
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int Users { get; set; }
    }

    internal sealed class Lease((string Key, Entry Entry)[] reserved) : IDisposable
    {
        private bool _disposed;
        internal (string Key, Entry Entry)[] Reserved { get; } = reserved;
        internal int Acquired { get; set; }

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
