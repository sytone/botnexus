using System.IO.Abstractions;

namespace BotNexus.Skills.Security;

/// <summary>
/// With protections enabled, installations must be ordinary paths unless linked roots are explicitly
/// authorized, and child links must remain inside the physical installation. Unprotected enumeration
/// follows links without containment enforcement, avoiding recursive directory cycles.
/// </summary>
internal static class SkillInstallationValidator
{
    private const int MaxEntries = 100_000;

    internal static string ResolveRoot(string root, IFileSystem fileSystem, bool allowSymlinkedSkills)
    {
        // Only the operator's opt-in authorizes the link target as a new containment boundary.
        var resolved = allowSymlinkedSkills
            ? SkillPathValidator.ResolvePath(root, fileSystem)
            : root;
        EnsureOrdinaryPath(resolved, fileSystem);
        return resolved;
    }

    internal static IReadOnlyList<string> CollectFiles(
        string root, IFileSystem fileSystem, bool protectionsEnabled = true,
        Func<string, bool>? includeEntry = null, CancellationToken cancellationToken = default)
    {
        if (protectionsEnabled && includeEntry is not null)
            throw new ArgumentException("Protected installation validation cannot exclude entries.", nameof(includeEntry));
        cancellationToken.ThrowIfCancellationRequested();
        // Protected collection requires an explicitly authorized, resolved root.
        if (protectionsEnabled)
            EnsureOrdinaryPath(root, fileSystem);
        var allowedRoot = SkillPath.CreateRoot(root, fileSystem);
        var files = new List<string>();
        var pending = new Stack<(string Path, bool Exit)>();
        var ancestors = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        pending.Push((root, false));
        var entries = 0;

        while (pending.TryPop(out var frame))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.Exit)
            {
                ancestors.Remove(frame.Path);
                continue;
            }

            var directory = protectionsEnabled
                ? ResolveContainedPath(frame.Path, allowedRoot, fileSystem)
                : SkillPathValidator.ResolvePath(frame.Path, fileSystem);
            if (!ancestors.Add(directory))
            {
                if (protectionsEnabled)
                    throw new InvalidDataException("Skill installation contains a directory link cycle.");
                // Unprotected discovery follows links but must not recurse forever.
                continue;
            }
            pending.Push((directory, true));

            // Protected enumeration reaches only directories whose canonical boundary was checked.
            foreach (var canonicalEntry in fileSystem.Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (protectionsEnabled && ++entries > MaxEntries)
                    throw new InvalidDataException($"Skill installation exceeds the {MaxEntries} entry validation limit.");

                var entry = fileSystem.Path.Combine(frame.Path, fileSystem.Path.GetFileName(canonicalEntry));
                if (includeEntry is not null && !includeEntry(entry))
                    continue;
                var resolved = protectionsEnabled ? ResolveContainedPath(entry, allowedRoot, fileSystem) : entry;
                var attributes = fileSystem.File.GetAttributes(resolved);
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push((entry, false));
                else
                    // Preserve the public alias so discovery and view_file use the same path.
                    files.Add(entry);
            }
        }

        return files;
    }

    internal static string ResolveContainedPath(string path, string root, IFileSystem fileSystem)
    {
        EnsureOrdinaryPath(root, fileSystem);
        return ResolveContainedPath(path, SkillPath.CreateRoot(root, fileSystem), fileSystem);
    }

    private static string ResolveContainedPath(string path, SkillPath root, IFileSystem fileSystem)
    {
        if (!SkillPathValidator.TryValidate(path, root, fileSystem, out var resolved, out var error))
            throw new InvalidDataException(error);
        // Unknown reparse types and unresolved links must fail closed too.
        EnsureOrdinaryPath(resolved.Value, fileSystem);
        return resolved.Value;
    }

    internal static void EnsureOrdinaryPath(string path, IFileSystem fileSystem)
    {
        var full = fileSystem.Path.GetFullPath(path);
        var root = fileSystem.Path.GetPathRoot(full)
            ?? throw new InvalidDataException($"Skill path '{path}' has no filesystem root.");
        var current = root;
        EnsureOrdinaryEntry(current, fileSystem);
        foreach (var segment in full[root.Length..].Split(
                     [fileSystem.Path.DirectorySeparatorChar, fileSystem.Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = fileSystem.Path.Combine(current, segment);
            EnsureOrdinaryEntry(current, fileSystem);
        }
    }

    private static FileAttributes EnsureOrdinaryEntry(string path, IFileSystem fileSystem)
    {
        var attributes = fileSystem.File.GetAttributes(path);
        var linkTarget = (attributes & FileAttributes.Directory) != 0
            ? fileSystem.DirectoryInfo.New(path).LinkTarget
            : fileSystem.FileInfo.New(path).LinkTarget;
        if ((attributes & FileAttributes.ReparsePoint) != 0 || linkTarget is not null)
            throw new InvalidDataException(
                $"Skill installation contains a link or reparse point at '{path}'. Install the skill as an ordinary directory, or enable allowSymlinkedSkills for trusted linked skill roots. Child links must remain inside the skill directory.");
        return attributes;
    }
}
