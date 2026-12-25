namespace BotNexus.Gateway.Context;

/// <summary>Presentation zones, not authorization levels or provider message roles.</summary>
public enum ContextPlacement
{
    /// <summary>Small platform-wide operating contract.</summary>
    Core,
    /// <summary>Operator-owned world guidelines.</summary>
    World,
    /// <summary>Agent identity and standing preferences.</summary>
    Agent,
    /// <summary>Selected tool, model and transport protocols.</summary>
    Capability,
    /// <summary>Effective execution environment and scope facts.</summary>
    Runtime,
    /// <summary>Selected memory and evidence, not new policy.</summary>
    Memory,
    /// <summary>Eligible skill catalog and preloaded knowledge.</summary>
    Skills,
    /// <summary>Conversation instructions and current working state.</summary>
    Conversation
}

/// <summary>Distinguishes instructions from preferences, factual context and presentation.</summary>
public enum ContextKind
{
    /// <summary>Source-owned behavioral rules.</summary>
    Instruction,
    /// <summary>Agent or user standing preferences.</summary>
    Preference,
    /// <summary>Facts or evidence supplied to support the task.</summary>
    Context,
    /// <summary>Formatting with no independent behavioral authority.</summary>
    Presentation
}

/// <summary>Ownership lifetime of a section, independent of its refresh cadence.</summary>
public enum ContextScope
{
    /// <summary>Platform-wide content.</summary>
    Platform,
    /// <summary>World-wide content.</summary>
    World,
    /// <summary>Agent-wide content.</summary>
    Agent,
    /// <summary>Conversation-owned content.</summary>
    Conversation,
    /// <summary>Session-local content.</summary>
    Session
}

/// <summary>Privacy eligibility checked before section resolution.</summary>
public enum ContextVisibility
{
    /// <summary>Content eligible in both private and shared conversations.</summary>
    Shared,
    /// <summary>Content withheld from conversations with non-owner participants.</summary>
    OwnerPrivate
}

/// <summary>Safe boundaries at which a producer's source revision can change.</summary>
[Flags]
public enum ContextRefresh
{
    /// <summary>Load when the handle is constructed.</summary>
    Handle = 1,
    /// <summary>Check at admission of a user interaction or follow-up.</summary>
    Interaction = 2,
    /// <summary>Check after a completed tool batch.</summary>
    ToolBatch = 4,
    /// <summary>Invalidation is applied by the next composition, not the notifier.</summary>
    SourceChange = 8
}

/// <summary>
/// Immutable producer metadata. Placement controls presentation only; runtime permissions
/// and source ownership still govern what a request may do.
/// </summary>
/// <param name="Id">Stable producer identity for snapshots and invalidation.</param>
/// <param name="Name">Diagnostic section name, never a changing cache-prefix header.</param>
/// <param name="Owner">Authority/provenance of the producer, not a permission grant.</param>
/// <param name="Kind">Whether the content is an instruction, preference, context or wrapper.</param>
/// <param name="Scope">Lifetime and ownership scope.</param>
/// <param name="Visibility">Privacy eligibility.</param>
/// <param name="Placement">Presentation zone.</param>
/// <param name="Order">Ordering within the zone; ties retain registration order.</param>
/// <param name="Refresh">Boundaries at which the producer checks revisions.</param>
/// <param name="MaxBytes">Optional UTF-8 ceiling; exceeding it fails rather than dropping required content.</param>
public sealed record ContextSectionDefinition(
    string Id,
    string Name,
    string Owner,
    ContextKind Kind,
    ContextScope Scope,
    ContextVisibility Visibility,
    ContextPlacement Placement,
    int Order,
    ContextRefresh Refresh,
    int? MaxBytes = null);
