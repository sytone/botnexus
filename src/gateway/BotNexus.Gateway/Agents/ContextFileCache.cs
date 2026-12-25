using System.IO.Abstractions;
using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Agents;

/// <summary>
/// Handle-local text reuse between tool batches. Interactions force a fresh read; batch checks
/// use filesystem revisions. An unstable source is rejected rather than publishing a torn snapshot.
/// </summary>
internal sealed class ContextFileCache(IFileSystem fileSystem)
{
    private readonly Dictionary<string, Entry> _entries = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal bool ForceRead { get; set; }

    internal ContextFile? Bootstrap { get; set; }

    internal async Task<string> ReadAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = Stamp(path);
            if (!ForceRead && _entries.TryGetValue(path, out var entry) && entry.Stamp == before)
                return entry.Content;
            var content = await fileSystem.File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var after = Stamp(path);
            if (before != after)
                continue;
            _entries[path] = new Entry(after, content);
            return content;
        }
        throw new IOException($"Prompt source '{path}' changed repeatedly while it was being read.");
    }

    private (DateTime LastWrite, long Length) Stamp(string path)
    {
        var info = fileSystem.FileInfo.New(path);
        return (info.LastWriteTimeUtc, info.Length);
    }

    private sealed record Entry((DateTime LastWrite, long Length) Stamp, string Content);
}
