using System.Globalization;
using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Gateway.Providers;

/// <summary>
/// Reads rate-limit headroom from provider response headers into a
/// <see cref="ProviderRateLimitSnapshot"/>, using every provider's
/// <see cref="IRateLimitHeaderDialect"/> followed by the conventional <c>x-ratelimit-*</c> names.
/// </summary>
/// <remarks>
/// The candidate header names for each field are resolved once at construction, so parsing on the
/// request path does no dialect lookups. Every dialect is tried for every provider: a host that
/// reports another vendor's dialect is still read, and the first header present with a parseable
/// value wins.
/// </remarks>
public sealed class RateLimitHeaderReader
{
    private readonly string[] _requestsLimit;
    private readonly string[] _requestsRemaining;
    private readonly string[] _requestsReset;
    private readonly string[] _inputTokensLimit;
    private readonly string[] _inputTokensRemaining;
    private readonly string[] _inputTokensReset;
    private readonly string[] _outputTokensLimit;
    private readonly string[] _outputTokensRemaining;
    private readonly string[] _outputTokensReset;
    private readonly string[] _tokensLimit;
    private readonly string[] _tokensRemaining;
    private readonly string[] _tokensReset;

    /// <summary>Creates the reader over every registered dialect.</summary>
    /// <param name="dialects">Provider dialects; read in ascending precedence before the conventional names.</param>
    public RateLimitHeaderReader(IEnumerable<IRateLimitHeaderDialect> dialects)
    {
        ArgumentNullException.ThrowIfNull(dialects);
        RateLimitHeaderNames[] names =
        [
            .. dialects
                .OrderBy(dialect => dialect.Precedence)
                .ThenBy(dialect => dialect.GetType().FullName, StringComparer.Ordinal)
                .Select(dialect => dialect.Names),
            RateLimitHeaderNames.Conventional,
        ];

        _requestsLimit = Collect(names, n => n.RequestsLimit);
        _requestsRemaining = Collect(names, n => n.RequestsRemaining);
        _requestsReset = Collect(names, n => n.RequestsReset);
        _inputTokensLimit = Collect(names, n => n.InputTokensLimit);
        _inputTokensRemaining = Collect(names, n => n.InputTokensRemaining);
        _inputTokensReset = Collect(names, n => n.InputTokensReset);
        _outputTokensLimit = Collect(names, n => n.OutputTokensLimit);
        _outputTokensRemaining = Collect(names, n => n.OutputTokensRemaining);
        _outputTokensReset = Collect(names, n => n.OutputTokensReset);
        _tokensLimit = Collect(names, n => n.TokensLimit);
        _tokensRemaining = Collect(names, n => n.TokensRemaining);
        _tokensReset = Collect(names, n => n.TokensReset);
    }

    /// <summary>
    /// Parses rate-limit headers into a snapshot.
    /// </summary>
    /// <param name="provider">Canonical provider id.</param>
    /// <param name="response">The response whose headers to read.</param>
    /// <param name="nowUtc">Reference instant for duration-style resets.</param>
    /// <returns>A snapshot; every field null when the provider reported nothing.</returns>
    public ProviderRateLimitSnapshot Parse(string provider, HttpResponseMessage response, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(response);
        var headers = response.Headers;

        return new ProviderRateLimitSnapshot(
            Provider: provider,
            RequestsLimit: Number(headers, _requestsLimit),
            RequestsRemaining: Number(headers, _requestsRemaining),
            RequestsResetUtc: Reset(headers, _requestsReset, nowUtc),
            InputTokensLimit: Number(headers, _inputTokensLimit),
            InputTokensRemaining: Number(headers, _inputTokensRemaining),
            InputTokensResetUtc: Reset(headers, _inputTokensReset, nowUtc),
            OutputTokensLimit: Number(headers, _outputTokensLimit),
            OutputTokensRemaining: Number(headers, _outputTokensRemaining),
            OutputTokensResetUtc: Reset(headers, _outputTokensReset, nowUtc),
            TokensLimit: Number(headers, _tokensLimit),
            TokensRemaining: Number(headers, _tokensRemaining),
            TokensResetUtc: Reset(headers, _tokensReset, nowUtc),
            ObservedAtUtc: nowUtc);
    }

    /// <summary>
    /// Parses a reset value that may be an instant or a duration.
    /// </summary>
    /// <remarks>
    /// Some providers state resets as RFC 3339 instants and others as Go-style durations ("6m0s",
    /// "1s"), which is why this accepts both rather than assuming a timestamp.
    /// </remarks>
    /// <param name="raw">Raw header value.</param>
    /// <param name="nowUtc">Reference instant, for the duration form.</param>
    /// <returns>The absolute reset instant, or null.</returns>
    internal static DateTimeOffset? ParseReset(string? raw, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        raw = raw.Trim();

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var instant))
            return instant;

        // Go-style duration: "1s", "6m0s", "1h2m3s", "150ms". Every component must
        // carry a supported unit; accepting only the recognized prefix would turn malformed
        // provider evidence into a plausible but incorrect reset instant.
        try
        {
            var total = TimeSpan.Zero;
            var seen = false;
            var i = 0;
            while (i < raw.Length)
            {
                var start = i;
                while (i < raw.Length && (char.IsDigit(raw[i]) || raw[i] == '.')) i++;
                if (i == start) return null;
                if (!double.TryParse(raw[start..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !double.IsFinite(value) || value < 0)
                {
                    return null;
                }

                var unitStart = i;
                while (i < raw.Length && !char.IsDigit(raw[i]) && raw[i] != '.') i++;
                var unit = raw[unitStart..i];

                var component = unit switch
                {
                    "ms" => TimeSpan.FromMilliseconds(value),
                    "s" => TimeSpan.FromSeconds(value),
                    "m" => TimeSpan.FromMinutes(value),
                    "h" => TimeSpan.FromHours(value),
                    _ => (TimeSpan?)null,
                };
                if (component is null) return null;

                total += component.Value;
                seen = true;
            }

            return seen ? nowUtc + total : null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static string[] Collect(RateLimitHeaderNames[] names, Func<RateLimitHeaderNames, string?> field) =>
        [.. names.Select(field).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    private static long? Number(System.Net.Http.Headers.HttpResponseHeaders headers, string[] names)
    {
        foreach (var name in names)
        {
            if (headers.TryGetValues(name, out var values) &&
                long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static DateTimeOffset? Reset(System.Net.Http.Headers.HttpResponseHeaders headers, string[] names, DateTimeOffset nowUtc)
    {
        foreach (var name in names)
        {
            if (headers.TryGetValues(name, out var values) && ParseReset(values.FirstOrDefault(), nowUtc) is { } reset)
                return reset;
        }

        return null;
    }
}
