using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BotNexus.Gateway.Tests.Sessions;

public sealed class PreCompactionMemoryFlusherTests
{
    private static readonly AgentId TestAgent = AgentId.From("agent-a");
    private static readonly SessionId TestSessionId = SessionId.From("session-1");

    // ─── ShouldFlush ───────────────────────────────────────────────────────────

    [Fact]
    public void ShouldFlush_WhenEnabled_AndInteractiveSession_AndNotFlushedThisCycle_ReturnsTrue()
    {
        var session = BuildInteractiveSession();
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        flusher.ShouldFlush(session, options).ShouldBeTrue();
    }

    [Fact]
    public void ShouldFlush_WhenDisabled_ReturnsFalse()
    {
        var session = BuildInteractiveSession();
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = false } };

        flusher.ShouldFlush(session, options).ShouldBeFalse();
    }

    [Fact]
    public void ShouldFlush_WhenNonInteractiveSession_ReturnsFalse()
    {
        // P9-E (#645): SessionType.Heartbeat is collapsed onto AgentSelf; the
        // non-interactive classification is unchanged.
        var session = BuildSession(SessionType.AgentSelf);
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        flusher.ShouldFlush(session, options).ShouldBeFalse();
    }

    [Fact]
    public void ShouldFlush_WhenUserAgentSessionDeliveredViaCronChannel_ReturnsFalse()
    {
        // P9-E (#645): cron sessions are now SessionType.UserAgent + ChannelType="cron".
        // Session.IsInteractive's channel exclusion keeps them out of the pre-compaction
        // memory-flush path.
        var session = BuildSession(SessionType.UserAgent);
        session.ChannelType = ChannelKey.From("cron");
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        flusher.ShouldFlush(session, options).ShouldBeFalse();
    }

    [Fact]
    public void ShouldFlush_WhenAlreadyFlushedThisCycle_ReturnsFalse()
    {
        var session = BuildInteractiveSession();
        // Record that flush ran for cycle 1 (current cycle = 0 summaries, upcoming = 1)
        session.Metadata[MemoryFlushOptions.MetadataKey] = 1;
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        flusher.ShouldFlush(session, options).ShouldBeFalse();
    }

    [Fact]
    public void ShouldFlush_AfterPreviousCompaction_ForNextCycle_ReturnsTrue()
    {
        var session = BuildInteractiveSession();
        // One compaction summary already exists (we are on cycle 1)
        session.History.Add(new SessionEntry
        {
            Role = MessageRole.System,
            Content = "summary",
            IsCompactionSummary = true
        });
        // Flush ran for cycle 1 (the one that added the first summary)
        session.Metadata[MemoryFlushOptions.MetadataKey] = 1;
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        // Now we're approaching cycle 2 — flush has not run for it yet
        flusher.ShouldFlush(session, options).ShouldBeTrue();
    }

    // ─── FlushAsync ────────────────────────────────────────────────────────────

    [Fact]
    public async Task FlushAsync_WhenIdle_RunsFlushTurnAndWaitsForItToComplete()
    {
        // #5317: compaction runs as soon as FlushAsync returns, so FlushAsync must not return (nor
        // stamp the cycle) until the flush turn has actually run - not merely been queued.
        var session = BuildInteractiveSession();
        var turn = new TaskCompletionSource<AgentResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleMock = new Mock<IAgentHandle>();
        handleMock.SetupGet(h => h.IsRunning).Returns(false);
        handleMock.Setup(h => h.PromptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => started.TrySetResult())
            .Returns(turn.Task);
        var flusher = CreateFlusher(handleMock.Object);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        var flush = flusher.FlushAsync(TestAgent, new GatewaySession(session), options);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        flush.IsCompleted.ShouldBeFalse();
        session.Metadata.ContainsKey(MemoryFlushOptions.MetadataKey).ShouldBeFalse();
        handleMock.Verify(h => h.PromptAsync(It.Is<string>(s => s.Length > 0), It.IsAny<CancellationToken>()), Times.Once);

        turn.SetResult(new AgentResponse { Content = "saved" });
        await flush;

        Convert.ToInt32(session.Metadata[MemoryFlushOptions.MetadataKey]).ShouldBe(1);
        session.History.Select(e => e.Role).ShouldBe([MessageRole.User, MessageRole.Assistant]);
        session.History[^1].Content.ShouldBe("saved");
    }

    [Fact]
    public async Task FlushAsync_WhenAgentIsMidRun_DoesNotQueueFlushOrStampCycle()
    {
        // #5317: a deferred side turn queued mid-run is only consumed after compaction has already
        // replaced the context, so the flush must not be claimed for this cycle.
        var session = BuildInteractiveSession();
        var handleMock = new Mock<IAgentHandle>();
        handleMock.SetupGet(h => h.IsRunning).Returns(true);
        handleMock.Setup(h => h.SteerDeferrableAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var flusher = CreateFlusher(handleMock.Object);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        await flusher.FlushAsync(TestAgent, new GatewaySession(session), options);

        session.Metadata.ContainsKey(MemoryFlushOptions.MetadataKey).ShouldBeFalse();
        handleMock.Verify(h => h.SteerDeferrableAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        handleMock.Verify(h => h.PromptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FlushAsync_WhenFlushTurnTimesOut_ReturnsWithoutStampingCycle()
    {
        var session = BuildInteractiveSession();
        var handleMock = new Mock<IAgentHandle>();
        handleMock.SetupGet(h => h.IsRunning).Returns(false);
        handleMock.Setup(h => h.PromptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>(async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new AgentResponse { Content = string.Empty };
            });
        var flusher = CreateFlusher(handleMock.Object);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true, TimeoutSeconds = 1 } };

        await flusher.FlushAsync(TestAgent, new GatewaySession(session), options).WaitAsync(TimeSpan.FromSeconds(10));

        session.Metadata.ContainsKey(MemoryFlushOptions.MetadataKey).ShouldBeFalse();
    }

    [Fact]
    public async Task FlushAsync_WhenNoLiveHandle_DoesNotThrow()
    {
        var session = BuildInteractiveSession();
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        var act = async () => await flusher.FlushAsync(TestAgent, new GatewaySession(session), options);
        await act.ShouldNotThrowAsync();
        session.Metadata.ContainsKey(MemoryFlushOptions.MetadataKey).ShouldBeFalse();
    }

    [Fact]
    public async Task FlushAsync_WhenFlushTurnThrows_DoesNotRethrowOrStampCycle()
    {
        var session = BuildInteractiveSession();
        var handleMock = new Mock<IAgentHandle>();
        handleMock.SetupGet(h => h.IsRunning).Returns(false);
        handleMock.Setup(h => h.PromptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("agent failed"));
        var flusher = CreateFlusher(handleMock.Object);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        var act = async () => await flusher.FlushAsync(TestAgent, new GatewaySession(session), options);
        await act.ShouldNotThrowAsync();
        session.Metadata.ContainsKey(MemoryFlushOptions.MetadataKey).ShouldBeFalse();
    }
    // ─── Helpers ───────────────────────────────────────────────────────────────

    private static PreCompactionMemoryFlusher CreateFlusher(IAgentHandle? handle = null)
    {
        var supervisorMock = new Mock<IAgentSupervisor>();
        supervisorMock.Setup(s => s.GetHandle(It.IsAny<AgentId>(), It.IsAny<SessionId>()))
            .Returns(handle);
        return new PreCompactionMemoryFlusher(supervisorMock.Object, NullLogger<PreCompactionMemoryFlusher>.Instance);
    }

    private static Session BuildInteractiveSession()
        => BuildSession(SessionType.UserAgent);

    private static Session BuildSession(SessionType type) => new()
    {
        SessionId = TestSessionId,
        SessionType = type
    };
}
