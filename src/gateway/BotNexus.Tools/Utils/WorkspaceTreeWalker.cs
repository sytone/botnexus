using System.IO.Abstractions;
using System.Text.RegularExpressions;
using BotNexus.Domain.Paths;

namespace BotNexus.Tools.Utils;

/// <summary>
/// One entry yielded by <see cref="WorkspaceTreeWalker.Enumerate"/>.
/// </summary>
/// <param name="FullPath">Absolute path of the entry as reached from the walk root.</param>
/// <param name="RelativePath">Path relative to the walk root, using the platform separator.</param>
/// <param name="Name">The entry's own name.</param>
/// <param name="IsDirectory">Whether the entry is a directory (including a directory link).</param>
/// <param name="Depth">1 for a direct child of the root, 2 for a grandchild, and so on.</param>
public readonly record struct WorkspaceTreeEntry(
    string FullPath,
    string RelativePath,
    string Name,
    bool IsDirectory,
    int Depth);

/// <summary>
/// Options for <see cref="WorkspaceTreeWalker.Enumerate"/>.
/// </summary>
public sealed record WorkspaceTreeWalkOptions
{
    /// <summary>
    /// Deepest entry depth to yield, where direct children of the root are depth 1. Directories at
    /// this depth are yielded but never listed, so a depth bound limits I/O rather than filtering it.
    /// <see langword="null"/> means unbounded.
    /// </summary>
    public int? MaxDepth { get; init; }

    /// <summary>
    /// Whether directories are yielded as entries as well as files. Pruned and linked directories are
    /// still yielded so a listing can show that they exist.
    /// </summary>
    public bool IncludeDirectories { get; init; }

    /// <summary>
    /// Lets a caller that explicitly asked for a pruned directory (for example a glob of
    /// <c>.github/**</c>) descend into it. Receives the directory's path relative to the walk root,
    /// with the platform separator, so an exemption can be tied to where the directory sits;
    /// <see langword="null"/> means pruned directories are never descended.
    /// </summary>
    public Func<string, bool>? DescendIntoPrunedDirectory { get; init; }
}

/// <summary>
/// The shared, lazy workspace walker for navigation tools: glob, grep, the read tool's directory
/// listing and Portal file search.
/// </summary>
/// <remarks>
/// <para>
/// Every caller used to enumerate the whole tree, including <c>.git</c> and <c>node_modules</c>,
/// and only then filter or cap the result, so a capped search cost the entire workspace (#5277).
/// This walker prunes during descent instead: directories named by
/// <see cref="GeneratedTreePolicy.IsPruned"/> are listed but not entered, a depth bound stops
/// descent, and because it is a lazy pre-order iterator a caller that stops at its result cap never
/// lists the directories it did not reach.
/// </para>
/// <para>
/// The walk root itself is never pruned, so an explicit request into <c>node_modules/pkg</c> still
/// works. Children are ordered per directory, case-insensitively, which makes output deterministic
/// across platforms without materialising the tree to sort it. Directory links are followed unless
/// they point back at the root or at a directory already on the current descent path, which is the
/// only way a walk can loop; listing failures in a subdirectory are skipped rather than failing the
/// whole walk. Cancellation is checked before every directory listing and every yielded entry.
/// </para>
/// </remarks>
public static class WorkspaceTreeWalker
{
    private static readonly char[] PatternSeparators = ['/', '\\'];

    /// <summary>
    /// Lazily walks <paramref name="root"/> in deterministic pre-order, pruning generated and
    /// dependency trees during descent.
    /// </summary>
    /// <param name="fileSystem">File system to walk; all listing goes through <see cref="IFileSystem.DirectoryInfo"/>.</param>
    /// <param name="root">Directory to walk. It is always listed, even when its own name is pruned.</param>
    /// <param name="options">Depth, directory and pruning-exemption options; defaults to files only, unbounded.</param>
    /// <param name="cancellationToken">Observed before each directory listing and each yielded entry.</param>
    public static IEnumerable<WorkspaceTreeEntry> Enumerate(
        IFileSystem fileSystem,
        string root,
        WorkspaceTreeWalkOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return Walk(fileSystem, fileSystem.Path.GetFullPath(root), options ?? new WorkspaceTreeWalkOptions(), cancellationToken);
    }

    /// <summary>
    /// Builds the pruning exemption for a glob pattern: a pruned directory is entered only when the
    /// pattern's directory segments can reach its relative path and the segment that lands on the
    /// pruned directory itself contains at least one literal character.
    /// </summary>
    /// <remarks>
    /// The literal-character rule is what keeps generic patterns cheap. <c>.github/**</c>,
    /// <c>.*/**</c> and <c>src/node_modules/**/*.js</c> name the directory and so enter it, while
    /// <c>**/*</c> and <c>*/*.yml</c> only match a pruned directory by accident of a wildcard and so
    /// do not. Matching the whole relative path, not just the name, means
    /// <c>src/node_modules/**/*.js</c> enters <c>src/node_modules</c> but never <c>lib/node_modules</c>.
    /// The final segment names files, so it is excluded, except that a trailing separator
    /// (<c>.github/</c>) means everything beneath, as it does for the glob matcher.
    /// </remarks>
    /// <param name="globPattern">Glob pattern relative to the walk root; <see langword="null"/> or blank exempts nothing.</param>
    public static Func<string, bool> DirectoriesNamedByPattern(string? globPattern)
    {
        if (string.IsNullOrWhiteSpace(globPattern))
        {
            return static _ => false;
        }

        var segments = globPattern.NormalizeGlobPattern().Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries);
        var directorySegments = segments
            .Take(segments.Length - 1)
            .Select(segment => segment == "**" ? null : SegmentPattern.For(segment))
            .ToArray();
        if (!directorySegments.Any(segment => segment?.HasLiteral == true))
        {
            return static _ => false;
        }

        return relativePath =>
        {
            var path = relativePath.Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries);
            return CanReach(directorySegments, path, 0, 0, new bool?[directorySegments.Length + 1, path.Length + 1]);
        };
    }

    /// <summary>
    /// Rewrites a glob into the form the glob matcher actually evaluates, so that planning a walk and
    /// deciding which pruned directories to open agree with what will match: <c>.</c> segments are
    /// dropped (<c>./docs/*.md</c> is <c>docs/*.md</c>) and a trailing separator means everything
    /// beneath (<c>docs/</c> is <c>docs/**</c>).
    /// </summary>
    /// <param name="globPattern">The caller's glob pattern.</param>
    public static string NormalizeGlobPattern(this string globPattern)
    {
        ArgumentNullException.ThrowIfNull(globPattern);
        var directorySuffixed = globPattern.Length > 0 && globPattern[^1] is '/' or '\\';
        var segments = globPattern.Split(PatternSeparators).Where(segment => segment != ".").ToList();
        var normalized = string.Join('/', segments).TrimEnd('/');
        if (directorySuffixed)
        {
            return normalized.Length == 0 ? "**" : normalized + "/**";
        }

        return normalized.Length == 0 ? globPattern : normalized;
    }

    // Whether the directory segments from patternIndex can consume the path from pathIndex, with the
    // path's last segment (the pruned directory) matched by a segment that names it literally.
    // A null segment is "**": it absorbs any number of leading path segments but never the pruned
    // directory itself. Each (patternIndex, pathIndex) state is answered once, because repeated "**"
    // segments otherwise revisit the same states exponentially often.
    private static bool CanReach(SegmentPattern?[] pattern, string[] path, int patternIndex, int pathIndex, bool?[,] memo)
    {
        if (pathIndex == path.Length)
        {
            return true;
        }

        if (patternIndex == pattern.Length)
        {
            return false;
        }

        if (memo[patternIndex, pathIndex] is { } known)
        {
            return known;
        }

        bool reachable;
        if (pattern[patternIndex] is not { } segment)
        {
            reachable = CanReach(pattern, path, patternIndex + 1, pathIndex, memo)
                || (pathIndex < path.Length - 1 && CanReach(pattern, path, patternIndex, pathIndex + 1, memo));
        }
        else
        {
            var isPrunedDirectory = pathIndex == path.Length - 1;
            reachable = segment.Regex.IsMatch(path[pathIndex])
                && (!isPrunedDirectory || segment.HasLiteral)
                && CanReach(pattern, path, patternIndex + 1, pathIndex + 1, memo);
        }

        memo[patternIndex, pathIndex] = reachable;
        return reachable;
    }

    private sealed record SegmentPattern(Regex Regex, bool HasLiteral)
    {
        public static SegmentPattern For(string segment)
        {
            // The glob matcher reads "*.*" as "*", so its dot is not a literal that names a directory.
            var effective = segment == "*.*" ? "*" : segment;
            return new(
                new Regex(
                    "^" + Regex.Escape(effective).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1)),
                effective.Any(character => character is not '*' and not '?'));
        }
    }

    private static IEnumerable<WorkspaceTreeEntry> Walk(
        IFileSystem fileSystem,
        string root,
        WorkspaceTreeWalkOptions options,
        CancellationToken cancellationToken)
    {
        // Each frame is one directory being listed, with the resolved path used for cycle detection.
        var stack = new Stack<(IEnumerator<IFileSystemInfo> Children, int Depth, string ResolvedPath)>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootDirectory = fileSystem.DirectoryInfo.New(root);
            stack.Push((List(rootDirectory, cancellationToken), 1, ResolveAncestors(fileSystem, ResolveDirectory(rootDirectory) ?? root)));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (children, depth, resolvedParent) = stack.Peek();
                if (!children.MoveNext())
                {
                    children.Dispose();
                    stack.Pop();
                    continue;
                }

                var child = children.Current;
                var entry = new WorkspaceTreeEntry(
                    child.FullName,
                    fileSystem.Path.GetRelativePath(root, child.FullName),
                    child.Name,
                    child is IDirectoryInfo,
                    depth);

                if (!entry.IsDirectory)
                {
                    yield return entry;
                    continue;
                }

                if (options.IncludeDirectories)
                {
                    yield return entry;
                }

                if (!ShouldDescend(entry, options))
                {
                    continue;
                }

                var resolved = IsLink(child)
                    ? ResolveDirectory((IDirectoryInfo)child) is { } target ? ResolveAncestors(fileSystem, target) : null
                    : fileSystem.Path.Combine(resolvedParent, child.Name);
                if (resolved is null || stack.Any(frame => SameOrAncestor(fileSystem, resolved, frame.ResolvedPath)))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                stack.Push((List(fileSystem.DirectoryInfo.New(child.FullName), cancellationToken), depth + 1, resolved));
            }
        }
        finally
        {
            while (stack.Count > 0)
            {
                stack.Pop().Children.Dispose();
            }
        }
    }

    private static bool ShouldDescend(WorkspaceTreeEntry directory, WorkspaceTreeWalkOptions options)
        => (options.MaxDepth is not { } maxDepth || directory.Depth < maxDepth)
            && (!GeneratedTreePolicy.IsPruned(directory.Name)
                || options.DescendIntoPrunedDirectory?.Invoke(directory.RelativePath) == true);

    // Listing always goes through IFileSystem.DirectoryInfo.New so tests can observe exactly which
    // directories a walk opened. One directory can hold a huge number of entries, so cancellation is
    // observed per entry rather than only once the whole listing has been read and sorted.
    private static IEnumerator<IFileSystemInfo> List(IDirectoryInfo directory, CancellationToken cancellationToken)
    {
        try
        {
            var children = new List<IFileSystemInfo>();
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                children.Add(child);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return children
                .OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(info => info.Name, StringComparer.Ordinal)
                .ToList()
                .GetEnumerator();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Enumerable.Empty<IFileSystemInfo>().GetEnumerator();
        }
    }

    // Only symbolic links and junctions report a target. Other reparse points, such as cloud-file
    // placeholders, are ordinary directories to walk; a link whose target cannot be read is treated as
    // a link that cannot be resolved, so it is not walked.
    private static bool IsLink(IFileSystemInfo info)
    {
        try
        {
            return info.LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // A directory's identity for cycle detection is where its links finally lead. A link that cannot be
    // resolved is treated as unwalkable rather than guessed at.
    private static string? ResolveDirectory(IDirectoryInfo directory)
    {
        try
        {
            return IsLink(directory)
                ? directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                : directory.FullName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Cycle identities must be fully resolved paths, or a root reached through an ancestor link (a
    // junction, a symlinked home, macOS /var) never matches a link inside it that leads back to its
    // real location, and the whole tree is walked again. Resolving the root and each link target once
    // is enough: a plain child's identity is its resolved parent's plus its name. Resolution is best
    // effort; a segment that cannot be inspected leaves the rest of the path as it is, and a chain of
    // more than MaxLinkHops links is treated as already resolved.
    private static string ResolveAncestors(IFileSystem fileSystem, string path)
    {
        var current = fileSystem.Path.GetFullPath(path);
        for (var hop = 0; hop < MaxLinkHops; hop++)
        {
            var pathRoot = fileSystem.Path.GetPathRoot(current);
            if (string.IsNullOrEmpty(pathRoot))
            {
                return current;
            }

            var segments = current[pathRoot.Length..].Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries);
            var prefix = pathRoot;
            string? redirected = null;
            for (var index = 0; index < segments.Length && redirected is null; index++)
            {
                prefix = fileSystem.Path.Combine(prefix, segments[index]);
                IFileSystemInfo? target;
                try
                {
                    target = fileSystem.Directory.ResolveLinkTarget(prefix, returnFinalTarget: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return current;
                }

                if (target is not null)
                {
                    redirected = fileSystem.Path.Combine([target.FullName, .. segments[(index + 1)..]]);
                }
            }

            if (redirected is null)
            {
                return current;
            }

            current = fileSystem.Path.GetFullPath(redirected);
        }

        return current;
    }

    private const int MaxLinkHops = 40;

    // A target that is a directory already on the descent path, or an ancestor of one, would re-enter it.
    private static bool SameOrAncestor(IFileSystem fileSystem, string candidate, string onPath)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var trimmedCandidate = fileSystem.Path.TrimEndingDirectorySeparator(candidate);
        var trimmedPath = fileSystem.Path.TrimEndingDirectorySeparator(onPath);

        // A file system root keeps its separator ("/" or "C:\"), so add one only where it is missing.
        var candidatePrefix = trimmedCandidate.Length > 0 && trimmedCandidate[^1] is '/' or '\\'
            ? trimmedCandidate
            : trimmedCandidate + fileSystem.Path.DirectorySeparatorChar;
        return string.Equals(trimmedCandidate, trimmedPath, comparison)
            || trimmedPath.StartsWith(candidatePrefix, comparison);
    }
}
