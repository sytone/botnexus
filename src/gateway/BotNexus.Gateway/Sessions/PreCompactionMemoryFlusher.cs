using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Audit;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Sessions;

/// <summary>
/// Runs a synthetic memory-flush agent turn on the live agent handle immediately before session
/// compaction, giving the agent an opportunity to write important context to disk before history
/// is summarised and truncated.
/// </summary>
/// <remarks>
/// #5317: the flush turn is awaited to completion (or the configured timeout) so compaction never
/// summarises ahead of it; only a turn that actually completed is logged as completed and stamps the
/// flush cycle. No new session or conversation is created. If no live handle exists the flush is
/// skipped. If the agent is mid-run (proactive in-loop compaction) the flush cannot run before
/// compaction, so it is skipped with a warning and the cycle is left unstamped.
/// </remarks>
public sealed class PreCompactionMemoryFlusher : IPreCompactionMemoryFlusher
{
    private readonly IAgentSupervisor _supervisor;
    private readonly ILogger<PreCompactionMemoryFlusher> _logger;
    private readonly IToolAuditSink _toolAudit;

    public PreCompactionMemoryFlusher(
        IAgentSupervisor supervisor,
        ILogger<PreCompactionMemoryFlusher> logger,
        IToolAuditSink? toolAudit = null)
    {
        _supervisor = supervisor;
        _logger = logger;
        _toolAudit = toolAudit ?? DefaultToolAuditSink.Instance;
    }

    /// <inheritdoc/>
    public bool ShouldFlush(Session session, CompactionOptions options)
    {
        if (!options.MemoryFlush.Enabled)
            return false;

        // Never flush for non-interactive sessions (heartbeat, cron, sub-agent)
        if (!session.IsInteractive)
            return false;

        // One flush per compaction cycle: track the compaction-cycle count in metadata.
        // We infer the current cycle count from the number of compaction summary entries.
        var currentCycle = session.History.Count(e => e.IsCompactionSummary);
        var lastFlushCycle = GetLastFlushCycle(session);

        return lastFlushCycle < currentCycle + 1; // flush has not run for the upcoming cycle
    }

    /// <inheritdoc/>
    public async Task FlushAsync(AgentId agentId, GatewaySession session, CompactionOptions options, CancellationToken ct = default)
    {
        // Use the live agent handle — no new session/conversation is created.
        var handle = _supervisor.GetHandle(agentId, session.SessionId);
        if (handle is null)
        {
            _logger.LogDebug(
                "Pre-compaction memory flush skipped for session {SessionId}: no live agent handle found.",
                session.SessionId);
            return;
        }

        if (handle.IsRunning)
        {
            // A side turn queued now would only run at the next idle boundary, after compaction has
            // already replaced the context, so it cannot serve its purpose. Fail visibly instead.
            _logger.LogWarning(
                "Pre-compaction memory flush not run for session {SessionId}: agent {AgentId} is mid-run, so a flush turn cannot complete before compaction. Compaction will proceed without a flush.",
                session.SessionId, agentId);
            return;
        }

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.MemoryFlush.TimeoutSeconds));

        try
        {
            _logger.LogInformation(
                "Pre-compaction memory flush starting for session {SessionId}, agent {AgentId}.",
                session.SessionId, agentId);

            AgentResponse response;
            try
            {
                response = await handle.PromptAsync(options.MemoryFlush.ContextText, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (AgentPromptInterruptedException interrupted)
            {
                // Persist what the interrupted flush turn did so compaction summarises it (#2616).
                session.AddEntry(new SessionEntry { Role = MessageRole.User, Content = options.MemoryFlush.ContextText });
                foreach (var entry in _toolAudit.ProjectBlockingRun(_toolAudit.CaptureBlockingRun(interrupted.PartialResponse)))
                    session.AddEntry(entry);
                throw;
            }

            // The flush turn ran on the live handle; record it in history ahead of compaction so its
            // tool activity is audited (#2616) and summarised rather than lost.
            session.AddEntry(new SessionEntry { Role = MessageRole.User, Content = options.MemoryFlush.ContextText });
            foreach (var entry in _toolAudit.ProjectBlockingRun(_toolAudit.CaptureBlockingRun(response)))
                session.AddEntry(entry);
            session.AddEntry(new SessionEntry { AgentRunId = response.AgentRunId, Role = MessageRole.Assistant, Content = response.Content });

            // Record that a flush has run for this compaction cycle.
            var currentCycle = session.History.Count(e => e.IsCompactionSummary) + 1;
            session.Metadata[MemoryFlushOptions.MetadataKey] = currentCycle;

            _logger.LogInformation(
                "Pre-compaction memory flush completed for session {SessionId}.",
                session.SessionId);
        }
        catch (Exception ex) when (ex is OperationCanceledException or AgentPromptInterruptedException
            && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Pre-compaction memory flush timed out after {Seconds}s for session {SessionId}. Compaction will proceed without a completed flush.",
                options.MemoryFlush.TimeoutSeconds, session.SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Pre-compaction memory flush failed for session {SessionId}. Compaction will proceed without a completed flush.",
                session.SessionId);
        }
        finally
        {
            timeoutCts.Dispose();
        }
    }

    private static int GetLastFlushCycle(Session session)
    {
        if (session.Metadata.TryGetValue(MemoryFlushOptions.MetadataKey, out var raw))
        {
            return raw switch
            {
                int i => i,
                long l => (int)l,
                System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number
                    => je.GetInt32(),
                _ => 0
            };
        }
        return 0;
    }
}
