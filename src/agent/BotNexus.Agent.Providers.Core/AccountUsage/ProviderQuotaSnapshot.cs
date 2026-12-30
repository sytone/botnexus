namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>Allow-listed account quota dimension. Missing or invalid fields are unknown, never zero.</summary>
public sealed class ProviderQuotaSnapshot
{
    /// <summary>Account API observation source.</summary>
    public string Source { get; init; } = "account-api";
    /// <summary>Recognized quota dimension.</summary>
    public required string QuotaId { get; init; }
    /// <summary>Provider quota units; no billing-credit conversion is asserted.</summary>
    public string Unit { get; init; } = "provider quota units";
    /// <summary>Finite nonnegative allowance, or unknown.</summary>
    public decimal? Entitlement { get; init; }
    /// <summary>Finite nonnegative remaining allowance; negative unlimited sentinels become unknown.</summary>
    public decimal? Remaining { get; init; }
    /// <summary>Provider-reported percentage in [0,100], or unknown.</summary>
    public decimal? PercentRemaining { get; init; }
    /// <summary>Finite nonnegative overage amount, or unknown.</summary>
    public decimal? OverageCount { get; init; }
    /// <summary>Provider permission, or unknown when omitted.</summary>
    public bool? OveragePermitted { get; init; }
    /// <summary>Explicit provider unlimited state, or unknown when omitted.</summary>
    public bool? IsUnlimited { get; init; }
    /// <summary>Validated ISO date, or unknown.</summary>
    public string? ResetDate { get; init; }
    /// <summary>True when any projected numeric, permission, unlimited or reset field is unknown.</summary>
    public bool IsPartial => Entitlement is null || Remaining is null || PercentRemaining is null ||
        OverageCount is null || OveragePermitted is null || IsUnlimited is null || ResetDate is null;
    /// <summary>UTC account response observation time.</summary>
    public DateTimeOffset ObservedAtUtc { get; init; }
}
