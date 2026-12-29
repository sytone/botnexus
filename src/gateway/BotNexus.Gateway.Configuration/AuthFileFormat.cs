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
    /// Reads every entry in document order. Entry names are case-insensitive and a later entry under any
    /// casing replaces an earlier one, so signing in again under another casing replaces the entry instead
    /// of shadowing it. An entry whose value is JSON <c>null</c> holds no sign-in and removes any earlier
    /// entry of that name, so a hand-edited placeholder neither reaches a reader nor makes the whole file
    /// unreadable, which would cost every other sign-in.
    /// </summary>
    /// <param name="json">The file content.</param>
    /// <returns>The entries; empty when the document is JSON <c>null</c>.</returns>
    /// <exception cref="JsonException">The content is not a valid auth file.</exception>
    public static Dictionary<string, AuthFileEntry> Parse(string json)
    {
        var entries = new Dictionary<string, AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Null)
            return entries;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("An auth file must be a JSON object of named entries.");

        // Applied property by property, because a name repeated with the same spelling around a
        // casing variant would otherwise collapse before the case-insensitive rules see the order.
        foreach (var property in root.EnumerateObject())
        {
            var entry = property.Value.Deserialize<AuthFileEntry>(Options);
            if (entry is null)
                entries.Remove(property.Name);
            else
                entries[property.Name] = entry;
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
