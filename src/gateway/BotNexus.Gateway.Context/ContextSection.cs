using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>
/// Shares metadata, identity-mode eligibility and revision framing across compiled producers.
/// Sections remain immutable and must include every additional rendering input in <see cref="Source"/>.
/// </summary>
public abstract class ContextSection(
    string id, string name, int order, ContextPlacement placement,
    string? xmlTag = null, string owner = "platform", ContextScope scope = ContextScope.Platform,
    ContextKind kind = ContextKind.Instruction, ContextVisibility visibility = ContextVisibility.Shared,
    int? maxBytes = null) : IContextSection
{
    /// <inheritdoc/>
    public ContextSectionDefinition Definition { get; } = new(
        id, name, owner, kind, scope, visibility, placement, order,
        scope == ContextScope.Platform && placement <= ContextPlacement.Capability
            ? ContextRefresh.Handle | ContextRefresh.SourceChange
            : ContextRefresh.Handle | ContextRefresh.Interaction | ContextRefresh.ToolBatch | ContextRefresh.SourceChange,
        maxBytes);

    /// <inheritdoc/>
    public int Order => Definition.Order;

    /// <inheritdoc/>
    public string SectionId => Definition.Id;

    /// <inheritdoc/>
    public string? XmlTag => xmlTag;

    /// <inheritdoc/>
    public virtual string? ResolveXmlTag(ContextResolutionContext context) => XmlTag;

    /// <summary>Increment when producer logic changes independently of its source inputs.</summary>
    protected virtual string Version => "1";

    /// <summary>Only the platform identity participates when all other context is disabled.</summary>
    protected virtual bool IncludeInIdentityMode => false;

    /// <summary>Additional source/tool eligibility, after the shared identity-mode check.</summary>
    protected virtual bool IsEligible(ContextResolutionContext context) => true;

    /// <summary>Dependencies beyond the shared mode, effective tool names and runtime capabilities.</summary>
    protected virtual IReadOnlyList<string?> Source(ContextResolutionContext context) => [];

    /// <inheritdoc/>
    public bool ShouldInclude(ContextResolutionContext context) =>
        (!context.IsIdentityOnly || IncludeInIdentityMode) && IsEligible(context);

    /// <inheritdoc/>
    public abstract IReadOnlyList<string> Build(ContextResolutionContext context);

    /// <inheritdoc/>
    public string GetSourceRevision(ContextResolutionContext context)
    {
        var data = context.Get<SystemContextData>("gateway");
        return ContextRevision.Compute(
            [Version, context.IsMinimal.ToString(), context.IsIdentityOnly.ToString(), context.Channel],
            (data?.RawToolNames ?? context.AvailableTools.ToList()).Order(StringComparer.Ordinal).ToArray(),
            data?.RuntimeCapabilities ?? [],
            Source(context));
    }

    private protected static SystemContextData GetGatewayData(ContextResolutionContext context) =>
        context.Get<SystemContextData>("gateway")
        ?? throw new InvalidOperationException("Resolved gateway context inputs are missing.");

    /// <summary>Frames selected file identities, contents and provenance for checksum-based reuse.</summary>
    protected static IReadOnlyList<string?> FileDependencies(IReadOnlyList<ContextFile> files) =>
        files.SelectMany(static file => new[] { file.Path, file.Content, file.Placement?.ToString() }).ToList();

    /// <summary>Keeps recurring-run agenda and conversation text in the same refresh dependency set.</summary>
    protected static IReadOnlyList<string?> ConversationDependencies(ConversationContext? conversation) =>
    [
        conversation?.ConversationId, conversation?.Title, conversation?.Purpose, conversation?.Instructions,
        conversation?.Todo, conversation?.RunStartedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
    ];

    /// <summary>Renders selected source files without changing their contents or provenance labels.</summary>
    public static IReadOnlyList<string> RenderFiles(IReadOnlyList<ContextFile> files, string heading, bool dynamic)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            return [];

        List<string> lines = [heading, ""];
        if (dynamic)
        {
            lines.Add("The following frequently-changing project context files are kept below the cache boundary when possible:");
            lines.Add(string.Empty);
        }
        else
        {
            lines.Add("The following project context files have been loaded:");
            if (files.Any(file => string.Equals(ContextFileOrdering.GetBasename(file.Path), "soul.md", StringComparison.Ordinal)))
                lines.Add("If SOUL.md is present, embody its persona and tone. Avoid stiff, generic replies; follow its guidance unless higher-priority instructions override it.");
            lines.Add(string.Empty);
        }

        foreach (var file in files)
        {
            lines.Add($"## {file.Path}");
            lines.Add(string.Empty);
            lines.Add(file.Content);
            lines.Add(string.Empty);
        }
        return lines;
    }

}
