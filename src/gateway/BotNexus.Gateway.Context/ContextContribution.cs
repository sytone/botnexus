namespace BotNexus.Gateway.Context;

/// <summary>
/// Represents prompt contribution.
/// </summary>
public sealed record ContextContribution
{
    /// <summary>
    /// Optional producer metadata. Legacy contributions remain dynamically resolved; hosts may
    /// assign a conservative dynamic placement when no ownership/refresh contract was declared.
    /// </summary>
    public ContextSectionDefinition? Definition { get; init; }
    /// <summary>
    /// Gets or sets the order.
    /// </summary>
    public int? Order { get; init; }

    /// <summary>
    /// Gets or sets the lines.
    /// </summary>
    public IReadOnlyList<string> Lines { get; init; } = [];

    /// <summary>
    /// Gets or sets the section heading.
    /// </summary>
    public string? SectionHeading { get; init; }
}
