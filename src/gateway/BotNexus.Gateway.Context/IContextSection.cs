namespace BotNexus.Gateway.Context;

/// <summary>
/// Defines the contract for a prompt section that contributes lines to the system prompt.
/// </summary>
public interface IContextSection
{
    /// <summary>
    /// Gets the ordering position of this section within the prompt pipeline.
    /// Lower values appear earlier in the assembled prompt.
    /// </summary>
    int Order { get; }

    /// <summary>
    /// Metadata for versioned composition. Legacy extension sections may omit it; the composer
    /// assigns an invocation-local identity and never assumes their content is revision-stable.
    /// </summary>
    ContextSectionDefinition? Definition => null;

    /// <summary>
    /// Cheap dependency revision used to skip rendering unchanged content. Null requires resolution
    /// on every composition; a producer must not return a revision that omits any rendering input.
    /// </summary>
    string? GetSourceRevision(ContextResolutionContext context) => null;

    /// <summary>
    /// Gets the optional stable identifier for this section. Used for override resolution
    /// and diagnostics. Null indicates an anonymous section that cannot be overridden.
    /// </summary>
    string? SectionId => null;

    /// <summary>
    /// Gets the optional XML tag name used to wrap this section's output in the assembled prompt.
    /// When non-null, the pipeline wraps the section output in &lt;tag&gt;...&lt;/tag&gt;.
    /// Null means no wrapping (content emitted raw — used for user workspace files).
    /// </summary>
    string? XmlTag => null;

    /// <summary>Resolves the wrapper for this composition; identity-only context may deliberately be unwrapped.</summary>
    string? ResolveXmlTag(ContextResolutionContext context) => XmlTag;

    /// <summary>
    /// Determines whether this section should be included given the current prompt context.
    /// </summary>
    bool ShouldInclude(ContextResolutionContext context);

    /// <summary>
    /// Builds the prompt lines for this section.
    /// </summary>
    IReadOnlyList<string> Build(ContextResolutionContext context);
}
