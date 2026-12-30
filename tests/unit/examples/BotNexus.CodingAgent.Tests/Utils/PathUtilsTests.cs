using BotNexus.Tools.Utils;

namespace BotNexus.CodingAgent.Tests.Utils;

public sealed class PathUtilsTests : IDisposable
{
    private readonly string _workingDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-pathutils-{Guid.NewGuid():N}");

    public PathUtilsTests()
    {
        Directory.CreateDirectory(_workingDirectory);
    }

    [Fact]
    public void ResolvePath_ReturnsPathWithinWorkingDirectory()
    {
        var resolved = PathUtils.ResolvePath(Path.Combine("src", "file.txt"), _workingDirectory);

        resolved.ShouldBe(Path.Combine(_workingDirectory, "src", "file.txt"));
    }

    [Fact]
    public void ResolvePath_WhenTraversalEscapesRoot_Throws()
    {
        var action = () => PathUtils.ResolvePath(Path.Combine("..", "outside.txt"), _workingDirectory);

        action.ShouldThrow<InvalidOperationException>()
            .Message.ShouldContain("Path traversal is not allowed");
    }

    [Fact]
    public void SanitizePath_NormalizesSegments()
    {
        var sanitized = PathUtils.SanitizePath(Path.Combine("folder", "child", "..", "file.txt"));

        sanitized.ShouldBe(Path.Combine("folder", "file.txt"));
    }

    [Fact]
    public void GetRelativePath_ComputesRelativePath()
    {
        var fullPath = Path.Combine(_workingDirectory, "nested", "target.txt");
        var relative = PathUtils.GetRelativePath(fullPath, _workingDirectory);

        relative.ShouldBe(Path.Combine("nested", "target.txt"));
    }

    [Fact]
    public void ResolvePath_WhenPathTraversesViaSymlinkOutsideRoot_ThrowsUnauthorizedAccessException()
    {
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-pathutils-outside-{Guid.NewGuid():N}");
        var symlinkPath = Path.Combine(_workingDirectory, "escape-link");
        Directory.CreateDirectory(outsideDirectory);

        try
        {
            try
            {
                _ = Directory.CreateSymbolicLink(symlinkPath, outsideDirectory);
            }
            catch (Exception ex) when (
                ex is UnauthorizedAccessException or PlatformNotSupportedException ||
                ex.Message.Contains("privilege", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var action = () => PathUtils.ResolvePath(Path.Combine("escape-link", "secret.txt"), _workingDirectory);

            action.ShouldThrow<UnauthorizedAccessException>();
        }
        finally
        {
            if (Directory.Exists(outsideDirectory))
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ResolvePath_WhenPathIsOutsideSymlinkRoot_ThrowsUnauthorizedAccessException()
    {
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-pathutils-outside-{Guid.NewGuid():N}");
        var symlinkPath = Path.Combine(_workingDirectory, "escape-link-root");
        Directory.CreateDirectory(outsideDirectory);

        try
        {
            try
            {
                _ = Directory.CreateSymbolicLink(symlinkPath, outsideDirectory);
            }
            catch (Exception ex) when (
                ex is UnauthorizedAccessException or PlatformNotSupportedException ||
                ex.Message.Contains("privilege", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var action = () => PathUtils.ResolvePath("escape-link-root", _workingDirectory);

            action.ShouldThrow<UnauthorizedAccessException>();
        }
        finally
        {
            if (Directory.Exists(outsideDirectory))
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
    }

    // ───────────────────────────────────────────────
    //  NormalizePath tests
    // ───────────────────────────────────────────────

    [Fact]
    public void NormalizePath_WithAbsolutePath_ReturnsNormalizedPath()
    {
        var input = Path.Combine(_workingDirectory, "src", "sub", "..", "file.txt");
        var expected = Path.Combine(_workingDirectory, "src", "file.txt");

        var result = PathUtils.NormalizePath(input);

        result.ShouldBe(expected);
    }

    [Fact]
    public void NormalizePath_WithRelativePathAndBaseDirectory_ResolvesCorrectly()
    {
        var relativePath = Path.Combine("src", "file.txt");
        var expected = Path.Combine(_workingDirectory, "src", "file.txt");

        var result = PathUtils.NormalizePath(relativePath, _workingDirectory);

        result.ShouldBe(expected);
    }

    [Fact]
    public void NormalizePath_WithRelativePathWithoutBaseDirectory_Throws()
    {
        var action = () => PathUtils.NormalizePath(Path.Combine("src", "file.txt"));

        action.ShouldThrow<ArgumentException>()
            .Message.ShouldContain("base directory");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizePath_WithEmptyPath_Throws(string? path)
    {
        var action = () => PathUtils.NormalizePath(path!);

        action.ShouldThrow<ArgumentException>()
            .Message.ShouldContain("Path cannot be empty");
    }

    [Fact]
    public void NormalizePath_WithOutOfWorkspacePath_DoesNotThrow()
    {
        // Create a second temp directory that is definitively outside _workingDirectory.
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-pathutils-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDirectory);

        try
        {
            var outsidePath = Path.Combine(outsideDirectory, "some", "file.txt");

            // NormalizePath should NOT throw for out-of-workspace paths (unlike ResolvePath).
            var result = PathUtils.NormalizePath(outsidePath);

            result.ShouldBe(outsidePath);
        }
        finally
        {
            if (Directory.Exists(outsideDirectory))
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
    }

    // ───────────────────────────────────────────────
    //  GetGitIgnoredPathsAsync tests
    // ───────────────────────────────────────────────

    [Fact]
    public async Task GetGitIgnoredPathsAsync_WithOutOfWorkspacePaths_DoesNotThrow()
    {
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-pathutils-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDirectory);

        try
        {
            var outsidePaths = new[]
            {
                Path.Combine(outsideDirectory, "file1.txt"),
                Path.Combine(outsideDirectory, "sub", "file2.txt"),
            };

            // Out-of-workspace paths must not throw (the bug that was fixed).
            var ignored = await PathUtils.GetGitIgnoredPathsAsync(outsidePaths, _workingDirectory);

            // Out-of-workspace paths are never reported as git-ignored by this workspace.
            ignored.ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(outsideDirectory))
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetGitIgnoredPathsAsync_WithMixedWorkspaceAndOutOfWorkspacePaths_ProcessesWorkspaceOnly()
    {
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-pathutils-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDirectory);

        try
        {
            var workspacePath = Path.Combine(_workingDirectory, "src", "app.cs");
            var outsidePath = Path.Combine(outsideDirectory, "external.cs");

            var allPaths = new[] { workspacePath, outsidePath };

            // Should not throw, and out-of-workspace paths must not appear in the ignored set.
            var ignored = await PathUtils.GetGitIgnoredPathsAsync(allPaths, _workingDirectory);

            ignored.ShouldNotContain(outsidePath,
                "out-of-workspace paths should never appear in the ignored set");
        }
        finally
        {
            if (Directory.Exists(outsideDirectory))
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetGitIgnoredPathsAsync_WithEmptyPaths_ReturnsEmptySet()
    {
        string?[] paths = ["", "   ", null];

        var ignored = await PathUtils.GetGitIgnoredPathsAsync(paths, _workingDirectory);

        ignored.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetGitIgnoredPathsAsync_WithOnlyWorkspacePaths_StillWorks()
    {
        // Regression test: existing behaviour for workspace-only paths must be preserved.
        var workspacePaths = new[]
        {
            Path.Combine(_workingDirectory, "src", "file1.cs"),
            Path.Combine(_workingDirectory, "tests", "file2.cs"),
        };

        // The temp directory is not a git repo, so git check-ignore will exit quickly.
        // We only assert the call completes without throwing.
        var ignored = await PathUtils.GetGitIgnoredPathsAsync(workspacePaths, _workingDirectory);

        ignored.ShouldBeEmpty();
    }

    public void Dispose()
    {
        if (Directory.Exists(_workingDirectory))
        {
            Directory.Delete(_workingDirectory, recursive: true);
        }
    }
}
