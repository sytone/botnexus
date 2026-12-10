using System.Text.Json.Nodes;

namespace BotNexus.Gateway.Configuration;

/// <summary>Upgrades the retired skills extension's settings without losing authored JSON.</summary>
public static class CoreSkillsMigration
{
    /// <summary>The retired extension identity, used only to consume upgrade input.</summary>
    public const string LegacyExtensionId = "botnexus-skills";

    /// <summary>
    /// Moves defaults and named-agent settings into <c>skills</c>. Canonical properties, including
    /// explicit nulls, win. Invalid or ambiguous input rejects the entire migration unchanged.
    /// </summary>
    public static bool Apply(ConfigDocument document, bool legacyExtensionDisabled = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        var candidate = document.Root.DeepClone().AsObject();
        var legacyMigration = LegacyGatewayExtensionsMigration.Apply(new ConfigDocument(candidate));
        if (!legacyMigration.Succeeded)
            throw new InvalidOperationException(string.Join(" ", legacyMigration.Errors));
        var changed = false;
        var loaderDisabled = Find(candidate, "gateway")?.Value is JsonObject gateway
            && Find(gateway, "extensionLoader")?.Value is JsonObject loader
            && Find(loader, "enabled")?.Value is JsonValue enabled && enabled.TryGetValue<bool>(out var loaderEnabled)
            && !loaderEnabled;
        legacyExtensionDisabled |= loaderDisabled;
        if (Find(candidate, "agents")?.Value is JsonObject agents)
        {
            foreach (var (id, value) in agents.ToArray())
            {
                if (value is not JsonObject agent ||
                    Find(agent, "extensions")?.Value is not JsonObject extensions ||
                    Find(extensions, LegacyExtensionId) is not { } legacy)
                    continue;

                var canonical = Find(agent, "skills");
                if (legacy.Value is not null && legacy.Value is not JsonObject)
                    throw new InvalidOperationException($"agents.{id}.extensions.{LegacyExtensionId} must be an object or null.");
                if (canonical is { Value: not null } && canonical.Value.Value is not JsonObject)
                    throw new InvalidOperationException($"agents.{id}.skills must be an object or null.");

                if (canonical is null)
                {
                    // The old projection stripped null extension entries. Keep its meaning:
                    // an omitted named block inherits defaults, rather than enabling new permissions.
                    if (legacy.Value is JsonObject settings)
                    {
                        var migratedSettings = settings.DeepClone().AsObject();
                        if (legacyExtensionDisabled)
                        {
                            foreach (var key in migratedSettings.Select(pair => pair.Key)
                                         .Where(key => key.Equals("enabled", StringComparison.OrdinalIgnoreCase)).ToArray())
                                migratedSettings.Remove(key);
                            migratedSettings["enabled"] = false;
                        }
                        agent["skills"] = migratedSettings;
                    }
                }
                else if (canonical.Value.Value is JsonObject destination && legacy.Value is JsonObject source)
                {
                    foreach (var property in source.GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                                 .Select(group => group.Last()))
                        if (Find(destination, property.Key) is null)
                            destination[property.Key] = legacyExtensionDisabled
                                && string.Equals(property.Key, "enabled", StringComparison.OrdinalIgnoreCase)
                                    ? JsonValue.Create(false) : property.Value?.DeepClone();
                    if (legacyExtensionDisabled && Find(destination, "enabled") is null)
                        destination["enabled"] = false;
                }

                extensions.Remove(legacy.Key);
                changed = true;
            }
        }

        if (legacyExtensionDisabled)
        {
            var agentSection = RequireObject(candidate, "agents");
            var defaults = RequireObject(agentSection, "defaults");
            if (Find(defaults, "skills") is null)
            {
                defaults["skills"] = new JsonObject { ["enabled"] = false };
                changed = true;
            }
            else if (Find(defaults, "skills")?.Value is JsonObject settings && Find(settings, "enabled") is null)
            {
                settings["enabled"] = false;
                changed = true;
            }
        }
        if (changed)
            document.ReplaceWith(new ConfigDocument(candidate));
        return changed;
    }

    /// <summary>
    /// Persists an idempotent upgrade under the canonical writer's locks and backup policy.
    /// Invalid input leaves both backends untouched; persistence failures stop startup and follow
    /// the canonical writer's recovery policy.
    /// </summary>
    public static Task UpgradeAsync(PlatformConfigWriter writer, bool legacyExtensionDisabled = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.MutateDocumentAsync(document => Apply(document, legacyExtensionDisabled),
            "before-skills-core-upgrade", cancellationToken);
    }

    private static JsonObject RequireObject(JsonObject parent, string name)
    {
        if (Find(parent, name) is not { } entry)
        {
            var child = new JsonObject();
            parent[name] = child;
            return child;
        }
        return entry.Value as JsonObject
            ?? throw new InvalidOperationException($"Cannot migrate skills because '{name}' is not an object.");
    }

    private static KeyValuePair<string, JsonNode?>? Find(JsonObject parent, string name)
    {
        var matches = parent.Where(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException($"Cannot migrate ambiguous duplicate configuration property '{name}'.");
        return matches.Length == 0 ? null : matches[0];
    }
}
