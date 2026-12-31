using System.Text.Json;
using BotNexus.Accounting;
using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>Read cumulative wire snapshots before cost adjustments. Missing fields retain earlier measurements.</summary>
public static class WireUsage
{
    public static ReportedUsage Completions(this JsonElement element, ReportedUsage? prior) =>
        Inclusive(element, prior, "prompt_tokens", "completion_tokens", "prompt_tokens_details", "completion_tokens_details");

    internal static ReportedUsage Responses(this JsonElement element) =>
        Inclusive(element, null, "input_tokens", "output_tokens", "input_tokens_details", "output_tokens_details");

    private static ReportedUsage Inclusive(JsonElement element, ReportedUsage? prior, string input, string output,
        string inputDetails, string outputDetails) => new(true,
            Counter(element, input) ?? prior?.Input,
            Counter(element, output) ?? prior?.Output,
            Detail(element, inputDetails, "cached_tokens") ?? prior?.CacheRead,
            Detail(element, inputDetails, "cache_write_tokens") ?? prior?.CacheWrite,
            Detail(element, outputDetails, "reasoning_tokens") ?? prior?.Reasoning,
            Counter(element, "total_tokens") ?? prior?.TotalTokens);

    /// <summary>Messages input excludes cache reads and creation. Billing is finalized by the transport.</summary>
    public static Usage Messages(this JsonElement element, Usage usage)
    {
        if (element.ValueKind != JsonValueKind.Object) return usage;
        var prior = usage.Reported;
        var reported = new ReportedUsage(false,
            Counter(element, "input_tokens") ?? prior?.Input,
            Counter(element, "output_tokens") ?? prior?.Output,
            Counter(element, "cache_read_input_tokens") ?? prior?.CacheRead,
            Counter(element, "cache_creation_input_tokens") ?? prior?.CacheWrite,
            Detail(element, "output_tokens_details", "reasoning_tokens") ?? prior?.Reasoning,
            Counter(element, "total_tokens") ?? prior?.TotalTokens);
        return usage with
        {
            Reported = reported,
            Input = reported.Input ?? usage.Input,
            Output = reported.Output ?? usage.Output,
            CacheRead = reported.CacheRead ?? usage.CacheRead,
            CacheWrite = reported.CacheWrite ?? usage.CacheWrite
        };
    }

    private static int? Detail(JsonElement element, string group, string field) =>
        element.TryGetProperty(group, out var details) ? Counter(details, field) : null;

    private static int? Counter(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0 ? count : null;
}
