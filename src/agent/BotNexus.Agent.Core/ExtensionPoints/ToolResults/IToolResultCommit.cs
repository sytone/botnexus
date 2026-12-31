namespace BotNexus.Agent.Core.ExtensionPoints.ToolResults;

/// <summary>
/// Owns short, in-memory state changes that depend on delivery of one tool result.
/// </summary>
/// <remarks>
/// Acceptance occurs after result publication. Abandonment must release only this execution's
/// reservations and must not undo another execution's accepted state. Neither method may block
/// on tool execution, I/O, or cancellation callbacks.
/// </remarks>
public interface IToolResultCommit
{
    /// <summary>Commits state after the executor publishes the result.</summary>
    void Accept();

    /// <summary>Releases this execution's reservation when its result cannot be published.</summary>
    void Abandon();
}
