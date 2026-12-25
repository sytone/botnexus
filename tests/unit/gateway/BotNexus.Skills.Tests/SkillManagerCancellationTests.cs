using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using BotNexus.Agent.Core.Types;
using BotNexus.Skills.Telemetry;
using NSubstitute;
using NSubstitute.Extensions;

namespace BotNexus.Skills.Tests;

public sealed class SkillManagerCancellationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostCommitTelemetry_AlreadyCancelled_DoesNotThrowOrRecord(bool hasTelemetry)
    {
        var (_, fileSystem, root) = CreateInstallation();
        var telemetry = hasTelemetry ? Substitute.For<ISkillUsageTelemetry>() : null;
        var manager = new SkillManagerTool(root, null, null, new SkillsConfig(), fileSystem, telemetry);
        var method = typeof(SkillManagerTool).GetMethod("RecordTelemetry", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull();
        var record = method.CreateDelegate<Action<Func<ISkillUsageTelemetry, Task>, CancellationToken>>(manager);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var recorded = false;

        record(_ =>
        {
            recorded = true;
            return Task.CompletedTask;
        }, cancellation.Token);

        recorded.ShouldBeFalse();
    }

    [Theory]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("patch")]
    [InlineData("write_file")]
    public async Task Mutate_BlockedTelemetry_DoesNotRetainInstallationLease(string action)
    {
        var (_, fileSystem, root) = CreateInstallation();
        var name = action == "create" ? "created" : "sample";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Record()
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Task.CompletedTask;
        }
        var telemetry = Substitute.For<ISkillUsageTelemetry>();
        telemetry.RecordCreatedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Record());
        telemetry.RecordPatchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Record());
        var config = new SkillsConfig { ProtectionsEnabled = true, AllowSkillCreation = true };
        var manager = new SkillManagerTool(root, null, null, config, fileSystem, telemetry);
        var operation = Task.Run(() => manager.ExecuteAsync("mutation", Arguments(action)));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var reader = new SkillTool(root, null, null, config, fileSystem);
            var loaded = await reader.ExecuteAsync("load", new Dictionary<string, object?>
            {
                ["action"] = "load",
                ["skillName"] = name
            });
            string.Concat(loaded.Content.Select(content => content.Value)).ShouldContain($"## Skill: {name}");
            var nextManager = new SkillManagerTool(root, null, config, fileSystem);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var deleted = await nextManager.ExecuteAsync("delete", new Dictionary<string, object?>
            {
                ["action"] = "delete",
                ["name"] = name
            }, timeout.Token);
            string.Concat(deleted.Content.Select(content => content.Value)).ShouldContain("deleted");
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("patch")]
    [InlineData("write_file")]
    public async Task Mutate_CancelledWhileReadingBackup_DoesNotWrite(string action)
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var path = action == "write_file"
            ? Path.Combine(root, "sample", "scripts", "run.js")
            : Path.Combine(root, "sample", "SKILL.md");
        var original = backing.File.ReadAllText(path);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fileSystem.File.Configure().ReadAllText(Arg.Any<string>()).Returns(call =>
        {
            if (!string.Equals(Path.GetFullPath(call.Arg<string>()), path, StringComparison.Ordinal))
                return backing.File.ReadAllText(call.Arg<string>());
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return original;
        });
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);
        var operation = Task.Run(() => manager.ExecuteAsync("cancelled", Arguments(action), cancellation.Token));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
        }
        finally
        {
            release.TrySetResult();
        }

        await Should.ThrowAsync<OperationCanceledException>(async () => await operation);
        fileSystem.File.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
        backing.File.ReadAllText(path).ShouldBe(original);
    }

    [Theory]
    [InlineData("create", false)]
    [InlineData("edit", false)]
    [InlineData("patch", false)]
    [InlineData("write_file", false)]
    [InlineData("write_file", true)]
    public async Task Mutate_CancelledDuringScan_CompletesRollback(string action, bool critical)
    {
        var (backing, fileSystem, root) = CreateInstallation();
        var name = action == "create" ? "created" : "sample";
        var path = action == "write_file"
            ? Path.Combine(root, name, "scripts", "run.js")
            : Path.Combine(root, name, "SKILL.md");
        var original = backing.File.Exists(path) ? backing.File.ReadAllText(path) : null;
        using var cancellation = new CancellationTokenSource();
        fileSystem.File.Configure().GetAttributes(Arg.Any<string>()).Returns(call =>
        {
            if (backing.File.Exists(path)
                && !string.Equals(backing.File.ReadAllText(path), original, StringComparison.Ordinal))
                cancellation.Cancel();
            return backing.File.GetAttributes(call.Arg<string>());
        });
        var config = new SkillsConfig { ProtectionsEnabled = true, AllowSkillCreation = true };
        var manager = new SkillManagerTool(root, null, config, fileSystem);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await manager.ExecuteAsync("cancelled", Arguments(action, critical), cancellation.Token));

        cancellation.IsCancellationRequested.ShouldBeTrue();
        if (original is null)
            backing.Directory.Exists(Path.Combine(root, name)).ShouldBeFalse();
        else
            backing.File.ReadAllText(path).ShouldBe(original);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("delete")]
    [InlineData("remove_file")]
    public async Task Mutate_CancelledDuringExistenceCheck_DoesNotStartMutation(string action)
    {
        var (backing, fileSystem, root) = CreateInstallation();
        using var cancellation = new CancellationTokenSource();
        var createdDir = Path.Combine(root, "created");
        if (action == "create")
        {
            var directory = Substitute.For<IDirectory>();
            directory.Exists(Arg.Any<string>()).Returns(call =>
            {
                var path = call.Arg<string>();
                if (string.Equals(path, createdDir, StringComparison.Ordinal))
                    cancellation.Cancel();
                return backing.Directory.Exists(path);
            });
            directory.CreateDirectory(Arg.Any<string>()).Returns(call =>
                backing.Directory.CreateDirectory(call.Arg<string>()));
            fileSystem.Directory.Returns(directory);
        }
        else
        {
            var checkedPath = action == "delete"
                ? Path.Combine(root, "sample", "SKILL.md")
                : Path.Combine(root, "sample", "scripts", "run.js");
            fileSystem.File.Configure().Exists(Arg.Any<string>()).Returns(call =>
            {
                var path = call.Arg<string>();
                if (string.Equals(Path.GetFullPath(path), checkedPath, StringComparison.Ordinal))
                    cancellation.Cancel();
                return backing.File.Exists(path);
            });
        }
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await manager.ExecuteAsync("cancelled", Arguments(action), cancellation.Token));

        backing.Directory.Exists(createdDir).ShouldBeFalse();
        backing.File.Exists(Path.Combine(root, "sample", "SKILL.md")).ShouldBeTrue();
        backing.File.Exists(Path.Combine(root, "sample", "scripts", "run.js")).ShouldBeTrue();
        fileSystem.File.DidNotReceive().Delete(Arg.Any<string>());
    }

    [Fact]
    public async Task Create_CancelledDuringDirectoryCreation_RollsBackWithoutWritingSkill()
    {
        var (backing, fileSystem, root) = CreateInstallation();
        using var cancellation = new CancellationTokenSource();
        var createdDir = Path.Combine(root, "created");
        var directory = Substitute.For<IDirectory>();
        directory.Exists(Arg.Any<string>()).Returns(call => backing.Directory.Exists(call.Arg<string>()));
        directory.CreateDirectory(createdDir).Returns(_ =>
        {
            var created = backing.Directory.CreateDirectory(createdDir);
            cancellation.Cancel();
            return created;
        });
        directory.When(dir => dir.Delete(createdDir, true)).Do(_ => backing.Directory.Delete(createdDir, true));
        fileSystem.Directory.Returns(directory);
        var manager = new SkillManagerTool(root, null, new SkillsConfig(), fileSystem);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await manager.ExecuteAsync("cancelled", Arguments("create"), cancellation.Token));

        fileSystem.File.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
        backing.Directory.Exists(createdDir).ShouldBeFalse();
    }

    private static IReadOnlyDictionary<string, object?> Arguments(string action, bool critical = false)
    {
        var name = action == "create" ? "created" : "sample";
        return new Dictionary<string, object?>
        {
            ["action"] = action,
            ["name"] = name,
            ["scope"] = "agent",
            ["oldText"] = "alpha",
            ["newText"] = "ALPHA",
            ["filePath"] = action is "write_file" or "remove_file" ? "scripts/run.js" : "SKILL.md",
            ["content"] = action == "write_file"
                ? critical ? "eval('untrusted bytes');" : "console.log('updated');"
                : $"---\nname: {name}\ndescription: Test skill\n---\nALPHA beta"
        };
    }

    private static (MockFileSystem Backing, IFileSystem FileSystem, string Root) CreateInstallation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"skill-manager-cancellation-{Guid.NewGuid():N}");
        var backing = new MockFileSystem();
        backing.AddFile(Path.Combine(root, "sample", "SKILL.md"),
            new MockFileData("---\nname: sample\ndescription: Test skill\n---\nalpha beta"));
        backing.AddFile(Path.Combine(root, "sample", "scripts", "run.js"),
            new MockFileData("console.log('safe');"));
        var fileSystem = Substitute.For<IFileSystem>();
        var file = Substitute.For<IFile>();
        file.Exists(Arg.Any<string>()).Returns(call => backing.File.Exists(call.Arg<string>()));
        file.GetAttributes(Arg.Any<string>()).Returns(call => backing.File.GetAttributes(call.Arg<string>()));
        file.ReadAllText(Arg.Any<string>()).Returns(call => backing.File.ReadAllText(call.Arg<string>()));
        file.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(call => backing.File.WriteAllText(call.ArgAt<string>(0), call.ArgAt<string>(1)));
        file.When(f => f.Delete(Arg.Any<string>())).Do(call => backing.File.Delete(call.Arg<string>()));
        fileSystem.File.Returns(file);
        fileSystem.Directory.Returns(backing.Directory);
        fileSystem.FileInfo.Returns(backing.FileInfo);
        fileSystem.DirectoryInfo.Returns(backing.DirectoryInfo);
        fileSystem.Path.Returns(backing.Path);
        return (backing, fileSystem, root);
    }
}
