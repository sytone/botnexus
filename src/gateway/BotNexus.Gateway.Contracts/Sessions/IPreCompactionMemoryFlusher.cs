using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Domain.Primitives;

namespace BotNexus.Gateway.Abstractions.Sessions;

/// <summary>
/// Pre-compaction memory flush service.
/// Fires a synthetic memory-trigger agent turn before compaction so the agent
/// can write important context to disk (e.g. memory/YYYY-MM-DD.md) before the
/// conversation history is summarised and truncated.
/// </summary>
public interface IPreCompactionMemoryFlusher
{
    /// <summary>
    /// Returns true when a memory flush should run before the next compaction cycle.
    /// </summary>
    bool ShouldFlush(Session session, CompactionOptions options);

    /// <summary>
    /// Runs a memory-flush agent turn on the live handle and awaits its completion (with timeout),
    /// recording the turn in <paramref name="session"/> history. Only a completed turn stamps the
    /// flush cycle; a mid-run agent, timeout or failure is logged as a warning (#5317).
    /// Non-fatal: exceptions are caught and logged — compaction always proceeds.
    /// </summary>
    Task FlushAsync(AgentId agentId, GatewaySession session, CompactionOptions options, CancellationToken ct = default);
}
