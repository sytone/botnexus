using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;

namespace BotNexus.Domain.Serialization;

/// <summary>Names a legacy serialized field at an API or extension-manifest compatibility boundary.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed class ContextFieldAliasAttribute(string name) : Attribute
{
    /// <summary>The legacy wire name; the annotated property retains the canonical context name.</summary>
    public string Name { get; } = name;
}

/// <summary>
/// Adapts serialized field names without adding alias properties or mutable parsing state to domain records.
/// Configuration consumers still use the central provider; this adapter never opens configuration files.
/// </summary>
public static class ContextFieldAliases
{
    /// <summary>
    /// Reads legacy names with order-independent canonical precedence. Writes canonical names unless
    /// an API explicitly opts into transitional legacy output; extension manifests stay canonical.
    /// </summary>
    public static IJsonTypeInfoResolver CreateResolver(bool includeLegacyOutput = false)
    {
        var supplied = new ConditionalWeakTable<object, HashSet<string>>();
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Kind != JsonTypeInfoKind.Object)
                return;

            var fields = info.Properties.Select(property => (
                Property: property,
                Aliases: property.AttributeProvider?.GetCustomAttributes(typeof(ContextFieldAliasAttribute), false)
                    .Cast<ContextFieldAliasAttribute>().ToArray() ?? [])).Where(static field => field.Aliases.Length > 0).ToArray();
            if (fields.Length == 0)
                return;

            var begin = info.OnDeserializing;
            var finish = info.OnDeserialized;
            info.OnDeserializing = instance =>
            {
                supplied.Add(instance, new(StringComparer.Ordinal));
                begin?.Invoke(instance);
            };
            info.OnDeserialized = instance =>
            {
                finish?.Invoke(instance);
                supplied.Remove(instance);
            };

            foreach (var (property, aliases) in fields)
            {
                var setter = property.Set
                    ?? throw new InvalidOperationException($"Context field '{info.Type.FullName}.{property.Name}' requires a setter for alias input.");
                property.Set = (instance, value) =>
                {
                    supplied.GetOrCreateValue(instance).Add(property.Name);
                    setter(instance, value);
                };
                foreach (var declaration in aliases)
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(declaration.Name);
                    if (info.Properties.Any(candidate => string.Equals(candidate.Name, declaration.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"Duplicate context field alias '{declaration.Name}' on '{info.Type.FullName}'.");
                    var alias = info.CreateJsonPropertyInfo(property.PropertyType, declaration.Name);
                    alias.Get = property.Get;
                    alias.Set = (instance, value) =>
                    {
                        if (!supplied.GetOrCreateValue(instance).Contains(property.Name))
                            setter(instance, value);
                    };
                    alias.CustomConverter = property.CustomConverter;
                    alias.NumberHandling = property.NumberHandling;
                    alias.ShouldSerialize = (_, _) => includeLegacyOutput;
                    info.Properties.Add(alias);
                }
            }
        });
        return resolver;
    }
}
