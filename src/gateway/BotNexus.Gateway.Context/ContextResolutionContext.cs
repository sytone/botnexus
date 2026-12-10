namespace BotNexus.Gateway.Context;

/// <summary>
/// Represents prompt context.
/// </summary>
public sealed record ContextResolutionContext
{
    /// <summary>
    /// Gets or sets the workspace dir.
    /// </summary>
    public required string WorkspaceDir { get; init; }

    /// <summary>Handle/scope partition for snapshot reuse; never shared between unrelated sessions.</summary>
    public string CacheIdentity { get; init; } = string.Empty;

    /// <summary>Withholds owner-private producers before their content is resolved.</summary>
    public bool IsShared { get; init; }

    /// <summary>
    /// Gets or sets the context files.
    /// </summary>
    public IReadOnlyList<ContextFile> ContextFiles { get; init; } = [];

    /// <summary>
    /// Gets or sets the available tools.
    /// </summary>
    public IReadOnlySet<string> AvailableTools { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets a value indicating whether is minimal.
    /// </summary>
    public bool IsMinimal { get; init; }

    /// <summary>Suppresses every producer except the platform identity without bypassing discovery.</summary>
    public bool IsIdentityOnly { get; init; }

    /// <summary>
    /// Gets or sets the channel.
    /// </summary>
    public string? Channel { get; init; }

    /// <summary>
    /// Gets or sets the extensions.
    /// </summary>
    public IDictionary<string, object?> Extensions { get; init; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    public T? Get<T>(string key)
    {
        if (!Extensions.TryGetValue(key, out var value) || value is not T typed)
        {
            return default;
        }

        return typed;
    }
}
