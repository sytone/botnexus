using System.Globalization;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.AccountUsage;

namespace BotNexus.Agent.Providers.Copilot.Discovery;

/// <summary>Bounded allow-listed parser independent of the legacy CLI discovery model.</summary>
public static class CopilotAccountQuotaParser
{
    /// <summary>Projects only known dimensions and finite valid fields; ignores raw private profile fields.</summary>
    public static IReadOnlyList<ProviderQuotaSnapshot> Parse(this JsonElement root, DateTimeOffset observedAtUtc)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("quota_snapshots", out var snapshots) || snapshots.ValueKind != JsonValueKind.Object)
            return [];
        string? reset = null;
        if (root.TryGetProperty("quota_reset_date", out var date) && date.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            reset = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var result = new List<ProviderQuotaSnapshot>(3);
        foreach (var dimension in new[] { "chat", "completions", "premium_interactions" })
        {
            if (!snapshots.TryGetProperty(dimension, out var item) || item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("quota_id", out var id) && (id.ValueKind != JsonValueKind.String || id.GetString() != dimension)) continue;
            result.Add(new ProviderQuotaSnapshot
            {
                QuotaId = dimension,
                Entitlement = Number(item, "entitlement"), Remaining = Number(item, "quota_remaining"),
                PercentRemaining = Number(item, "percent_remaining", 100), OverageCount = Number(item, "overage_count"),
                OveragePermitted = Boolean(item, "overage_permitted"), IsUnlimited = Boolean(item, "unlimited"),
                ResetDate = reset, ObservedAtUtc = observedAtUtc
            });
        }
        return result.AsReadOnly();
    }

    private static decimal? Number(JsonElement item, string name, decimal maximum = decimal.MaxValue) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) &&
        number >= 0 && number <= maximum ? number : null;
    private static bool? Boolean(JsonElement item, string name) => item.TryGetProperty(name, out var value) ?
        value.ValueKind == JsonValueKind.True ? true : value.ValueKind == JsonValueKind.False ? false : null : null;
}
