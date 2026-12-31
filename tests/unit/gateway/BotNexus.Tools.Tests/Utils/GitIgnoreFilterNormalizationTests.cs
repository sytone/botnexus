using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Tools.Utils;

namespace BotNexus.Tools.Tests.Utils;

/// <summary>
/// Pins that streaming gitignore filtering resolves each candidate's links once. Resolution walks every
/// path segment on disk, so resolving twice doubled the cost of filtering a large walk.
/// </summary>
public sealed class GitIgnoreFilterNormalizationTests
{
    // Never created on disk, so git cannot answer and no process is needed to exercise the filter.
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "git-ignore-filter-normalization-ws"));

    [Fact]
    public async Task FilterGitIgnoredAsync_ResolvesEachCandidateOnce()
    {
        var candidates = Enumerable.Range(0, 3).Select(index => Path.Combine(Root, "src", $"file{index}.cs")).ToList();
        var fileSystem = new FileExistsCountingFileSystem(
            candidates.ToDictionary(path => path, _ => new MockFileData("x")),
            Root);

        var kept = new List<string>();
        await foreach (var path in PathUtils.FilterGitIgnoredAsync(candidates, Root, fileSystem))
        {
            kept.Add(path);
        }

        kept.ShouldBe(candidates);
        candidates.Select(fileSystem.FileExistsChecks).ShouldAllBe(checks => checks == 1);
    }

    private sealed class FileExistsCountingFileSystem : MockFileSystem
    {
        private readonly CountingFile _file;

        public FileExistsCountingFileSystem(IDictionary<string, MockFileData> files, string currentDirectory)
            : base(files, currentDirectory)
        {
            _file = new CountingFile(this);
        }

        public override IFile File => _file;

        public int FileExistsChecks(string path) => _file.Checks.GetValueOrDefault(path);
    }

    private sealed class CountingFile(IMockFileDataAccessor accessor) : MockFile(accessor)
    {
        public ConcurrentDictionary<string, int> Checks { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override bool Exists(string? path)
        {
            if (path is not null)
            {
                Checks.AddOrUpdate(path, 1, (_, count) => count + 1);
            }

            return base.Exists(path);
        }
    }
}
