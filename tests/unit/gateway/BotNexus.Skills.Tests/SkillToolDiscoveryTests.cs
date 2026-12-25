using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Core.Types;
using BotNexus.Skills;
using NSubstitute;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Configuration;
using System.Text.Json;

namespace BotNexus.Skills.Tests;

public sealed class SkillToolDiscoveryTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "skill-tool-discovery-tests");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_Discovery_OmitsNavigationButKeepsContentAndSecurityFresh(bool protectionsEnabled)
    {
        var backing = new MockFileSystem();
        var homePath = Path.Combine(Root, "home");
        var skillsPath = Path.Combine(homePath, "skills");
        CreateSkill(backing, skillsPath, "requested");
        var fileSystem = TrackReads(backing);
        var workspace = Substitute.For<IAgentWorkspaceManager>();
        workspace.GetWorkspacePath("test-agent").Returns(Path.Combine(Root, "workspace"));
        var home = new BotNexusHome(fileSystem, homePath);
        var handler = new SkillContextHookHandler(workspace, fileSystem, home: home);
        var agentId = AgentId.From("test-agent");
        var hookEvent = new BeforePromptBuildEvent(agentId, new AgentDescriptor
        {
            AgentId = agentId,
            DisplayName = "Test",
            ModelId = "test",
            ApiProvider = "test",
            Skills = JsonSerializer.SerializeToElement(new { protectionsEnabled, autoLoad = new[] { "requested" } })
        }, "prompt", []);

        var before = (await handler.HandleAsync(hookEvent)).ShouldNotBeNull();
        before.AppendSystemContext.ShouldNotBeNull().ShouldContain("requested instructions");
        if (protectionsEnabled)
            fileSystem.Directory.Received(1).EnumerateFileSystemEntries(Path.Combine(skillsPath, "requested"));
        else
            fileSystem.Directory.DidNotReceive().EnumerateFileSystemEntries(Arg.Any<string>());

        CreateSkill(backing, skillsPath, "requested", "Updated instructions");
        backing.File.WriteAllText(Path.Combine(skillsPath, "requested", "scripts", "run.js"), "eval('untrusted')");
        var after = await handler.HandleAsync(hookEvent);
        if (protectionsEnabled)
            after.ShouldBeNull();
        else
            after.ShouldNotBeNull().AppendSystemContext.ShouldNotBeNull().ShouldContain("Updated instructions");
    }

    [Theory]
    [InlineData("list")]
    [InlineData("catalog")]
    [InlineData("view_file")]
    public async Task Discovery_WithoutLinkedListing_DoesNotWalkSupportTrees(string action)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        backing.AddFile(Path.Combine(Root, "requested", "scripts", ".python_packages", "dependency.py"),
            new MockFileData("dependency"));
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), fileSystem);

        if (action == "catalog")
            tool.GetDiscoveredSkills(includeLinkedFiles: false).ShouldHaveSingleItem().Name.ShouldBe("requested");
        else
            Text(await tool.ExecuteAsync("request", Args(action, "requested"))).ShouldContain("requested");

        fileSystem.Directory.DidNotReceive().EnumerateFileSystemEntries(Arg.Any<string>());
    }

    [Theory]
    [InlineData(".python_packages")]
    [InlineData(".venv")]
    [InlineData("node_modules")]
    [InlineData("__pycache__")]
    [InlineData("__pypackages__")]
    public async Task Load_LinkedListing_DoesNotTraverseGeneratedDependencies(string directory)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var dependency = Path.Combine(Root, "requested", "scripts", directory);
        backing.AddFile(Path.Combine(dependency, "nested", "dependency.py"), new MockFileData("dependency"));
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), fileSystem);

        var text = Text(await tool.ExecuteAsync("load", Args("load", "requested")));

        text.ShouldContain("scripts/run.js");
        text.ShouldContain("references/guide.md");
        text.ShouldNotContain("dependency.py");
        fileSystem.Directory.DidNotReceive().EnumerateFileSystemEntries(dependency);
        fileSystem.File.DidNotReceive().GetAttributes(Path.Combine(dependency, "nested"));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("load")]
    [InlineData("view_file")]
    public async Task Discovery_ProtectedInstallation_EnumeratesOncePerRequest(string action)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig { ProtectionsEnabled = true }, fileSystem);

        Text(await tool.ExecuteAsync("request", Args(action, "requested"))).ShouldContain("requested");

        foreach (var directory in new[] { Path.Combine(Root, "requested"),
                     Path.Combine(Root, "requested", "scripts"), Path.Combine(Root, "requested", "references") })
            fileSystem.Directory.Received(1).EnumerateFileSystemEntries(directory);
    }

    [Fact]
    public async Task List_ChangedCatalog_ReflectsEditsAdditionsAndRemovalsWithoutCache()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "first");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);
        Text(await tool.ExecuteAsync("before", Args("list", "first"))).ShouldContain("first");
        backing.Directory.Delete(Path.Combine(Root, "first"), recursive: true);
        CreateSkill(backing, Root, "second");
        backing.File.WriteAllText(Path.Combine(Root, "second", "SKILL.md"),
            "---\nname: second\ndescription: Updated description\n---\nUpdated instructions");

        var text = Text(await tool.ExecuteAsync("after", Args("list", "second")));

        text.ShouldContain("second");
        text.ShouldContain("Updated description");
        text.ShouldNotContain("first");
    }

    [Theory]
    [InlineData("../requested")]
    [InlineData(@"..\requested")]
    [InlineData(@"\\server\share\requested")]
    [InlineData("C:\\requested")]
    public async Task ViewFile_InvalidSkillName_RejectsBeforeAccessingFileSystem(string skillName)
    {
        var fileSystem = Substitute.For<IFileSystem>();
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), fileSystem);

        var result = await tool.ExecuteAsync("invalid", Args("view_file", skillName));

        Text(result).ShouldContain("Error: invalid skillName");
        fileSystem.ReceivedCalls().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(6)]
    [InlineData(1)]
    public async Task Load_DiscoveryRetries_ReuseScannedNamesAndRespectSharedBudget(int limit)
    {
        var backing = new MockFileSystem();
        var names = Enumerable.Range(0, 6).Select(index => $"skill-{index}").ToArray();
        foreach (var name in names)
            CreateSkill(backing, Root, name);
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig
        {
            ProtectionsEnabled = true,
            MaxLoadedSkills = limit
        }, fileSystem);
        var started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var competingLoads = new List<Task<AgentToolResult>>();
        for (var index = 0; index < names.Length - 1; index++)
        {
            var name = names[index];
            var nextName = names[index + 1];
            var path = Path.Combine(Root, name, "SKILL.md");
            fileSystem.File.ReadAllText(path).Returns(_ =>
            {
                if (started.Add(nextName))
                    competingLoads.Add(tool.ExecuteAsync(nextName, Args("load", nextName)));
                return backing.File.ReadAllText(path);
            });
        }

        var first = await tool.ExecuteAsync(names[0], Args("load", names[0]));
        var results = (await Task.WhenAll(competingLoads)).Append(first).ToArray();

        tool.SessionLoadedSkills.Count.ShouldBe(limit);
        results.Count(result => Text(result).Contains("reason=count_limit")).ShouldBe(names.Length - limit);
        // The outer request must never rescan its own unchanged installation after contention.
        fileSystem.File.Received(1).ReadAllText(Path.Combine(Root, names[0], "SKILL.md"));
    }

    [Fact]
    public async Task Load_PendingResult_IsNotLoadedUntilAccepted()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);

        using (var scope = ToolExecutionScope.Begin())
        {
            Text(await tool.ExecuteAsync("pending", Args("load", "requested")))
                .ShouldContain("requested instructions");
            tool.SessionLoadedSkills.ShouldBeEmpty();

            scope.Accept();
            tool.SessionLoadedSkills.ShouldContain("requested");
        }

        Text(await tool.ExecuteAsync("repeat", Args("load", "requested")))
            .ShouldContain("already loaded");
    }

    [Fact]
    public async Task Load_AbandonedResult_ReleasesReservationAndDoesNotSuppressRetry()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);
        using (var scope = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("pending", Args("load", "requested"));
            scope.Abandon();
        }

        tool.SessionLoadedSkills.ShouldBeEmpty();
        Text(await tool.ExecuteAsync("retry", Args("load", "requested")))
            .ShouldContain("requested instructions");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Load_OldAbandon_DoesNotRemoveLaterAcceptedLoad(bool replaceContext)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);
        using (var oldScope = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("old", Args("load", "requested"));
            if (replaceContext)
                tool.OnContextReplaced();
            using (var newerScope = ToolExecutionScope.Begin())
            {
                Text(await tool.ExecuteAsync("newer", Args("load", "requested")))
                    .ShouldContain("requested instructions");
                newerScope.Accept();
            }
            oldScope.Abandon();
        }

        tool.SessionLoadedSkills.ShouldContain("requested");
        Text(await tool.ExecuteAsync("repeat", Args("load", "requested")))
            .ShouldContain("already loaded");
    }

    [Fact]
    public async Task Load_ContextReplacedDuringDiscovery_RefreshesContentWithoutCommittingOldGeneration()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested", "older instructions");
        var fileSystem = TrackReads(backing);
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), fileSystem);
        var path = Path.Combine(Root, "requested", "SKILL.md");
        var replaced = false;
        fileSystem.File.ReadAllText(path).Returns(_ =>
        {
            var content = backing.File.ReadAllText(path);
            if (!replaced)
            {
                replaced = true;
                CreateSkill(backing, Root, "requested", "newer instructions");
                tool.OnContextReplaced();
            }
            return content;
        });

        var text = Text(await tool.ExecuteAsync("old-generation", Args("load", "requested")));

        text.ShouldContain("newer instructions");
        text.ShouldNotContain("older instructions");
        tool.SessionLoadedSkills.ShouldBeEmpty();
        Text(await tool.ExecuteAsync("new-generation", Args("load", "requested")))
            .ShouldContain("newer instructions");
        tool.SessionLoadedSkills.ShouldContain("requested");
    }

    [Fact]
    public async Task Load_ContextReplacedBeforeAcceptance_DoesNotRestoreStaleLoadedState()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);
        using (var scope = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("pending", Args("load", "requested"));
            tool.OnContextReplaced();
            scope.Accept();
        }

        tool.SessionLoadedSkills.ShouldBeEmpty();
        Text(await tool.ExecuteAsync("reload", Args("load", "requested")))
            .ShouldContain("requested instructions");
    }

    [Fact]
    public async Task Load_PendingResult_ReservesSharedBudgetUntilAbandoned()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "first");
        CreateSkill(backing, Root, "second");
        var tool = new SkillTool(Root, null, null, new SkillsConfig
        {
            ProtectionsEnabled = true,
            MaxLoadedSkills = 1
        }, backing);
        using (var scope = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("first", Args("load", "first"));
            using (var competingScope = ToolExecutionScope.Begin())
            {
                Text(await tool.ExecuteAsync("second", Args("load", "second")))
                    .ShouldContain("reason=count_limit");
                competingScope.Accept();
            }
            scope.Abandon();
        }

        Text(await tool.ExecuteAsync("retry", Args("load", "second")))
            .ShouldContain("second instructions");
        tool.SessionLoadedSkills.ShouldBe(["second"]);
    }

    [Fact]
    public async Task Load_UnloadedBeforeAcceptance_DoesNotResurrectReservation()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);
        using (var scope = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("pending", Args("load", "requested"));
            tool.TryUnload("requested");
            scope.Accept();
        }

        tool.SessionLoadedSkills.ShouldBeEmpty();
        Text(await tool.ExecuteAsync("reload", Args("load", "requested")))
            .ShouldContain("requested instructions");
    }

    [Fact]
    public async Task Load_OlderAcceptance_DoesNotOverwriteNewerAcceptedContent()
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "requested", "older instructions");
        var tool = new SkillTool(Root, null, null, new SkillsConfig(), backing);
        using (var older = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("older", Args("load", "requested"));
            CreateSkill(backing, Root, "requested", "newer instructions");
            using (var newer = ToolExecutionScope.Begin())
            {
                Text(await tool.ExecuteAsync("newer", Args("load", "requested")))
                    .ShouldContain("newer instructions");
                newer.Accept();
            }
            older.Accept();
        }

        Text(await tool.ExecuteAsync("repeat", Args("load", "requested")))
            .ShouldContain("already loaded");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(120)]
    public async Task Load_PendingContentChanges_KeepReservationInSharedBudget(int refreshedLength)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "first", new string('x', 90));
        CreateSkill(backing, Root, "second", new string('y', 20));
        var tool = new SkillTool(Root, null, null, new SkillsConfig
        {
            ProtectionsEnabled = true,
            MaxSkillContentChars = 100
        }, backing);
        using (var pending = ToolExecutionScope.Begin())
        {
            await tool.ExecuteAsync("first", Args("load", "first"));
            CreateSkill(backing, Root, "first", new string('x', refreshedLength));
            using (var competing = ToolExecutionScope.Begin())
            {
                Text(await tool.ExecuteAsync("second", Args("load", "second")))
                    .ShouldContain("reason=content_limit");
                competing.Accept();
            }
            pending.Abandon();
        }

        Text(await tool.ExecuteAsync("retry", Args("load", "second")))
            .ShouldContain(new string('y', 20));
    }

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Load_Replacement_DoesNotDisplaceOtherOccupiedBudget(bool acceptOther)
    {
        var backing = new MockFileSystem();
        CreateSkill(backing, Root, "first", new string('x', 20));
        CreateSkill(backing, Root, "other", new string('y', 60));
        var tool = new SkillTool(Root, null, null, new SkillsConfig
        {
            ProtectionsEnabled = true,
            MaxSkillContentChars = 100
        }, backing);
        using var first = ToolExecutionScope.Begin();
        Text(await tool.ExecuteAsync("first", Args("load", "first")))
            .ShouldContain(new string('x', 20));
        using var other = ToolExecutionScope.Begin();
        Text(await tool.ExecuteAsync("other", Args("load", "other")))
            .ShouldContain(new string('y', 60));
        if (acceptOther)
            other.Accept();
        CreateSkill(backing, Root, "first", new string('x', 80));
        using var replacement = ToolExecutionScope.Begin();

        Text(await tool.ExecuteAsync("replacement", Args("load", "first")))
            .ShouldContain("reason=content_limit");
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
        var directory = Substitute.For<IDirectory>();
        directory.Exists(Arg.Any<string>()).Returns(call => backing.Directory.Exists(call.Arg<string>()));
        directory.GetDirectories(Arg.Any<string>()).Returns(call => backing.Directory.GetDirectories(call.Arg<string>()));
        directory.EnumerateFileSystemEntries(Arg.Any<string>())
            .Returns(call => backing.Directory.EnumerateFileSystemEntries(call.Arg<string>()));
        fileSystem.File.Returns(file);
        fileSystem.Directory.Returns(directory);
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
