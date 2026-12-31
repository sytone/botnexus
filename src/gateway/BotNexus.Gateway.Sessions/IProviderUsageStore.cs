using BotNexus.Accounting;
using BotNexus.Domain.Primitives;

namespace BotNexus.Gateway.Sessions;

/// <summary>Optional durable session capability independent of transcript reads and saves.</summary>
public interface IProviderUsageStore
{
    /// <summary>Establish a durable uncertainty marker before exposing the nonblocking observer.</summary>
    void BeginProviderUsageWriter(Guid writerId);

    /// <summary>Retire only this writer's marker. An uncertain drain must preserve gaps durably.</summary>
    Task EndProviderUsageWriterAsync(Guid writerId, bool confirmed, CancellationToken cancellationToken = default);

    /// <summary>First write wins per retained attempt. Does not create or reopen sessions.</summary>
    Task<ProviderUsageWriteResult> AppendProviderUsageAsync(ProviderAttemptUsage attempt,
        CancellationToken cancellationToken = default);

    /// <summary>Count known dropped observations separately from retention. False if the owner no longer exists.</summary>
    Task<bool> RecordProviderUsageLossAsync(SessionId sessionId, int count, CancellationToken cancellationToken = default);

    /// <summary>Newest first. Pass the previous page's exclusive cursor, or null to start.</summary>
    Task<ProviderUsagePage> ReadProviderUsageAsync(SessionId sessionId, int limit, long? cursor = null,
        CancellationToken cancellationToken = default);
}

public enum ProviderUsageWriteResult { Stored, Duplicate, SessionUnavailable }

/// <summary>Incomplete denotes missing evidence across the session, not a further page.</summary>
public sealed record ProviderUsagePage(IReadOnlyList<ProviderAttemptUsage> Items, long? NextCursor,
    long EvictedCount, long LostCount, bool IsIncomplete);
