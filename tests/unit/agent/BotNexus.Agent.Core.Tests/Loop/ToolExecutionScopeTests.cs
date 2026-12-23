using BotNexus.Agent.Core.ExtensionPoints.ToolExecution;
using BotNexus.Agent.Core.ExtensionPoints.ToolResults;
using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Tests.TestUtils;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core.Models;
using System.Text.Json;

namespace BotNexus.Agent.Core.Tests.Loop;

public sealed class ToolExecutionScopeTests
{
    [Theory]
    [InlineData(ToolExecutionMode.Sequential, false)]
    [InlineData(ToolExecutionMode.Sequential, true)]
    [InlineData(ToolExecutionMode.Parallel, false)]
    [InlineData(ToolExecutionMode.Parallel, true)]
    public async Task ExecuteAsync_OnlyAcceptsStateAfterSuccessfulPublication(ToolExecutionMode mode, bool failPublication)
    {
        var commit = new Commit();
        var tool = new CommittingTool(commit);
        var publicationObserved = false;
        var execution = ToolExecutor.ExecuteAsync(
            new AgentContext(null, [], [tool]),
            new AssistantAgentMessage(string.Empty,
                [new ToolCallContent("commit-call", tool.Name, new Dictionary<string, object?>())], StopReason.ToolUse),
            TestHelpers.CreateTestConfig(toolExecutionMode: mode),
            evt =>
            {
                if (evt is ToolExecutionEndEvent)
                    commit.Accepted.ShouldBe(0);
                if (evt is MessageEndEvent { Message: ToolResultAgentMessage })
                {
                    publicationObserved = true;
                    commit.Accepted.ShouldBe(0);
                    if (failPublication)
                        throw new InvalidOperationException("result publication failed");
                }
                return Task.CompletedTask;
            }, CancellationToken.None);

        if (failPublication)
            await Should.ThrowAsync<InvalidOperationException>(() => execution);
        else
            _ = await execution.WaitAsync(TimeSpan.FromSeconds(10));
        publicationObserved.ShouldBeTrue();
        commit.Accepted.ShouldBe(failPublication ? 0 : 1);
        commit.Abandoned.ShouldBe(failPublication ? 1 : 0);
    }

    [Fact]
    public void RegisterResult_DirectCall_AcceptsImmediately()
    {
        var commit = new Commit();
        ToolExecutionScope.RegisterResult(commit);
        commit.Accepted.ShouldBe(1);
        commit.Abandoned.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResultSettlement_OnlyCommitsTheChosenOutcome(bool accept)
    {
        var commit = new Commit();
        using (var scope = ToolExecutionScope.Begin())
        {
            ToolExecutionScope.RegisterResult(commit);
            commit.Accepted.ShouldBe(0);
            commit.Abandoned.ShouldBe(0);
            if (accept)
                scope.Accept();
            else
                scope.Abandon();
        }
        commit.Accepted.ShouldBe(accept ? 1 : 0);
        commit.Abandoned.ShouldBe(accept ? 0 : 1);
    }

    [Fact]
    public async Task Abandon_WorkerRegistersAfterOwnerStops_RejectsLateState()
    {
        using var scope = ToolExecutionScope.Begin();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new Commit();
        var worker = Task.Run(async () =>
        {
            await release.Task;
            ToolExecutionScope.RegisterResult(commit);
        });
        scope.Abandon();
        release.SetResult();
        await worker.WaitAsync(TimeSpan.FromSeconds(10));
        commit.Accepted.ShouldBe(0);
        commit.Abandoned.ShouldBe(1);
    }

    [Fact]
    public void Abandon_InvalidatesOwnedStateWithoutWaitingForGeneralTokenCallbacks()
    {
        using var scope = ToolExecutionScope.Begin();
        using var cancellation = new CancellationTokenSource();
        var owned = new OwnedCancellation();
        using var registration = ToolExecutionScope.RegisterCancellation(owned, cancellation.Token);
        scope.Abandon();
        owned.Cancelled.ShouldBeTrue();
        cancellation.IsCancellationRequested.ShouldBeFalse();
    }

    private sealed class CommittingTool(Commit commit) : IAgentTool
    {
        public string Name => "commit_tool";
        public string Label => Name;
        public Tool Definition => new(Name, "Acceptance fixture",
            JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone());
        public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
            IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default)
            => Task.FromResult(arguments);
        public Task<AgentToolResult> ExecuteAsync(
            string toolCallId, IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default, AgentToolUpdateCallback? onUpdate = null)
        {
            ToolExecutionScope.RegisterResult(commit);
            return Task.FromResult(new AgentToolResult([]));
        }
    }

    private sealed class Commit : IToolResultCommit
    {
        public int Accepted { get; private set; }
        public int Abandoned { get; private set; }
        public void Accept() => Accepted++;
        public void Abandon() => Abandoned++;
    }

    private sealed class OwnedCancellation : IToolExecutionCancellation
    {
        public bool Cancelled { get; private set; }
        public void Cancel() => Cancelled = true;
    }
}
