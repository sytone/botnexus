using System.Text.Json;
using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Skills;

/// <summary>Resolves Skills configuration while keeping named-agent semantics explicit.</summary>
public static class SkillsConfigResolver
{
    /// <summary>
    /// Uses named-agent settings as authored, inherits omitted filesystem permissions from
    /// agent defaults, and combines security acknowledgements from both scopes.
    /// </summary>
    public static SkillsConfig? Resolve(AgentDescriptor descriptor)
    {
        var named = Bind(descriptor.Skills);
        var defaults = Bind(descriptor.DefaultSkills);
        if (named is null && defaults is null)
            return null;

        var source = named ?? defaults ?? new SkillsConfig();
        return new SkillsConfig
        {
            Enabled = ResolvePermission(descriptor, "enabled", defaults?.Enabled ?? true),
            ProtectionsEnabled = ResolvePermission(descriptor, "protectionsEnabled", defaults?.ProtectionsEnabled ?? false),
            AllowSymlinkedSkills = ResolvePermission(descriptor, "allowSymlinkedSkills", defaults?.AllowSymlinkedSkills ?? false),
            AutoLoad = source.AutoLoad,
            Disabled = source.Disabled,
            Allowed = source.Allowed,
            MaxLoadedSkills = source.MaxLoadedSkills,
            MaxSkillContentChars = source.MaxSkillContentChars,
            TrustMode = source.TrustMode,
            AllowSkillCreation = ResolvePermission(descriptor, "allowSkillCreation", defaults?.AllowSkillCreation ?? true),
            AllowSkillDeletion = ResolvePermission(descriptor, "allowSkillDeletion", defaults?.AllowSkillDeletion ?? true),
            AllowSharedSkillManagement = ResolvePermission(descriptor, "allowSharedSkillManagement",
                defaults?.AllowSharedSkillManagement ?? new SkillsConfig().AllowSharedSkillManagement),
            SecurityAcknowledgements = Combine(defaults?.SecurityAcknowledgements, source.SecurityAcknowledgements)
        };
    }

    private static bool ResolvePermission(AgentDescriptor descriptor, string propertyName, bool defaultValue)
    {
        if (TryReadPermission(descriptor.Skills, propertyName, out var namedValue))
            return namedValue;
        if (TryReadPermission(descriptor.DefaultSkills, propertyName, out var inheritedValue))
            return inheritedValue;
        return defaultValue;
    }

    private static bool TryReadPermission(
        JsonElement? scope,
        string propertyName,
        out bool value)
    {
        value = default;
        if (scope is not { ValueKind: JsonValueKind.Object } settings)
            return false;

        // Match case-insensitive typed binding: the last authored boolean wins.
        var found = false;
        foreach (var property in settings.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = property.Value.GetBoolean();
                found = true;
            }
        }

        return found;
    }

    internal static SkillsConfig? Bind(JsonElement? element)
        => element is null or { ValueKind: JsonValueKind.Null } ? null
            : JsonSerializer.Deserialize<SkillsConfig>(element.Value.GetRawText(), SkillsJson.Options)
                ?? throw new JsonException("Core skills settings must be an object.");

    private static List<Security.SkillSecurityAcknowledgement>? Combine(
        IReadOnlyList<Security.SkillSecurityAcknowledgement>? defaults,
        IReadOnlyList<Security.SkillSecurityAcknowledgement>? named)
    {
        if (defaults is not { Count: > 0 } && named is not { Count: > 0 })
            return null;
        return [.. defaults ?? [], .. named ?? []];
    }
}
