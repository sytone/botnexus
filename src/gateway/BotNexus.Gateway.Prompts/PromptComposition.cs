using System.Security.Cryptography;
using System.Text;

namespace BotNexus.Gateway.Prompts;

/// <summary>Resolved, immutable content and diagnostic revisions for one eligible producer.</summary>
/// <param name="Definition">Source-owned metadata.</param>
/// <param name="SourceRevision">Revision of the inputs, null for legacy producers without a cheap revision.</param>
/// <param name="Checksum">Hash of serialized model-visible content, not injected into that content.</param>
/// <param name="Utf8Bytes">Serialized size including any XML wrapper.</param>
/// <param name="Lines">Owned read-only copy of rendered lines.</param>
public sealed record PromptSectionSnapshot(
    PromptSectionDefinition Definition,
    string? SourceRevision,
    string Checksum,
    int Utf8Bytes,
    IReadOnlyList<string> Lines)
{
    /// <summary>Serialization wrapper, included in snapshot eligibility and checksum.</summary>
    public string? XmlTag { get; init; }
}

/// <summary>Composition manifest with stable and dynamic text kept distinct until serialization.</summary>
public sealed record PromptComposition
{
    /// <summary>Application marker; it is not an instruction section or a provider cache directive.</summary>
    public const string CacheBoundary = "<!-- BOTNEXUS_CACHE_BOUNDARY -->";

    /// <summary>Ordered resolved sections, without timestamps or checksums in the model prompt.</summary>
    public required IReadOnlyList<PromptSectionSnapshot> Sections { get; init; }

    /// <summary>None-mode compositions carry only identity and do not expose a cache marker.</summary>
    public bool IncludeCacheBoundary { get; init; } = true;

    /// <summary>Deterministic core/world/agent/capability prefix.</summary>
    public string StablePrefix => Render(Sections.Where(static s => s.Definition.Placement <= PromptPlacement.Capability));

    /// <summary>Runtime, selected memory, skills and conversation working context.</summary>
    public string DynamicContext => Render(Sections.Where(static s => s.Definition.Placement > PromptPlacement.Capability));

    /// <summary>Final system text; history and structured tools remain separate provider inputs.</summary>
    public string Text => string.Join("\n", new[] { StablePrefix, IncludeCacheBoundary ? CacheBoundary : string.Empty, DynamicContext }
        .Where(static text => text.Length > 0));

    internal static string Render(IEnumerable<PromptSectionSnapshot> sections) =>
        string.Join("\n", sections.SelectMany(static s => s.Lines).Where(static line => line.Length > 0));
}

/// <summary>
/// Handle-local snapshot reuse. The owner serializes composition and invalidation at safe
/// boundaries. A changed cache identity clears all entries before any private content is resolved.
/// </summary>
public sealed class PromptSnapshotCache
{
    private readonly Dictionary<string, PromptSectionSnapshot> _snapshots = new(StringComparer.Ordinal);
    private string? _identity;

    /// <summary>Marks one producer stale; no source reads or rebuilds occur on the notifying path.</summary>
    public void Invalidate(string sectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionId);
        _snapshots.Remove(sectionId);
    }

    internal void SelectIdentity(string identity)
    {
        if (string.Equals(_identity, identity, StringComparison.Ordinal))
            return;
        _snapshots.Clear();
        _identity = identity;
    }

    internal PromptSectionSnapshot Resolve(
        IPromptSection section, PromptSectionDefinition definition, PromptContext context)
    {
        var revision = section.GetSourceRevision(context);
        _snapshots.TryGetValue(definition.Id, out var previous);
        if (revision is not null && previous is not null
            && previous.Definition == definition && previous.SourceRevision == revision && previous.XmlTag == section.XmlTag)
            return previous;

        var content = section.Build(context);
        var lines = content.Any(static line => line.Length > 0)
            ? string.IsNullOrEmpty(section.XmlTag)
                ? content.ToArray()
                : new[] { $"<{section.XmlTag}>" }.Concat(content).Append($"</{section.XmlTag}>").ToArray()
            : [];
        var text = string.Join("\n", lines.Where(static line => line.Length > 0));
        var bytes = Encoding.UTF8.GetBytes(text);
        if (definition.MaxBytes is { } limit && bytes.Length > limit)
            throw new InvalidOperationException(
                $"Prompt section '{definition.Id}' requires {bytes.Length} UTF-8 bytes, exceeding its {limit}-byte budget.");
        var checksum = Convert.ToHexString(SHA256.HashData(bytes));
        if (previous is not null && previous.Definition == definition
            && previous.SourceRevision == revision && previous.Checksum == checksum && previous.XmlTag == section.XmlTag
            && previous.Lines.SequenceEqual(lines, StringComparer.Ordinal))
            return previous;
        var snapshot = new PromptSectionSnapshot(
            definition, revision, checksum, bytes.Length, Array.AsReadOnly(lines)) { XmlTag = section.XmlTag };
        _snapshots[definition.Id] = snapshot;
        return snapshot;
    }
}
