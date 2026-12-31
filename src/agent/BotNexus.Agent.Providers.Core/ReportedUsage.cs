namespace BotNexus.Accounting;

/// <summary>
/// Provider counters before billing normalization. Null means unreported, not measured zero.
/// Reasoning is part of output; TotalTokens is never reconstructed from the other counters.
/// </summary>
public sealed record ReportedUsage(
    bool InputIncludesCache,
    int? Input = null,
    int? Output = null,
    int? CacheRead = null,
    int? CacheWrite = null,
    int? Reasoning = null,
    int? TotalTokens = null)
{
    /// <summary>Overlay a cumulative snapshot, never summing repeated samples or mixing conventions.</summary>
    internal ReportedUsage MergeOver(ReportedUsage? prior) =>
        prior is null || prior.InputIncludesCache != InputIncludesCache || ReferenceEquals(prior, this) ? this : this with
        {
            Input = Input ?? prior.Input,
            Output = Output ?? prior.Output,
            CacheRead = CacheRead ?? prior.CacheRead,
            CacheWrite = CacheWrite ?? prior.CacheWrite,
            Reasoning = Reasoning ?? prior.Reasoning,
            TotalTokens = TotalTokens ?? prior.TotalTokens
        };

    /// <summary>Known prompt tokens, adding disjoint cache buckets only. Overflow is unknown.</summary>
    public int? PromptTokens
    {
        get
        {
            if (Input is not >= 0) return null;
            if (InputIncludesCache) return Input;
            if (CacheRead < 0 || CacheWrite < 0) return null;
            var prompt = (long)Input.Value + (CacheRead ?? 0) + (CacheWrite ?? 0);
            return prompt <= int.MaxValue ? (int)prompt : null;
        }
    }
}
