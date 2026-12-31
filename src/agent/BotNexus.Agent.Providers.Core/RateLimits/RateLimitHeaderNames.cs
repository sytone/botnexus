namespace BotNexus.Agent.Providers.Core.RateLimits;

/// <summary>
/// Response header names that carry one rate-limit dialect's limit, remaining and reset values for
/// each budget. A <c>null</c> name means the dialect does not report that field. Reset headers may
/// carry either an absolute instant or a duration.
/// </summary>
public sealed record RateLimitHeaderNames
{
    /// <summary>
    /// The conventional <c>x-ratelimit-*</c> names used by many OpenAI-compatible APIs. Always read
    /// after every provider dialect.
    /// </summary>
    public static RateLimitHeaderNames Conventional { get; } = new()
    {
        RequestsLimit = "x-ratelimit-limit-requests",
        RequestsRemaining = "x-ratelimit-remaining-requests",
        RequestsReset = "x-ratelimit-reset-requests",
        TokensLimit = "x-ratelimit-limit-tokens",
        TokensRemaining = "x-ratelimit-remaining-tokens",
        TokensReset = "x-ratelimit-reset-tokens",
    };

    /// <summary>Header carrying the request-count limit.</summary>
    public string? RequestsLimit { get; init; }

    /// <summary>Header carrying the requests remaining in the window.</summary>
    public string? RequestsRemaining { get; init; }

    /// <summary>Header carrying when the request budget resets.</summary>
    public string? RequestsReset { get; init; }

    /// <summary>Header carrying the input-token limit.</summary>
    public string? InputTokensLimit { get; init; }

    /// <summary>Header carrying the input tokens remaining in the window.</summary>
    public string? InputTokensRemaining { get; init; }

    /// <summary>Header carrying when the input-token budget resets.</summary>
    public string? InputTokensReset { get; init; }

    /// <summary>Header carrying the output-token limit.</summary>
    public string? OutputTokensLimit { get; init; }

    /// <summary>Header carrying the output tokens remaining in the window.</summary>
    public string? OutputTokensRemaining { get; init; }

    /// <summary>Header carrying when the output-token budget resets.</summary>
    public string? OutputTokensReset { get; init; }

    /// <summary>Header carrying the combined token limit.</summary>
    public string? TokensLimit { get; init; }

    /// <summary>Header carrying the combined tokens remaining in the window.</summary>
    public string? TokensRemaining { get; init; }

    /// <summary>Header carrying when the combined token budget resets.</summary>
    public string? TokensReset { get; init; }
}
