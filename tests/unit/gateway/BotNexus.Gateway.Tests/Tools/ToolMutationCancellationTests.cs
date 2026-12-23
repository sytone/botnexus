using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Tools;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Tools;

public sealed class ToolMutationCancellationTests
{
    [Fact]
    public async Task EditAsync_CancelledDuringRead_DoesNotWriteAfterReadReturns()
    {
        var root = Path.GetFullPath($"cancelled-edit-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "file.txt");
        var backing = new MockFileSystem(new Dictionary<string, MockFileData> { [path] = new("before") });
        var fileSystem = Substitute.For<IFileSystem>();
        var file = Substitute.For<IFile>();
        fileSystem.File.Returns(file);
        fileSystem.Path.Returns(backing.Path);
        file.Exists(path).Returns(true);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        file.ReadAllBytes(path).Returns(_ =>
        {
            entered.TrySetResult();
            release.Wait();
            return backing.File.ReadAllBytes(path);
        });
        file.When(f => f.WriteAllText(path, Arg.Any<string>(), Arg.Any<Encoding>()))
            .Do(call => backing.File.WriteAllText(path, call.ArgAt<string>(1), call.ArgAt<Encoding>(2)));
        var tool = new EditTool(root, fileSystem);
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["path"] = "file.txt",
            ["edits"] = new[] { new Dictionary<string, object?> { ["oldText"] = "before", ["newText"] = "after" } }
        });
        var execution = Task.Run(() => tool.ExecuteAsync("cancelled-edit", arguments, cancellation.Token));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
        }
        finally
        {
            release.Set();
        }

        await Should.ThrowAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
        backing.File.ReadAllText(path).ShouldBe("before");
    }

    [Fact]
    public async Task WriteAsync_CancelledDuringPathResolution_DoesNotCreateParentDirectory()
    {
        var root = Path.GetFullPath($"cancelled-write-{Guid.NewGuid():N}");
        var parent = Path.Combine(root, "new-directory");
        var path = Path.Combine(parent, "file.txt");
        var fileSystem = new MockFileSystem();
        var validator = Substitute.For<IPathValidator>();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        validator.ValidateAndResolve("new-directory/file.txt", FileAccessMode.Write).Returns(_ =>
        {
            entered.TrySetResult();
            release.Wait();
            return path;
        });
        var tool = new WriteTool(root, validator, fileSystem);
        var execution = Task.Run(() => tool.ExecuteAsync("cancelled-write", new Dictionary<string, object?>
        {
            ["path"] = "new-directory/file.txt", ["content"] = "not written"
        }, cancellation.Token));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
        }
        finally
        {
            release.Set();
        }

        await Should.ThrowAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
        fileSystem.Directory.Exists(parent).ShouldBeFalse();
        fileSystem.File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public async Task ShellAsync_AlreadyCancelled_DoesNotAttemptToLaunchMissingExecutable()
    {
        var tool = new ShellTool(shellCommand: [Path.Combine(Path.GetTempPath(), $"missing-shell-{Guid.NewGuid():N}")]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => tool.ExecuteAsync(
            "cancelled-shell", new Dictionary<string, object?> { ["command"] = "echo never-started" }, cancellation.Token));
    }
}
