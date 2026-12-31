namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>Allow-listed local account quota state; unknown accounts return unavailable without reflecting input.</summary>
public sealed class ProviderAccountQuotaState
{
    /// <summary>The observation source, not local usage.</summary>
    public string Source { get; init; } = "account-api";
    /// <summary>Canonical configured instance, or null when unavailable.</summary>
    public string? Instance { get; init; }
    /// <summary>
    /// Last successful allow-listed dimensions, empty when unknown. The provider bounds this set;
    /// every API projection serves it whole, so a partial account view is never shown as complete.
    /// </summary>
    public IReadOnlyList<ProviderQuotaSnapshot> Snapshots { get; init; } = [];
    /// <summary>Last successful observation, null before success or after rotation.</summary>
    public DateTimeOffset? LastSuccessAtUtc { get; init; }
    /// <summary>Last attempt time, null before a refresh.</summary>
    public DateTimeOffset? LastAttemptAtUtc { get; init; }
    /// <summary>Earliest permitted attempt; normal successful refresh also honors the provider's success caching.</summary>
    public DateTimeOffset? NextRefreshAtUtc { get; init; }
    /// <summary>Local attempt status without upstream details.</summary>
    public string AttemptState { get; init; } = "unavailable";
    /// <summary>Fixed local refresh disposition: unavailable, not-requested, refreshing, throttled, success, error or cancelled. Does not replace the last AttemptState.</summary>
    public string RefreshState { get; init; } = "unavailable";
    /// <summary>Fixed diagnostic only: identity-unavailable, capacity-unavailable, not-yet-requested, refresh-in-progress, refresh-throttled, upstream-error, refresh-cancelled, success, success-empty, success-partial or success-stale. Never reflects request or upstream data.</summary>
    public string Reason { get; init; } = "identity-unavailable";
    /// <summary>Whether the retained success is expired or the latest attempt did not succeed.</summary>
    public bool IsStale { get; init; }
}
