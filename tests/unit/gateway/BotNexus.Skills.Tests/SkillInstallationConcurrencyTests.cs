using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Core.Types;
using NSubstitute;

namespace BotNexus.Skills.Tests;

public sealed class SkillInstallationConcurrencyTests
{
    [Fact]
    public async Task Patch_RelativeRoot_UsesInjectedFileSystemWorkingDirectoryForLeaseMembership()
    {
        var currentDirectory = Path.Combine(Path.GetTempPath(), $"skill-installation-working-directory-{Guid.NewGuid():N}");
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory);
        const string root = "agent-skills";
        var path = Path.Combine(root, "sample", "SKILL.md");
        fileSystem.AddFile(path, new MockFileData("---\nname: sample\ndescription: Test skill\n---\nalpha beta"));
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);

        Text(await manager.ExecuteAsync("patch", Patch("alpha", "ALPHA"))).ShouldContain("Patched");

        fileSystem.File.ReadAllText(path).ShouldContain("ALPHA beta");
    }

    [Fact]
    public async Task Patch_RejectedCandidateRecoversBeforeSelection_RemainsExcludedWithoutLease()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var rejectedRoot = Path.Combine(root, "rejected");
        var rejectedCandidate = Path.Combine(rejectedRoot, "sample");
        backing.AddFile(Path.Combine(rejectedCandidate, "SKILL.md"),
            new MockFileData("---\nname: sample\ndescription: Rejected\n---\nalpha beta"));
        var resolutions = 0;
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(call =>
        {
            var path = call.Arg<string>();
            if (string.Equals(path, rejectedCandidate, StringComparison.Ordinal) && ++resolutions == 1)
                throw new IOException("Transient resolution failure");
            return backing.DirectoryInfo.New(path);
        });
        fileSystem.DirectoryInfo.Returns(directoryInfo);
        var manager = new SkillManagerTool(root, rejectedRoot, new SkillsConfig(), fileSystem);

        Text(await manager.ExecuteAsync("patch", Patch("alpha", "ALPHA"))).ShouldContain("Patched");

        fileSystem.File.DidNotReceive().ReadAllText(Path.Combine(rejectedCandidate, "SKILL.md"));
        backing.File.ReadAllText(Path.Combine(root, "sample", "SKILL.md")).ShouldContain("ALPHA beta");
        backing.File.ReadAllText(Path.Combine(rejectedCandidate, "SKILL.md")).ShouldContain("alpha beta");
    }

    [Fact]
    public async Task Patch_AliasRoots_SerializeUsingResolvedTarget()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var aliasRoot = Path.Combine(root, "alias");
        var aliasCandidate = Path.Combine(aliasRoot, "sample");
        backing.AddFile(Path.Combine(aliasCandidate, "SKILL.md"),
            new MockFileData("---\nname: sample\ndescription: Test skill\n---\nalpha beta"));
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(call =>
        {
            var path = call.Arg<string>();
            if (!string.Equals(path, aliasCandidate, StringComparison.Ordinal))
                return backing.DirectoryInfo.New(path);
            var info = Substitute.For<IDirectoryInfo>();
            info.LinkTarget.Returns(Path.Combine(root, "sample"));
            return info;
        });
        fileSystem.DirectoryInfo.Returns(directoryInfo);
        var firstManager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);
        var secondManager = new SkillManagerTool(aliasRoot, null, new SkillsConfig(), fileSystem);
        Task<AgentToolResult>? competingPatch = null;
        fileSystem.File.ReadAllText(Path.Combine(root, "sample", "SKILL.md")).Returns(_ =>
        {
            competingPatch = secondManager.ExecuteAsync("alias", Patch("beta", "BETA"));
            competingPatch.IsCompleted.ShouldBeFalse();
            return backing.File.ReadAllText(Path.Combine(root, "sample", "SKILL.md"));
        });

        Text(await firstManager.ExecuteAsync("first", Patch("alpha", "ALPHA"))).ShouldContain("Patched");
        Text(await competingPatch.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(5))).ShouldContain("Patched");
    }

    [Fact]
    public async Task Patch_CandidateBreaksDuringAdmission_FallsBackWithoutReadingRejectedCandidate()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var brokenRoot = Path.Combine(root, "broken");
        var brokenCandidate = Path.Combine(brokenRoot, "sample");
        backing.AddFile(Path.Combine(brokenCandidate, "SKILL.md"),
            new MockFileData("---\nname: sample\ndescription: Rejected\n---\nalpha beta"));
        var resolutions = 0;
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(call =>
        {
            var path = call.Arg<string>();
            if (string.Equals(path, brokenCandidate, StringComparison.Ordinal) && ++resolutions > 1)
                throw new IOException("Installation link broke while admission was pending");
            return backing.DirectoryInfo.New(path);
        });
        fileSystem.DirectoryInfo.Returns(directoryInfo);
        var manager = new SkillManagerTool(root, brokenRoot, new SkillsConfig(), fileSystem);

        var result = await manager.ExecuteAsync("patch", Patch("alpha", "ALPHA"));

        Text(result).ShouldContain("Patched");
        Text(result).ShouldContain("Skipped unsafe skill candidate");
        fileSystem.File.DidNotReceive().ReadAllText(Path.Combine(brokenCandidate, "SKILL.md"));
        backing.File.ReadAllText(Path.Combine(root, "sample", "SKILL.md")).ShouldContain("ALPHA beta");
    }

    [Fact]
    public void Discover_CancelledDuringAdmission_DoesNotReadInstallation()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var candidate = Path.Combine(root, "sample");
        using var cancellation = new CancellationTokenSource();
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(call =>
        {
            var path = call.Arg<string>();
            if (string.Equals(path, candidate, StringComparison.Ordinal))
                cancellation.Cancel();
            return backing.DirectoryInfo.New(path);
        });
        fileSystem.DirectoryInfo.Returns(directoryInfo);

        Should.Throw<OperationCanceledException>(() => SkillDiscovery.Discover(
            root, null, null, fileSystem, cancellationToken: cancellation.Token));

        fileSystem.File.DidNotReceive().ReadAllText(Arg.Any<string>());
    }

    [Fact]
    public async Task Patch_LinkTargetReplacedWhileQueued_RetainsLogicalInstallationLock()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var candidate = Path.Combine(root, "sample");
        var target = Path.Combine(root, "target-one");
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(call =>
        {
            var path = call.Arg<string>();
            if (!string.Equals(path, candidate, StringComparison.Ordinal))
                return backing.DirectoryInfo.New(path);
            var info = Substitute.For<IDirectoryInfo>();
            info.LinkTarget.Returns(target);
            return info;
        });
        fileSystem.DirectoryInfo.Returns(directoryInfo);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        fileSystem.File.ReadAllText(Path.Combine(candidate, "SKILL.md")).Returns(_ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            return backing.File.ReadAllText(Path.Combine(candidate, "SKILL.md"));
        });
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);
        var first = Task.Run(() => manager.ExecuteAsync("first", Patch("alpha", "ALPHA")));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = manager.ExecuteAsync("second", Patch("beta", "BETA"));
        target = Path.Combine(root, "target-two");
        var third = manager.ExecuteAsync("third", Patch("Test skill", "Updated skill"));
        try
        {
            third.IsCompleted.ShouldBeFalse();
            Volatile.Read(ref reads).ShouldBe(1);
        }
        finally
        {
            release.TrySetResult();
            var results = await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));
            results.ShouldAllBe(result => Text(result).Contains("Patched", StringComparison.Ordinal));
        }
        backing.File.ReadAllText(Path.Combine(candidate, "SKILL.md")).ShouldContain("ALPHA BETA");
    }

    [Fact]
    public async Task Patch_CancelledWhileQueued_ReleasesReservationWithoutReading()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var path = Path.Combine(root, "sample", "SKILL.md");
        using var cancellation = new CancellationTokenSource();
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);
        Task<AgentToolResult>? queued = null;
        var reads = 0;
        fileSystem.File.ReadAllText(path).Returns(_ =>
        {
            if (++reads == 1)
            {
                queued = manager.ExecuteAsync("cancelled", Patch("beta", "BETA"), cancellation.Token);
                cancellation.Cancel();
            }
            return backing.File.ReadAllText(path);
        });

        Text(await manager.ExecuteAsync("first", Patch("alpha", "ALPHA"))).ShouldContain("Patched");
        await Should.ThrowAsync<OperationCanceledException>(async () => await queued.ShouldNotBeNull());
        reads.ShouldBe(1);
        Text(await manager.ExecuteAsync("retry", Patch("beta", "BETA"))).ShouldContain("Patched");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Discover_BusyInstallation_SkipsWithoutReadingUnlockedBytes(
        bool healthyFallback, bool independentFileSystem)
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var fallbackRoot = Path.Combine(root, "fallback");
        if (healthyFallback)
            backing.AddFile(Path.Combine(fallbackRoot, "sample", "SKILL.md"),
                new MockFileData("---\nname: sample\ndescription: Healthy fallback\n---\nFallback instructions"));
        IFileSystem discoveryFileSystem = fileSystem;
        if (independentFileSystem)
        {
            var independent = new MockFileSystem();
            independent.AddFile(Path.Combine(root, "sample", "SKILL.md"),
                new MockFileData("---\nname: sample\ndescription: Independent fixture\n---\nSeparate mock storage"));
            discoveryFileSystem = independent;
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = Path.Combine(root, "sample", "SKILL.md");
        fileSystem.File.ReadAllText(path).Returns(_ =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return backing.File.ReadAllText(path);
        });
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);
        var patch = Task.Run(() => manager.ExecuteAsync("patch", Patch("alpha", "ALPHA")));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var discovery = Task.Run(() => SkillDiscovery.Discover(
            healthyFallback ? fallbackRoot : null, null, root, discoveryFileSystem, skillNames: ["sample"]));
        try
        {
            var skills = await discovery.WaitAsync(TimeSpan.FromSeconds(2));
            if (healthyFallback)
                skills.ShouldHaveSingleItem().Source.ShouldBe(SkillSource.Global);
            else
                skills.ShouldBeEmpty();
        }
        finally
        {
            release.TrySetResult();
            await patch;
            await discovery;
        }
        SkillDiscovery.Discover(null, null, root, discoveryFileSystem, skillNames: ["sample"])
            .ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Patch_UnresolvableOtherCandidate_UsesHealthyInstallation(bool brokenHigherPriority)
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var brokenRoot = Path.Combine(root, "broken");
        var brokenCandidate = Path.Combine(brokenRoot, "sample");
        backing.AddFile(Path.Combine(brokenCandidate, "SKILL.md"),
            new MockFileData("---\nname: sample\ndescription: Rejected\n---\nalpha beta"));
        var directoryInfo = Substitute.For<IDirectoryInfoFactory>();
        directoryInfo.New(Arg.Any<string>()).Returns(call =>
        {
            var path = call.Arg<string>();
            if (string.Equals(path, brokenCandidate, StringComparison.Ordinal))
                throw new IOException("Broken installation link");
            return backing.DirectoryInfo.New(path);
        });
        fileSystem.DirectoryInfo.Returns(directoryInfo);
        var manager = brokenHigherPriority
            ? new SkillManagerTool(root, brokenRoot, new SkillsConfig(), fileSystem)
            : new SkillManagerTool(brokenRoot, root, new SkillsConfig(), fileSystem);

        var result = await manager.ExecuteAsync("patch", Patch("alpha", "ALPHA"));

        Text(result).ShouldContain("Patched");
        backing.File.ReadAllText(Path.Combine(root, "sample", "SKILL.md")).ShouldContain("ALPHA beta");
        backing.File.ReadAllText(Path.Combine(brokenCandidate, "SKILL.md")).ShouldContain("alpha beta");
    }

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
