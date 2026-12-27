using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Types;

namespace BotNexus.Agent.Core.Tests.Loop;

public sealed class ToolStartupDispatcherTests
{
    [Fact]
    public async Task RunAsync_SaturatedOwner_FailsBoundedlyWithoutBlockingAnotherOwner()
    {
        var saturated = new ToolStartupDispatcher(1);
        var unrelated = new ToolStartupDispatcher(1);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = saturated.RunAsync(() =>
        {
            entered.TrySetResult();
            release.Wait();
            return Task.FromResult(new AgentToolResult([]));
        }, CancellationToken.None);
        Task<AgentToolResult>? queued = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            queued = saturated.RunAsync(() => Task.FromResult(new AgentToolResult([])), CancellationToken.None);
            await unrelated.RunAsync(() => Task.FromResult(new AgentToolResult([])), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            var failure = await Should.ThrowAsync<InvalidOperationException>(
                () => queued.WaitAsync(TimeSpan.FromSeconds(10)));
            failure.Message.ShouldContain("capacity");
            release.IsSet.ShouldBeFalse();
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
            if (queued is not null)
            {
                try { await queued.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (InvalidOperationException) { }
            }
        }
    }

    [Fact]
    public async Task RunAsync_AbandonedStartup_RetainsAdmissionUntilWorkerReturns()
    {
        var dispatcher = new ToolStartupDispatcher(1);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onPool = true;
        var first = dispatcher.RunAsync(() =>
        {
            onPool = Thread.CurrentThread.IsThreadPoolThread;
            entered.SetResult();
            release.Wait();
            return Task.FromResult(new AgentToolResult([]));
        }, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var callerCancellation = new CancellationTokenSource();
            callerCancellation.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(
                () => first.WaitAsync(callerCancellation.Token));
            var secondStarted = false;
            var second = dispatcher.RunAsync(() =>
            {
                secondStarted = true;
                return Task.FromResult(new AgentToolResult([]));
            }, cancellation.Token);
            cancellation.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => second);
            secondStarted.ShouldBeFalse();
            onPool.ShouldBeFalse();
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task RunAsync_AsyncWait_DoesNotOccupyStartupAdmission()
    {
        var dispatcher = new ToolStartupDispatcher(1);
        var response = new TaskCompletionSource<AgentToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = dispatcher.RunAsync(() =>
        {
            entered.SetResult();
            return response.Task;
        }, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await dispatcher.RunAsync(
                () => Task.FromResult(new AgentToolResult([])), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            response.TrySetResult(new AgentToolResult([]));
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
