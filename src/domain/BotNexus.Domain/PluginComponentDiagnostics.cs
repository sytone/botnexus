namespace BotNexus.Domain.Plugins;

/// <summary>Bounded diagnostics shared by installed-plugin records and import policy.</summary>
public static class PluginComponentDiagnostics
{
    private static readonly string[] Categories = ["agents", "commands", "hooks", "mcp", "lsp"];

    /// <summary>Filters persisted categories to the stable vocabulary without publisher-controlled text.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> categories)
        => Categories.Where(category => categories.Contains(category, StringComparer.Ordinal)).ToArray();

    /// <summary>Explains inactive components without disclosing paths, commands or credentials.</summary>
    public static IReadOnlyList<string> Warnings(bool skillsOnly, IEnumerable<string> skipped)
        => !skillsOnly ? [] : new[] { "Skills-only support: foreign components remain inactive." }
            .Concat(Normalize(skipped).Select(category => $"Skipped {category}: preserved as inactive content (partial support)."))
            .ToArray();
}
