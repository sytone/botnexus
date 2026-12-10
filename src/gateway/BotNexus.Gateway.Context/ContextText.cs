namespace BotNexus.Gateway.Context;

/// <summary>
/// Represents prompt text.
/// </summary>
public static class ContextText
{
    /// <summary>Resolves an explicit section override while preserving the caller's fallback when it is absent.</summary>
    public static IReadOnlyList<string> ResolveOverride(string? overrideValue, IReadOnlyList<string> fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        var section = NormalizeStructuredSection(overrideValue);
        return string.IsNullOrWhiteSpace(section) ? fallback : [section, ""];
    }

    /// <summary>
    /// Executes normalize structured section.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The normalize structured section result.</returns>
    public static string NormalizeStructuredSection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n').Select(static line => line.TrimEnd());
        return string.Join("\n", lines).Trim();
    }

    /// <summary>
    /// Executes normalize capability ids.
    /// </summary>
    /// <param name="capabilities">The capabilities.</param>
    /// <returns>The normalize capability ids result.</returns>
    public static IReadOnlyList<string> NormalizeCapabilityIds(IEnumerable<string> capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);

        return capabilities
            .Select(capability => capability.Trim().ToLowerInvariant())
            .Where(static capability => capability.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static capability => capability, StringComparer.Ordinal)
            .ToList();
    }
}
