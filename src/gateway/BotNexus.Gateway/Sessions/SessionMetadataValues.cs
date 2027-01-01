using System.Globalization;
using System.Text.Json;

namespace BotNexus.Gateway.Sessions;

/// <summary>
/// Reads typed values from session metadata whether the session was created in memory or reloaded
/// from SQLite.
/// </summary>
/// <remarks>
/// The SQLite store deserialises metadata as <c>Dictionary&lt;string, object?&gt;</c>, so a value
/// written as an <see cref="int"/> comes back as a <see cref="JsonElement"/> (#5320). A reader that
/// only matches CLR primitives silently loses the value after a reload.
/// </remarks>
internal static class SessionMetadataValues
{
    /// <summary>
    /// Reads an <see cref="int"/> from a metadata value stored as an integer, a numeric string, or a
    /// <see cref="JsonElement"/> number or string. Fractional and out-of-range values are rejected.
    /// </summary>
    public static bool TryReadInt32(object? raw, out int value)
    {
        long candidate;
        switch (raw)
        {
            case int i:
                value = i;
                return true;
            case long l:
                candidate = l;
                break;
            case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                candidate = parsed;
                break;
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var number):
                candidate = number;
                break;
            case JsonElement { ValueKind: JsonValueKind.String } element
                when long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedElement):
                candidate = parsedElement;
                break;
            default:
                value = 0;
                return false;
        }

        if (candidate is < int.MinValue or > int.MaxValue)
        {
            value = 0;
            return false;
        }

        value = (int)candidate;
        return true;
    }
}
