using System.Text.Json;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Conversations;

/// <summary>
/// Single source of truth for every positional <see cref="SqliteDataReader"/> mapping used by
/// <see cref="SqliteConversationStore"/> (issue #1627). Each method owns the ordinals for exactly
/// one row shape so the magic column indexes are never duplicated across the store's read methods.
/// </summary>
/// <remarks>
/// <para>
/// Ordinals are resolved by column name (<see cref="SqliteDataReader.GetOrdinal(string)"/>) once
/// per mapper call rather than as bare integer literals, so the C# mapping is self-documenting and
/// resilient to additive SELECT changes - but the SELECT column set itself is unchanged; this is a
/// behaviour-preserving extraction, not a schema or projection change.
/// </para>
/// <para>
/// The runtime <c>reader.FieldCount &gt; N</c> defensive probing that previously guarded the
/// trailing columns has been removed (#1627). Schema creation (<c>EnsureCreatedAsync</c> /
/// migrations) always runs before any read, so a missing expected column is a genuine fault and
/// must surface as a thrown <see cref="IndexOutOfRangeException"/> / <see cref="InvalidOperationException"/>
/// from the reader rather than being silently tolerated as a skipped field.
/// </para>
/// </remarks>
internal static class SqliteDataReaderExtensions
{
    /// <summary>
    /// Maps the current row of a <c>conversations</c> reader to a <see cref="Conversation"/>. The
    /// column projection must match the <c>SELECT</c> in
    /// <see cref="SqliteConversationStore"/>'s single-row and batched conversation loaders so both
    /// paths hydrate identically. Child collections (bindings / participants) are NOT populated
    /// here - the caller attaches them.
    /// </summary>
    internal static Conversation MapConversation(this SqliteDataReader reader, ILogger? logger = null)
    {
        var conversationId = ConversationId.From(reader.GetString(reader.GetOrdinal("id")));
        var conversation = new Conversation
        {
            ConversationId = conversationId,
            AgentId = AgentId.From(reader.GetString(reader.GetOrdinal("agent_id"))),
            Title = reader.GetString(reader.GetOrdinal("title")),
            Purpose = GetNullableString(reader, "purpose"),
            IsDefault = reader.GetInt64(reader.GetOrdinal("is_default")) != 0,
            Status = ParseConversationStatus(reader.GetString(reader.GetOrdinal("status"))),
            CreatedAt = ParseTimestamp(reader.GetString(reader.GetOrdinal("created_at"))),
            UpdatedAt = ParseTimestamp(reader.GetString(reader.GetOrdinal("updated_at"))),
            // #2131: the optimistic-concurrency revision the caller's snapshot is pinned to.
            Version = GetVersion(reader),
            Instructions = GetNullableString(reader, "instructions"),
            CanvasHtml = GetNullableString(reader, "canvas_html"),
            Initiator = DeserializeInitiator(GetNullableString(reader, "initiator")),
            Kind = ParseConversationKind(GetNullableString(reader, "kind")),
            Source = ParseConversationSource(GetOptionalString(reader, "source")),
            // #2121: NULL / absent (every row persisted before the column existed) means
            // "originator not recorded"; it must hydrate as null rather than throw.
            SourceId = GetOptionalString(reader, "source_id"),
            // #2338: NULL (the value for every pre-existing row) means "top-level conversation".
            ParentConversationId = ParseOptionalConversationId(GetOptionalString(reader, "parent_conversation_id")),
            SpawningToolCallId = GetOptionalString(reader, "spawning_tool_call_id"),
            Visibility = ParseConversationVisibility(GetOptionalString(reader, "visibility")),
            WorldId = GetNullableString(reader, "world_id") ?? string.Empty,
            IsPinned = !reader.IsDBNull(reader.GetOrdinal("is_pinned")) && reader.GetInt64(reader.GetOrdinal("is_pinned")) != 0,
            PinnedAt = GetNullableTimestamp(reader, "pinned_at"),
            TodoJson = GetNullableString(reader, "todo_json"),
            PendingAskUserJson = GetNullableString(reader, "pending_ask_user_json"),
            ModelOverride = GetNullableString(reader, "model_override"),
            ThinkingOverride = GetNullableString(reader, "thinking_override"),
            ContextWindowOverride = GetNullableInt(reader, "context_window_override"),
            CompactionTokenCeiling = GetNullableInt(reader, "compaction_token_ceiling"),
            // #2523: absent for every row persisted before the column existed, and absent from any
            // pre-migration projection - GetOptionalString tolerates both, hydrating as "no overlay".
            ToolOverrideJson = GetOptionalString(reader, "tool_override_json")
        };

        conversation.RestoreMetadataFromPersistence(
            DeserializeMetadata(GetNullableString(reader, "metadata"), conversationId, logger));

        var activeSessionOrdinal = reader.GetOrdinal("active_session_id");
        if (!reader.IsDBNull(activeSessionOrdinal))
            conversation.ActiveSessionId = SessionId.From(reader.GetString(activeSessionOrdinal));

        return conversation;
    }

    /// <summary>
    /// Maps the current row of the active-conversation summary <c>SELECT</c> (used by
    /// <c>GetSummariesAsync</c>) to a <see cref="ConversationSummary"/>. The supplied
    /// <paramref name="roster"/> is the participant list resolved by the caller's batch query and
    /// is attached verbatim, mirroring the prior inline shape.
    /// </summary>
    internal static ConversationSummary MapSummary(this SqliteDataReader reader, IReadOnlyList<ParticipantSummary> roster)
        => new(
            reader.GetString(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("agent_id")),
            reader.GetString(reader.GetOrdinal("title")),
            reader.GetInt64(reader.GetOrdinal("is_default")) != 0,
            reader.GetString(reader.GetOrdinal("status")),
            GetNullableString(reader, "active_session_id"),
            checked((int)reader.GetInt64(reader.GetOrdinal("binding_count"))),
            ParseTimestamp(reader.GetString(reader.GetOrdinal("created_at"))),
            ParseTimestamp(reader.GetString(reader.GetOrdinal("updated_at"))),
            GetNullableString(reader, "purpose"),
            GetNullableString(reader, "kind") ?? ConversationKind.HumanAgent.ToString(),
            GetOptionalString(reader, "source") ?? ConversationSource.Channel.ToString(),
            GetOptionalString(reader, "visibility") ?? ConversationVisibility.UserFacing.ToString(),
            !reader.IsDBNull(reader.GetOrdinal("is_pinned")) && reader.GetInt64(reader.GetOrdinal("is_pinned")) != 0,
            GetNullableTimestamp(reader, "pinned_at"),
            roster,
            // #2121: carry the minting registration / job id into the summary so the portal can
            // classify a conversation without an extra per-feature list call.
            GetOptionalString(reader, "source_id"));

    /// <summary>
    /// Maps a <c>conversation_participants</c> row (<c>citizen_kind, citizen_id, role</c>) to a
    /// <see cref="SessionParticipant"/>, or returns <see langword="null"/> when the citizen kind is
    /// unknown (the same skip behaviour as the per-conversation read). <paramref name="offset"/>
    /// shifts the ordinals so the batched loader's <c>conversation_id</c>-prefixed projection can
    /// share this mapper.
    /// </summary>
    internal static SessionParticipant? MapParticipant(this SqliteDataReader reader, int offset, ILogger? logger = null)
    {
        var kindRaw = reader.GetString(offset + 0);
        var idValue = reader.GetString(offset + 1);
        var role = reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2);
        if (!TryComposeCitizen(kindRaw, idValue, out var citizen, logger))
            return null;
        return new SessionParticipant
        {
            CitizenId = citizen,
            Role = role
        };
    }

    /// <summary>
    /// Maps a roster row from the active-participant batch query to a lightweight
    /// <see cref="ParticipantSummary"/>. <paramref name="offset"/> shifts the ordinals past the
    /// leading <c>conversation_id</c> grouping column projected by that query.
    /// </summary>
    internal static ParticipantSummary MapParticipantSummary(this SqliteDataReader reader, int offset)
        => new(
            reader.GetString(offset + 0),
            reader.GetString(offset + 1),
            reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2));

    /// <summary>
    /// Maps a <c>conversation_bindings</c> row to a <see cref="ChannelBinding"/>. <paramref name="offset"/>
    /// shifts the column ordinals so a projection that prefixes <c>conversation_id</c> (the batched
    /// loader) can reuse the same mapper as the per-conversation projection. The trailing column
    /// order must stay identical to the per-conversation bindings <c>SELECT</c>.
    /// </summary>
    internal static ChannelBinding MapBinding(this SqliteDataReader reader, int offset) => new()
    {
        BindingId = BindingId.From(reader.GetString(offset + 0)),
        ChannelType = ChannelKey.From(reader.GetString(offset + 1)),
        ChannelAddress = ChannelAddress.From(reader.GetString(offset + 2)),
        Mode = ParseBindingMode(reader.GetString(offset + 3)),
        ThreadingMode = ParseThreadingMode(reader.GetString(offset + 4)),
        DisplayPrefix = reader.IsDBNull(offset + 5) ? null : reader.GetString(offset + 5),
        BoundAt = ParseTimestamp(reader.GetString(offset + 6)),
        LastInboundAt = reader.IsDBNull(offset + 7) ? null : ParseTimestamp(reader.GetString(offset + 7)),
        LastOutboundAt = reader.IsDBNull(offset + 8) ? null : ParseTimestamp(reader.GetString(offset + 8))
    };

    /// <summary>
    /// Reads the #2131 optimistic-concurrency revision. The column is NOT NULL DEFAULT 1, so a
    /// persisted row is always at 1 or higher; the fallback exists only for a projection that
    /// predates the migration (never produced by this store's own SELECTs).
    /// </summary>
    private static long GetVersion(SqliteDataReader reader)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (!string.Equals(reader.GetName(i), "version", StringComparison.OrdinalIgnoreCase))
                continue;
            return reader.IsDBNull(i) ? 1L : reader.GetInt64(i);
        }

        return 1L;
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static int? GetNullableInt(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : checked((int)reader.GetInt64(ordinal));
    }

    private static DateTimeOffset? GetNullableTimestamp(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : ParseTimestamp(reader.GetString(ordinal));
    }

    private static DateTimeOffset ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(value, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

    private static ConversationStatus ParseConversationStatus(string? value)
        => Enum.TryParse<ConversationStatus>(value, ignoreCase: true, out var parsed)
            ? parsed
            : ConversationStatus.Active;

    private static ConversationKind ParseConversationKind(string? value)
        => Enum.TryParse<ConversationKind>(value, ignoreCase: true, out var parsed)
            ? parsed
            : ConversationKind.HumanAgent;

    /// <summary>
    /// Reads a column that may not be present in the projection at all. Unlike
    /// <c>GetNullableString</c> (which assumes the ordinal exists and lets <c>GetOrdinal</c> throw
    /// on a short row - deliberate loudness for the legacy columns, see the type remarks), this
    /// tolerates absence. Used only for columns added late enough that a caller may still be
    /// selecting a pre-migration projection.
    /// </summary>
    private static string? GetOptionalString(SqliteDataReader reader, string column)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (!string.Equals(reader.GetName(i), column, StringComparison.OrdinalIgnoreCase))
                continue;
            return reader.IsDBNull(i) ? null : reader.GetString(i);
        }

        return null;
    }

    // Back-compat contract (#2301): a NULL/absent/garbage `source` value must hydrate as Channel
    // rather than throw, so every conversation row persisted before the column existed still loads.
    private static ConversationSource ParseConversationSource(string? value)
        => Enum.TryParse<ConversationSource>(value, ignoreCase: true, out var parsed)
            ? parsed
            : ConversationSource.Channel;

    // #2338: hydrate the nested-run parent edge. NULL / empty is the overwhelmingly common case
    // (every top-level conversation, and every row persisted before the column existed), and
    // ConversationId's Vogen validation rejects blank values, so the blank check is load-bearing
    // rather than defensive tidiness.
    private static ConversationId? ParseOptionalConversationId(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : ConversationId.From(value);
    // Back-compat contract (#2340): a NULL/absent/garbage `visibility` value must hydrate as
    // UserFacing rather than throw, so every conversation row persisted before the column existed
    // still loads AND stays visible. Failing closed here would silently vacuum a user's whole
    // conversation list on upgrade.
    private static ConversationVisibility ParseConversationVisibility(string? value)
        => Enum.TryParse<ConversationVisibility>(value, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : ConversationVisibility.UserFacing;

    private static BindingMode ParseBindingMode(string? value)
        => Enum.TryParse<BindingMode>(value, ignoreCase: true, out var parsed)
            ? parsed
            : BindingMode.Interactive;

    private static ThreadingMode ParseThreadingMode(string? value)
        => Enum.TryParse<ThreadingMode>(value, ignoreCase: true, out var parsed)
            ? parsed
            : ThreadingMode.Single;

    // #1751: guard the stored metadata column read. A single corrupt value must not throw
    // JsonException out of MapConversation and abort the whole list/scan (one bad row would poison
    // every conversation load). On parse failure we log a warning with the conversation id and fall
    // back to an empty metadata dictionary so the row still hydrates.
    private static Dictionary<string, object?> DeserializeMetadata(string? metadataJson, ConversationId conversationId, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
            return [];

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(metadataJson, SqliteConversationStore.JsonOptions) ?? [];
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(
                ex,
                "Skipping corrupt metadata for conversation '{ConversationId}'; hydrating with empty metadata.",
                conversationId.Value);
            return [];
        }
    }

    private static CitizenId? DeserializeInitiator(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return CitizenId.TryParse(raw, out var citizen) ? citizen : null;
    }

    // Composition (kind/id -> CitizenId) lives on the value type; the store only adapts the
    // persisted kind label and surfaces an unknown species explicitly via the log rather than
    // dropping the row silently. Behaviour is unchanged for known kinds: the row is still skipped.
    private static bool TryComposeCitizen(string kindRaw, string idValue, out CitizenId citizen, ILogger? logger = null)
    {
        citizen = default;
        if (!Enum.TryParse<CitizenKind>(kindRaw, ignoreCase: true, out var kind)
            || !CitizenId.TryParse(kind, idValue, out citizen))
        {
            logger?.LogWarning(
                "Skipping conversation participant with unknown or invalid citizen kind '{CitizenKind}'.",
                kindRaw);
            return false;
        }
        return true;
    }
}
