using System.Diagnostics;
using System.IO.Abstractions;
using BotNexus.Tools.Utils;

namespace BotNexus.Tools.Integration.Tests;

/// <summary>
/// Cycle detection when the walk root is itself reached through a link. Needs real links, because
/// MockFileSystem cannot list through a linked ancestor.
/// </summary>
public sealed class WorkspaceTreeWalkerPhysicalLinkTests : IDisposable
{
    private readonly string _root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"botnexus-walker-links-{Guid.NewGuid():N}"));
    private readonly List<string> _links = [];

    [Fact]
    public void Enumerate_RootReachedThroughAncestorLink_DetectsALinkBackToTheWorkspace()
    {
        var workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(Path.Combine(workspace, "real"));
        File.WriteAllText(Path.Combine(workspace, "real", "a.txt"), "x");
        CreateDirectoryLink(Path.Combine(workspace, "real", "loop"), workspace);
        var alias = Path.Combine(_root, "ws-alias");
        CreateDirectoryLink(alias, workspace);

        var files = WorkspaceTreeWalker.Enumerate(new FileSystem(), Path.Combine(alias, "real"))
            .Select(entry => entry.RelativePath)
            .ToList();

        files.ShouldBe(["a.txt"]);
    }

    [Fact]
    public void Enumerate_LinkWhoseTargetPassesThroughAnotherLink_IsRecognisedAsACycle()
    {
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(Path.Combine(real, "child"));
        File.WriteAllText(Path.Combine(real, "child", "x.txt"), "x");
        var alias = Path.Combine(_root, "alias");
        CreateDirectoryLink(alias, real);
        // The recorded target names the directory through "alias", so only resolving every component
        // shows that it is real/child, the directory that contains the link.
        CreateDirectoryLink(Path.Combine(real, "child", "loop"), Path.Combine(alias, "child"));

        var files = WorkspaceTreeWalker.Enumerate(new FileSystem(), real)
            .Select(entry => entry.RelativePath)
            .ToList();

        files.ShouldBe([Path.Combine("child", "x.txt")]);
    }

    // Symbolic links need a privilege on Windows that a junction does not, and either is a link the
    // walker must recognise.
    private void CreateDirectoryLink(string linkPath, string targetPath)
    {
        _links.Add(linkPath);
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is UnauthorizedAccessException or IOException)
        {
        }

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Unable to start cmd.exe to create a directory junction.");
        if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("mklink did not finish.");
        }

        if (!Directory.Exists(linkPath))
        {
            throw new InvalidOperationException($"Unable to create a directory link at '{linkPath}'.");
        }
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        // Remove links first so deleting the tree never follows one.
        foreach (var link in _links)
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
        }

        Directory.Delete(_root, recursive: true);
    }
}
