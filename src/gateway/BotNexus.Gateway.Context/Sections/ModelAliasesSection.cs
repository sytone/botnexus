using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the ModelAliases section's content and source dependencies.</summary>
public sealed class ModelAliasesSection() : ContextSection(
    "model-aliases", "Model aliases", 80, ContextPlacement.Runtime,
    owner: "runtime", scope: ContextScope.Session, kind: ContextKind.Context)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => GetGatewayData(context).Parameters.ModelAliasLines ?? [];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        if (data.Parameters.ModelAliasLines is not { Count: > 0 } || data.IsMinimal)
        {
            return [string.Empty];
        }

        var lines = new List<string>
        {
            string.Empty,
            "## Model Aliases",
            "Prefer aliases when specifying model overrides; full provider/model is also accepted."
        };
        lines.AddRange(data.Parameters.ModelAliasLines.Select(ContextText.NormalizeStructuredSection).Where(static line => !string.IsNullOrWhiteSpace(line)));
        lines.Add(string.Empty);
        return lines;
    }
}
