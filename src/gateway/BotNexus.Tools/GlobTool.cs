using System.IO.Abstractions;
using System.Text;
using System.Text.Json;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Tools.Utils;
using BotNexus.Agent.Providers.Core.Models;
using Microsoft.Extensions.FileSystemGlobbing;

namespace BotNexus.Tools;

/// <summary>
/// Expands glob patterns against repository files with .gitignore filtering.
/// </summary>
/// <remarks>
/// <para>
/// The walk goes through <see cref="WorkspaceTreeWalker"/>: it starts at the pattern's literal leading
/// directories, prunes generated and dependency trees (dot-directories, <c>node_modules</c>, Python caches)
/// unless the pattern names them (<c>.github/**</c>), and stops one match past the result cap. Matches
/// are then checked via <see cref="PathUtils.FilterGitIgnoredAsync"/> to keep ignored artifacts
/// (build output, local secrets, generated files) out of model-visible results.
/// </para>
/// <para>
/// Returned paths are normalized as working-directory-relative paths for stable downstream tool chaining,
/// and the capped result is sorted for output. When the cap is hit the tool says more matches exist rather
/// than counting them, because counting would mean walking the whole tree.
/// </para>
/// </remarks>
public sealed class GlobTool : IAgentTool
{
    private const int MaxResults = 1000;
    private static readonly char[] GlobMetacharacters = ['*', '?', '[', '{'];
    private readonly string _workingDirectory;
    private readonly IPathValidator? _validator;
    private readonly IFileSystem _fileSystem;

    /// <summary>
    /// Initializes the glob tool.
    /// </summary>
    /// <param name="workingDirectory">Repository root used as the default glob base.</param>
    /// <param name="fileSystem">File system abstraction for testability.</param>
    public GlobTool(string workingDirectory, IFileSystem? fileSystem = null)
        : this(workingDirectory, validator: null, fileSystem)
    {
    }

    /// <summary>
    /// Initializes the glob tool.
    /// </summary>
    /// <param name="workingDirectory">Repository root used as the default glob base.</param>
    /// <param name="validator">Path validator for access checks.</param>
    /// <param name="fileSystem">File system abstraction for testability.</param>
    public GlobTool(string workingDirectory, IPathValidator? validator, IFileSystem? fileSystem = null)
    {
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory))
            : Path.GetFullPath(workingDirectory);
        _validator = validator;
        _fileSystem = fileSystem ?? new FileSystem();
    }

    /// <inheritdoc />
    public string Name => "glob";

    /// <inheritdoc />
    public string Label => "Glob Files";

    /// <summary>Content source classification for turn-taint accumulation (#2519). Local filesystem path listing.</summary>
    public string ContentSource => ToolContentSource.Local;

    /// <inheritdoc />
    public Tool Definition => new(
        Name,
        "Find files by glob pattern with optional base path. Dot-directories (such as .git and .github), node_modules, __pycache__ and __pypackages__ are skipped unless the pattern names them (for example .github/**/*.yml) or the path argument points into one.",
        JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "pattern": {
                  "type": "string",
                  "description": "Glob pattern, e.g. **/*.cs or src/**/*.md."
                },
                "path": {
                  "type": "string",
                  "description": "Optional base directory relative to working directory."
                }
              },
              "required": ["pattern"]
            }
            """).RootElement.Clone());

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pattern = ReadRequiredString(arguments, "pattern");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("pattern cannot be empty.");
        }

        var prepared = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["pattern"] = pattern
        };

        if (arguments.TryGetValue("path", out var pathObj) && pathObj is not null)
        {
            prepared["path"] = ReadRequiredString(arguments, "path");
        }

        return Task.FromResult<IReadOnlyDictionary<string, object?>>(prepared);
    }

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(
        string toolCallId,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default,
        AgentToolUpdateCallback? onUpdate = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pattern = arguments["pattern"]?.ToString()
                      ?? throw new ArgumentException("Missing required argument: pattern.");

        // Patterns are matched relative to the base directory, so a ".." segment can only ever reach
        // outside it. Reject it before any listing; the path argument is where a different base goes.
        if (pattern.Split(['/', '\\']).Any(segment => segment == ".."))
        {
            throw new ArgumentException(
                $"Glob pattern '{pattern}' must not contain '..' segments; pass the directory to search as the path argument.");
        }
        var rawPath = arguments.TryGetValue("path", out var pathObj) && pathObj is not null
            ? pathObj.ToString()!
            : ".";
        var baseDirectory = _validator?.ValidateAndResolve(rawPath, FileAccessMode.Read);
        if (_validator is not null && baseDirectory is null)
        {
            return new AgentToolResult(
                [new AgentToolContent(AgentToolContentType.Text, $"Access denied: path '{rawPath}' is not permitted for read")]);
        }

        baseDirectory ??= PathUtils.ResolvePath(rawPath, _workingDirectory, _fileSystem);

        if (!_fileSystem.Directory.Exists(baseDirectory))
        {
            // #3569: when the miss is this sub-agent's own reclaimed workspace, say so explicitly.
            // "Base directory ... does not exist" reads as a bad argument, so the agent retried
            // other paths instead of stopping - 28 of the 66 recorded failures came through here.
            ReclaimedWorkspacePreflight.ThrowIfReclaimed(
                _workingDirectory,
                _fileSystem.Directory.Exists);

            throw new DirectoryNotFoundException($"Base directory '{baseDirectory}' does not exist.");
        }

        // The walk below is synchronous file system work; never run it on the caller's thread.
        await Task.Yield();

        var plan = PlanWalk(baseDirectory, pattern.NormalizeGlobPattern(), cancellationToken);
        if (plan is not { } walkPlan)
        {
            return new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "No matches.")]);
        }

        var (walkRoot, walkPattern, maxDepth) = walkPlan;

        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddInclude(walkPattern);
        var candidates = WorkspaceTreeWalker.Enumerate(
                _fileSystem,
                walkRoot,
                new WorkspaceTreeWalkOptions
                {
                    MaxDepth = maxDepth,
                    DescendIntoPrunedDirectory = WorkspaceTreeWalker.DirectoriesNamedByPattern(walkPattern)
                },
                cancellationToken)
            .Where(entry => matcher.Match(entry.RelativePath.Replace('\\', '/')).HasMatches)
            .Select(entry => Path.GetFullPath(entry.FullPath))
            .Where(path => _validator?.CanRead(path) ?? true);

        // One past the cap is enough to know more matches exist; the walk stops there.
        var matches = new List<string>();
        await foreach (var path in PathUtils.FilterGitIgnoredAsync(
                               candidates,
                               _workingDirectory,
                               _fileSystem,
                               remainingResults: () => MaxResults + 1 - matches.Count,
                               cancellationToken: cancellationToken)
                           .ConfigureAwait(false))
        {
            matches.Add(path);
            if (matches.Count > MaxResults)
            {
                break;
            }
        }

        if (matches.Count == 0)
        {
            return new AgentToolResult([new AgentToolContent(AgentToolContentType.Text, "No matches.")]);
        }

        var builder = new StringBuilder();
        foreach (var match in matches
                     .Take(MaxResults)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                     .Select(path => PathUtils.GetRelativePath(path, _workingDirectory)))
        {
            builder.AppendLine(match);
        }

        if (matches.Count > MaxResults)
        {
            builder.AppendLine($"[Showing first {MaxResults} matches; more matches exist]");
        }

        return new AgentToolResult(
            [new AgentToolContent(AgentToolContentType.Text, builder.ToString().TrimEnd())]);
    }

    // Starts the walk at the pattern's literal leading directories ("docs/**/*.md" walks docs/ only)
    // and, when the rest has no "**", bounds the depth to the rest's segment count, so a narrow
    // pattern never lists the whole tree.
    //
    // A literal segment only moves the root when exactly one child directory matches it
    // case-insensitively, as the matcher does; "docs" and "DOCS" can both exist on a case-sensitive
    // file system, and the walk then keeps that level in the pattern instead of dropping a casing.
    // When no directory matches a literal segment at all, nothing can match and the plan is null, so
    // a pattern such as "missing/**/*.cs" lists nothing rather than every other subtree. ".." is
    // rejected and "." segments are normalized away before planning, so a pattern can never relocate
    // the walk outside the base directory. A directory link is never promoted to the walk root: the
    // walker's cycle guard only applies to links it meets while descending, so "root-link/**" with
    // root-link -> / would otherwise walk the whole file system.
    private (string Root, string Pattern, int? MaxDepth)? PlanWalk(
        string baseDirectory, string pattern, CancellationToken cancellationToken)
    {
        var segments = pattern.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var literalCount = segments
            .Take(segments.Length - 1)
            .TakeWhile(segment => segment.IndexOfAny(GlobMetacharacters) < 0)
            .Count();
        var root = baseDirectory;
        var consumed = 0;
        while (consumed < literalCount)
        {
            var (count, child) = MatchingChildDirectories(root, segments[consumed], cancellationToken);
            if (count == 0)
            {
                return null;
            }

            if (child is null)
            {
                break;
            }

            root = child;
            consumed++;
        }

        var rest = segments[consumed..];
        var maxDepth = rest.Any(segment => segment.Contains("**", StringComparison.Ordinal))
            ? (int?)null
            : rest.Length;
        return (root, string.Join('/', rest), maxDepth);
    }

    // Counts (up to two) the child directories named like the segment, returning the path only for a
    // single match that is not a link. A listing failure reports "unknown" (-1) so the plan keeps that
    // level in the pattern rather than concluding nothing matches.
    private (int Count, string? Path) MatchingChildDirectories(string parent, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var matches = new List<IDirectoryInfo>(2);
            foreach (var directory in _fileSystem.DirectoryInfo.New(parent).EnumerateDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(directory.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(directory);
                    if (matches.Count == 2)
                    {
                        break;
                    }
                }
            }

            return matches.Count == 1 && matches[0].LinkTarget is null
                ? (1, Path.GetFullPath(matches[0].FullName))
                : (matches.Count, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (-1, null);
        }
    }

    private static string ReadRequiredString(IReadOnlyDictionary<string, object?> arguments, string key)
    {
        if (!arguments.TryGetValue(key, out var value) || value is null)
        {
            throw new ArgumentException($"Missing required argument: {key}.");
        }

        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()
                ?? throw new ArgumentException($"Argument '{key}' cannot be null."),
            JsonElement element => element.ToString(),
            _ => value.ToString() ?? throw new ArgumentException($"Argument '{key}' is invalid.")
        };
    }
}
