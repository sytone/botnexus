namespace BotNexus.Agent.Providers.Core.RateLimits;

/// <summary>
/// A provider's vendor-specific rate-limit response headers. The host reads every dialect, in
/// ascending <see cref="Precedence"/>, before falling back to the conventional
/// <c>x-ratelimit-*</c> names in <see cref="RateLimitHeaderNames.Conventional"/>; the first header
/// present with a parseable value wins for each field.
/// </summary>
public interface IRateLimitHeaderDialect : IProviderContract
{
    /// <summary>
    /// Read order among dialects; lower is read first. Dialects with equal precedence are read in
    /// ordinal order of their type's full name.
    /// </summary>
    int Precedence { get; }

    /// <summary>The header names this dialect reports; <c>null</c> for a field it does not report.</summary>
    RateLimitHeaderNames Names { get; }
}
