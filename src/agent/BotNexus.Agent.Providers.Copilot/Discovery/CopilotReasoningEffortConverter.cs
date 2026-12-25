using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotNexus.Agent.Providers.Copilot.Discovery;

/// <summary>Preserves absent/null versus explicit false/empty advertised effort without guessing values.</summary>
public sealed class CopilotReasoningEffortConverter : JsonConverter<IReadOnlyList<string>>
{
    /// <inheritdoc/>
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.False)
            return [];
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Copilot reasoning capability is incompatible.");
        var values = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String || values.Count >= 16)
                throw new JsonException("Copilot reasoning capability is incompatible.");
            var value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value) || value.Length > 512)
                throw new JsonException("Copilot reasoning capability is incompatible.");
            values.Add(value);
        }
        if (reader.TokenType != JsonTokenType.EndArray)
            throw new JsonException("Copilot reasoning capability is incompatible.");
        return values.ToArray();
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var effort in value)
            writer.WriteStringValue(effort);
        writer.WriteEndArray();
    }
}
