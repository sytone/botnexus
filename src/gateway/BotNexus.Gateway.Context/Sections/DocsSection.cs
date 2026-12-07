using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Docs section's content and source dependencies.</summary>
public sealed class DocsSection() : ContextSection("docs", "Documentation", 100, ContextPlacement.Capability)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.DocsPath];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.Parameters.DocsPath, data.IsMinimal, data.ReadToolName);
    }

    /// <summary>Renders the Docs block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(string? docsPath, bool isMinimal, string readToolName)
    {
        _ = readToolName;
        var normalizedDocsPath = ContextText.NormalizeStructuredSection(docsPath);
        if (string.IsNullOrWhiteSpace(normalizedDocsPath) || isMinimal)
            return [];

        return
        [
            "## Documentation",
            $"BotNexus docs: {normalizedDocsPath}",
            "Mirror: https://docs.botnexus.ai",
            "Source: https://github.com/botnexus/botnexus",
            "Community: https://discord.com/invite/clawd",
            "Find new skills: https://clawhub.ai",
            "For BotNexus behavior, commands, config, or architecture: consult local docs first.",
            "When diagnosing issues, run `botnexus status` yourself when possible; only ask the user if you lack access (e.g., sandboxed).",
            ""
        ];
    }
}
