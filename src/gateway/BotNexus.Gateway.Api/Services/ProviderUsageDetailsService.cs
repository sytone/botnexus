using System.Collections.Immutable;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Cron;
using BotNexus.Gateway.Api.Controllers;

namespace BotNexus.Gateway.Api.Services;

/// <summary>Local observations with separate SQL activity, never an estimated provider headroom calculation.</summary>
public sealed class ProviderUsageDetailsService
{
    private static readonly TimeSpan HeaderFreshness = TimeSpan.FromMinutes(5);
    private readonly ProviderAccountUsageSources _sources;
    private readonly ICronStore _cronStore;
    private readonly TimeProvider _clock;

    /// <summary>Creates the projection over the provider usage sources and the scheduled-run store.</summary>
    /// <param name="sources">The provider account usage router.</param>
    /// <param name="cronStore">The scheduled-run activity store.</param>
    /// <param name="timeProvider">The clock; the system clock when <c>null</c>.</param>
    public ProviderUsageDetailsService(ProviderAccountUsageSources sources, ICronStore cronStore, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(cronStore);
        _sources = sources;
        _cronStore = cronStore;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Returns a bounded allowlisted projection for <paramref name="instance"/>, or for the default
    /// instance when none is named. The provider reads one stable credential generation, so
    /// old-account facts never cross a credential rotation.
    /// </summary>
    /// <exception cref="ArgumentException">The activity interval is empty or inverted.</exception>
    public async Task<ProviderUsageDetails> ReadAsync(string? instance = null, DateTimeOffset? startUtc = null,
        DateTimeOffset? endUtc = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow().ToUniversalTime();
        var end = (endUtc ?? now).ToUniversalTime();
        var start = startUtc?.ToUniversalTime() ?? (end.Ticks < TimeSpan.TicksPerDay ? DateTimeOffset.MinValue : end.AddDays(-1));
        if (start > end || (start == end && (startUtc.HasValue || endUtc.HasValue)))
            throw new ArgumentException("Invalid activity interval.");
        ScheduledUsageDetails scheduled;
        try
        {
            var activity = await _cronStore.GetRunActivityAsync(new() { StartInclusive = start, EndExclusive = end, TopJobLimit = 10 }, cancellationToken).ConfigureAwait(false);
            scheduled = new()
            {
                State = "available", ObservedAtUtc = now,
                IsPartial = activity.WindowTruncatedByNow || activity.WindowTruncatedByRetention ||
                    activity.Totals.MeasuredRunCount < activity.Totals.RunCount || activity.Totals.RunningRunCount > 0 || activity.Totals.UnfinalizedRunCount > 0 ||
                    activity.Totals.PromptTokenRunCount < activity.Totals.RunCount || activity.Totals.CompletionTokenRunCount < activity.Totals.RunCount ||
                    activity.Totals.TurnRunCount < activity.Totals.RunCount || activity.Totals.ToolCallRunCount < activity.Totals.RunCount ||
                    activity.Totals.DurationRunCount < activity.Totals.RunCount,
                Data = new(activity.RequestedStartInclusiveUtc, activity.RequestedEndExclusiveUtc, activity.EffectiveStartInclusiveUtc,
                    activity.EffectiveEndExclusiveUtc, activity.WindowTruncatedByRetention, activity.WindowTruncatedByNow,
                    activity.Totals, activity.TopJobs.Take(10).Select(x => new ScheduledUsageJob(x.JobId.Value, x.Totals)).ToImmutableArray())
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // Store capabilities, overflow, SQLite diagnostics and paths never escape this boundary.
            scheduled = new() { ObservedAtUtc = now };
        }
        cancellationToken.ThrowIfCancellationRequested();
        // Resolve account/header attribution after the only await, including sanitized store failures.
        // Sample local freshness now rather than before a potentially slow SQL read.
        return ReadLocal(instance, _clock.GetUtcNow().ToUniversalTime(), cancellationToken) with { Scheduled = scheduled };
    }

    private ProviderUsageDetails ReadLocal(string? instance, DateTimeOffset now, CancellationToken ct)
    {
        var snapshot = _sources.Snapshot();
        var (source, resolved) = snapshot.Resolve(instance);
        var usage = source.ReadUsage(resolved, ct);
        var details = new ProviderUsageDetails
        {
            DefaultInstance = snapshot.DefaultInstance,
            AvailableInstances = [.. snapshot.Instances],
            LegacyUnattributedHeaderResponses = _sources.LegacyUnattributedObservations,
        };
        if (usage is null) return details;

        var account = usage.Quota;
        return details with
        {
            Instance = usage.Instance,
            Account = new()
            {
                State = account.LastSuccessAtUtc is null ? "unavailable" : account.IsStale ? "stale" : "fresh",
                Snapshots = account.Snapshots.ToImmutableArray(), LastSuccessAtUtc = account.LastSuccessAtUtc,
                LastAttemptAtUtc = account.LastAttemptAtUtc, NextRefreshAtUtc = account.NextRefreshAtUtc, AttemptState = account.AttemptState,
                RefreshState = account.RefreshState, Reason = account.Reason
            },
            Headers = usage.Headers.Select(h => ProjectHeader(h, now)).ToImmutableArray(),
        };
    }

    private static HeaderUsageDetails ProjectHeader(ProviderHeaderQuotaObservation observation, DateTimeOffset now) => new()
    {
        QuotaId = observation.QuotaId, CountUnit = observation.CountUnit, State = now - observation.ObservedAt >= HeaderFreshness ? "stale" : "fresh",
        ObservedAtUtc = observation.ObservedAt.ToUniversalTime(), Entitlement = observation.Entitlement,
        RemainingPercent = observation.RemainingPercent, TotalRemainingCount = observation.TotalRemainingCount,
        OverageCount = observation.OverageCount, OveragePermitted = observation.OveragePermitted,
        ResetAtUtc = observation.ResetAt?.ToUniversalTime(), IsUnlimited = observation.IsUnlimited
    };
}
