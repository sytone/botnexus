using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Tools.Utils;
using NSubstitute;

namespace BotNexus.Tools.Tests.Utils;

public sealed class WorkspaceTreeWalkerTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "walker-ws"));

    private static string At(params string[] segments) => Path.Combine([Root, .. segments]);

    private static ListingRecordingFileSystem FileSystem(params string[] relativeFiles)
    {
        var files = relativeFiles.ToDictionary(
            file => At(file.Split('/')),
            _ => new MockFileData("x"));
        var fileSystem = new ListingRecordingFileSystem(files, Root);
        fileSystem.Directory.CreateDirectory(Root);
        return fileSystem;
    }

    private static List<string> RelativePaths(IEnumerable<WorkspaceTreeEntry> entries)
        => entries.Select(entry => entry.RelativePath.Replace(Path.DirectorySeparatorChar, '/')).ToList();

    [Theory]
    [InlineData(".git")]
    [InlineData(".python_packages")]
    [InlineData("node_modules")]
    [InlineData("NODE_MODULES")]
    [InlineData("__pycache__")]
    [InlineData("__pypackages__")]
    public void Enumerate_GeneratedOrDependencyDirectory_IsListedButNeverDescendedInto(string prunedName)
    {
        var fileSystem = FileSystem("src/a.cs", $"{prunedName}/deep/inner.cs");

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(
            fileSystem, Root, new WorkspaceTreeWalkOptions { IncludeDirectories = true }));

        entries.ShouldBe([prunedName, "src", "src/a.cs"], ignoreOrder: true);
        fileSystem.OpenedAnyUnder(At(prunedName)).ShouldBeFalse();
    }

    [Fact]
    public void Enumerate_RootInsidePrunedDirectory_IsStillWalked()
    {
        var fileSystem = FileSystem("node_modules/pkg/index.js", "node_modules/pkg/lib/util.js");

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(fileSystem, At("node_modules", "pkg")));

        entries.ShouldBe(["index.js", "lib/util.js"]);
    }

    [Fact]
    public void Enumerate_PrunedDirectoryExemptedByCaller_IsDescended()
    {
        var fileSystem = FileSystem(".github/workflows/ci.yml", ".git/config");

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(
            fileSystem,
            Root,
            new WorkspaceTreeWalkOptions { DescendIntoPrunedDirectory = name => name == ".github" }));

        entries.ShouldBe([".github/workflows/ci.yml"]);
        fileSystem.OpenedAnyUnder(At(".git")).ShouldBeFalse();
    }

    [Fact]
    public void Enumerate_MaxDepth_StopsDescentInsteadOfFilteringAfterwards()
    {
        var fileSystem = FileSystem("top.txt", "a/one.txt", "a/b/two.txt", "a/b/c/three.txt");

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(
            fileSystem, Root, new WorkspaceTreeWalkOptions { MaxDepth = 2, IncludeDirectories = true }));

        entries.ShouldBe(["a", "a/b", "a/one.txt", "top.txt"]);
        fileSystem.OpenedAnyUnder(At("a", "b")).ShouldBeFalse();
    }

    [Fact]
    public void Enumerate_WhenCallerStopsEarly_DoesNotListRemainingDirectories()
    {
        var files = Enumerable.Range(0, 50).Select(index => $"dir{index:D2}/file.txt").ToArray();
        var fileSystem = FileSystem(files);

        var first = WorkspaceTreeWalker.Enumerate(fileSystem, Root).First();

        first.RelativePath.ShouldBe(Path.Combine("dir00", "file.txt"));
        fileSystem.OpenedDirectories.Count.ShouldBeLessThanOrEqualTo(2);
    }

    [Fact]
    public void Enumerate_WhenCancelledMidWalk_ThrowsBeforeListingFurtherDirectories()
    {
        var fileSystem = FileSystem("a/one.txt", "b/two.txt", "c/three.txt");
        using var cancellation = new CancellationTokenSource();
        fileSystem.OnDirectoryOpened = path =>
        {
            if (path.EndsWith("a", StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }
        };

        Should.Throw<OperationCanceledException>(
            () => WorkspaceTreeWalker.Enumerate(fileSystem, Root, cancellationToken: cancellation.Token).ToList());
        fileSystem.OpenedAnyUnder(At("c")).ShouldBeFalse();
    }

    [Fact]
    public void Enumerate_DirectorySymlinkCycle_IsListedButNotFollowed()
    {
        var fileSystem = FileSystem("real/file.txt");
        fileSystem.Directory.CreateSymbolicLink(At("real", "loop"), Root);

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(
            fileSystem, Root, new WorkspaceTreeWalkOptions { IncludeDirectories = true }));

        entries.ShouldBe(["real", "real/file.txt", "real/loop"]);
    }

    [Fact]
    public void Enumerate_DirectoryLinkToTheFileSystemRoot_IsNotFollowed()
    {
        var fileSystem = FileSystem("real/file.txt");
        var fileSystemRoot = Path.GetPathRoot(Root) ?? throw new InvalidOperationException("Root has no path root.");
        // MockFileSystem has no entry for "/" on Linux, and resolving a link to it then fails inside the mock.
        fileSystem.AddDirectory(fileSystemRoot);
        fileSystem.Directory.CreateSymbolicLink(At("real", "everything"), fileSystemRoot);

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(
            fileSystem, Root, new WorkspaceTreeWalkOptions { IncludeDirectories = true }));

        entries.ShouldBe(["real", "real/everything", "real/file.txt"]);
        fileSystem.OpenedAnyUnder(At("real", "everything")).ShouldBeFalse();
    }

    [Fact]
    public void Enumerate_ReparsePointDirectoryWithoutALinkTarget_IsWalkedLikeAnOrdinaryDirectory()
    {
        // Cloud-file placeholders and similar non-link reparse points carry the attribute but no target.
        var fileSystem = FileSystem("cloud/synced.txt");
        fileSystem.File.SetAttributes(At("cloud"), FileAttributes.Directory | FileAttributes.ReparsePoint);

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(fileSystem, Root));

        entries.ShouldBe(["cloud/synced.txt"]);
    }

    [Fact]
    public void Enumerate_WhenCancelledWhileListingOneDirectory_StopsPullingItsEntries()
    {
        using var cancellation = new CancellationTokenSource();
        var pulled = 0;
        IEnumerable<IFileSystemInfo> HugeListing()
        {
            for (var index = 0; index < 10_000; index++)
            {
                pulled++;
                if (index == 0)
                {
                    cancellation.Cancel();
                }

                var file = Substitute.For<IFileSystemInfo>();
                file.Name.Returns($"{index:D5}.txt");
                yield return file;
            }
        }

        var directory = Substitute.For<IDirectoryInfo>();
        directory.LinkTarget.Returns((string?)null);
        directory.FullName.Returns(Root);
        directory.EnumerateFileSystemInfos().Returns(_ => HugeListing());
        var fileSystem = new MockFileSystem();
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(directory);
        var walked = Substitute.For<IFileSystem>();
        walked.Path.Returns(fileSystem.Path);
        walked.DirectoryInfo.Returns(directoryInfo);

        Should.Throw<OperationCanceledException>(
            () => WorkspaceTreeWalker.Enumerate(walked, Root, cancellationToken: cancellation.Token).ToList());
        pulled.ShouldBeLessThanOrEqualTo(2);
    }

    [Fact]
    public void Enumerate_OrdersEachDirectoryCaseInsensitivelyInPreOrder()
    {
        var fileSystem = FileSystem("b.txt", "A/z.txt", "A/a.txt", "c/x.txt");

        var entries = RelativePaths(WorkspaceTreeWalker.Enumerate(fileSystem, Root));

        entries.ShouldBe(["A/a.txt", "A/z.txt", "b.txt", "c/x.txt"]);
    }

    [Theory]
    [InlineData(".github/**", ".github", true)]
    [InlineData(".github/", ".github", true)]
    [InlineData(".github/workflows/*.yml", ".github", true)]
    [InlineData("src/node_modules/**/*.js", "src/node_modules", true)]
    [InlineData("src/node_modules/**/*.js", "lib/node_modules", false)]
    [InlineData("src/node_modules/**/*.js", "node_modules", false)]
    [InlineData("**/.github/*.yml", "a/b/.github", true)]
    [InlineData(".*/**", ".vscode", true)]
    [InlineData("node_*/**", "node_modules", true)]
    [InlineData("**/*", ".github", false)]
    [InlineData("*/*.yml", ".github", false)]
    [InlineData("**/.env", ".env", false)]
    [InlineData("src/**/*.cs", "src/node_modules", false)]
    [InlineData(".github/**", "docs/.github", false)]
    [InlineData(null, ".github", false)]
    [InlineData("./.github/**/*.yml", ".github", true)]
    [InlineData("src/./node_modules/**", "src/node_modules", true)]
    [InlineData("**/*.*/*", ".git", false)]
    public void DirectoriesNamedByPattern_DescendsOnlyIntoDirectoriesThePatternNamesAtThatPosition(
        string? pattern, string relativeDirectory, bool expected)
    {
        var relative = relativeDirectory.Replace('/', Path.DirectorySeparatorChar);

        WorkspaceTreeWalker.DirectoriesNamedByPattern(pattern)(relative).ShouldBe(expected);
    }

    [Fact]
    public async Task DirectoriesNamedByPattern_WithManyGlobstars_AnswersWithoutExponentialBacktracking()
    {
        // Twelve "**" over a 40-deep path that never matches: unmemoized backtracking explores on the
        // order of C(52, 12) states and never finishes, while the memoized check visits about 500.
        var pattern = string.Concat(Enumerable.Repeat("**/a/", 12)) + "b/node_modules/**";
        var relative = string.Join(Path.DirectorySeparatorChar, Enumerable.Repeat("a", 40).Append("node_modules"));
        var descends = WorkspaceTreeWalker.DirectoriesNamedByPattern(pattern);

        var answer = await Task.Run(() => descends(relative)).WaitAsync(TimeSpan.FromSeconds(30));

        answer.ShouldBeFalse();
    }
}