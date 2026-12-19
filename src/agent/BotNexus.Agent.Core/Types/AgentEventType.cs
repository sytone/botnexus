namespace BotNexus.Agent.Core.Types;

/// <summary>
/// Identifies the specific event emitted during the pi-mono style agent loop lifecycle.
/// </summary>
public enum AgentEventType
{
    /// <summary>
    /// Signals the start of an agent run.
    /// </summary>
    AgentStart,

    /// <summary>
    /// Signals the end of an agent run.
    /// </summary>
    AgentEnd,

    /// <summary>
    /// Signals the start of an agent turn.
    /// </summary>
    TurnStart,

    /// <summary>
    /// Signals the end of an agent turn.
    /// </summary>
    TurnEnd,

    /// <summary>
    /// Signals the start of assistant message production.
    /// </summary>
    MessageStart,

    /// <summary>
    /// Signals an incremental update while producing an assistant message.
    /// </summary>
    MessageUpdate,

    /// <summary>
    /// Signals completion of assistant message production.
    /// </summary>
    MessageEnd,

    /// <summary>
    /// Signals the start of a tool execution.
    /// </summary>
    ToolExecutionStart,

    /// <summary>
    /// Signals an incremental update while a tool executes.
    /// </summary>
    ToolExecutionUpdate,

    /// <summary>
    /// Signals completion of a tool execution.
    /// </summary>
    ToolExecutionEnd,

    /// <summary>
    /// Signals a bounded provider retry, shared-circuit, admission, probe, or recovery transition.
    /// </summary>
    ProviderRecovery,

    /// <summary>
    /// Signals that the post-turn claim auditor detected one or more artifact-shaped
    /// claims in the agent's final message that lack a backing tool call (#1600).
    /// </summary>
    ClaimAudit,

    /// <summary>
    /// Signals the outcome of a host-coordinated follow-on provider phase, such as a cascade review.
    /// </summary>
    ProviderPhase,
}
