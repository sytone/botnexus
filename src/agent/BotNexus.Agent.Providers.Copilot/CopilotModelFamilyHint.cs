using BotNexus.Agent.Providers.Core.ModelFamilies;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Copilot model ids never contain "copilot", so the canonical instance and its transport ids are
/// the only evidence that a model is Copilot-served. Tenant instances keep their own ids and are not
/// hinted, matching the behaviour before the hint moved into this package.
/// </summary>
public sealed class CopilotModelFamilyHint : IProviderModelFamilyHint
{
    /// <inheritdoc />
    public string? FamilyFor(string providerId)
        => string.Equals(providerId, CopilotProviderInstances.Canonical, StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerId, "github-copilot-completions", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerId, "github-copilot-messages", StringComparison.OrdinalIgnoreCase)
            ? "copilot"
            : null;
}