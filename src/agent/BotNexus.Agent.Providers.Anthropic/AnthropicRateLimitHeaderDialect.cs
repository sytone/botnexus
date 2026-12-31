using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>
/// Anthropic's <c>anthropic-ratelimit-*</c> headers. Unlike the conventional names they report
/// separate input- and output-token budgets, and state resets as RFC 3339 instants.
/// </summary>
public sealed class AnthropicRateLimitHeaderDialect : IRateLimitHeaderDialect
{
    private static readonly RateLimitHeaderNames HeaderNames = new()
    {
        RequestsLimit = "anthropic-ratelimit-requests-limit",
        RequestsRemaining = "anthropic-ratelimit-requests-remaining",
        RequestsReset = "anthropic-ratelimit-requests-reset",
        InputTokensLimit = "anthropic-ratelimit-input-tokens-limit",
        InputTokensRemaining = "anthropic-ratelimit-input-tokens-remaining",
        InputTokensReset = "anthropic-ratelimit-input-tokens-reset",
        OutputTokensLimit = "anthropic-ratelimit-output-tokens-limit",
        OutputTokensRemaining = "anthropic-ratelimit-output-tokens-remaining",
        OutputTokensReset = "anthropic-ratelimit-output-tokens-reset",
        TokensLimit = "anthropic-ratelimit-tokens-limit",
        TokensRemaining = "anthropic-ratelimit-tokens-remaining",
        TokensReset = "anthropic-ratelimit-tokens-reset",
    };

    /// <inheritdoc />
    public int Precedence => 0;

    /// <inheritdoc />
    public RateLimitHeaderNames Names => HeaderNames;
}
