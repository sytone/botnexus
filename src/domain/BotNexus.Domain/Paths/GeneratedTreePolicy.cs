namespace BotNexus.Domain.Paths;

/// <summary>
/// The single name policy for directories that workspace navigation (glob, grep, directory listing,
/// Portal file search and skill linked-file listing) never descends into on its own.
/// </summary>
/// <remarks>
/// <para>
/// These trees are generated, vendored or tool metadata rather than content an agent or a person is
/// navigating: dot-directories (which includes <c>.git</c>, <c>.venv</c> and editor state),
/// <c>node_modules</c>, and Python's <c>__pycache__</c> and <c>__pypackages__</c>. They are also
/// routinely the largest subtrees in a workspace, so walking them first and bounding results
/// afterwards made a capped search cost the whole tree.
/// </para>
/// <para>
/// This is a navigation policy, not a security policy. Security validation and trust catalogs keep
/// their own, deliberately different, rules because they must see content that navigation hides.
/// </para>
/// </remarks>
public static class GeneratedTreePolicy
{
    /// <summary>
    /// Returns <see langword="true"/> when a directory with this name should be listed but not walked
    /// unless the caller explicitly asked for it. Comparison is case-insensitive because Windows and
    /// macOS treat <c>NODE_MODULES</c> and <c>node_modules</c> as the same directory.
    /// </summary>
    /// <param name="name">A single path segment, not a path.</param>
    public static bool IsPruned(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith('.')
            || string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "__pycache__", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "__pypackages__", StringComparison.OrdinalIgnoreCase);
    }
}
