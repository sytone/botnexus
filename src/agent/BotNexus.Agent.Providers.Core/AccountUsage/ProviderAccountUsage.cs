namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>
/// The latest quota facts a provider read from its own response headers for one dimension. Header
/// percentages and counts are independent fields; neither is derived from the other.
/// </summary>
/// <param name="QuotaId">The recognized dimension.</param>
/// <param name="ObservedAt">When the response carrying the headers was observed.</param>
/// <param name="Entitlement">Finite entitlement count, or unknown.</param>
/// <param name="RemainingPercent">Provider remaining percentage, or unknown.</param>
/// <param name="TotalRemainingCount">Provider remaining count, or unknown.</param>
/// <param name="OverageCount">Finite overage count, or unknown.</param>
/// <param name="OveragePermitted">Explicit overage permission, or unknown.</param>
/// <param name="ResetAt">Validated reset instant, or unknown.</param>
/// <param name="IsUnlimited">Unlimited state, or unknown.</param>
public sealed record ProviderHeaderQuotaObservation(
    string QuotaId,
    DateTimeOffset ObservedAt,
    decimal? Entitlement,
    decimal? RemainingPercent,
    decimal? TotalRemainingCount,
    decimal? OverageCount,
    bool? OveragePermitted,
    DateTimeOffset? ResetAt,
    bool? IsUnlimited)
{
    /// <summary>
    /// What <see cref="Entitlement"/>, <see cref="TotalRemainingCount"/> and <see cref="OverageCount"/>
    /// count (requests or credits, for example); no billing conversion is implied.
    /// </summary>
    public string CountUnit { get; init; } = "provider quota units";
}

/// <summary>
/// One account's quota facts, read for a single stable credential generation so facts from before
/// and after a credential rotation are never mixed.
/// </summary>
/// <param name="Instance">The verified canonical instance.</param>
/// <param name="Quota">The cached account API state for that generation.</param>
/// <param name="Headers">The current-generation response-header observations.</param>
public sealed record ProviderAccountUsage(
    string Instance,
    ProviderAccountQuotaState Quota,
    IReadOnlyList<ProviderHeaderQuotaObservation> Headers);
