using System.IO.Abstractions;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// Secret-bearing files are swapped in whole and owner-only, so a rewrite never truncates the
/// previous content or leaves a readable staged copy behind (#2392).
/// </summary>
public sealed class OwnerOnlyFileReplacerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "botnexus-owner-only-" + Guid.NewGuid().ToString("N"));
    private readonly OwnerOnlyFileReplacer _replacer = new(new FileSystem());

    [Fact]
    public void Replace_SwapsTheContentInWholeAndRestrictsItToTheOwner()
    {
        var path = Path.Combine(_root, "auth.json");
        _replacer.Replace(path, "first");
        _replacer.Replace(path, "second");

        File.ReadAllText(path).ShouldBe("second");
        Directory.GetFiles(_root).Select(Path.GetFileName).ShouldBe(["auth.json"]);
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void Replace_WhenTheSwapFails_LeavesNoStagedCopy()
    {
        var path = Path.Combine(_root, "auth.json");
        Directory.CreateDirectory(path);

        Should.Throw<IOException>(() => _replacer.Replace(path, "secret"));

        Directory.GetFiles(_root).ShouldBeEmpty();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
