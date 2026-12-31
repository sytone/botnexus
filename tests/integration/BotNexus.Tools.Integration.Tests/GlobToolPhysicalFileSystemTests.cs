using BotNexus.Tools;

namespace BotNexus.Tools.Integration.Tests;

/// <summary>
/// Glob behaviour that depends on the host file system's own semantics, which MockFileSystem does not
/// model faithfully: on Linux it stores <c>docs</c> and <c>DOCS</c> as separate directories but lists
/// each with the other's files.
/// </summary>
public sealed class GlobToolPhysicalFileSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"botnexus-glob-case-{Guid.NewGuid():N}");

    [Fact]
    public async Task Glob_LiteralPrefixDifferingOnlyByCase_MatchesEveryCasing()
    {
        // Two directories on a case-sensitive file system, one on a case-insensitive one; the matcher
        // is case-insensitive, so both files match either way.
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "a.md"), "x");
        Directory.CreateDirectory(Path.Combine(_root, "DOCS"));
        await File.WriteAllTextAsync(Path.Combine(_root, "DOCS", "b.md"), "x");

        var result = await new GlobTool(_root).ExecuteAsync(
            "call", new Dictionary<string, object?> { ["pattern"] = "docs/*.md" });

        result.Content.ShouldHaveSingleItem().Value
            .Split(Environment.NewLine)
            .Select(Path.GetFileName)
            .ShouldBe(["a.md", "b.md"]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}