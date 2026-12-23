using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Core.Types;
using NSubstitute;

namespace BotNexus.Skills.Tests;

public sealed class SkillInstallationConcurrencyTests
{
    [Fact]
    public async Task Patch_OverlappingReadModifyWrite_PreservesBothSuccessfulChanges()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var config = new SkillsConfig();
        var firstManager = new SkillManagerTool(root, null, config, fileSystem);
        var secondManager = new SkillManagerTool(root, null, config, fileSystem);
        var path = Path.Combine(root, "sample", "SKILL.md");
        Task<AgentToolResult>? competingPatch = null;
        var captured = false;
        fileSystem.File.ReadAllText(path).Returns(_ =>
        {
            var content = backing.File.ReadAllText(path);
            if (!captured)
            {
                captured = true;
                competingPatch = secondManager.ExecuteAsync("second", Patch("beta", "BETA"));
            }
            return content;
        });

        var first = await firstManager.ExecuteAsync("first", Patch("alpha", "ALPHA"));
        var second = await competingPatch.ShouldNotBeNull();

        Text(first).ShouldContain("Patched");
        Text(second).ShouldContain("Patched");
        captured.ShouldBeTrue();
        backing.File.ReadAllText(path).ShouldBe("---\nname: sample\ndescription: Test skill\n---\nALPHA BETA");
    }

    [Fact]
    public async Task ViewFile_WriteDuringValidation_CannotExposeBytesAwaitingRollback()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var config = new SkillsConfig { ProtectionsEnabled = true, AllowSkillCreation = true };
        var viewer = new SkillTool(SkillDiscovery.Discover(root, null, null, backing), config, fileSystem);
        var manager = new SkillManagerTool(root, null, config, fileSystem);
        var scriptPath = Path.Combine(root, "sample", "scripts", "run.js");
        Task<AgentToolResult>? view = null;
        fileSystem.File.When(file => file.WriteAllText(scriptPath, Arg.Any<string>())).Do(call =>
        {
            var content = call.ArgAt<string>(1);
            backing.File.WriteAllText(scriptPath, content);
            if (content.Contains("untrusted", StringComparison.Ordinal))
                view = viewer.ExecuteAsync("view", new Dictionary<string, object?>
                {
                    ["action"] = "view_file",
                    ["skillName"] = "sample",
                    ["filePath"] = "scripts/run.js"
                });
        });

        var write = await manager.ExecuteAsync("write", new Dictionary<string, object?>
        {
            ["action"] = "write_file",
            ["name"] = "sample",
            ["filePath"] = "scripts/run.js",
            ["content"] = "eval('untrusted bytes');"
        });
        var result = await view.ShouldNotBeNull();

        Text(result).ShouldContain("console.log");
        Text(result).ShouldNotContain("untrusted bytes");
        Text(write).ShouldContain("Rolled back");
    }

    private static IReadOnlyDictionary<string, object?> Patch(string oldText, string newText)
        => new Dictionary<string, object?>
        {
            ["action"] = "patch",
            ["name"] = "sample",
            ["oldText"] = oldText,
            ["newText"] = newText
        };

    private static (MockFileSystem Backing, IFileSystem FileSystem, string Root) CreateInstallation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"skill-installation-concurrency-{Guid.NewGuid():N}");
        var backing = new MockFileSystem();
        backing.AddFile(Path.Combine(root, "sample", "SKILL.md"),
            new MockFileData("---\nname: sample\ndescription: Test skill\n---\nalpha beta"));
        backing.AddFile(Path.Combine(root, "sample", "scripts", "run.js"),
            new MockFileData("console.log('safe');"));
        var fileSystem = Substitute.For<IFileSystem>();
        var file = Substitute.For<IFile>();
        file.Exists(Arg.Any<string>()).Returns(c => backing.File.Exists(c.Arg<string>()));
        file.GetAttributes(Arg.Any<string>()).Returns(c => backing.File.GetAttributes(c.Arg<string>()));
        file.ReadAllText(Arg.Any<string>()).Returns(c => backing.File.ReadAllText(c.Arg<string>()));
        file.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(c => backing.File.WriteAllText(c.ArgAt<string>(0), c.ArgAt<string>(1)));
        fileSystem.File.Returns(file);
        fileSystem.Directory.Returns(backing.Directory);
        fileSystem.FileInfo.Returns(backing.FileInfo);
        fileSystem.DirectoryInfo.Returns(backing.DirectoryInfo);
        fileSystem.Path.Returns(backing.Path);
        return (backing, fileSystem, root);
    }

    private static string Text(AgentToolResult result)
        => string.Concat(result.Content.Select(content => content.Value));
}
