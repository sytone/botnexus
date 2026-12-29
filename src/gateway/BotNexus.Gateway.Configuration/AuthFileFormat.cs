using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// The one on-disk format of <c>auth.json</c>. The gateway's token refresh and the CLI's sign-in both
/// rewrite the whole file, so they share the entry type and these options: a field one writer models
/// and the other does not would otherwise be dropped whenever the other rewrites the file, losing a
/// sign-in's authority binding.
/// </summary>
public static class AuthFileFormat
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Reads every entry. Entry names are case-insensitive and a later casing-only duplicate wins, so
    /// signing in again under another casing replaces the entry instead of shadowing it. An entry whose
    /// value is JSON <c>null</c> holds no sign-in and is dropped, so a hand-edited placeholder neither
    /// reaches a reader nor makes the whole file unreadable, which would cost every other sign-in.
    /// </summary>
    /// <param name="json">The file content.</param>
    /// <returns>The entries; empty when the document is JSON <c>null</c>.</returns>
    /// <exception cref="JsonException">The content is not a valid auth file.</exception>
    public static Dictionary<string, AuthFileEntry> Parse(string json)
    {
        var parsed = JsonSerializer.Deserialize<Dictionary<string, AuthFileEntry>>(json, Options);
        var entries = new Dictionary<string, AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in parsed ?? [])
        {
            // The non-nullable annotation is not enforced when deserializing.
            if (entry is null)
                entries.Remove(name);
            else
                entries[name] = entry;
        }
        return entries;
    }

    /// <summary>Renders <paramref name="entries"/> as the complete file content.</summary>
    /// <param name="entries">Every entry the file is to hold.</param>
    public static string Serialize(IReadOnlyDictionary<string, AuthFileEntry> entries)
        => JsonSerializer.Serialize(entries, Options);

    /// <summary>True when both entries persist as the same content.</summary>
    internal static bool SameContent(AuthFileEntry left, AuthFileEntry right)
        => string.Equals(JsonSerializer.Serialize(left, Options), JsonSerializer.Serialize(right, Options), StringComparison.Ordinal);
}
