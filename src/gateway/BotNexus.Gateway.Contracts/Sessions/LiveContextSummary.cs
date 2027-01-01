namespace BotNexus.Gateway.Abstractions.Sessions;

/// <summary>
/// Produces a compaction summary inside the session's live provider context (same system prompt,
/// tools, native message history and model) so the provider can reuse the session's prompt cache.
/// </summary>
public interface ILiveContextSummarySource
{
    /// <summary>
    /// Appends <paramref name="instruction"/> as the final user message of the live context and
    /// requests the summary from the session's own model.
    /// </summary>
    /// <param name="instruction">The summary instruction, including required sections and any prior summary.</param>
    /// <param name="options">The resolved compaction policy for this operation (timeouts and summary budget).</param>
    /// <param name="cancellationToken">Caller cancellation; it propagates rather than producing a fallback result.</param>
    /// <returns>The summary, or the reason the live context could not produce one.</returns>
    Task<LiveContextSummaryResult> SummarizeAsync(
        string instruction,
        CompactionOptions options,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether the live context carries every listed tool result, so a summary of it covers the
    /// stored entries being folded (a resumed agent may hold a projection without them).
    /// </summary>
    /// <param name="toolCallIds">Tool-call identifiers of the stored tool results being folded.</param>
    /// <returns><see langword="true"/> when every identifier has a tool result in the live context.</returns>
    bool ContainsToolResults(IReadOnlyCollection<string> toolCallIds);
}

/// <summary>Outcome of a live-context summary request.</summary>
public enum LiveContextSummaryStatus
{
    /// <summary>The live context produced a non-empty summary.</summary>
    Completed,

    /// <summary>The live context cannot be used, for example because it does not fit the model window.</summary>
    Unavailable,

    /// <summary>The request was attempted but timed out, failed or returned no usable text.</summary>
    Failed
}

/// <summary>Provider-reported token usage of one compaction summary call.</summary>
/// <param name="InputTokens">Uncached input tokens.</param>
/// <param name="CacheReadTokens">Input tokens served from the provider prompt cache.</param>
/// <param name="CacheWriteTokens">Input tokens written to the provider prompt cache.</param>
/// <param name="OutputTokens">Generated output tokens.</param>
public sealed record CompactionSummaryUsage(int InputTokens, int CacheReadTokens, int CacheWriteTokens, int OutputTokens);

/// <summary>Result of <see cref="ILiveContextSummarySource.SummarizeAsync"/>.</summary>
/// <param name="Status">Whether a summary was produced.</param>
/// <param name="Summary">The summary text; empty unless <see cref="LiveContextSummaryStatus.Completed"/>.</param>
/// <param name="ModelId">The model that served the request, when one was called.</param>
/// <param name="Usage">Provider-reported usage, when one was called.</param>
/// <param name="Reason">Diagnostic reason for an unavailable or failed result.</param>
public sealed record LiveContextSummaryResult(
    LiveContextSummaryStatus Status,
    string Summary,
    string? ModelId,
    CompactionSummaryUsage? Usage,
    string? Reason)
{
    /// <summary>Creates a result for a live context that cannot be used.</summary>
    /// <param name="reason">Why the live context is unavailable.</param>
    /// <returns>An unavailable result.</returns>
    public static LiveContextSummaryResult Unavailable(string reason)
        => new(LiveContextSummaryStatus.Unavailable, string.Empty, null, null, reason);
}
