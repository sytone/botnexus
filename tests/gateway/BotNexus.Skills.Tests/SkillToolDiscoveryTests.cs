using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Core.Types;
using BotNexus.Skills;
using NSubstitute;

namespace BotNexus.Skills.Tests;

public sealed class SkillToolDiscoveryTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "skill-tool-discovery-tests");

    [Theory]
    [InlineData("load")]
    [InlineData("view_file")]
    public async Task ExecuteAsync_NamedRequest_DoesNotReadUnrelatedInstallations(string action)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        CreateSkill(backing, Root, "unrelated");
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig { ProtectionsEnabled = true }, fileSystem);

        var result = await tool.ExecuteAsync("request", Args(action, "requested"));

        Text(result).ShouldContain("requested instructions");
        fileSystem.File.DidNotReceive().ReadAllText(Path.Combine(Root, "unrelated", "SKILL.md"));
        fileSystem.File.DidNotReceive().ReadAllText(Path.Combine(Root, "unrelated", "scripts", "run.js"));
    }

    [Theory]
    [InlineData("load")]
    [InlineData("view_file")]
    public async Task ExecuteAsync_InstallationChanges_RevalidatesBeforeReturningContent(string action)
    {
        var fileSystem = new MockFileSystem();
        CreateSkill(fileSystem, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig { ProtectionsEnabled = true }, fileSystem);
        Text(await tool.ExecuteAsync("first", Args(action, "requested"))).ShouldContain("requested instructions");
        fileSystem.File.WriteAllText(
            Path.Combine(Root, "requested", "scripts", "run.js"),
            "eval('untrusted code')");

        var result = await tool.ExecuteAsync("changed", Args(action, "requested"));

        Text(result).ShouldContain("not found");
        Text(result).ShouldNotContain("requested instructions");
    }

    [Fact]
    public async Task Load_PreviouslyLoadedAndAutoLoadedSkills_StillConsumeBudget()
    {
        var fileSystem = new MockFileSystem();
        CreateSkill(fileSystem, Root, "auto-loaded");
        CreateSkill(fileSystem, Root, "already-loaded");
        CreateSkill(fileSystem, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig
        {
            ProtectionsEnabled = true,
            AutoLoad = ["auto-loaded"],
            MaxLoadedSkills = 2
        }, fileSystem);
        Text(await tool.ExecuteAsync("first", Args("load", "already-loaded")))
            .ShouldContain("already-loaded instructions");

        var result = await tool.ExecuteAsync("second", Args("load", "requested"));

        Text(result).ShouldContain("reason=count_limit");
        Text(result).ShouldNotContain("requested instructions");
    }

    [Fact]
    public async Task Load_CompetingRequestDuringDiscovery_DoesNotExceedSharedBudget()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "first");
        CreateSkill(backing, Root, "second");
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig
        {
            ProtectionsEnabled = true,
            MaxLoadedSkills = 1
        }, fileSystem);
        Task<AgentToolResult>? competingLoad = null;
        var firstPath = Path.Combine(Root, "first", "SKILL.md");
        fileSystem.File.ReadAllText(firstPath).Returns(_ =>
        {
            // Enter the competing request after the first request captured its discovery names.
            competingLoad ??= tool.ExecuteAsync("second", Args("load", "second"));
            return backing.File.ReadAllText(firstPath);
        });

        var first = await tool.ExecuteAsync("first", Args("load", "first"));
        var secondTask = competingLoad.ShouldNotBeNull();
        var second = await secondTask;

        tool.SessionLoadedSkills.Count.ShouldBe(1);
        new[] { Text(first), Text(second) }.Count(text => text.Contains("reason=count_limit")).ShouldBe(1);
    }

    [Fact]
    public async Task Load_CancellationDuringDiscovery_DoesNotSuppressRetry()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var fileSystem = TrackReads(backing);
        using var cancellation = new CancellationTokenSource();
        var path = Path.Combine(Root, "requested", "SKILL.md");
        fileSystem.File.ReadAllText(path).Returns(_ =>
        {
            cancellation.Cancel();
            return backing.File.ReadAllText(path);
        });
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), fileSystem);

        await Should.ThrowAsync<OperationCanceledException>(
            () => tool.ExecuteAsync("cancelled", Args("load", "requested"), cancellation.Token));

        tool.SessionLoadedSkills.ShouldBeEmpty();
        Text(await tool.ExecuteAsync("retry", Args("load", "requested")))
            .ShouldContain("requested instructions");
    }

    [Fact]
    public async Task Load_SlowDiscovery_DoesNotBlockUnrelatedLoad()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "first");
        CreateSkill(backing, Root, "second");
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), fileSystem);
        Task<AgentToolResult>? competingLoad = null;
        var completedDuringDiscovery = false;
        var path = Path.Combine(Root, "first", "SKILL.md");
        fileSystem.File.ReadAllText(path).Returns(_ =>
        {
            competingLoad ??= tool.ExecuteAsync("second", Args("load", "second"));
            completedDuringDiscovery = competingLoad.IsCompletedSuccessfully;
            return backing.File.ReadAllText(path);
        });

        Text(await tool.ExecuteAsync("first", Args("load", "first"))).ShouldContain("first instructions");
        await competingLoad.ShouldNotBeNull();

        completedDuringDiscovery.ShouldBeTrue();
        tool.SessionLoadedSkills.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ViewFile_HigherPriorityInstallationChanges_ResolvesFreshOverrideAndFallback()
    {
        var fileSystem = new MockFileSystem();
        var global = Path.Combine(Root, "global");
        var agent = Path.Combine(Root, "agent");
        CreateSkill(fileSystem, global, "requested", "global instructions");
        var tool = new SkillTool(global, agent, null, new SkillsConfig { ProtectionsEnabled = true }, fileSystem);
        Text(await tool.ExecuteAsync("global", Args("view_file", "REQUESTED"))).ShouldContain("global instructions");
        CreateSkill(fileSystem, agent, "requested", "agent instructions");
        Text(await tool.ExecuteAsync("override", Args("view_file", "requested"))).ShouldContain("agent instructions");
        fileSystem.File.WriteAllText(Path.Combine(agent, "requested", "scripts", "run.js"), "eval('untrusted code')");

        var result = await tool.ExecuteAsync("fallback", Args("view_file", "requested"));

        Text(result).ShouldContain("global instructions");
        Text(result).ShouldNotContain("agent instructions");
    }

    private static IFileSystem TrackReads(MockFileSystem backing)
    {
        var fileSystem = Substitute.For<IFileSystem>();
        var file = Substitute.For<IFile>();
        file.Exists(Arg.Any<string>()).Returns(call => backing.File.Exists(call.Arg<string>()));
        file.GetAttributes(Arg.Any<string>()).Returns(call => backing.File.GetAttributes(call.Arg<string>()));
        file.ReadAllText(Arg.Any<string>()).Returns(call => backing.File.ReadAllText(call.Arg<string>()));
        fileSystem.File.Returns(file);
        fileSystem.Directory.Returns(backing.Directory);
        fileSystem.FileInfo.Returns(backing.FileInfo);
        fileSystem.DirectoryInfo.Returns(backing.DirectoryInfo);
        fileSystem.Path.Returns(backing.Path);
        return fileSystem;
    }

    private static void CreateSkill(MockFileSystem fileSystem, string root, string name, string? content = null)
    {
        var directory = Path.Combine(root, name);
        fileSystem.AddFile(Path.Combine(directory, "SKILL.md"),
            new MockFileData($"---\nname: {name}\ndescription: Test skill\n---\n{content ?? $"{name} instructions"}"));
        fileSystem.AddFile(Path.Combine(directory, "references", "guide.md"),
            new MockFileData(content ?? $"{name} instructions"));
        fileSystem.AddFile(Path.Combine(directory, "scripts", "run.js"),
            new MockFileData("console.log('safe');"));
    }

    private static IReadOnlyDictionary<string, object?> Args(string action, string skillName)
        => new Dictionary<string, object?>
        {
            ["action"] = action,
            ["skillName"] = skillName,
            ["filePath"] = "references/guide.md"
        };

    private static string Text(AgentToolResult result)
        => string.Concat(result.Content.Select(content => content.Value));
}
