namespace BotNexus.Gateway.Context;

/// <summary>
/// A prompt section backed by a delegate that lazily builds its content lines.
/// Supports an optional <see cref="SectionId"/> for override resolution and
/// an optional <see cref="XmlTag"/> for XML wrapping in the assembled prompt.
/// </summary>
public sealed class LambdaContextSection : IContextSection
{
    private readonly Func<ContextResolutionContext, IReadOnlyList<string>> _buildFunc;
    private readonly Func<ContextResolutionContext, bool>? _shouldIncludeFunc;

    /// <summary>
    /// Creates a new <see cref="LambdaContextSection"/> with the given order and build delegate.
    /// </summary>
    /// <param name="order">Ordering position within the pipeline.</param>
    /// <param name="buildFunc">Delegate that produces the prompt lines.</param>
    /// <param name="sectionId">Optional stable identifier for override resolution.</param>
    /// <param name="shouldIncludeFunc">Optional predicate controlling inclusion. Defaults to always included.</param>
    /// <param name="xmlTag">Optional XML tag name for wrapping this section's output.</param>
    public LambdaContextSection(
        int order,
        Func<ContextResolutionContext, IReadOnlyList<string>> buildFunc,
        string? sectionId = null,
        Func<ContextResolutionContext, bool>? shouldIncludeFunc = null,
        string? xmlTag = null,
        ContextSectionDefinition? definition = null,
        Func<ContextResolutionContext, string?>? sourceRevision = null)
    {
        ArgumentNullException.ThrowIfNull(buildFunc);
        Order = order;
        _buildFunc = buildFunc;
        SectionId = sectionId;
        _shouldIncludeFunc = shouldIncludeFunc;
        XmlTag = xmlTag;
        Definition = definition;
        _sourceRevision = sourceRevision;
    }

    private readonly Func<ContextResolutionContext, string?>? _sourceRevision;

    /// <inheritdoc/>
    public ContextSectionDefinition? Definition { get; }

    /// <inheritdoc/>
    public string? GetSourceRevision(ContextResolutionContext context) => _sourceRevision?.Invoke(context);

    /// <inheritdoc/>
    public int Order { get; }

    /// <inheritdoc/>
    public string? SectionId { get; }

    /// <inheritdoc/>
    public string? XmlTag { get; }

    /// <inheritdoc/>
    public bool ShouldInclude(ContextResolutionContext context) =>
        _shouldIncludeFunc?.Invoke(context) ?? true;

    /// <inheritdoc/>
    public IReadOnlyList<string> Build(ContextResolutionContext context) =>
        _buildFunc(context);
}
