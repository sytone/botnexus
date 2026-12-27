using System.ComponentModel;
using System.Diagnostics;
using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using System.Text;
using BotNexus.Domain.Paths;
using BotNexus.Gateway.Abstractions.Security;

namespace BotNexus.Tools.Utils;

/// <summary>
/// Provides path normalization, containment validation, and repository ignore checks for coding-agent tools.
/// </summary>
/// <remarks>
/// <para>
/// Most public helpers enforce workspace containment: file system operations must stay inside the configured
/// working directory root to prevent accidental or malicious path traversal beyond the repository boundary.
/// The exception is <see cref="NormalizePath"/>, which normalizes without enforcing containment — intended
/// for paths that have already been validated by <see cref="IPathValidator"/>.
/// </para>
/// <para>
/// Containment-enforcing methods throw <see cref="InvalidOperationException"/> when a caller provides unsafe input.
/// Tool implementations intentionally surface those exceptions to the agent loop as structured tool errors.
/// </para>
/// </remarks>
public static class PathUtils
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    /// <summary>
    /// Resolves a user-provided path against a working directory while enforcing root containment.
    /// </summary>
    /// <param name="relative">The user path, absolute or relative.</param>
    /// <param name="workingDirectory">The repository root used as the containment boundary.</param>
    /// <returns>A normalized absolute path guaranteed to remain under <paramref name="workingDirectory"/>.</returns>
    /// <remarks>
    /// <para>
    /// A leading <c>~</c> is expanded to the user's home directory via
    /// <see cref="HomePathExpander"/> <em>before</em> the containment check runs (issue #3013).
    /// The order is load-bearing in both directions and is pinned by tests: expanding after the check
    /// would report a legitimate home path as escaping the workspace, while skipping the check for
    /// expanded paths would turn <c>~</c> into a workspace-escape primitive. Containment is therefore
    /// evaluated against the <em>expanded</em> path, so <c>~/...</c> succeeds only when the home
    /// directory genuinely lies inside the workspace root and still throws otherwise.
    /// </para>
    /// <para>
    /// Before this, <see cref="SanitizePath"/> treated <c>~</c> as an ordinary path segment, so
    /// <c>~/notes.md</c> silently resolved to a literal directory named <c>~</c> inside the workspace.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when inputs are empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when path traversal escapes the root boundary.</exception>
    public static string ResolvePath(string relative, string workingDirectory, IFileSystem? fileSystem = null)
    {
        if (string.IsNullOrWhiteSpace(relative))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(relative));
        }

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));
        }

        var root = Path.GetFullPath(workingDirectory);

        // Expand '~' FIRST: the containment check below must see the real home path, not the literal
        // tilde segment. See the ordering note in this method's remarks.
        var usedHomeToken = HomePathExpander.StartsWithHomeToken(relative.Trim());
        var expandedInput = HomePathExpander.Expand(relative.Trim());
        var sanitizedInput = SanitizePath(expandedInput);

        var resolved = Path.IsPathRooted(sanitizedInput)
            ? Path.GetFullPath(sanitizedInput)
            : Path.GetFullPath(Path.Combine(root, sanitizedInput));

        if (!IsUnderRoot(resolved, root))
        {
            // Name '~' explicitly when the caller used it: the expanded absolute path alone does not
            // tell them which part of their input produced it.
            throw new InvalidOperationException(usedHomeToken
                ? $"Path '{relative}' expands the '~' home directory to '{resolved}', which is outside working directory '{root}'."
                : $"Path '{relative}' resolves outside working directory '{root}'.");
        }

        var resolvedFinal = ResolveFinalTargetPath(resolved, fileSystem);
        if (!IsUnderRoot(resolvedFinal, root))
        {
            throw new UnauthorizedAccessException(
                $"Symlink target escapes working directory: {relative}");
        }

        return resolved;
    }

    /// <summary>
    /// Normalizes separators and validates that parent-directory traversal does not escape the current root.
    /// </summary>
    /// <param name="path">The raw path value from tool input.</param>
    /// <returns>A sanitized path with canonical separators and collapsed <c>.</c>/<c>..</c> segments.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when traversal attempts to escape root scope.</exception>
    public static string SanitizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(path));
        }

        var normalizedSeparators = path.Trim()
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

        if (Path.IsPathRooted(normalizedSeparators))
        {
            var root = Path.GetPathRoot(normalizedSeparators)
                       ?? throw new InvalidOperationException("Unable to resolve path root.");

            var suffix = normalizedSeparators[root.Length..];
            var normalizedSuffix = NormalizeSegments(suffix);
            var rooted = Path.Combine(root, normalizedSuffix);
            return Path.GetFullPath(rooted);
        }

        return NormalizeSegments(normalizedSeparators);
    }

    /// <summary>
    /// Normalizes a path to its full canonical form without enforcing workspace containment.
    /// Use this for paths that have already been validated by <see cref="IPathValidator"/>.
    /// </summary>
    /// <param name="path">The path to normalize (absolute or relative).</param>
    /// <param name="baseDirectory">Optional base directory for resolving relative paths.</param>
    /// <param name="fileSystem">Optional file system abstraction.</param>
    /// <returns>A normalized absolute path.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is empty or relative without a base directory.</exception>
    public static string NormalizePath(string path, string? baseDirectory = null, IFileSystem? fileSystem = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(path));
        }

        var sanitized = SanitizePath(path);

        string resolved;
        if (Path.IsPathRooted(sanitized))
        {
            resolved = Path.GetFullPath(sanitized);
        }
        else if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            resolved = Path.GetFullPath(Path.Combine(Path.GetFullPath(baseDirectory), sanitized));
        }
        else
        {
            throw new ArgumentException(
                "A base directory is required to resolve a relative path.", nameof(baseDirectory));
        }

        // Resolve symlinks but do NOT enforce containment — the caller has already validated access.
        return ResolveFinalTargetPath(resolved, fileSystem);
    }

    /// <summary>
    /// Returns a display-friendly relative path from <paramref name="basePath"/> to <paramref name="fullPath"/>.
    /// </summary>
    /// <param name="fullPath">The full path to convert.</param>
    /// <param name="basePath">The base path to compute relativity from.</param>
    /// <returns>A relative path suitable for user-facing output.</returns>
    public static string GetRelativePath(string fullPath, string basePath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("Full path cannot be empty.", nameof(fullPath));
        }

        if (string.IsNullOrWhiteSpace(basePath))
        {
            throw new ArgumentException("Base path cannot be empty.", nameof(basePath));
        }

        var normalizedFullPath = Path.GetFullPath(fullPath);
        var normalizedBasePath = Path.GetFullPath(basePath);
        return Path.GetRelativePath(normalizedBasePath, normalizedFullPath);
    }

    /// <summary>
    /// Returns the subset of <paramref name="paths"/> that are ignored by the workspace's <c>.gitignore</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Paths are partitioned into workspace and out-of-workspace groups. Only workspace paths are checked
    /// against <c>git check-ignore</c>; out-of-workspace paths are silently excluded because this
    /// workspace's <c>.gitignore</c> does not govern files in other repositories.
    /// </para>
    /// <para>
    /// The exchange with git drains standard output and error while the paths are still being written.
    /// Writing every path first deadlocked once git's reply filled the pipe buffer, which a few thousand
    /// ignored paths do (#5276). The whole exchange runs under <see cref="GitCheckIgnoreTimeout"/> and
    /// the caller's token, and the git process tree is killed when either fires. A git failure, a
    /// missing git, a non-repository workspace or the deadline all mean "nothing is ignored", matching
    /// the behaviour callers have always relied on; only the caller's cancellation is rethrown. A
    /// workspace that is not on the physical disk means the same, without starting git at all.
    /// </para>
    /// </remarks>
    /// <param name="paths">Candidate file paths (absolute) to check; blank entries are skipped.</param>
    /// <param name="workingDirectory">The workspace root whose <c>.gitignore</c> rules apply.</param>
    /// <param name="fileSystem">Optional file system abstraction for testability.</param>
    /// <param name="cancellationToken">Cancels the exchange and kills the git process.</param>
    /// <returns>A set of absolute paths from <paramref name="paths"/> that are git-ignored within the workspace.</returns>
    public static async Task<HashSet<string>> GetGitIgnoredPathsAsync(
        IEnumerable<string?> paths,
        string workingDirectory,
        IFileSystem? fileSystem = null,
        CancellationToken cancellationToken = default)
        => (await CheckGitIgnoredAsync(paths, workingDirectory, fileSystem, cancellationToken).ConfigureAwait(false)).Ignored;

    /// <summary>
    /// Streams <paramref name="candidates"/> in their original order, dropping the ones the workspace's
    /// <c>.gitignore</c> ignores, so a caller with a result cap stops walking as soon as it has enough.
    /// </summary>
    /// <remarks>
    /// Candidates are checked in batches that start small, so the first results arrive after one short
    /// git exchange, and double up to a ceiling so a large walk does not spawn git per handful of files.
    /// A caller with a result cap passes <paramref name="remainingResults"/> so a batch never reaches
    /// further into the walk than the results it still needs, apart from a small minimum batch that
    /// keeps a run of ignored paths from costing one git process per path.
    /// Once git reports that it cannot answer (not a repository, git missing, deadline) the remaining
    /// candidates pass through unchecked rather than paying for a failing process per batch.
    /// </remarks>
    /// <param name="candidates">Absolute candidate paths, typically a lazy walk.</param>
    /// <param name="workingDirectory">The workspace root whose <c>.gitignore</c> rules apply.</param>
    /// <param name="fileSystem">Optional file system abstraction for testability.</param>
    /// <param name="remainingResults">
    /// Read before each batch: how many more kept paths the caller can still use. <see langword="null"/>
    /// means the caller consumes everything.
    /// </param>
    /// <param name="cancellationToken">Observed per candidate and passed to each git exchange.</param>
    public static async IAsyncEnumerable<string> FilterGitIgnoredAsync(
        IEnumerable<string> candidates,
        string workingDirectory,
        IFileSystem? fileSystem = null,
        Func<int>? remainingResults = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var fs = fileSystem ?? new FileSystem();
        var batchSize = FirstGitIgnoreBatchSize;
        var gitAnswers = true;
        var batch = new List<string>(batchSize);
        using var enumerator = candidates.GetEnumerator();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var more = enumerator.MoveNext();
            if (more && !gitAnswers)
            {
                yield return enumerator.Current;
                continue;
            }

            if (more)
            {
                batch.Add(enumerator.Current);
                if (batch.Count < BatchLimit(batchSize, remainingResults))
                {
                    continue;
                }
            }

            if (batch.Count > 0)
            {
                var check = await CheckGitIgnoredAsync(batch, workingDirectory, fs, cancellationToken).ConfigureAwait(false);
                gitAnswers = check.GitAnswered;
                foreach (var candidate in batch)
                {
                    // The caller may cancel between advances while a large batch is still being handed out.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!check.IgnoredInputs.Contains(candidate))
                    {
                        yield return candidate;
                    }
                }

                batch.Clear();
                batchSize = Math.Min(batchSize * 2, MaxGitIgnoreBatchSize);
            }

            if (!more)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Bounds one <c>git check-ignore</c> exchange. Generous because a cold repository on a slow disk
    /// can take seconds to load its index, yet finite so a wedged git can never hang a tool call.
    /// </summary>
    internal static readonly TimeSpan GitCheckIgnoreTimeout = TimeSpan.FromSeconds(30);

    private const int FirstGitIgnoreBatchSize = 128;
    private const int MaxGitIgnoreBatchSize = 4096;

    private static int BatchLimit(int batchSize, Func<int>? remainingResults)
        => remainingResults is null
            ? batchSize
            : Math.Min(batchSize, Math.Max(FirstGitIgnoreBatchSize, remainingResults()));

    // Ignored is the matched subset as resolved absolute paths; IgnoredInputs is the same answer keyed
    // by the caller's original strings, so a streaming caller never resolves a path a second time.
    // GitAnswered is false when git could not answer at all, so a streaming caller can stop asking.
    private readonly record struct GitIgnoreCheck(HashSet<string> Ignored, HashSet<string> IgnoredInputs, bool GitAnswered);

    // git runs against the physical disk, so a workspace that is not there (an in-memory test file
    // system, or a deleted directory) can only make it fail; skip starting it.
    private static readonly IFileSystem PhysicalFileSystem = new FileSystem();

    private static async Task<GitIgnoreCheck> CheckGitIgnoredAsync(
        IEnumerable<string?> paths,
        string workingDirectory,
        IFileSystem? fileSystem,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        var fs = fileSystem ?? new FileSystem();
        var root = Path.GetFullPath(workingDirectory);

        // Partition paths: workspace paths get the full ResolvePath containment check;
        // out-of-workspace paths are normalized only (their repo's .gitignore doesn't live here).
        var workspacePaths = new List<string>();
        var workspaceInputs = new List<(string Input, string Normalized)>();
        foreach (var path in paths)
        {
            // Normalizing can touch the file system per path, and the git deadline has not started yet.
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var normalized = NormalizePath(path, workingDirectory, fs);
            if (IsUnderRoot(normalized, root))
            {
                workspacePaths.Add(normalized);
                workspaceInputs.Add((path, normalized));
            }
            // Out-of-workspace paths are never git-ignored by THIS workspace's .gitignore.
        }

        var ignored = new HashSet<string>(PathComparer);
        var ignoredInputs = new HashSet<string>(StringComparer.Ordinal);
        workspacePaths = workspacePaths.Distinct(PathComparer).ToList();
        if (workspacePaths.Count == 0)
        {
            return new GitIgnoreCheck(ignored, ignoredInputs, GitAnswered: true);
        }

        if (!PhysicalFileSystem.Directory.Exists(workingDirectory))
        {
            return new GitIgnoreCheck(ignored, ignoredInputs, GitAnswered: false);
        }

        var relativeToAbsolute = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in workspacePaths)
        {
            var relative = GetRelativePath(path, workingDirectory)
                .Replace(Path.DirectorySeparatorChar, '/');
            relativeToAbsolute.TryAdd(relative, path);
        }

        var output = await RunGitCheckIgnoreAsync(workingDirectory, relativeToAbsolute.Keys, cancellationToken)
            .ConfigureAwait(false);
        if (output is null)
        {
            return new GitIgnoreCheck(ignored, ignoredInputs, GitAnswered: false);
        }

        // -z replies are NUL-terminated and never quoted, so each entry is exactly a path that was sent.
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var relative = entry.Replace('\\', '/');
            if (relativeToAbsolute.TryGetValue(relative, out var absolute))
            {
                ignored.Add(absolute);
            }
            else
            {
                var resolvedIgnored = ResolvePath(relative, workingDirectory, fs);
                ignored.Add(resolvedIgnored);
            }
        }

        foreach (var (input, normalized) in workspaceInputs)
        {
            if (ignored.Contains(normalized))
            {
                ignoredInputs.Add(input);
            }
        }

        return new GitIgnoreCheck(ignored, ignoredInputs, GitAnswered: true);
    }

    // Returns git's standard output, or null when git could not answer (failed to start, not a
    // repository, crashed, or overran the deadline). Only the caller's own cancellation throws.
    private static async Task<string?> RunGitCheckIgnoreAsync(
        string workingDirectory,
        IEnumerable<string> relativePaths,
        CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(workingDirectory);
        startInfo.ArgumentList.Add("check-ignore");
        startInfo.ArgumentList.Add("--stdin");
        // NUL-terminated input and output: without it git C-quotes names with special or non-ASCII
        // characters in its reply, which then never match the path that was sent.
        startInfo.ArgumentList.Add("-z");

        Process? started;
        try
        {
            started = Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }

        if (started is null)
        {
            return null;
        }

        using var process = started;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GitCheckIgnoreTimeout);

        // A blocked pipe write does not observe a token on every platform, so the deadline and the
        // caller's cancellation act by killing git, which breaks the pipe and unblocks every await.
        using var killOnCancel = deadline.Token.Register(static state => KillQuietly((Process)state!), process);

        // Start draining both output pipes before writing a single path: git answers while it reads.
        var standardOutput = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var standardError = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            try
            {
                foreach (var relative in relativePaths)
                {
                    await process.StandardInput.WriteAsync(relative.AsMemory(), deadline.Token).ConfigureAwait(false);
                    await process.StandardInput.WriteAsync("\0".AsMemory(), deadline.Token).ConfigureAwait(false);
                }

                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Git closed its input early (for example "not a git repository"); its exit code decides.
            }

            var output = await standardOutput.WaitAsync(deadline.Token).ConfigureAwait(false);
            await standardError.WaitAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return process.ExitCode > 1 ? null : output;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            KillQuietly(process);
            await ObserveQuietlyAsync(standardOutput, standardError).ConfigureAwait(false);
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already exited or never fully started; nothing left to stop. Kill(true) reports a failure to
            // stop part of the tree as AggregateException, which must not escape the deadline's timer
            // callback or mask the exchange's own outcome.
        }
    }

    // A killed git leaves the drain tasks to finish with a broken pipe. Observe them, bounded, so no
    // faulted task goes unobserved and no reader outlives the call by more than a moment.
    private static async Task ObserveQuietlyAsync(params Task[] drains)
    {
        try
        {
            await Task.WhenAll(drains).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            // The drain outcome no longer matters once git has been stopped.
        }
    }

    private static string NormalizeSegments(string path)
    {
        var stack = new Stack<string>();
        var segments = path.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count == 0)
                {
                    throw new InvalidOperationException($"Path traversal is not allowed: '{path}'.");
                }

                stack.Pop();
                continue;
            }

            stack.Push(segment);
        }

        return string.Join(Path.DirectorySeparatorChar, stack.Reverse());
    }

    private static bool IsUnderRoot(string path, string root)
    {
        var normalizedRoot = EnsureTrailingSeparator(Path.GetFullPath(root));
        var normalizedPath = Path.GetFullPath(path);

        return normalizedPath.StartsWith(normalizedRoot, PathComparison)
               || PathComparer.Equals(
                   normalizedPath.TrimEnd(Path.DirectorySeparatorChar),
                   normalizedRoot.TrimEnd(Path.DirectorySeparatorChar));
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private static string ResolveFinalTargetPath(string fullPath, IFileSystem? fileSystem)
    {
        var fs = fileSystem ?? new FileSystem();
        var current = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(current);
        if (string.IsNullOrWhiteSpace(root))
        {
            return current;
        }

        var rootPath = Path.GetFullPath(root);
        var segments = current[rootPath.Length..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        var currentPath = rootPath;
        for (var i = 0; i < segments.Length; i++)
        {
            currentPath = Path.Combine(currentPath, segments[i]);

            if (fs.Directory.Exists(currentPath))
            {
                var directoryInfo = fs.DirectoryInfo.New(currentPath);
                if (directoryInfo.LinkTarget is not null)
                {
                    var resolvedTarget = directoryInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? currentPath;
                    currentPath = AppendRemainingSegments(resolvedTarget, segments, i + 1);
                    return Path.GetFullPath(currentPath);
                }
            }
            else if (fs.File.Exists(currentPath))
            {
                var fileInfo = fs.FileInfo.New(currentPath);
                if (fileInfo.LinkTarget is not null)
                {
                    var resolvedTarget = fileInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? currentPath;
                    currentPath = AppendRemainingSegments(resolvedTarget, segments, i + 1);
                    return Path.GetFullPath(currentPath);
                }
            }
            else
            {
                break;
            }
        }

        return current;
    }

    private static string AppendRemainingSegments(string basePath, IReadOnlyList<string> segments, int startIndex)
    {
        var path = basePath;
        for (var i = startIndex; i < segments.Count; i++)
        {
            path = Path.Combine(path, segments[i]);
        }

        return path;
    }
}
