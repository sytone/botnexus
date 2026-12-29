using System.Collections.Immutable;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Cron;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace BotNexus.Gateway.Api.Controllers;

/// <summary>Admin-only companion projection; the existing observed-request usage route is unchanged.</summary>
[ApiController]
[Route("api/providers/usage/details")]
[Produces("application/json")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProviderUsageDetailsController(ProviderUsageDetailsService service) : ControllerBase
{
    /// <summary>Reads local quota observations and bounded gateway-wide scheduled activity; never refreshes upstream.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <param name="instance">The configured instance; the default instance when omitted.</param>
    /// <param name="startUtc">Inclusive activity window start; one day before the end when omitted.</param>
    /// <param name="endUtc">Exclusive activity window end; now when omitted.</param>
    [HttpGet]
    [ProducesResponseType<ProviderUsageDetails>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProviderUsageDetailsError>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetDetails(CancellationToken cancellationToken,
        [FromQuery] string? instance = null, [FromQuery] DateTimeOffset? startUtc = null, [FromQuery] DateTimeOffset? endUtc = null)
    {
        if (HttpContext?.Items.TryGetValue(GatewayAuthMiddleware.CallerIdentityItemKey, out var caller) != true ||
            caller is not GatewayCallerIdentity { IsAdmin: true }) return StatusCode(StatusCodes.Status403Forbidden);
        try
        {
            return Ok(await service.ReadAsync(instance, startUtc, endUtc, cancellationToken).ConfigureAwait(false));
        }
        catch (ArgumentException)
        {
            return BadRequest(new ProviderUsageDetailsError("Invalid activity interval."));
        }
    }
}

/// <summary>Sanitized validation response.</summary>
/// <param name="Error">Fixed public validation text.</param>
public sealed record ProviderUsageDetailsError(string Error);

/// <summary>Immutable, bounded companion response; quota and activity are deliberately separate sources.</summary>
public sealed record ProviderUsageDetails
{
    /// <summary>Verified account instance; null for unknown, unsupported or unstable credentials.</summary>
    public string? Instance { get; init; }
    /// <summary>The instance a request that names none reads; null when no provider reports account usage.</summary>
    public string? DefaultInstance { get; init; }
    /// <summary>At most 64 instance names and provider types that report account usage, independent of credential availability.</summary>
    public ImmutableArray<ProviderUsageInstance> AvailableInstances { get; init; } = [];
    /// <summary>Local account API cache state, never an implicit upstream request.</summary>
    public AccountUsageDetails Account { get; init; } = new();
    /// <summary>At most three current-generation response-header observations.</summary>
    public ImmutableArray<HeaderUsageDetails> Headers { get; init; } = [];
    /// <summary>Gateway-wide legacy observations without verified account attribution; not quota units.</summary>
    public long LegacyUnattributedHeaderResponses { get; init; }
    /// <summary>Separate gateway-wide scheduled-run SQL measurements.</summary>
    public ScheduledUsageDetails Scheduled { get; init; } = new();
    /// <summary>No supported mapping combines account counts, header percentages, tokens or billing credits.</summary>
    public string QuotaMapping => "unknown; sources and units are not interchangeable";
}

/// <summary>Allowlisted local account state and observation/refresh timestamps.</summary>
public sealed record AccountUsageDetails
{
    /// <summary>Origin of the cached quota facts.</summary>
    public string Source => "account-api";
    /// <summary>
    /// The quota unit every snapshot reports, or <c>null</c> when there are no snapshots or their units
    /// differ. Units are per dimension; this account-level value exists only when it cannot contradict
    /// one of them. Never local token or request burn.
    /// </summary>
    public string? Unit => Snapshots.Select(s => s.Unit).Distinct(StringComparer.Ordinal).ToList() is [var shared] ? shared : null;
    /// <summary>Fresh, stale or unavailable local success state.</summary>
    public string State { get; init; } = "unavailable";
    /// <summary>Every allowlisted quota dimension the provider reports, preserving provider fractions.</summary>
    public ImmutableArray<ProviderQuotaSnapshot> Snapshots { get; init; } = [];
    /// <summary>True when absent or any source fields are unknown.</summary>
    public bool IsPartial => Snapshots.IsEmpty || Snapshots.Any(x => x.IsPartial);
    /// <summary>Last successful account observation.</summary>
    public DateTimeOffset? LastSuccessAtUtc { get; init; }
    /// <summary>Last explicit refresh attempt.</summary>
    public DateTimeOffset? LastAttemptAtUtc { get; init; }
    /// <summary>Earliest locally permitted refresh attempt.</summary>
    public DateTimeOffset? NextRefreshAtUtc { get; init; }
    /// <summary>Sanitized local refresh status.</summary>
    public string AttemptState { get; init; } = "unavailable";
    /// <summary>Current local refresh disposition, independent of retained success freshness and last attempt outcome.</summary>
    public string RefreshState { get; init; } = "unavailable";
    /// <summary>Fixed account diagnostic from ProviderAccountQuotaState; identity-unavailable intentionally does not guess unsupported versus ambiguous identity.</summary>
    public string Reason { get; init; } = "identity-unavailable";
}

/// <summary>Header-only facts; rem percentage is never treated as a count.</summary>
public sealed record HeaderUsageDetails
{
    /// <summary>Recognized source header dimension.</summary>
    public required string QuotaId { get; init; }
    /// <summary>Response-header source, not the account API.</summary>
    public string Source => "response-headers";
    /// <summary>The unit the provider reports for the count fields; no billing conversion is implied.</summary>
    public string CountUnit { get; init; } = "provider quota units";
    /// <summary>Unit of the rem field only.</summary>
    public string RemainingPercentUnit => "percent";
    /// <summary>Fresh or stale observation state.</summary>
    public required string State { get; init; }
    /// <summary>UTC response observation timestamp.</summary>
    public required DateTimeOffset ObservedAtUtc { get; init; }
    /// <summary>Finite entitlement count, or unknown.</summary>
    public decimal? Entitlement { get; init; }
    /// <summary>Provider rem percentage, independent of remaining count.</summary>
    public decimal? RemainingPercent { get; init; }
    /// <summary>Provider totRem count, independent of rem percentage.</summary>
    public decimal? TotalRemainingCount { get; init; }
    /// <summary>Finite overage count, or unknown.</summary>
    public decimal? OverageCount { get; init; }
    /// <summary>Explicit provider overage permission, or unknown.</summary>
    public bool? OveragePermitted { get; init; }
    /// <summary>Validated explicit reset instant, or unknown.</summary>
    public DateTimeOffset? ResetAtUtc { get; init; }
    /// <summary>Established unlimited sentinel pair state, or unknown.</summary>
    public bool? IsUnlimited { get; init; }
    /// <summary>Whether any projected field remains unknown.</summary>
    public bool IsPartial => Entitlement is null || RemainingPercent is null || TotalRemainingCount is null || OverageCount is null ||
        OveragePermitted is null || ResetAtUtc is null || IsUnlimited is null;
}

/// <summary>Scheduled activity availability and honest coverage labels, including when data is empty.</summary>
public sealed record ScheduledUsageDetails
{
    /// <summary>SQL scheduled-run source, never quota or transcript estimates.</summary>
    public string Source => "scheduled-run-sql";
    /// <summary>Activity units, independent of provider quota units.</summary>
    public string Unit => "tokens, runs, turns, tool calls and milliseconds";
    /// <summary>Explicit lack of provider/account attribution.</summary>
    public string Scope => "gateway-wide, provider-unattributed";
    /// <summary>Fixed coverage disclaimer; delegated runs may overlap, and live counts are not finalized.</summary>
    public string Measurement => "Scheduled-run measurements only; delegated overlap is possible; running and unfinalized runs are incomplete.";
    /// <summary>No cache-token field is measured by this source.</summary>
    public string CacheMeasurement => "unsupported";
    /// <summary>No all-conversation burn is measured by this source.</summary>
    public string AllConversationMeasurement => "unsupported";
    /// <summary>Available (including empty) or unavailable without private diagnostic details.</summary>
    public string State { get; init; } = "unavailable";
    /// <summary>UTC time of this local activity read.</summary>
    public DateTimeOffset? ObservedAtUtc { get; init; }
    /// <summary>True for unavailable, truncated or incompletely measured intervals.</summary>
    public bool IsPartial { get; init; } = true;
    /// <summary>UTC window and SQL measurements, absent when unavailable.</summary>
    public ScheduledUsageData? Data { get; init; }
}

/// <summary>Activity window metadata survives empty results; totals always cover all matching jobs.</summary>
/// <param name="RequestedStartInclusiveUtc">Requested inclusive UTC start.</param>
/// <param name="RequestedEndExclusiveUtc">Requested exclusive UTC end.</param>
/// <param name="EffectiveStartInclusiveUtc">Retention/now-clamped UTC start.</param>
/// <param name="EffectiveEndExclusiveUtc">Now-clamped UTC end.</param>
/// <param name="WindowTruncatedByRetention">Conservative retention clamp indicator.</param>
/// <param name="WindowTruncatedByNow">Future endpoint clamp indicator.</param>
/// <param name="Totals">All matching jobs, not the top-ten subset.</param>
/// <param name="TopJobs">At most ten SQL-ranked jobs.</param>
public sealed record ScheduledUsageData(DateTimeOffset RequestedStartInclusiveUtc, DateTimeOffset RequestedEndExclusiveUtc,
    DateTimeOffset EffectiveStartInclusiveUtc, DateTimeOffset EffectiveEndExclusiveUtc, bool WindowTruncatedByRetention,
    bool WindowTruncatedByNow, CronRunActivityTotals Totals, ImmutableArray<ScheduledUsageJob> TopJobs);

/// <summary>A ranked persisted job identity and measurements, without current provider inference.</summary>
/// <param name="JobId">Persisted job identity.</param>
/// <param name="Totals">Measured activity for this job.</param>
public sealed record ScheduledUsageJob(string JobId, CronRunActivityTotals Totals);
