using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Tools.Tests.Utils;

namespace BotNexus.Tools.Tests;

/// <summary>
/// Pins how glob, grep and the read tool's directory listing walk a workspace (#5277): generated
/// and dependency trees are pruned during descent, an explicit request into one still works, and
/// cancellation is observed inside the walk.
/// </summary>
public sealed class FileToolWalkTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "file-tool-walk-ws"));

    private static string At(params string[] segments) => Path.Combine([Root, .. segments]);

    private static ListingRecordingFileSystem Workspace(params (string Path, string Content)[] files)
    {
        var fileSystem = new ListingRecordingFileSystem(
            files.ToDictionary(file => At(file.Path.Split('/')), file => new MockFileData(file.Content)),
            Root);
        fileSystem.Directory.CreateDirectory(Root);
        return fileSystem;
    }

    private static ListingRecordingFileSystem GeneratedTreeWorkspace() => Workspace(
        ("src/app.cs", "needle"),
        ("node_modules/pkg/index.js", "needle"),
        ("node_modules/pkg/lib/deep.cs", "needle"),
        (".git/objects/blob.cs", "needle"),
        ("__pycache__/mod.cs", "needle"),
        (".github/workflows/ci.yml", "needle"));

    private static Task<AgentToolResult> RunAsync(
        IAgentTool tool, CancellationToken cancellationToken = default, params (string Key, object? Value)[] arguments)
        => tool.ExecuteAsync("call", arguments.ToDictionary(argument => argument.Key, argument => argument.Value), cancellationToken);

    private static string Text(AgentToolResult result) => result.Content.ShouldHaveSingleItem().Value;

    [Fact]
    public async Task Glob_GeneratedTrees_AreNeverDescendedInto()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", "**/*.cs")));

        output.ShouldBe(Path.Combine("src", "app.cs"));
        fileSystem.OpenedAnyUnder(At("node_modules")).ShouldBeFalse();
        fileSystem.OpenedAnyUnder(At(".git")).ShouldBeFalse();
        fileSystem.OpenedAnyUnder(At("__pycache__")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_PatternNamingDotDirectory_StillMatchesInsideIt()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", ".github/**/*.yml")));

        output.ShouldBe(Path.Combine(".github", "workflows", "ci.yml"));
        fileSystem.OpenedAnyUnder(At(".git")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_ExplicitPathIntoPrunedDirectory_IsWalked()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(
            new GlobTool(Root, fileSystem), default, ("pattern", "**/*"), ("path", "node_modules/pkg")));

        output.Split(Environment.NewLine).ShouldBe([
            Path.Combine("node_modules", "pkg", "index.js"),
            Path.Combine("node_modules", "pkg", "lib", "deep.cs")]);
    }

    [Fact]
    public async Task Glob_LiteralPrefixAndNoGlobstar_ListsOnlyTheNamedDirectory()
    {
        var fileSystem = Workspace(("docs/readme.md", "x"), ("docs/sub/deep.md", "x"), ("src/other.md", "x"));

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", "docs/*.md")));

        output.ShouldBe(Path.Combine("docs", "readme.md"));
        fileSystem.OpenedAnyUnder(At("src")).ShouldBeFalse();
        fileSystem.OpenedAnyUnder(At("docs", "sub")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_PatternWithParentSegments_NeverListsOutsideTheBaseDirectory()
    {
        var outside = Path.GetFullPath(Path.Combine(Root, "..", "file-tool-walk-private"));
        var fileSystem = Workspace(("docs/readme.md", "x"));
        fileSystem.AddFile(Path.Combine(outside, "secret.txt"), new MockFileData("x"));

        var error = await Should.ThrowAsync<ArgumentException>(() => RunAsync(
            new GlobTool(Root, fileSystem), default, ("pattern", "docs/../../file-tool-walk-private/*.txt")));

        error.Message.ShouldContain("'..'");
        fileSystem.OpenedAnyUnder(outside).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_LiteralPrefixThatNamesNoDirectory_ListsNothingBeneathTheBase()
    {
        var fileSystem = Workspace(("src/deep/app.cs", "x"));

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", "missing/**/*.cs")));

        output.ShouldBe("No matches.");
        fileSystem.OpenedAnyUnder(At("src")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_CancelledWhilePlanningALiteralPrefix_OpensNoDeeperLevel()
    {
        var fileSystem = Workspace(("a/b/c/doc.md", "x"));
        using var cancellation = new CancellationTokenSource();
        fileSystem.OnDirectoryOpened = path =>
        {
            if (string.Equals(Path.TrimEndingDirectorySeparator(path), Root, StringComparison.OrdinalIgnoreCase))
            {
                cancellation.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(
            () => RunAsync(new GlobTool(Root, fileSystem), cancellation.Token, ("pattern", "a/b/c/*.md")));

        fileSystem.OpenedAnyUnder(At("a")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_DotSegmentPrefix_IsBoundedLikeThePlainPrefix()
    {
        var fileSystem = Workspace(("docs/readme.md", "x"), ("src/other.md", "x"));

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", "./docs/*.md")));

        output.ShouldBe(Path.Combine("docs", "readme.md"));
        fileSystem.OpenedAnyUnder(At("src")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_LiteralPrefixThatIsALinkToAnAncestor_IsNotWalked()
    {
        var fileSystem = Workspace(("src/app.cs", "x"));
        var fileSystemRoot = Path.GetPathRoot(Root) ?? throw new InvalidOperationException("Root has no path root.");
        // MockFileSystem has no entry for "/" on Linux, and resolving a link to it then fails inside the mock.
        fileSystem.AddDirectory(fileSystemRoot);
        fileSystem.Directory.CreateSymbolicLink(At("root-link"), fileSystemRoot);

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", "root-link/**/*.cs")));

        output.ShouldBe("No matches.");
        fileSystem.OpenedAnyUnder(At("root-link")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_DirectorySuffixedPattern_MatchesEverythingBeneathIt()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", ".github/")));

        output.ShouldBe(Path.Combine(".github", "workflows", "ci.yml"));
    }

    [Fact]
    public async Task Glob_WhenMatchesExceedCap_StopsWalkingAndSaysMoreExist()
    {
        var files = Enumerable.Range(0, 1001).Select(index => ($"a/{index:D4}.txt", "x"))
            .Append(("b/late.txt", "x"))
            .ToArray();
        var fileSystem = Workspace(files);

        var output = Text(await RunAsync(new GlobTool(Root, fileSystem), default, ("pattern", "**/*.txt")));

        var lines = output.Split(Environment.NewLine);
        lines.Length.ShouldBe(1001);
        lines[^1].ShouldBe("[Showing first 1000 matches; more matches exist]");
        lines[..^1].ShouldBeInOrder(SortDirection.Ascending, StringComparer.OrdinalIgnoreCase);
        fileSystem.OpenedAnyUnder(At("b")).ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_WhenCancelledDuringWalk_Throws()
    {
        var fileSystem = Workspace(("a/one.txt", "x"), ("b/two.txt", "x"));
        using var cancellation = new CancellationTokenSource();
        fileSystem.OnDirectoryOpened = path =>
        {
            if (path.EndsWith($"{Path.DirectorySeparatorChar}a", StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(
            () => RunAsync(new GlobTool(Root, fileSystem), cancellation.Token, ("pattern", "**/*.txt")));
        fileSystem.OpenedAnyUnder(At("b")).ShouldBeFalse();
    }

    [Fact]
    public async Task Grep_GeneratedTrees_AreNeverDescendedInto()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(new GrepTool(Root, fileSystem), default, ("pattern", "needle")));

        output.ShouldBe($"{Path.Combine("src", "app.cs")}:1: needle");
        fileSystem.OpenedAnyUnder(At("node_modules")).ShouldBeFalse();
        fileSystem.OpenedAnyUnder(At(".git")).ShouldBeFalse();
    }

    [Fact]
    public async Task Grep_ExplicitPathIntoPrunedDirectory_SearchesIt()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(
            new GrepTool(Root, fileSystem), default, ("pattern", "needle"), ("path", "node_modules/pkg")));

        output.Split(Environment.NewLine).ShouldBe([
            $"{Path.Combine("node_modules", "pkg", "index.js")}:1: needle",
            $"{Path.Combine("node_modules", "pkg", "lib", "deep.cs")}:1: needle"]);
    }

    [Fact]
    public async Task Grep_IncludeGlobNamingDotDirectory_SearchesIt()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(
            new GrepTool(Root, fileSystem), default, ("pattern", "needle"), ("glob", ".github/**")));

        output.ShouldBe($"{Path.Combine(".github", "workflows", "ci.yml")}:1: needle");
    }

    [Fact]
    public async Task Grep_IncludeGlobWithDirectorySuffix_SearchesInsideIt()
    {
        var fileSystem = GeneratedTreeWorkspace();

        var output = Text(await RunAsync(
            new GrepTool(Root, fileSystem), default, ("pattern", "needle"), ("glob", ".github/")));

        output.ShouldBe($"{Path.Combine(".github", "workflows", "ci.yml")}:1: needle");
    }

    [Fact]
    public async Task Grep_IncludeNamingANestedPrunedDirectory_OpensOnlyThatCopy()
    {
        var fileSystem = Workspace(
            ("src/node_modules/a/x.js", "needle"),
            ("lib/node_modules/b/y.js", "needle"));

        var output = Text(await RunAsync(
            new GrepTool(Root, fileSystem), default, ("pattern", "needle"), ("glob", "src/node_modules/**/*.js")));

        output.ShouldBe($"{Path.Combine("src", "node_modules", "a", "x.js")}:1: needle");
        fileSystem.OpenedAnyUnder(At("lib", "node_modules")).ShouldBeFalse();
    }

    [Fact]
    public async Task Grep_WhenCancelledDuringWalk_Throws()
    {
        var fileSystem = Workspace(("a/one.txt", "needle"), ("b/two.txt", "needle"));
        using var cancellation = new CancellationTokenSource();
        fileSystem.OnDirectoryOpened = path =>
        {
            if (path.EndsWith($"{Path.DirectorySeparatorChar}a", StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(
            () => RunAsync(new GrepTool(Root, fileSystem), cancellation.Token, ("pattern", "needle")));
        fileSystem.OpenedAnyUnder(At("b")).ShouldBeFalse();
    }

    [Fact]
    public async Task ReadDirectoryListing_ShowsPrunedDirectoriesWithoutDescendingOrPassingDepthTwo()
    {
        var fileSystem = Workspace(
            ("top.txt", "x"),
            ("src/app.cs", "x"),
            ("src/nested/deeper/file.cs", "x"),
            ("node_modules/pkg/index.js", "x"));

        var output = Text(await RunAsync(new ReadTool(Root, fileSystem), default, ("path", ".")));

        var separator = Path.DirectorySeparatorChar;
        output.Split(Environment.NewLine).ShouldBe([
            $"node_modules{separator}",
            $"src{separator}",
            $"src{separator}app.cs",
            $"src{separator}nested{separator}",
            "top.txt"]);
        fileSystem.OpenedAnyUnder(At("node_modules")).ShouldBeFalse();
        fileSystem.OpenedAnyUnder(At("src", "nested")).ShouldBeFalse();
    }
}
