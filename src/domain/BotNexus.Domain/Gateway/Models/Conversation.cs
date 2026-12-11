using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;

namespace BotNexus.Gateway.Abstractions.Models;

/// <summary>
/// Domain model for a conversation — a named, persistent grouping of one or more sessions
/// across potentially multiple channels.
/// </summary>
public sealed record Conversation
{
    /// <summary>
    /// Gets the unique conversation identifier. Write-once on construction — the primary key of
    /// the row must never be reassignable after the conversation exists, or every cached lookup,
    /// binding, and session parent-link keyed on it silently goes stale. Pinned by
    /// <c>ModelImmutabilityArchitectureTests</c> (issue #2316).
    /// </summary>
    public ConversationId ConversationId { get; init; }

    /// <summary>
    /// Gets or sets the id of the world this conversation belongs to. Stamped by the
    /// conversation store on persistence using the gateway's resolved <see cref="WorldIdentity"/>
    /// (see <c>IWorldContext</c>). Defaults to empty string so pre-Phase-9 rows and in-memory
    /// constructs deserialise unchanged — stores lazily backfill the field on read when empty so
    /// older data converges to the current world id without an explicit migration script.
    /// </summary>
    /// <remarks>
    /// Cross-world relayed conversations (see <c>CrossWorldFederationController</c>) carry the
    /// receiving world id here; the source world id is preserved on <see cref="Metadata"/>
    /// (<c>sourceWorldId</c>). This keeps the typed field locally meaningful (the world that
    /// owns this row) while still allowing federation traces to be reconstructed from metadata.
    /// </remarks>
    public string WorldId { get; set; } = string.Empty;

    /// <summary>
    /// Gets the agent that owns this conversation. Write-once on construction — the
    /// <c>ConversationAgentIdImmutabilityArchitectureTests</c> fence (and the broader
    /// <c>ModelImmutabilityArchitectureTests</c> fence, issue #2316) pins this so a
    /// conversation's owning agent cannot drift after the row is persisted. This is the
    /// invariant that lets <see cref="IAgentIdentityResolver"/> cache the resolved
    /// value for the lifetime of the conversation (P9-H, issue #662, directive W-4).
    /// </summary>
    public AgentId AgentId { get; init; }

    /// <summary>Gets or sets the human-readable title of this conversation.</summary>
    public string Title { get; set; } = "New conversation";

    /// <summary>Gets or sets the persisted description of this conversation's intent.</summary>
    public string? Purpose { get; set; }

    /// <summary>Gets or sets a value indicating whether this is the agent's default conversation.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Gets or sets the lifecycle status of this conversation.</summary>
    public ConversationStatus Status { get; set; } = ConversationStatus.Active;

    /// <summary>Gets when this conversation was created. Write-once creation-time fact.</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets when this conversation was last modified.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Gets or sets the optimistic-concurrency revision of this conversation (issue #2131).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Monotonically incremented by the store on every mutation that writes conversation columns
    /// (full save, pin, metadata/override patch, archive, canvas-state write). A hydrated
    /// conversation therefore carries the revision it was read at, and
    /// <c>IConversationStore.SaveAsync</c> - which is a full-row upsert of the whole aggregate -
    /// compares-and-swaps on it so a caller that mutated only <see cref="Title"/> from a stale
    /// snapshot cannot silently write back the stale value of every <em>other</em> column and
    /// clobber a pin, canvas, todo or override committed after its read. The mismatch surfaces as
    /// a <c>ConversationConcurrencyException</c> rather than being lost.
    /// </para>
    /// <para>
    /// <c>0</c> means "not loaded from a store" (a freshly constructed aggregate). The store treats
    /// that as an unconditional write so bare construct-then-save call sites keep working; every
    /// persisted row is at <c>1</c> or higher, so any conversation that came out of the store is
    /// concurrency-checked.
    /// </para>
    /// <para>
    /// <c>TouchAsync</c> deliberately does NOT bump the version: it only stamps
    /// <see cref="UpdatedAt"/> and runs on the hot message-processing path, so versioning it would
    /// manufacture conflicts without protecting any field.
    /// </para>
    /// </remarks>
    public long Version { get; set; }

    /// <summary>Gets or sets the session currently active within this conversation, if any.</summary>
    public SessionId? ActiveSessionId { get; set; }

    /// <summary>Gets or sets the channel bindings that route messages into and out of this conversation.</summary>
    public List<ChannelBinding> ChannelBindings { get; set; } = [];

    /// <summary>
    /// Gets the arbitrary extension metadata for this conversation.
    /// </summary>
    /// <remarks>
    /// The backing dictionary is intentionally private. Callers must use the CRUD methods on this
    /// aggregate so reads and snapshots cannot leak mutable nested values and writes have explicit
    /// missing/duplicate-key outcomes. <see cref="JsonIncludeAttribute"/> preserves the legacy
    /// <c>metadata</c> JSON property for file storage; persistence assemblies use the internal
    /// snapshot/restore bridge below rather than accessing this property directly.
    /// </remarks>
    [JsonInclude]
    [JsonPropertyName("metadata")]
    private Dictionary<string, object?> Metadata { get; set; } = [];

    /// <summary>Creates a metadata entry when the key is not already present.</summary>
    public ConversationMetadataMutation CreateMetadata(string key, object? value)
    {
        ValidateMetadataKey(key);
        if (Metadata.ContainsKey(key))
            return ConversationMetadataMutation.AlreadyExists;

        Metadata.Add(key, CloneMetadataValue(value));
        return ConversationMetadataMutation.Created;
    }

    /// <summary>Reads a metadata entry into a defensive value snapshot.</summary>
    public bool TryReadMetadata(string key, out object? value)
    {
        ValidateMetadataKey(key);
        if (!Metadata.TryGetValue(key, out var stored))
        {
            value = null;
            return false;
        }

        value = CloneMetadataValue(stored);
        return true;
    }

    /// <summary>Updates an existing metadata entry.</summary>
    public ConversationMetadataMutation UpdateMetadata(string key, object? value)
    {
        ValidateMetadataKey(key);
        if (!Metadata.ContainsKey(key))
            return ConversationMetadataMutation.NotFound;

        Metadata[key] = CloneMetadataValue(value);
        return ConversationMetadataMutation.Updated;
    }

    /// <summary>Creates or updates a metadata entry and reports which operation occurred.</summary>
    public ConversationMetadataMutation UpsertMetadata(string key, object? value)
    {
        ValidateMetadataKey(key);
        var outcome = Metadata.ContainsKey(key)
            ? ConversationMetadataMutation.Updated
            : ConversationMetadataMutation.Created;
        Metadata[key] = CloneMetadataValue(value);
        return outcome;
    }

    /// <summary>Deletes a metadata entry when present.</summary>
    public ConversationMetadataMutation DeleteMetadata(string key)
    {
        ValidateMetadataKey(key);
        return Metadata.Remove(key)
            ? ConversationMetadataMutation.Deleted
            : ConversationMetadataMutation.NotFound;
    }

    /// <summary>Returns a deep, stable snapshot of all metadata entries.</summary>
    public IReadOnlyDictionary<string, object?> SnapshotMetadata()
        => Metadata.ToDictionary(
            pair => pair.Key,
            pair => CloneMetadataValue(pair.Value),
            StringComparer.Ordinal);

    /// <summary>Returns a persistence snapshot without exposing the backing dictionary.</summary>
    internal IReadOnlyDictionary<string, object?> GetMetadataPersistenceSnapshot()
        => SnapshotMetadata();

    /// <summary>Restores metadata while hydrating a legacy persisted conversation.</summary>
    internal void RestoreMetadataFromPersistence(IReadOnlyDictionary<string, object?> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Metadata = metadata.ToDictionary(
            pair => pair.Key,
            pair => CloneMetadataValue(pair.Value),
            StringComparer.Ordinal);
    }

    private static void ValidateMetadataKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0)
            throw new ArgumentException("Metadata keys cannot be empty.", nameof(key));
    }

    private static object? CloneMetadataValue(object? value)
        => value switch
        {
            null => null,
            JsonElement element => element.Clone(),
            IReadOnlyDictionary<string, object?> dictionary => dictionary.ToDictionary(
                pair => pair.Key,
                pair => CloneMetadataValue(pair.Value),
                StringComparer.Ordinal),
            IDictionary<string, object?> dictionary => dictionary.ToDictionary(
                pair => pair.Key,
                pair => CloneMetadataValue(pair.Value),
                StringComparer.Ordinal),
            IDictionary dictionary => CloneDictionary(dictionary),
            IEnumerable sequence when value is not string => sequence.Cast<object?>()
                .Select(CloneMetadataValue)
                .ToList(),
            _ => value
        };

    private static Dictionary<string, object?> CloneDictionary(IDictionary dictionary)
    {
        var clone = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dictionary)
        {
            if (entry.Key is string key)
                clone[key] = CloneMetadataValue(entry.Value);
        }

        return clone;
    }

    /// <summary>Gets or sets the last canvas HTML rendered for this conversation, if any.</summary>
    public string? CanvasHtml { get; set; }

    /// <summary>
    /// Gets or sets the canvas key-value state for this conversation. Used by canvas tools
    /// to store and retrieve structured state that persists across sessions and gateway restarts.
    /// <c>null</c> means no state has been set; an empty dictionary means state was cleared.
    /// </summary>
    public Dictionary<string, JsonElement>? CanvasState { get; set; }

    /// <summary>Gets or sets conversation-scoped instructions injected into the system prompt on session start.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// Gets or sets the per-conversation todo list state as an opaque JSON string, persisted on the
    /// conversation row alongside <see cref="CanvasHtml"/> and <see cref="Instructions"/>. Used by the
    /// <c>todo</c> tool to externalize a multi-step plan into structured state that survives sessions and
    /// compaction (see issue #1464). <c>null</c> means no todo state has been set. The concrete JSON shape
    /// (an <c>items</c> array of <c>{ id, text, status, createdAt, updatedAt }</c>) is owned by the todo
    /// tool that reads and writes it; the store treats this field as opaque text.
    /// </summary>
    public string? TodoJson { get; set; }

    /// <summary>
    /// Gets or sets the pending <c>ask_user</c> prompt for this conversation as an opaque JSON string,
    /// persisted on the conversation row alongside <see cref="CanvasHtml"/> and <see cref="TodoJson"/>.
    /// When an agent pauses on an interactive prompt, the full request (id, prompt, choices, timeout
    /// policy) is stored here so a reloaded tab, a newly-opened window, or a client that missed the live
    /// <c>UserInputRequired</c> event can hydrate the prompt on connect, and so the prompt survives a
    /// gateway restart (ask_user durability, issue #1488). <c>null</c> means no prompt is waiting. The
    /// concrete JSON shape (a serialized <c>AskUserRequest</c>) is owned by the ask_user flow that writes
    /// and clears it; the store treats this field as opaque text.
    /// </summary>
    public string? PendingAskUserJson { get; set; }

    /// <summary>
    /// Gets or sets the citizen that opened this conversation — the user who sent the first
    /// inbound message, or the agent that programmatically created it (via <c>conversation_new</c>
    /// tool calls, heartbeats, cron triggers, etc.). Set by the router on creation and treated as
    /// write-once provenance; producers must not overwrite it on subsequent saves. <c>null</c> for
    /// legacy conversations created before this field existed and for paths where the creator's
    /// identity is not yet authenticated (see issue #527 for the HTTP create-endpoint follow-up).
    /// </summary>
    /// <remarks>
    /// This is distinct from <see cref="AgentId"/>, which is the agent that <em>owns</em> the
    /// conversation. For agent-initiated conversations the two are typically the same citizen, but
    /// they are not required to be — e.g. a heartbeat-triggered conversation may be initiated by a
    /// system agent yet owned by the target user-facing agent.
    /// </remarks>
    public CitizenId? Initiator { get; init; }

    /// <summary>
    /// Gets or sets the citizen-pairing discriminator for this conversation. Defaults to
    /// <see cref="ConversationKind.HumanAgent"/> so pre-Phase-4 rows deserialize unchanged.
    /// Set explicitly when a non-default pairing creates the conversation (e.g.
    /// <c>IAgentExchangeService.ConverseAsync</c> sets <see cref="ConversationKind.AgentAgent"/>;
    /// sub-agent spawn sets <see cref="ConversationKind.AgentSubAgent"/>).
    /// </summary>
    /// <remarks>
    /// Authoritative replacement for the historical "infer pairing from <c>SessionId</c> substring"
    /// shape (see F-3). Read by the portal/list/permission layers without having to walk session
    /// ids.
    /// </remarks>
    public ConversationKind Kind { get; init; } = ConversationKind.HumanAgent;

    /// <summary>
    /// Gets the origination trigger for this conversation - what caused it to exist (a schedule, an
    /// inbound webhook, a human on a channel, or an agent). Stamped once by the origin path that
    /// mints the conversation and never afterwards: this is <c>init</c>-only by design, mirroring
    /// <see cref="AgentId"/>, so an inbound event can never poison it the way the mutable
    /// client-side virtual-session flag could (epic #2300, following #2248; that flag is now deleted).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to <see cref="ConversationSource.Channel"/> so every row persisted before this
    /// field existed deserializes unchanged. Callers on a real origin path must stamp explicitly
    /// rather than lean on the default.
    /// </para>
    /// <para>
    /// Orthogonal to <see cref="Kind"/>: <c>Kind</c> is the pairing topology, <c>Source</c> is the
    /// trigger. Rendering decisions (read-only? show the composer? group under "cron"?) are meant
    /// to be a pure projection over <c>(Kind, Source)</c> plus the client's own selection source,
    /// never a re-derivation from session-id substrings.
    /// </para>
    /// </remarks>
    public ConversationSource Source { get; init; } = ConversationSource.Channel;

    /// <summary>
    /// Gets the stable identity of the thing that <em>minted</em> this conversation: the webhook
    /// registration id when <see cref="Source"/> is <see cref="ConversationSource.Webhook"/>, the
    /// cron job id when it is <see cref="ConversationSource.Cron"/>, and <see langword="null"/>
    /// otherwise (issue #2121).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Meaningful <em>only</em> in combination with <see cref="Source"/> - the value is an opaque
    /// identifier drawn from whichever registry owns that origin, and the two fields are a pair.
    /// A client reading <c>(Source, SourceId)</c> can attribute a conversation to the exact
    /// registration or job that produced it without a second per-feature list call and without
    /// parsing the title or the session id.
    /// </para>
    /// <para>
    /// <c>init</c>-only for exactly the reason <see cref="Source"/> is: provenance is a
    /// creation-time fact, and an inbound event must never be able to re-attribute a persisted
    /// conversation to a different webhook registration or cron job. Splitting the pair across a
    /// write-once discriminator and a mutable identifier would leave the poisoning hole open.
    /// </para>
    /// <para>
    /// Defaults to <see langword="null"/>, which is also what every row persisted before this
    /// column existed hydrates to. <c>null</c> means "originator not recorded", never "no origin":
    /// <see cref="Source"/> remains authoritative for the origin itself.
    /// </para>
    /// </remarks>
    public string? SourceId { get; init; }

    /// <summary>
    /// Gets the conversation that spawned this one, when this conversation is a nested run rather
    /// than a top-level thread. <c>null</c> for every ordinary conversation (and for every row
    /// persisted before this field existed, which therefore deserializes unchanged).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The missing <em>edge</em> that issue #2338 identifies. A sub-agent run is a full conversation,
    /// but before this field the only available link to its supervisor was
    /// <c>SubAgentSpawnRequest.InheritedConversationId</c> - which is why that value got jammed into
    /// the child session's <see cref="ConversationId"/> identity field, collapsing two distinct
    /// conversations onto one id and flooding the parent's SignalR group with the child's internals.
    /// Modelling the relationship explicitly lets the child keep its own identity.
    /// </para>
    /// <para>
    /// Write-once (<c>init</c>-only), like every other domain identity property pinned by
    /// <c>ModelImmutabilityArchitectureTests</c> (#2319): a conversation's parentage is a
    /// creation-time fact, and re-parenting a persisted conversation would silently invalidate every
    /// listing filter and expand-in-place render that keys off it.
    /// </para>
    /// <para>
    /// Presentation contract: conversations with a non-null parent are <em>nested</em> and must not
    /// appear at top level in conversation listings (see <c>GetSummariesAsync</c> in each
    /// <c>IConversationStore</c> implementation). This is the correct fix for the listing complaint
    /// that #468 originally addressed by collapsing the identity.
    /// </para>
    /// </remarks>
    public ConversationId? ParentConversationId { get; init; }

    /// <summary>
    /// Gets the id of the tool call in the parent conversation that spawned this one (e.g. the
    /// <c>spawn_subagent</c> call). <c>null</c> when this conversation was not spawned by a tool
    /// call. Write-once for the same reason as <see cref="ParentConversationId"/>.
    /// </summary>
    /// <remarks>
    /// Binds the nested run back to the <em>exact</em> originating tool call rather than forcing a
    /// channel to guess by timestamp, which is what lets an adapter render the run as an expandable
    /// card in place of that call.
    /// </remarks>
    public string? SpawningToolCallId { get; init; }

    /// Gets who may see this conversation - whether it is a user-facing row, a read-only inspectable
    /// view, or runtime bookkeeping that must never be rendered. Stamped once by the origin path
    /// that mints the conversation and <c>init</c>-only thereafter, exactly like <see cref="Source"/>
    /// (issue #2340).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to <see cref="ConversationVisibility.UserFacing"/> so every row persisted before this
    /// field existed deserializes unchanged and stays visible.
    /// </para>
    /// <para>
    /// Orthogonal to the other four axes. <see cref="Kind"/> is topology, <see cref="Source"/> is the
    /// trigger, <see cref="Initiator"/> is identity and <see cref="Status"/> is lifecycle; none of
    /// them answers "should a user ever see this row?". This field replaces the last surviving
    /// id-prefix probe (a client-side <c>internal:</c> conversation-id test): behaviour keyed on the
    /// TEXT of an opaque identifier is a hidden coupling between id-minting and rendering code that
    /// fails silently in both directions.
    /// </para>
    /// </remarks>
    public ConversationVisibility Visibility { get; init; } = ConversationVisibility.UserFacing;

    /// <summary>Gets or sets whether this conversation is pinned to the top of the list.</summary>
    public bool IsPinned { get; set; }

    /// <summary>Gets or sets when this conversation was pinned. Null if not pinned. Used for ordering among pinned conversations (most recently pinned first).</summary>
    public DateTimeOffset? PinnedAt { get; set; }

    /// <summary>
    /// Gets or sets the citizens currently participating in this conversation. Populated as
    /// a side effect of inbound message routing and the agent-exchange handshake — see
    /// <c>IConversationStore.AddParticipantsAsync</c>, which is the only sanctioned mutation
    /// path (the <c>ConversationParticipantsMutationArchitectureTests</c> fence bans direct
    /// list mutation outside of conversation-store implementations and the one-shot backfill
    /// migration). Direct read access is fine.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Replaces the pre-P9-F <c>Session.Participants</c> field. The conversation is the
    /// durable owner of the participant set; a session is just a bounded transcript window
    /// inside it. Storing the set on the conversation means a citizen's "what am I in?"
    /// query (used by channels for inbox-style views) is one indexed lookup against this
    /// list rather than a fan-out scan over every session.
    /// </para>
    /// <para>
    /// The list deduplicates by <c>SessionParticipant.CitizenId</c>; the role on the first
    /// add for a given citizen is the role that wins (subsequent adds for the same citizen
    /// are merged-as-no-op so concurrent producers don't fight over a role label). See
    /// <c>SqliteConversationStore.AddParticipantsAsync</c> for the canonical implementation.
    /// </para>
    /// </remarks>
    public List<SessionParticipant> Participants { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-conversation model override - the model identifier that beats the
    /// agent's configured default for every session in this conversation. <c>null</c> means no
    /// conversation-level override is set, so resolution falls through to the agent layer (see
    /// <c>ModelOverrideResolver</c>, PBI5 / issue #1706). Persisted on the conversation row
    /// alongside <see cref="Instructions"/> and <see cref="TodoJson"/>; the store treats it as an
    /// opaque model-id string and does not validate it (capability validation happens at the API
    /// boundary before the value is stored).
    /// </summary>
    public string? ModelOverride { get; set; }

    /// <summary>
    /// Gets or sets the per-conversation thinking-level override as its wire token (e.g.
    /// <c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>). <c>null</c>
    /// means no conversation-level override, so resolution falls through to the agent layer.
    /// Stored as the opaque token string mirroring the <see cref="ModelOverride"/> pattern so the
    /// domain layer does not take a dependency on the provider enum; the API boundary parses and
    /// validates it against the resolved model's capabilities before persistence (issue #1706).
    /// </summary>
    public string? ThinkingOverride { get; set; }

    /// <summary>
    /// Gets or sets the per-conversation context-window override in tokens. <c>null</c> means no
    /// conversation-level override, so resolution falls through to the agent layer. Validated at the
    /// API boundary against the resolved model's maximum context window before persistence
    /// (issue #1706).
    /// </summary>
    public int? ContextWindowOverride { get; set; }

    /// <summary>Optional positive compaction trigger ceiling in tokens; null inherits the enclosing scope. Not model capacity.</summary>
    [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.Strict)]
    public int? CompactionTokenCeiling { get; set; }

    /// <summary>
    /// Gets or sets the per-conversation tool-availability overlay as an opaque JSON string
    /// (issue #2523). <c>null</c> means no overlay, so every session in this conversation gets the
    /// agent's configured tool set unchanged - which is what every row persisted before this column
    /// existed hydrates to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Persisted alongside <see cref="ModelOverride"/> and <see cref="TodoJson"/> so a
    /// blast-radius restriction survives reconnect, a new session in the same conversation, and a
    /// gateway restart. The store treats the value as opaque text; the concrete shape (a serialized
    /// <c>SessionToolOverride</c> carrying <c>enabledTools</c> / <c>disabledTools</c>) is owned by
    /// the gateway security layer that reads and writes it.
    /// </para>
    /// <para>
    /// The overlay is <b>narrowing-only</b>: it can drop tools the agent has, but it can never grant
    /// one the agent lacks. Widening through this field is structurally impossible in
    /// <c>SessionToolOverrideResolver</c>, which is what stops a writable conversation column from
    /// becoming a privilege-escalation seam.
    /// </para>
    /// </remarks>
    public string? ToolOverrideJson { get; set; }
}

/// <summary>Reports the result of a conversation metadata key mutation.</summary>
public enum ConversationMetadataMutation
{
    Created,
    AlreadyExists,
    Updated,
    Deleted,
    NotFound
}
