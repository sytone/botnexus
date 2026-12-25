namespace BotNexus.Gateway.Context;

/// <summary>Resolves eligible producers into versioned snapshots before deterministic assembly.</summary>
public sealed class ContextPipeline(ContextSnapshotCache? snapshotCache = null, ContextPlacement legacyPlacement = ContextPlacement.Capability)
{
    private readonly List<IContextSection> _sections = [];
    private readonly List<IContextContributor> _contributors = [];
    private readonly ContextSnapshotCache _cache = snapshotCache ?? new();

    /// <summary>Registers a producer; its definition owns placement and within-zone ordering.</summary>
    public ContextPipeline Add(IContextSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        _sections.Add(section);
        return this;
    }

    /// <summary>Registers standalone extension producers without resolving their content yet.</summary>
    public ContextPipeline AddContributors(IEnumerable<IContextContributor> contributors)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        _contributors.AddRange(contributors);
        return this;
    }

    /// <summary>Serializes ordered sections without an application cache marker for standalone consumers.</summary>
    public string Build(ContextResolutionContext context) => string.Join("\n", BuildLines(context));

    /// <summary>Returns ordered serialized lines, including declared XML wrappers.</summary>
    public IReadOnlyList<string> BuildLines(ContextResolutionContext context) =>
        Compose(context).Sections.SelectMany(static section => section.Lines).ToList();

    /// <summary>
    /// Checks visibility before resolution, reuses valid snapshots, and fails explicitly for
    /// duplicate identities or exceeded budgets. A composition is published only after all producers succeed.
    /// </summary>
    public ContextComposition Compose(ContextResolutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _cache.SelectIdentity($"{context.WorkspaceDir}\n{context.CacheIdentity}\n{context.IsShared}");
        var resolved = new List<(ContextSectionSnapshot Snapshot, int Index)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var section in _sections)
            Resolve(section, section.Definition ?? LegacyDefinition(section.SectionId, section.Order), index++);

        foreach (var contributor in _contributors)
        {
            if (contributor.Target is not null || !contributor.ShouldInclude(context))
                continue;
            var contribution = contributor.GetContribution(context);
            var definition = contribution.Definition ?? LegacyDefinition(null, contribution.Order ?? contributor.Priority);
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(contribution.SectionHeading))
                lines.Add($"## {contribution.SectionHeading}");
            lines.AddRange(contribution.Lines);
            Resolve(new LambdaContextSection(definition.Order, _ => lines, definition: definition), definition, index++);
        }

        return new ContextComposition
        {
            Sections = resolved.OrderBy(static entry => entry.Snapshot.Definition.Placement)
                .ThenBy(static entry => entry.Snapshot.Definition.Order)
                .ThenBy(static entry => entry.Index)
                .Select(static entry => entry.Snapshot).ToList().AsReadOnly()
        };

        ContextSectionDefinition LegacyDefinition(string? id, int order) => new(
            id ?? $"legacy-{index}", id ?? "Legacy contribution", "extension",
            ContextKind.Context, ContextScope.Session, ContextVisibility.Shared,
            legacyPlacement, order, ContextRefresh.Interaction | ContextRefresh.ToolBatch);

        void Resolve(IContextSection section, ContextSectionDefinition definition, int position)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Owner);
            if (definition.MaxBytes is <= 0)
                throw new ArgumentOutOfRangeException(nameof(definition), $"Prompt section '{definition.Id}' has an invalid budget.");
            if (!ids.Add(definition.Id))
                throw new InvalidOperationException($"Duplicate prompt section identity '{definition.Id}'.");
            if ((context.IsShared && definition.Visibility == ContextVisibility.OwnerPrivate) || !section.ShouldInclude(context))
                return;
            var snapshot = _cache.Resolve(section, definition, context);
            if (snapshot.Lines.Count > 0)
                resolved.Add((snapshot, position));
        }
    }
}
