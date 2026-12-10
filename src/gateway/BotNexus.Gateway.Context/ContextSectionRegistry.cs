using System.Reflection;

namespace BotNexus.Gateway.Context;

/// <summary>
/// Discovers immutable compiled producers once and fails startup for malformed or duplicate sections.
/// It does not load source files, external assemblies or executable plugins.
/// </summary>
public sealed class ContextSectionRegistry
{
    private static long _reflectionScans;

    private ContextSectionRegistry(IReadOnlyList<ContextSection> sections) => Sections = sections;

    /// <summary>Gateway startup touches this registry; later compositions reuse the same producers.</summary>
    public static ContextSectionRegistry Shared { get; } = Freeze(typeof(ContextSectionRegistry).Assembly);

    /// <summary>Number of candidate types inspected, so callers can verify discovery is startup-only.</summary>
    public static long ReflectionScans => Interlocked.Read(ref _reflectionScans);

    /// <summary>Frozen producer order: placement, section order, then ordinal identity for ties.</summary>
    public IReadOnlyList<ContextSection> Sections { get; }

    /// <summary>Scans explicitly supplied compiled assemblies, following the instruction-variant registry convention.</summary>
    public static ContextSectionRegistry Freeze(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        return FreezeTypes(assemblies.SelectMany(static assembly => assembly.GetTypes()));
    }

    /// <summary>Scopes malformed-discovery tests without placing invalid producers in the production registry.</summary>
    public static ContextSectionRegistry FreezeTypes(IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var sections = new List<ContextSection>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            Interlocked.Increment(ref _reflectionScans);
            if (!type.IsClass || type.IsAbstract || !typeof(ContextSection).IsAssignableFrom(type))
                continue;
            if (type.ContainsGenericParameters || type.GetConstructor(Type.EmptyTypes) is null)
                throw new InvalidOperationException($"Context section '{type.FullName}' requires a public parameterless constructor.");
            if (Activator.CreateInstance(type) is not ContextSection section)
                throw new InvalidOperationException($"Context section '{type.FullName}' could not be constructed.");
            ArgumentException.ThrowIfNullOrWhiteSpace(section.Definition.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(section.Definition.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(section.Definition.Owner);
            if (!ids.Add(section.SectionId))
                throw new InvalidOperationException($"Duplicate context section identity '{section.SectionId}'.");
            if (section.Definition.MaxBytes is <= 0)
                throw new InvalidOperationException($"Context section '{section.SectionId}' has an invalid byte budget.");
            sections.Add(section);
        }

        return new(sections.OrderBy(static section => section.Definition.Placement)
            .ThenBy(static section => section.Order)
            .ThenBy(static section => section.SectionId, StringComparer.Ordinal).ToList().AsReadOnly());
    }
}
