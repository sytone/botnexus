using System.Text.Json;
using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Skills;

/// <summary>Shared case-insensitive JSON policy for core skill settings and request bodies.</summary>
public static class SkillsJson
{
    /// <summary>Names the native configuration scope in operator-facing policy refusals.</summary>
    public const string ConfigSourceDescription = "agent descriptor skills (agents.<id>.skills / agents.defaults.skills)";

    /// <summary>Reads camelCase operator settings without silently retaining constructor defaults.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Keeps persisted skill metadata readable while using the same binding policy.</summary>
    public static readonly JsonSerializerOptions IndentedOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    /// <summary>Binds optional user input; malformed input is reported as an absent binding.</summary>
    public static T? Bind<T>(JsonElement element) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(element.GetRawText(), Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Binds authored named-agent settings without merging server defaults.</summary>
    public static T? Bind<T>(AgentDescriptor descriptor) where T : class
        => descriptor.Skills is { ValueKind: JsonValueKind.Object } settings ? Bind<T>(settings) : null;
}
