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

    [Theory]
    [InlineData("1")]
    [InlineData("\"1\"")]
    public void ShouldFlush_WhenReloadedCycleAlreadyFlushed_ReturnsFalse(string cycleJson)
    {
        var session = BuildInteractiveSession();
        session.Metadata[MemoryFlushOptions.MetadataKey] =
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(cycleJson);
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        flusher.ShouldFlush(session, options).ShouldBeFalse();
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("99999999999")]
    public void ShouldFlush_WhenReloadedCycleIsNotAnInt32_FallsBackToCycleZeroWithoutThrowing(string cycleJson)
    {
        var session = BuildInteractiveSession();
        session.Metadata[MemoryFlushOptions.MetadataKey] =
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(cycleJson);
        var flusher = CreateFlusher();
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        flusher.ShouldFlush(session, options).ShouldBeTrue();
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
    public async Task FlushAsync_WhenLiveHandleAvailable_CallsSteerAsync()
    {
        var session = BuildInteractiveSession();
        var handleMock = new Mock<IAgentHandle>();
        handleMock.Setup(h => h.SteerDeferrableAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var supervisorMock = new Mock<IAgentSupervisor>();
        supervisorMock.Setup(s => s.GetHandle(TestAgent, TestSessionId))
            .Returns(handleMock.Object);

        var flusher = new PreCompactionMemoryFlusher(supervisorMock.Object, NullLogger<PreCompactionMemoryFlusher>.Instance);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        await flusher.FlushAsync(TestAgent, session, options);

        handleMock.Verify(h => h.SteerDeferrableAsync(
            It.Is<string>(s => s.Length > 0),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FlushAsync_WhenNoLiveHandle_DoesNotThrow()
    {
        var session = BuildInteractiveSession();
        var supervisorMock = new Mock<IAgentSupervisor>();
        supervisorMock.Setup(s => s.GetHandle(It.IsAny<AgentId>(), It.IsAny<SessionId>()))
            .Returns((IAgentHandle?)null);

        var flusher = new PreCompactionMemoryFlusher(supervisorMock.Object, NullLogger<PreCompactionMemoryFlusher>.Instance);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        // No live handle — should skip silently without throwing
        var act = async () => await flusher.FlushAsync(TestAgent, session, options);
        await act.ShouldNotThrowAsync();
    }

    [Fact]
    public async Task FlushAsync_WhenSteerThrows_DoesNotRethrow()
    {
        var session = BuildInteractiveSession();
        var handleMock = new Mock<IAgentHandle>();
        handleMock.Setup(h => h.SteerDeferrableAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("agent failed"));

        var supervisorMock = new Mock<IAgentSupervisor>();
        supervisorMock.Setup(s => s.GetHandle(TestAgent, TestSessionId))
            .Returns(handleMock.Object);

        var flusher = new PreCompactionMemoryFlusher(supervisorMock.Object, NullLogger<PreCompactionMemoryFlusher>.Instance);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        // Non-fatal: should not throw
        var act = async () => await flusher.FlushAsync(TestAgent, session, options);
        await act.ShouldNotThrowAsync();
    }

    [Fact]
    public async Task FlushAsync_WhenSucceeds_RecordsFlushCycleInMetadata()
    {
        var session = BuildInteractiveSession();
        var handleMock = new Mock<IAgentHandle>();
        handleMock.Setup(h => h.SteerDeferrableAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var supervisorMock = new Mock<IAgentSupervisor>();
        supervisorMock.Setup(s => s.GetHandle(TestAgent, TestSessionId))
            .Returns(handleMock.Object);

        var flusher = new PreCompactionMemoryFlusher(supervisorMock.Object, NullLogger<PreCompactionMemoryFlusher>.Instance);
        var options = new CompactionOptions { MemoryFlush = new MemoryFlushOptions { Enabled = true } };

        await flusher.FlushAsync(TestAgent, session, options);

        session.Metadata.ContainsKey(MemoryFlushOptions.MetadataKey).ShouldBeTrue();
        Convert.ToInt32(session.Metadata[MemoryFlushOptions.MetadataKey]).ShouldBe(1);
    }

    // ─── Helpers ───────────────────────────────────────────────────────────────

    private static PreCompactionMemoryFlusher CreateFlusher()
    {
        var supervisorMock = new Mock<IAgentSupervisor>();
        supervisorMock.Setup(s => s.GetHandle(It.IsAny<AgentId>(), It.IsAny<SessionId>()))
            .Returns((IAgentHandle?)null);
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
