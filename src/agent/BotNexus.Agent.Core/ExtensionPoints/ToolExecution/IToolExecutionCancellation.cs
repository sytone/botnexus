namespace BotNexus.Agent.Core.ExtensionPoints.ToolExecution;

/// <summary>
/// Invalidates executor-owned live state before an interrupted turn can finish.
/// </summary>
/// <remarks>
/// This is only for short, nonblocking in-memory invalidation, not arbitrary tool cleanup.
/// General cancellation callbacks remain cooperative and are observed separately.
/// </remarks>
public interface IToolExecutionCancellation
{
    /// <summary>Invalidates the execution's live state. Repeated calls must be harmless.</summary>
    void Cancel();
}
